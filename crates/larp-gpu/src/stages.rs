//! Optional timing of the title's overlapping update, recording and submission.
//! Frame IDs are the existing Reflex IDs. Lists can originate on several
//! threads, so their maxima describe a present interval, not one tick.
use std::cell::Cell;
use std::sync::atomic::{AtomicU64, Ordering::Relaxed};
use std::sync::{Mutex, OnceLock};
use std::time::{Duration, Instant};

pub(crate) mod allocations;
pub(crate) mod delivery;
pub(crate) mod transition;

/// Record the first present following a successful upscale, even when
/// the interval is shorter than the slow-frame threshold.
#[derive(Default)]
pub(crate) struct Entry {
    started: bool,
    frames: u32,
    max_us: u64,
    over_45: u32,
}

impl Entry {
    pub(crate) fn present(&mut self, frame: u64, interval_us: u64) {
        if self.started || frame >= 1800 {
            crate::ownedslab::startup::retire();
        }
        if !self.started {
            if crate::dlss::evaluated_count() != 0 {
                self.started = true;
                tracing::info!(frame, interval_us, "Chaser world entry");
            }
        } else if self.frames < 120 {
            self.frames += 1;
            self.max_us = self.max_us.max(interval_us);
            self.over_45 += u32::from(interval_us >= 45_000);
            if self.frames == 120 {
                tracing::info!(
                    frames = self.frames, max_us = self.max_us, over_45 = self.over_45,
                    "Chaser after entry"
                );
            }
        }
    }
}

#[derive(Clone, Copy)]
pub(crate) enum Point {
    Wake,
    Flip,
    End,
    Post,
    Origin,
    Present,
}

#[derive(Default, Clone, Copy)]
struct Frame {
    id: u64,
    sleep: u64,
    cpu: Option<u64>,
    poll: Option<u64>,
    at: [u64; 6],
}

// Only compare counters on the thread that started the tick. A missing
// flip must not attribute subsequent waits to an older frame.
#[derive(Clone, Copy)]
struct Update {
    id: u64,
    cpu: Option<u64>,
    poll_ns: u64,
}

thread_local! {
    static UPDATE: Cell<Option<Update>> = const { Cell::new(None) };
}

// Windows accounts user and kernel time in coarse steps. A single delta
// can exceed wall time. It is only an estimate of activity during a stall.
fn thread_us() -> Option<u64> {
    use windows_sys::Win32::Foundation::FILETIME;
    use windows_sys::Win32::System::Threading::{GetCurrentThread, GetThreadTimes};
    let zero = FILETIME {
        dwLowDateTime: 0,
        dwHighDateTime: 0,
    };
    let (mut created, mut exited, mut kernel, mut user) = (zero, zero, zero, zero);
    // SAFETY: the pseudo-handle refers to this thread and all outputs are writable.
    let ok = unsafe {
        GetThreadTimes(
            GetCurrentThread(),
            &mut created,
            &mut exited,
            &mut kernel,
            &mut user,
        )
    };
    let ticks = |t: FILETIME| (u64::from(t.dwHighDateTime) << 32) | u64::from(t.dwLowDateTime);
    (ok != 0).then(|| (ticks(kernel) + ticks(user)) / 10)
}

fn take_update(id: u64) -> Option<Update> {
    let update = UPDATE.get().filter(|s| s.id == id)?;
    UPDATE.set(None);
    Some(update)
}

pub(crate) fn title_sleep(sleep: impl FnOnce()) {
    if !enabled() || UPDATE.get().is_none() {
        return sleep();
    }
    let start = Instant::now();
    sleep();
    if let Some(mut update) = UPDATE.get() {
        update.poll_ns += start.elapsed().as_nanos() as u64;
        UPDATE.set(Some(update));
    }
}

impl Frame {
    fn stamp(&mut self, id: u64, point: Point, time: u64) {
        if self.id != id {
            *self = Self {
                id,
                ..Self::default()
            };
        }
        self.at[point as usize] = time;
    }
}

