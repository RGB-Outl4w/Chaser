//! Single-use experiment for a base that blocked both previous sessions.
//! The launcher or offline ranker supplies a key, never a descriptor. Only the live
//! registry can authorize work. The normal worker owns any actual compile.
use super::observer::pairs::{Edge, enabled, event};
use super::{
    AVAILABLE, Arc, IN_WAIT, NOT_QUEUED, PEAK, Pending, QUEUE, QUEUED, Queue, SHARED, WAITING,
    WORKERS, avail_memory_headroom, bulk_building, lazy_pipelines, making_now, observer, startup,
    startup_active, wait_all_graphics, waiting,
};
use std::sync::atomic::{AtomicBool, AtomicU32, Ordering::Relaxed};
use std::sync::{LazyLock, OnceLock, Weak};
use std::time::{Duration, Instant};

const INPUT_LIMIT: usize = 8 << 20;
const LIFETIME: Duration = Duration::from_millis(33);
static SPENT: AtomicBool = AtomicBool::new(false);
static SELECTED: OnceLock<Receipt> = OnceLock::new();

// Keep an identity, never a compiled pipeline or any of its inputs. Once a
// warm object is released a later foreground build must not get the credit.
struct Receipt {
    base: Weak<Pending>,
    requested: AtomicBool,
    finished: AtomicBool,
}

fn receipt(p: &Pending) -> Option<&'static Receipt> {
    SELECTED.get().filter(|r| std::ptr::eq(r.base.as_ptr(), p))
}

pub(super) fn first_demand(p: &Pending, ready: bool) {
    if let Some(r) = receipt(p) {
        if !r.requested.swap(true, Relaxed) {
            tracing::info!(ready = u8::from(ready), "Chaser assist demand");
        }
    }
}

fn result(released: bool, made: Option<bool>) -> u8 {
    match (released, made) {
        (true, _) => 2,
        (false, Some(true)) => 1,
        (false, Some(false)) => 3,
        (false, None) => 0,
    }
}

pub(super) fn worker_done(p: &Pending, began: Instant) {
    let Some(r) = receipt(p) else { return };
    if !r.finished.swap(true, Relaxed) {
        let worker_us = began.elapsed().as_micros().min(u32::MAX as u128) as u32;
        let state = result(p.warmed.load(Relaxed), p.made.get().map(Option::is_some));
        tracing::info!(state, worker_us, "Chaser assist result");
    }
}

pub(super) fn spent() -> bool {
    SPENT.load(Relaxed)
}
static LEARNING: LazyLock<bool> = LazyLock::new(|| {
    let get = |k| std::env::var(k).unwrap_or_default();
    get("CHASER_ADAPTIVE") == "assist"
        && get("LARP_FRAME_RATE") == "30"
        && get("LARP_FRAME_GENERATION") == "0"
        && get("LARP_XESS_FG") == "0"
        && get("LARP_LAZY_PIPELINES") == "1"
        && wait_all_graphics()
});

pub(super) fn learning() -> bool {
    *LEARNING
}

// The ordinary startup list already handles >=50 ms. Only keep bounded,
// smaller waits on real draws. No shader names or descriptors are persisted.
pub(super) fn note_wait(p: &Pending, ms: u64) {
    static ROWS: AtomicU32 = AtomicU32::new(0);
    if learning()
        && (10..50).contains(&ms)
        && !startup_active()
        && legal_inputs(p)
        && ROWS
            .fetch_update(Relaxed, Relaxed, |n| (n < 256).then_some(n + 1))
            .is_ok()
    {
        tracing::info!(ms, key = p.key(), "Chaser assist wait");
    }
}

fn decision(code: u64) {
    if learning() {
        tracing::info!(code, "Chaser assist decision");
    }
}

pub(super) struct Trial {
    key: String,
    live: bool,
    player: bool,
    clean: u8,
}

pub(super) struct Offer {
    base: Arc<Pending>,
    frame: u64,
    epoch: u64,
    since: Instant,
}

fn idle() -> bool {
    WORKERS.load(Relaxed) > 0
        && !startup_active()
        && !bulk_building()
        && waiting() == 0
        && making_now() == 0
        && IN_WAIT.load(Relaxed) == 0
}

fn legal_inputs(p: &Pending) -> bool {
    p.graphics.is_some()
        && p.base.is_none()
        && p.shaders
            .iter()
            .any(|s| matches!(s.stage, "mesh" | "vertex"))
        && p.shaders.iter().all(|s| !s.container.is_empty())
        && p.shaders
            .iter()
            .try_fold(0usize, |n, s| n.checked_add(s.container.len()))
            .is_some_and(|n| n <= INPUT_LIMIT)
        && super::super::skipped_shader(&p.shaders).is_none()
}

fn eligible(p: &Pending) -> bool {
    legal_inputs(p)
        && p.queue_state.load(Relaxed) == NOT_QUEUED
        && p.asked.load(Relaxed) == u64::MAX
        && !p.warmed.load(Relaxed)
        && p.made.get().is_none()
}

impl Trial {
    fn parse(mode: &str, key: String) -> Option<Self> {
        if key.len() != 32
            || !key
                .bytes()
                .all(|b| b.is_ascii_hexdigit() && !b.is_ascii_uppercase())
        {
            return None;
        }
        let live = match mode {
            "shadow" => false,
            "one" => true,
            _ => return None,
        };
        Some(Self {
            key,
            live,
            player: false,
            clean: 0,
        })
    }

