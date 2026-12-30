//! Opt-in, shutdown-only flight recorder. IDs and clocks only. No resource data.
use super::{Late, Line};
use std::io::{BufWriter, Write};
use std::sync::{
    Mutex, OnceLock,
    atomic::{AtomicBool, AtomicU64, Ordering::Relaxed},
};
use windows_sys::Win32::System::Performance::{QueryPerformanceCounter, QueryPerformanceFrequency};

// Use the existing periodic totals even on runs without per-event clocks
// and per-frame memory probes. This switch adds no code to relay_wait.
pub(crate) fn totals() -> bool {
    static ON: OnceLock<bool> = OnceLock::new();
    *ON.get_or_init(|| std::env::var("CHASER_QUEUE_TOTALS").as_deref() == Ok("1"))
}

// High bits count entries, low bits count currently sleeping submitters.
// A sample must veto both an open wait and a wait wholly between presents.
static CAPACITY: AtomicU64 = AtomicU64::new(0);
static WATCH: AtomicBool = AtomicBool::new(false);

pub(crate) fn watch_capacity() {
    WATCH.store(true, Relaxed);
}
pub(super) fn capacity_begin() -> bool {
    let watched = WATCH.load(Relaxed);
    if watched {
        CAPACITY.fetch_add((1 << 32) + 1, Relaxed);
    }
    watched
}
pub(super) fn capacity_end() {
    CAPACITY.fetch_sub(1, Relaxed);
}
pub(crate) fn capacity_veto(previous: &mut u64) -> bool {
    let now = CAPACITY.load(Relaxed);
    let changed = now != *previous;
    *previous = now;
    changed || now as u32 != 0
}

const N: usize = 65536;
static TRACE: OnceLock<Trace> = OnceLock::new();
static ACTIVE: AtomicBool = AtomicBool::new(false);
#[derive(Default, Copy, Clone)]
struct Event {
    sequence: u64,
    tick: u64,
    kind: &'static str,
    data: [u64; 6],
}
struct Trace {
    file: std::path::PathBuf,
    hz: u64,
    first: u64,
    events: Box<[Mutex<Event>]>,
    next: AtomicU64,
    cutoff: AtomicU64,
    lost: AtomicU64,
    done: AtomicBool,
}

fn tick() -> u64 {
    let mut v = 0;
    // SAFETY: the OS writes one counter to the local variable.
    unsafe { QueryPerformanceCounter(&mut v) };
    v as u64
}

pub(super) fn init() {
    let Some(file) = std::env::var_os("CHASER_RETIRE_TRACE") else {
        return;
    };
    if file.is_empty() || !super::late() {
        return;
    }
    let mut hz = 0;
    // SAFETY: output points to one writable integer.
    unsafe { QueryPerformanceFrequency(&mut hz) };
    if hz <= 0 {
        return;
    }
    TRACE.get_or_init(|| Trace {
        file: file.into(),
        hz: hz as u64,
        first: std::env::var("CHASER_RETIRE_FIRST").ok().and_then(|v| v.parse().ok()).unwrap_or(1500),
        events: (0..N).map(|_| Mutex::default()).collect(),
        next: AtomicU64::new(0),
        cutoff: AtomicU64::new(u64::MAX),
        lost: AtomicU64::new(0),
        done: AtomicBool::new(false),
    });
    ACTIVE.store(true, Relaxed);
}

#[inline]
pub(crate) fn active() -> bool {
    ACTIVE.load(Relaxed)
}

pub(crate) fn event(kind: &'static str, data: [u64; 6]) {
    if !active() {
        return;
    }
    let Some(t) = TRACE.get() else { return };
    let now = tick();
    if now > t.cutoff.load(Relaxed) {
        ACTIVE.store(false, Relaxed);
        return;
    }
    let seq = t.next.fetch_add(1, Relaxed) + 1;
    // No locks are shared with rendering or other slots. Never wait for a late writer.
    if let Ok(mut cell) = t.events[(seq as usize - 1) % N].try_lock()
        && cell.sequence < seq
    {
        *cell = Event {
            sequence: seq,
            tick: now,
            kind,
            data,
        };
    } else {
        t.lost.fetch_add(1, Relaxed);
    }
}

pub(super) fn snapshot(kind: &'static str, line: &Line) {
    if !active() {
        return;
    }
    let (number, q, f) = line
        .line
        .iter()
        .find_map(|e| {
            if let Late::Run(v) = e {
                Some((v.number, v.queue as u64, v.fence))
            } else {
                None
            }
        })
        .unwrap_or_default();
    event(
        kind,
        [
            line.lists as u64,
            line.settling as u64,
            number,
            q,
            f,
            crate::frame::current(),
        ],
    );
    if let Some(host) = super::host() {
        // SAFETY: read-only fence queries on the active host.
        let [g, c, copy] = unsafe {
            [
                host.fences[0].GetCompletedValue(),
                host.fences[1].GetCompletedValue(),
                host.copy_fence.GetCompletedValue(),
            ]
        };
        event("completed", [g, c, copy, 0, 0, 0]);
    }
}

pub(super) fn waited(us: u64) {
    if !active() {
        return;
    }
    let frame = crate::frame::current();
    event("duration", [frame, us, 0, 0, 0, 0]);
    if us >= 6000
        && let Some(t) = TRACE.get()
        && frame >= t.first
    {
        let _ = t
            .cutoff
            .compare_exchange(u64::MAX, tick() + t.hz / 20, Relaxed, Relaxed);
    }
}

impl Trace {
    fn save(&self) -> std::io::Result<()> {
        let mut out = BufWriter::new(std::fs::File::create_new(&self.file)?);
        let last = self.next.load(Relaxed);
        writeln!(
            out,
            "hz,{},last,{},lost,{},cutoff,{}",
            self.hz,
            last,
            self.lost.load(Relaxed),
            self.cutoff.load(Relaxed)
        )?;
        for seq in last.saturating_sub(N as u64) + 1..=last {
            let e = *self.events[(seq as usize - 1) % N]
                .lock()
                .unwrap_or_else(|e| e.into_inner());
            if e.sequence != seq {
                continue;
            }
            let [a, b, c, d, f, g] = e.data;
            writeln!(out, "{seq},{},{},{a},{b},{c},{d},{f},{g}", e.tick, e.kind)?;
        }
        out.flush()
    }
}
pub(crate) fn finish() {
    ACTIVE.store(false, Relaxed);
    if let Some(t) = TRACE.get()
        && !t.done.swap(true, Relaxed)
    {
        if let Err(error) = t.save() {
            tracing::warn!(%error,"Chaser retirement diagnostic unavailable");
        } else {
            tracing::info!(
                events = t.next.load(Relaxed),
                lost = t.lost.load(Relaxed),
                "Chaser retirement trace saved"
            );
        }
    }
}