#[derive(Default)]
struct Trace {
    frames: [Frame; 16],
    update: Option<(u64, u32)>,
    previous: u64,
    last_call: u64,
    gap: u64,
    longest: u64,
    translate: u64,
    submit: u64,
    local: u64,
    worker: u64,
    calls: u32,
    logged: u32,
}

impl Trace {
    fn pending(&self, time: u64) -> Option<(u64, u32, u64)> {
        let (id, thread) = self.update?;
        let frame = &self.frames[id as usize % self.frames.len()];
        let [wake, flip, end, ..] = frame.at;
        if frame.id != id || wake == 0 || flip != 0 || end != 0 {
            return None;
        }
        let elapsed = time.checked_sub(wake)?;
        (elapsed >= 35_000).then_some((id, thread, elapsed))
    }

    fn frame(&mut self, id: u64) -> &mut Frame {
        &mut self.frames[id as usize % 16]
    }

    fn execute(&mut self, start: u64, end: u64) {
        if self.last_call != 0 {
            self.gap = self.gap.max(start.saturating_sub(self.last_call));
        }
        self.last_call = self.last_call.max(end);
        self.longest = self.longest.max(end.saturating_sub(start));
        self.calls += 1;
    }
}

fn locked() -> std::sync::MutexGuard<'static, Trace> {
    static TRACE: OnceLock<Mutex<Trace>> = OnceLock::new();
    TRACE
        .get_or_init(Mutex::default)
        .lock()
        .unwrap_or_else(std::sync::PoisonError::into_inner)
}

pub(crate) fn memory_timing() -> bool {
    enabled() || delivery::probing()
}

pub(crate) fn enabled() -> bool {
    static ON: OnceLock<bool> = OnceLock::new();
    *ON.get_or_init(|| std::env::var("CHASER_STAGE_TIMING").as_deref() == Ok("1"))
}

static FIRST_DLSS: OnceLock<Instant> = OnceLock::new();

pub(crate) fn dlss_ready() {
    crate::host::audit::ready();
    if enabled() {
        FIRST_DLSS.get_or_init(Instant::now);
    }
}

/// Arm a single diagnostic snapshot relative to the first DLSS feature.
/// The observer sleeps outside the selected two seconds. Never unwind a
/// thread while holding the timing lock.
pub fn watch_update(after_ms: u64, capture: fn()) {
    if !enabled() || after_ms > 600_000 {
        return;
    }
    let result = std::thread::Builder::new()
        .name("chaser-update-trace".into())
        .spawn(move || {
            let started = Instant::now();
            let first = loop {
                if let Some(first) = FIRST_DLSS.get() {
                    break *first;
                }
                if started.elapsed() > Duration::from_secs(300) {
                    return;
                }
                std::thread::sleep(Duration::from_millis(100));
            };
            let delay = Duration::from_millis(after_ms);
            std::thread::sleep(delay.saturating_sub(first.elapsed()));
            while first.elapsed() < delay + Duration::from_secs(2) {
                let pending = locked().pending(now());
                if let Some((tick, thread, elapsed_us)) = pending {
                    let at_ms = first.elapsed().as_millis() as u64;
                    tracing::info!(
                        tick,
                        thread,
                        elapsed_us,
                        at_ms,
                        "Chaser sampling stalled update"
                    );
                    capture();
                    return;
                }
                std::thread::sleep(Duration::from_millis(2));
            }
            tracing::info!(after_ms, "Chaser update trace window ended without a stall");
        });
    if let Err(error) = result {
        tracing::warn!(%error, "Chaser update sampling unavailable");
    }
}

pub(crate) fn now() -> u64 {
    static ZERO: OnceLock<Instant> = OnceLock::new();
    if enabled() {
        ZERO.get_or_init(Instant::now).elapsed().as_micros() as u64 + 1
    } else {
        0
    }
}

