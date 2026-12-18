//! Admission telemetry. Only an explicit, separately armed trial can offer a job.
//! The wire format and the outcome horizon are checked by chaser-lab/adaptive.py.
use super::{
    IN_WAIT, WORKERS, avail_memory_headroom, bulk_building, making_now, startup_active, waiting,
};
use std::sync::OnceLock;
use std::sync::atomic::{AtomicBool, Ordering::Relaxed};
use std::time::Instant;

const OUTSIDE: u16 = 1;
const LATE: u16 = 2;
const WAIT: u16 = 4;
const BUSY: u16 = 8;
const RAM: u16 = 16;
const COMMIT: u16 = 32;
const CARD: u16 = 64;
const UNKNOWN: u16 = 128;
const OFFER: u16 = 256;
const BATCH: usize = 60;
const HORIZON: u64 = 3;
const RECOVERY: u8 = 15;

// Synchronous trace output on the presenting thread skewed every 60th
// interval. Reserve just over 90 minutes at 30 FPS only for opted-in runs.
const BLOCKS: usize = 2800;
static TRACE: OnceLock<Trace> = OnceLock::new();

struct Block {
    ns: u64,
    peak_ns: u64,
    flags: [u16; BATCH],
}

struct Trace {
    blocks: Box<[OnceLock<Block>]>,
    invalid: AtomicBool,
    flushed: AtomicBool,
}

impl Trace {
    fn new(count: usize) -> Self {
        Self {
            blocks: (0..count).map(|_| OnceLock::new()).collect(),
            invalid: AtomicBool::new(false),
            flushed: AtomicBool::new(false),
        }
    }

    fn record(&self, index: usize, block: Block) {
        if !self
            .blocks
            .get(index)
            .is_some_and(|cell| cell.set(block).is_ok())
        {
            self.invalid.store(true, Relaxed);
        }
    }

    fn drain(&self, mut write: impl FnMut(usize, &Block)) -> Option<usize> {
        if self.flushed.swap(true, Relaxed) {
            return None;
        }
        let mut count = 0;
        for (i, cell) in self.blocks.iter().enumerate() {
            if let Some(block) = cell.get() {
                write((i + 1) * BATCH, block);
                count += 1;
            }
        }
        Some(count)
    }
}

pub(crate) fn finish() {
    if let Some(trace) = TRACE.get() {
        let start = Instant::now();
        if let Some(blocks)=trace.drain(|end, block| {
            tracing::info!(end, ns=block.ns, peak_ns=block.peak_ns, flags=?block.flags, "Chaser adaptive v2");
        }) {
            tracing::info!(blocks, invalid=trace.invalid.load(Relaxed),
                bytes=std::mem::size_of_val(&*trace.blocks), flush_us=start.elapsed().as_micros() as u64,
                "Chaser adaptive v2 end_of_trace");
        }
    }
}

struct Sample {
    dt: u32,
    active: bool,
    blocked: bool,
    busy: bool,
    memory: Option<(u64, u64)>,
    card_room: Option<bool>,
    pressure: bool,
}

impl Sample {
    fn flags(&self) -> u16 {
        let mut flags = 0;
        if !self.active {
            flags |= OUTSIDE;
        }
        if self.dt >= 40_000 {
            flags |= LATE;
        }
        if self.blocked {
            flags |= WAIT;
        }
        if self.busy {
            flags |= BUSY;
        }
        if let Some((commit, ram)) = self.memory {
            if ram < super::startup::RESERVE {
                flags |= RAM;
            }
            if commit < super::startup::RESERVE {
                flags |= COMMIT;
            }
        } else {
            flags |= UNKNOWN;
        }
        if self.card_room.is_none() {
            flags |= UNKNOWN;
        }
        if self.pressure || self.card_room == Some(false) {
            flags |= CARD;
        }
        flags
    }
}

pub(crate) struct Adaptive {
    count: u64,
    clean: u8,
    capacity_epoch: u64,
    trial: Option<super::assist::Trial>,
    flags: [u16; BATCH],
    ns: u64,
    peak_ns: u64,
}

impl Adaptive {
    fn new() -> Self {
        Self {
            count: 0,
            clean: 0,
            capacity_epoch: 0,
            trial: super::assist::Trial::from_env(),
            flags: [0; BATCH],
            ns: 0,
            peak_ns: 0,
        }
    }

    pub(crate) fn from_env() -> Option<Self> {
        if super::assist::learning() {
            if super::assist::spent() {
                return None;
            }
            // Player assist does not allocate or flush the lab's long trace.
            let state = Self::new();
            return state.trial.is_some().then_some(state);
        }
        (std::env::var("CHASER_ADAPTIVE").as_deref() == Ok("observe")).then(|| {
            TRACE.get_or_init(|| Trace::new(BLOCKS));
            Self::new()
        })
    }

