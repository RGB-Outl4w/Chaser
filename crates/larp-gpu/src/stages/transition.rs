//! Chaser-only transition measurements. CPU phases can overlap across threads.
//! GPU ticks are always differenced on a single calibrated queue.
use std::sync::{
    OnceLock,
    atomic::{AtomicU64, Ordering::Relaxed},
};

const MIB: u64 = 1 << 20;
pub(crate) fn transfers() -> bool {
    static ON: OnceLock<bool> = OnceLock::new();
    *ON.get_or_init(|| std::env::var("CHASER_TRANSFERS").as_deref() == Ok("1"))
}

// Keep the original transfer trial intact, but allow a deadline without
// changing batching, forecasting or the cache trim policy.
pub(crate) fn compact_budget() -> bool {
    static ON: OnceLock<bool> = OnceLock::new();
    *ON.get_or_init(|| transfers() || std::env::var("CHASER_COMPACT_BUDGET").as_deref() == Ok("1"))
}

pub(crate) fn early_trim() -> bool {
    static ON: OnceLock<bool> = OnceLock::new();
    *ON.get_or_init(|| transfers() && std::env::var("CHASER_EARLY_TRIM").as_deref() == Ok("1"))
}

pub(crate) fn try_mip_trim() -> bool {
    static ON: OnceLock<bool> = OnceLock::new();
    *ON.get_or_init(|| transfers() || std::env::var("CHASER_TRY_MIP_TRIM").as_deref() == Ok("1"))
}

static LATE: AtomicU64 = AtomicU64::new(u64::MAX);

pub(crate) fn recovering(frame: u64) -> bool {
    matches!(frame.checked_sub(LATE.load(Relaxed)), Some(0 | 1))
}

#[derive(Default)]
pub(crate) struct Growth {
    last: Option<(u64, u64)>,
    estimate: u64,
}

impl Growth {
    // Use only adjacent samples. Decay quickly after a burst. Never treat a
    // missing memory sample or a long pause as an allocation.
    pub(crate) fn update(&mut self, frame: u64, used: u64) -> u64 {
        let previous = std::mem::replace(&mut self.last, (used != 0).then_some((frame, used)));
        self.estimate = match previous {
            Some((at, before)) if used != 0 && frame.checked_sub(at) == Some(1) => used
                .saturating_sub(before)
                .max(self.estimate / 2)
                .min(128 * MIB),
            _ => 0,
        };
        self.estimate
    }
}

pub(crate) fn shortfall(used: u64, target: u64, reserve: u64, growth: u64, slack: u64) -> u64 {
    // The existing pressure path handles today's deficit. Only the extra
    // forecast demand may cause an early cache retirement.
    let demand = used.saturating_add(reserve).saturating_add(growth);
    demand
        .saturating_sub(target)
        .saturating_sub(slack)
        .min(growth)
        .min(8 * MIB)
}

pub(crate) fn device_times(sent: u64, begin: u64, end: u64, hz: u64) -> Option<(u64, u64)> {
    if sent == 0 || hz == 0 {
        return None;
    }
    let micros = |ticks: u64| u64::try_from(u128::from(ticks) * 1_000_000 / u128::from(hz)).ok();
    Some((
        micros(begin.checked_sub(sent)?)?,
        micros(end.checked_sub(begin)?)?,
    ))
}

// Samples retain their origin token. Drop rather than block the title if a
// diagnostic runs behind, including during teardown or paused presentation.
#[derive(Clone, Copy)]
struct Memory {
    frame: u64,
    card: crate::cardmem::Figures,
    pool: u64,
    pool_budget: u64,
    refused: u64,
}

static MEMORY: std::sync::Mutex<std::collections::VecDeque<Memory>> =
    std::sync::Mutex::new(std::collections::VecDeque::new());
static DROPPED: AtomicU64 = AtomicU64::new(0);

pub(crate) fn memory(frame: u64, card: crate::cardmem::Figures, pool: u64, pool_budget: u64, refused: u64) {
    if let Ok(mut q) = MEMORY.try_lock() && q.len() < 32 {
        q.push_back(Memory { frame, card, pool, pool_budget, refused });
    } else {
        DROPPED.fetch_add(1, Relaxed);
    }
}

fn log_memory() {
    let mut batch = [None; 32];
    if let Ok(mut q) = MEMORY.try_lock() {
        for (slot, sample) in batch.iter_mut().zip(q.drain(..)) {
            *slot = Some(sample);
        }
    }
    for Memory { frame, card, pool, pool_budget, refused } in batch.into_iter().flatten() {
        tracing::info!(frame, used = card.used, budget = card.budget, target = card.target(),
            system = card.system, pool, pool_budget, refused, "Chaser memory sample");
    }
    let dropped = DROPPED.swap(0, Relaxed);
    if dropped != 0 {
        tracing::info!(dropped, "Chaser missing memory samples");
    }
}

#[derive(Default)]
pub(crate) struct Block {
    first: u64,
    values: Vec<u64>,
}