pub(crate) fn mark(id: u64, point: Point) {
    if enabled() && id != 0 {
        let t = now();
        let update = match point {
            Point::Flip => take_update(id).map(|s| {
                let cpu = s.cpu.and_then(|start| thread_us()?.checked_sub(start));
                (cpu, s.poll_ns / 1000)
            }),
            Point::End => {
                take_update(id);
                None
            }
            _ => None,
        };
        let mut trace = locked();
        let frame = trace.frame(id);
        frame.stamp(id, point, t);
        if let Some((cpu, poll)) = update {
            frame.cpu = cpu;
            frame.poll = Some(poll);
        }
    }
}

pub(crate) fn tick(id: u64, sleep: u64) {
    if enabled() {
        let t = now();
        UPDATE.set(Some(Update {
            id,
            cpu: thread_us(),
            poll_ns: 0,
        }));
        let mut trace = locked();
        // SAFETY: this is a query of the calling thread only.
        trace.update = Some((id, unsafe {
            windows_sys::Win32::System::Threading::GetCurrentThreadId()
        }));
        let frame = trace.frame(id);
        frame.stamp(id, Point::Wake, t);
        frame.sleep = sleep;
    }
}

static RECORD: AtomicU64 = AtomicU64::new(0);
static LISTS: AtomicU64 = AtomicU64::new(0);

pub(crate) fn close(start: u64) {
    if start != 0 {
        RECORD.fetch_max(now().saturating_sub(start), Relaxed);
        LISTS.fetch_add(1, Relaxed);
    }
}

// Totals by completion interval. Calls may overlap one another and the guest.
pub(crate) fn thin(local: u64, worker: u64) {
    if (local != 0 || worker != 0) && enabled() {
        let mut trace = locked();
        trace.local += local;
        trace.worker += worker;
    }
}

pub(crate) fn execute(began: Instant, translated: Duration) {
    if enabled() {
        let end = now();
        let elapsed = began.elapsed();
        let start = end.saturating_sub(elapsed.as_micros() as u64);
        let mut trace = locked();
        trace.execute(start, end);
        trace.translate += translated.as_micros() as u64;
        trace.submit += elapsed.saturating_sub(translated).as_micros() as u64;
    }
}

// Choose a bounded contiguous window instead of spending the sample budget
// on earlier hitches. Zero retains the original slow-interval filter.
fn sample(first: u64, frame: u64, interval_us: i64, logged: u32) -> bool {
    logged < 256 && if first == 0 {
        interval_us >= 40_000
    } else {
        interval_us >= 0 && frame >= first && frame - first < 256
    }
}

// Negative means a missing or out-of-order marker. Zero is a valid duration.
fn span(a: u64, b: u64) -> i64 {
    if a == 0 || b < a { -1 } else { (b - a) as i64 }
}