    fn observe(&mut self, sample: Sample) -> bool {
        let mut flags = sample.flags();
        self.clean = if flags == 0 {
            self.clean.saturating_add(1)
        } else {
            0
        };
        self.count += 1;
        // Fixed, disjoint opportunities for all recovery policies. The outcome
        // is the NEXT three intervals. Never use any of them to make this offer.
        if self.count % HORIZON == 0 && self.clean >= RECOVERY {
            flags |= OFFER;
        }
        self.flags[((self.count - 1) % BATCH as u64) as usize] = flags;
        self.count % BATCH as u64 == 0
    }

    pub(crate) fn present(&mut self, dt: u32, draws: u64, wait_us: u64) {
        // Once the sole player offer is spent, later presents need no more
        // admission samples. Independent lab observation continues as usual.
        if super::assist::learning() && super::assist::spent() {
            return;
        }
        let start = Instant::now();
        let full = self.observe(Sample {
            dt,
            active: draws >= 500 && !startup_active() && !bulk_building(),
            blocked: wait_us != 0 || IN_WAIT.load(Relaxed) != 0,
            busy: WORKERS.load(Relaxed) == 0 || waiting() != 0 || making_now() != 0,
            memory: avail_memory_headroom(),
            card_room: crate::cardmem::observed_figures().map(|f| f.used < f.target()),
            pressure: crate::cardmem::pressure_level() != 0,
        });
        let flags = self.flags[((self.count - 1) % BATCH as u64) as usize];
        let clear = if super::assist::learning() {
            let veto = crate::host::retirement::capacity_veto(&mut self.capacity_epoch);
            !veto && flags & !OFFER == 0
        } else {
            super::observer::retry_sample(flags & !OFFER, &mut self.capacity_epoch)
        };
        if let Some(trial) = &mut self.trial {
            trial.sample(clear, self.capacity_epoch);
        }
        let cost = start.elapsed().as_nanos() as u64;
        self.ns += cost;
        self.peak_ns = self.peak_ns.max(cost);
        if full {
            if let Some(trace) = TRACE.get() {
                trace.record(
                    self.count as usize / BATCH - 1,
                    Block {
                        ns: self.ns,
                        peak_ns: self.peak_ns,
                        flags: self.flags,
                    },
                );
            }
            self.ns = 0;
            self.peak_ns = 0;
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn shutdown_trace_is_bounded_and_only_flushed_once() {
        let trace = Trace::new(1);
        let block = || Block {
            ns: 100,
            peak_ns: 50,
            flags: [0; BATCH],
        };
        trace.record(0, block());
        assert!(!trace.invalid.load(Relaxed));
        trace.record(1, block());
        assert!(trace.invalid.load(Relaxed));
        let mut ends = Vec::new();
        assert_eq!(trace.drain(|end, _| ends.push(end)), Some(1));
        assert_eq!(trace.drain(|_, _| panic!("duplicate flush")), None);
        assert_eq!(ends, [60]);
        assert!(std::mem::size_of::<OnceLock<Block>>() * BLOCKS < 512 * 1024);
    }
    fn clear() -> Sample {
        Sample {
            dt: 33_333,
            active: true,
            blocked: false,
            busy: false,
            memory: Some((8 << 30, 8 << 30)),
            card_room: Some(true),
            pressure: false,
        }
    }
    #[test]
    fn pressure_is_independent_and_missing_data_fails_closed() {
        assert_eq!(clear().flags(), 0);
        assert_eq!(
            Sample {
                memory: None,
                ..clear()
            }
            .flags(),
            UNKNOWN
        );
        assert_eq!(
            Sample {
                card_room: None,
                ..clear()
            }
            .flags(),
            UNKNOWN
        );
        assert_eq!(
            Sample {
                card_room: Some(false),
                ..clear()
            }
            .flags(),
            CARD
        );
        assert_eq!(
            Sample {
                memory: Some((1, 8 << 30)),
                ..clear()
            }
            .flags(),
            COMMIT
        );
        assert_eq!(
            Sample {
                memory: Some((8 << 30, 1)),
                ..clear()
            }
            .flags(),
            RAM
        );
        assert_eq!(
            Sample {
                dt: 40_000,
                active: false,
                busy: true,
                blocked: true,
                pressure: true,
                ..clear()
            }
            .flags(),
            OUTSIDE | LATE | BUSY | WAIT | CARD
        );
    }
    #[test]
    fn one_slot_recovers_across_blocks_and_cannot_see_the_future() {
        let mut a = Adaptive::new();
        for n in 1..=60 {
            assert_eq!(a.observe(clear()), n == 60);
        }
        assert_eq!(a.flags.iter().filter(|&&v| v == OFFER).count(), 16);
        a.observe(Sample {
            busy: true,
            ..clear()
        });
        assert_eq!(a.flags[59], OFFER);
        for _ in 62..=78 {
            a.observe(clear());
        }
        assert_eq!(a.flags[0], BUSY);
        assert!(a.flags[1..17].iter().all(|&v| v == 0));
        assert_eq!(a.flags[17], OFFER);
    }
}