    pub(super) fn from_env() -> Option<Self> {
        if learning() {
            let mut trial = Self::parse(
                "one",
                std::env::var("CHASER_ASSIST_KEY").unwrap_or_default(),
            );
            if let Some(t) = &mut trial {
                t.player = true;
                crate::host::retirement::watch_capacity();
            }
            decision(if trial.is_some() { 2 } else { 1 });
            return trial;
        }
        let mode = std::env::var("CHASER_TRIAL_MODE").ok()?;
        Self::parse(&mode, std::env::var("CHASER_TRIAL_BASE").ok()?)
    }

    fn recover(&mut self, ok: bool) -> bool {
        self.clean = if ok { self.clean.saturating_add(1) } else { 0 };
        self.clean >= if self.player { 15 } else { 3 }
    }

    pub(super) fn sample(&mut self, clear: bool, epoch: u64) {
        if spent()
            || !self.recover(clear)
            || !(self.player || enabled())
            || !lazy_pipelines()
            || !wait_all_graphics()
            || !idle()
        {
            return;
        }
        let base = {
            let Ok(shared) = SHARED.try_lock() else {
                return;
            };
            let Some(p) = shared.as_ref().and_then(|m| m.get(&self.key)) else {
                return;
            };
            p.clone()
        };
        // One decision for this process, even if a swap chain is recreated.
        if SPENT.swap(true, Relaxed) {
            return;
        }
        if !eligible(&base) {
            decision(5);
            event(Some(&base), Edge::Cancel, 1);
            return;
        }
        if !self.live {
            event(Some(&base), Edge::Shadow, 0);
            return;
        }
        let Ok(mut queue) = QUEUE.try_lock() else {
            decision(6);
            event(Some(&base), Edge::Cancel, 2);
            return;
        };
        event(Some(&base), Edge::Offer, 0);
        decision(3);
        queue.offer = Some(Offer {
            base,
            frame: crate::frame::current(),
            epoch,
            since: Instant::now(),
        });
        drop(queue);
        // Only a background-eligible worker will accept the offer. A wake
        // of a requested-only worker must not leave the offer stranded.
        AVAILABLE.notify_all();
    }
}

fn veto(expired: bool, capacity: bool, pressure: bool, busy: bool) -> Option<u64> {
    if expired {
        Some(3)
    } else if capacity {
        Some(4)
    } else if pressure {
        Some(5)
    } else if busy {
        Some(6)
    } else {
        None
    }
}

pub(super) fn claim(queue: &mut Queue) {
    let Some(Offer {
        base,
        frame,
        mut epoch,
        since,
    }) = queue.offer.take()
    else {
        return;
    };
    let pressure = !startup::room(avail_memory_headroom())
        || crate::cardmem::pressure_level() != 0
        || !crate::cardmem::observed_figures().is_some_and(|f| f.used < f.target());
    if let Some(reason) = veto(
        since.elapsed() >= LIFETIME || crate::frame::current() != frame,
        crate::host::retirement::capacity_veto(&mut epoch),
        pressure,
        !idle() || !eligible(&base),
    ) {
        event(Some(&base), Edge::Cancel, reason);
        decision(4 + reason);
        return;
    }
    // Same lock as title claims. Retain via the normal memory-guarded preload
    // policy. Never set asked here or teach the startup list a speculative hit.
    base.mark_preload_drawn();
    if queue.push(&base, QUEUED) == Some(true) {
        if learning() {
            // Still under QUEUE, before the worker can pop this job. A
            // foreground request can win the asked CAS outside that lock.
            SELECTED.get_or_init(|| Receipt {
                base: Arc::downgrade(&base),
                requested: AtomicBool::new(false),
                finished: AtomicBool::new(false),
            });
            if base.asked.load(Relaxed) != u64::MAX {
                first_demand(&base, false);
            }
        }
        observer::variant(&base, observer::Kind::Queue(false));
        PEAK.fetch_max(WAITING.fetch_add(1, Relaxed) + 1, Relaxed);
        decision(4);
    } else {
        decision(5);
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn a_rebuild_cannot_reclassify_an_evicted_warm_object() {
        assert_eq!(result(false, Some(true)), 1);
        assert_eq!(result(true, None), 2);
        assert_eq!(result(true, Some(true)), 2);
        assert_eq!(result(false, Some(false)), 3);
        assert_eq!(result(false, None), 0);
    }

    #[test]
    fn trial_is_explicit_single_key_and_requires_recovery() {
        let key = "a".repeat(32);
        for bad in ["", "on", "1", "two"] {
            assert!(Trial::parse(bad, key.clone()).is_none());
        }
        assert!(Trial::parse("one", "a".repeat(33)).is_none());
        assert!(Trial::parse("one", "x".repeat(32)).is_none());
        assert!(Trial::parse("one", key.clone()).unwrap().live);
        let mut t = Trial::parse("shadow", key).unwrap();
        assert!(!t.live);
        let flags = [true, true, false, true, true, true];
        assert_eq!(
            flags.map(|ok| t.recover(ok)),
            [false, false, false, false, false, true]
        );
    }

    #[test]
    fn player_admission_requires_fifteen_contiguous_clear_samples() {
        assert!(Trial::parse("one", "A".repeat(32)).is_none());
        let mut t = Trial::parse("one", "a".repeat(32)).unwrap();
        t.player = true;
        for _ in 0..14 {
            assert!(!t.recover(true));
        }
        assert!(!t.recover(false));
        for _ in 0..14 {
            assert!(!t.recover(true));
        }
        assert!(t.recover(true));
    }

    #[test]
    fn late_work_and_new_pressure_cancel_before_claim() {
        assert_eq!(veto(false, false, false, false), None);
        for i in 0..4 {
            assert_eq!(veto(i == 0, i == 1, i == 2, i == 3), Some(i + 3));
        }
    }
}