pub(crate) fn finish(id: u64) {
    if !enabled() {
        return;
    }
    let end = now();
    let mut trace = locked();
    let previous = std::mem::replace(&mut trace.previous, end);
    let list_us = RECORD.swap(0, Relaxed);
    let lists = LISTS.swap(0, Relaxed);
    let gap_us = std::mem::take(&mut trace.gap);
    let execute_us = std::mem::take(&mut trace.longest);
    let translate_sum_us = std::mem::take(&mut trace.translate);
    let submit_sum_us = std::mem::take(&mut trace.submit);
    let local_sum_us = std::mem::take(&mut trace.local);
    let worker_sum_us = std::mem::take(&mut trace.worker);
    let calls = std::mem::take(&mut trace.calls);
    trace.last_call = end;
    let interval_us = span(previous, end);
    static FIRST: OnceLock<u64> = OnceLock::new();
    let first = *FIRST.get_or_init(|| {
        std::env::var("CHASER_STAGE_FIRST").ok().and_then(|s| s.parse().ok()).unwrap_or(0)
    });
    let frame = crate::queue::presented();
    if !sample(first, frame, interval_us, trace.logged) {
        return;
    }
    trace.logged += 1;
    let sample = *trace.frame(id);
    drop(trace);
    let f = if id != 0 && sample.id == id {
        sample
    } else {
        Frame::default()
    };
    let [wake, flip, done, post, origin, present] = f.at;
    tracing::info!(
        frame,
        tick = id,
        interval_us,
        sleep_us = if wake == 0 { -1 } else { f.sleep as i64 },
        cpu_us = f.cpu.map_or(-1, |v| v as i64),
        poll_us = f.poll.map_or(-1, |v| v as i64),
        simulation_us = span(wake, done),
        to_flip_us = span(wake, flip),
        handoff_us = span(flip, post),
        to_origin_us = span(post, origin),
        origin_to_present_us = span(origin, present),
        show_us = span(present, end),
        lead_us = span(wake, end),
        calls,
        gap_us,
        execute_us,
        translate_sum_us,
        submit_sum_us,
        local_sum_us,
        worker_sum_us,
        lists,
        list_us,
        "Chaser frame stages"
    );
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn focused_stage_window_skips_early_hitches_and_keeps_fast_neighbors() {
        assert!(sample(0, 27, 40_000, 255));
        assert!(!sample(0, 27, 39_999, 0));
        assert!(!sample(6200, 6199, 100_000, 0));
        assert!(!sample(6200, 6200, -1, 0));
        assert!(sample(6200, 6200, 33_333, 0));
        assert!(sample(6200, 6455, 33_333, 255));
        assert!(!sample(6200, 6456, 50_000, 10));
        assert!(!sample(6200, 6455, 50_000, 256));
    }

    #[test]
    fn snapshot_only_during_a_slow_unfinished_update() {
        let mut t = Trace::default();
        assert_eq!(t.pending(40_000), None);
        t.update = Some((42, 13));
        t.frame(42).stamp(42, Point::Wake, 5);
        assert_eq!(t.pending(35_004), None);
        assert_eq!(t.pending(35_005), Some((42, 13, 35_000)));
        t.frame(42).stamp(42, Point::Flip, 35_006);
        assert_eq!(t.pending(38_000), None);
        t.frame(58).stamp(58, Point::Wake, 40_000);
        assert_eq!(t.pending(80_000), None);
        t.update = Some((58, 13));
        t.frame(58).stamp(58, Point::End, 41_000);
        assert_eq!(t.pending(80_000), None);
    }

    #[test]
    fn update_belongs_to_one_tick_on_one_thread() {
        UPDATE.set(Some(Update {
            id: 5,
            cpu: thread_us(),
            poll_ns: 1234,
        }));
        assert!(take_update(4).is_none());
        std::thread::spawn(|| assert!(take_update(5).is_none()))
            .join()
            .unwrap();
        assert_eq!(take_update(5).unwrap().poll_ns, 1234);
        assert!(take_update(5).is_none());
    }

    #[test]
    fn sleep_is_forwarded_once_outside_a_tick() {
        let mut called = 0;
        title_sleep(|| called += 1);
        assert_eq!(called, 1);
    }

    #[test]
    fn ring_reuse_does_not_inherit_missing_markers() {
        let mut t = Trace::default();
        t.frame(1).stamp(1, Point::Wake, 5);
        t.frame(1).sleep = 4;
        t.frame(17).stamp(17, Point::Post, 90);
        let f = *t.frame(17);
        assert_eq!(f.sleep, 0);
        assert_eq!(span(f.at[0], f.at[3]), -1);
        assert_eq!(span(7, 6), -1);
        assert_eq!(span(7, 7), 0);
    }

    #[test]
    fn overlapping_calls_do_not_create_false_idle_time() {
        let mut t = Trace::default();
        t.execute(10, 100);
        t.execute(30, 50);
        t.execute(107, 120);
        assert_eq!((t.calls, t.longest, t.gap), (3, 90, 7));
    }
}