impl Block {
    fn add(&mut self, frame: u64, interval: u64) -> Option<(u64, Vec<u64>)> {
        let gap = !self.values.is_empty()
            && self.first.checked_add(self.values.len() as u64) != Some(frame);
        let prior = gap.then(|| (self.first, std::mem::take(&mut self.values)));
        if self.values.is_empty() {
            self.first = frame;
        }
        self.values.push(interval);
        if self.values.len() == 60 {
            Some((self.first, std::mem::take(&mut self.values)))
        } else {
            prior
        }
    }
    pub(crate) fn present(&mut self, frame: u64, interval: u64, present: u64) {
        if super::memory_timing() {
            log_memory();
        }
        if interval >= 40_000 {
            LATE.store(frame, Relaxed);
        }
        crate::mips::transition::report(frame);
        crate::mips::pages::report(frame);
        crate::texheap::stream::report(frame);
        static SERIES: OnceLock<bool> = OnceLock::new();
        if *SERIES.get_or_init(|| std::env::var("CHASER_INTERVALS").as_deref() == Ok("1"))
            && let Some((first, values)) = self.add(frame, interval)
        {
            tracing::info!(first, intervals_us=?values, "Chaser present block");
        }
        if !super::enabled() {
            return;
        }
        let [
            relay,
            fence,
            execute,
            residency,
            copy,
            back,
            pacing,
            oversleep,
            trim,
            resolve,
            sync,
            late,
            early,
            catch_up,
            compact,
        ] = std::array::from_fn(|i| SAMPLES[i].swap(0, Relaxed));
        if interval >= 40_000 || relay >= 8_000 || fence >= 8_000 || oversleep >= 1_500 {
            tracing::info!(
                frame,
                interval_us = interval,
                present_us = present,
                relay_us = relay,
                fence_us = fence,
                execute_us = execute,
                residency_us = residency,
                copy_us = copy,
                readback_us = back,
                pacing_us = pacing,
                oversleep_us = oversleep,
                trim_us = trim,
                compact_us = compact,
                resolve_us = resolve,
                sync_us = sync,
                deferred = late,
                early,
                catch_up,
                inflight = crate::host::started().saturating_sub(crate::host::finished()),
                "Chaser transition CPU"
            );
        }
    }
}

#[derive(Clone, Copy)]
pub(crate) enum Work {
    Relay,
    Fence,
    Execute,
    Residency,
    Copy,
    Readback,
    Pacing,
    Oversleep,
    Trim,
    Resolve,
    Sync,
    Deferred,
    Early,
    CatchUp,
    Compact,
}
const COUNTERS: usize = Work::Compact as usize + 1;
static SAMPLES: [AtomicU64; COUNTERS] = [const { AtomicU64::new(0) }; COUNTERS];
impl Work {
    pub(crate) fn add(self, value: u64) {
        if value != 0 && super::enabled() {
            SAMPLES[self as usize].fetch_add(value, Relaxed);
        }
    }
    pub(crate) fn time(self) -> Timer {
        Timer(self, super::now())
    }
}
pub(crate) struct Timer(Work, u64);
impl Drop for Timer {
    fn drop(&mut self) {
        if self.1 != 0 {
            self.0.add(super::now().saturating_sub(self.1));
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn forecast_only_uses_recent_growth_and_survives_budget_changes() {
        let mut m = Growth::default();
        assert_eq!(m.update(1, 200 * MIB), 0);
        assert_eq!(m.update(2, 240 * MIB), 40 * MIB);
        assert_eq!(m.update(3, 380 * MIB), 128 * MIB);
        assert_eq!(m.update(4, 360 * MIB), 64 * MIB);
        assert_eq!(m.update(12, 380 * MIB), 0);
        assert_eq!(m.update(13, 0), 0);
        assert_eq!(m.update(14, 500 * MIB), 0);
    }
    #[test]
    fn only_trim_for_a_predicted_shortfall_without_counting_slack_twice() {
        assert_eq!(shortfall(500, 700, 100, 50, 0), 0);
        assert_eq!(shortfall(500, 700, 100, 128, 24), 4);
        assert_eq!(shortfall(570, 700, 100, 128, 99), 0);
        assert_eq!(shortfall(620, 700, 100, 0, 0), 0);
        assert_eq!(shortfall(600, 700, 100, 128 * MIB, 0), 8 * MIB);
    }
    #[test]
    fn replay_blocks_do_not_join_gaps_or_duplicate_frames() {
        let mut block = Block::default();
        assert!(block.add(17, 44_001).is_none());
        assert!(block.add(18, 30_000).is_none());
        assert_eq!(block.add(20, 34_000), Some((17, vec![44_001, 30_000])));
        assert_eq!(block.add(20, 36_000), Some((20, vec![34_000])));
        for n in 21..=78 {
            assert!(block.add(n, 33_333).is_none());
        }
        let (first, values) = block.add(79, 45_123).unwrap();
        assert_eq!((first, values.len(), values[59]), (20, 60, 45_123));
    }
    #[test]
    fn same_clock_span_does_not_count_queue_delay_as_execution() {
        assert_eq!(
            device_times(1000, 2500, 4600, 1_000_000),
            Some((1500, 2100))
        );
        assert_eq!(device_times(0, 2500, 4600, 1_000_000), None);
        assert_eq!(device_times(3000, 2500, 4600, 1_000_000), None);
        assert_eq!(device_times(500, 2500, 1000, 1_000_000), None);
        assert_eq!(device_times(100, 2500, 4600, 0), None);
    }
}
