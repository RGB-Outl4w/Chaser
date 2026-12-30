//! Allocation work since the previous slow submission or present. Driver
//! calls can overlap on different workers. These are sums, not wall time.
//! Owner timings can include an inner Uav/Upload sample. Never add them together.
use std::sync::Mutex;
use std::time::Instant;

#[derive(Default, Clone, Copy)]
struct Work {
    count: u64,
    bytes: u64,
    ns: u64,
    longest_us: u64,
    small: u64,
}

#[derive(Clone, Copy)]
pub(crate) enum Kind {
    Scratch,
    Owned,
    Uploaded,
    Mirrored,
    Texture,
    Uav,
    Upload,
    Constants,
    MappedBudget,
    CardBudget,
    Arguments,
    DetileReserve,
}

const NAMES: [&str; Kind::DetileReserve as usize + 1] = [
    "scratch", "owned", "uploaded", "mirrored", "texture", "uav", "upload",
    "constants", "mapped_budget", "card_budget", "arguments", "detile_reserve",
];
static WORK: Mutex<Option<[Work; NAMES.len()]>> = Mutex::new(None);

pub(crate) struct Sample {
    kind: Kind,
    bytes: u64,
    start: Instant,
}

pub(crate) fn sample(kind: Kind, bytes: u64) -> Option<Sample> {
    crate::perf_flags::driver_timing().then(|| Sample {
        kind,
        bytes,
        start: Instant::now(),
    })
}

impl Drop for Sample {
    fn drop(&mut self) {
        let ns = self.start.elapsed().as_nanos() as u64;
        let mut work = WORK.lock().unwrap_or_else(|e| e.into_inner());
        let w = &mut work.get_or_insert_with(Default::default)[self.kind as usize];
        w.count += 1;
        w.bytes += self.bytes;
        w.ns += ns;
        w.longest_us = w.longest_us.max(ns / 1000);
        w.small += u64::from(self.bytes == 65536);
    }
}

pub(crate) fn flush(frame: u64, phase: &str) {
    if !crate::perf_flags::driver_timing() {
        return;
    }
    let Some(work) = WORK.lock().unwrap_or_else(|e| e.into_inner()).take() else {
        return;
    };
    for (kind, w) in NAMES.into_iter().zip(work) {
        let owner = matches!(kind, "scratch" | "constants" | "mapped_budget" | "card_budget" | "arguments" | "detile_reserve");
        if w.ns >= 1_000_000 || (owner && w.count > 0) {
            tracing::info!(
                frame,
                phase,
                kind,
                count = w.count,
                kib = w.bytes / 1024,
                small = w.small,
                total_us = w.ns / 1000,
                longest_us = w.longest_us,
                "Chaser allocation work"
            );
        }
    }
}
