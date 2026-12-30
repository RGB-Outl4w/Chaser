//! Optional overlap for already requested stream uploads. The graphics
//! submission is still the sole consumer and publishes in original order.
use super::{MIPS, OPS, Op, Store};
use crate::stages::transition::{Work, shortfall, transfers};
use std::sync::{
    Arc,
    atomic::{AtomicBool, AtomicU64, Ordering::Relaxed},
};

const BURST: usize = 128;
static READY: AtomicBool = AtomicBool::new(false);
static HEADROOM: AtomicBool = AtomicBool::new(false);
static LAST: AtomicU64 = AtomicU64::new(0);
static EARLY: AtomicU64 = AtomicU64::new(0);
static MERGED: AtomicU64 = AtomicU64::new(0);
static DUPLICATES: AtomicU64 = AtomicU64::new(0);
static DEFERRED: AtomicU64 = AtomicU64::new(0);
static RETIRED: AtomicU64 = AtomicU64::new(0);
static LIMITED: AtomicU64 = AtomicU64::new(0);

pub(crate) fn report(frame: u64) {
    if frame % 300 != 0
        || !(crate::stages::transition::try_mip_trim() || crate::stages::transition::compact_budget())
    {
        return;
    }
    let early = EARLY.swap(0, Relaxed);
    let merged = MERGED.swap(0, Relaxed);
    let duplicates = DUPLICATES.swap(0, Relaxed);
    let deferred = DEFERRED.swap(0, Relaxed);
    let retired = RETIRED.swap(0, Relaxed);
    let limited = LIMITED.swap(0, Relaxed);
    if early | merged | duplicates | deferred | retired | limited != 0 {
        tracing::info!(
            frame,
            early,
            merged,
            duplicates,
            deferred,
            retired,
            limited,
            "Chaser stream transfers"
        );
    }
}

pub(super) fn appended(before: usize, after: usize) {
    if before < BURST && after >= BURST {
        READY.store(true, Relaxed);
    }
}

pub(crate) fn overlap() {
    if !READY.load(Relaxed) || !transfers() || !HEADROOM.load(Relaxed) {
        return;
    }
    if let Ok(ops) = OPS.try_lock()
        && READY.swap(false, Relaxed)
        && ops.len() >= BURST
    {
        // Only hand immutable Arc references to the existing bounded workers.
        // Leave the actual copy operations and all dependency barriers in OPS.
        let queued = super::prepare_burst(&ops[..ops.len().min(1024)]) as u64;
        EARLY.fetch_add(queued, Relaxed);
        Work::Early.add(queued);
    }
}

fn may_defer(frame: u64, last: u64) -> bool {
    matches!(frame.checked_sub(last), Some(1 | 2))
}

#[test]
fn transition_maintenance_cannot_starve_even_with_continuous_contention() {
    assert!(may_defer(10, 9));
    assert!(may_defer(11, 9));
    assert!(!may_defer(12, 9));
    assert!(!may_defer(9, 10));
}

pub(super) fn maintenance(frame: u64) {
    let last = LAST.load(Relaxed);
    // Defer optional housekeeping for at most two frames. Existing trims
    // inside release() and the allocation pressure checks are unconditional.
    let mut guard = match MIPS.try_lock() {
        Ok(g) => g,
        Err(std::sync::TryLockError::WouldBlock) if may_defer(frame, last) => {
            HEADROOM.store(false, Relaxed);
            Work::Deferred.add(1);
            DEFERRED.fetch_add(1, Relaxed);
            return;
        }
        Err(std::sync::TryLockError::Poisoned(err)) => err.into_inner(),
        Err(std::sync::TryLockError::WouldBlock) => MIPS.lock().unwrap_or_else(|e| e.into_inner()),
    };
    LAST.store(frame, Relaxed);
    let Some(m) = guard.as_mut() else { return };
    m.store.trim();
    if transfers() {
        forecast(&mut m.store, frame);
    }
}

fn eligible(users: u32, refs: usize, issued: u64, done: u64, bytes: u64, remaining: u64) -> bool {
    users == 0 && refs == 1 && issued <= done && bytes > 0 && bytes <= remaining
}

fn forecast(store: &mut Store, frame: u64) {
    const MIB: u64 = 1 << 20;
    let Some(f) = crate::cardmem::figures() else {
        HEADROOM.store(false, Relaxed);
        store.growth.update(frame, 0);
        return;
    };
    let growth = store.growth.update(frame, f.used);
    let spare = f
        .target()
        .saturating_sub(f.used.saturating_add(f.reserve()));
    HEADROOM.store(spare >= growth + (64 * MIB), Relaxed);
    if !crate::stages::transition::early_trim()
        || growth <= spare
        || store.kept.is_empty()
        || f.used >= f.target()
    {
        return;
    }
    let Some([heaps, taken]) = crate::texheap::bytes() else {
        return;
    };
    let slack = heaps
        .saturating_sub(taken)
        .saturating_add(store.going.iter().map(|g| g.2).sum::<u64>());
    let target = shortfall(f.used, f.target(), f.reserve(), growth, slack);
    if target == 0 {
        return;
    }
    let done = crate::host::finished();
    let mut bytes = 0;
    let mut count = 0;
    // The usual drop path still retires via the submission fence. Limit
    // work and never evict a live handle to meet a prediction.
    let mut victims = Vec::new();
    for (&at, &name) in store.kept.iter().take(32) {
        let Some(s) = store.by_name.get(&name) else {
            continue;
        };
        if eligible(
            s.users,
            Arc::strong_count(&s.hosted),
            s.released,
            done,
            s.bytes,
            target - bytes,
        ) {
            victims.push((at, name));
            bytes += s.bytes;
            if bytes >= target || victims.len() == 8 {
                break;
            }
        }
    }
    for (at, name) in victims {
        store.kept.remove(&at);
        count += usize::from(store.drop_named(frame, name).is_some());
    }
    RETIRED.fetch_add(bytes, Relaxed);
    if count != 0 && crate::stages::enabled() {
        tracing::info!(
            frame,
            growth,
            spare,
            slack,
            target,
            count,
            bytes,
            "Chaser forecast trim"
        );
    }
}

// Only discretionary relocation is time sliced. Always finish an exchange,
// including all its aliases, and let at least one move make progress.
pub(super) fn budget(over: bool, always: bool, recovering: bool) -> Option<std::time::Duration> {
    if over || always {
        return None;
    }
    Some(std::time::Duration::from_micros(if recovering {
        500
    } else {
        2000
    }))
}

pub(super) fn limited() {
    LIMITED.fetch_add(1, Relaxed);
}

#[test]
fn transition_budget_preserves_urgent_and_forced_compaction() {
    for late in [false, true] {
        assert_eq!(budget(true, false, late), None);
        assert_eq!(budget(false, true, late), None);
    }
    assert_eq!(budget(false, false, true).unwrap().as_micros(), 500);
    assert_eq!(budget(false, false, false).unwrap().as_micros(), 2000);
}

fn extend_unique<T: PartialEq>(parts: &mut Vec<T>, copies: Vec<T>) -> usize {
    let mut skipped = 0;
    for copy in copies {
        if parts.last() == Some(&copy) {
            skipped += 1;
        } else {
            parts.push(copy);
        }
    }
    skipped
}

pub(super) fn push(ops: &mut Vec<Op>, next: Op) {
    if let Op::Upload {
        into,
        buffer,
        copies,
    } = next
    {
        if let Some(Op::Upload {
            into: prior,
            buffer: src,
            copies: parts,
        }) = ops.last_mut()
            && Arc::ptr_eq(prior, &into)
            && *src == buffer
        {
            MERGED.fetch_add(1, Relaxed);
            let skipped = extend_unique(parts, copies);
            if skipped != 0 {
                DUPLICATES.fetch_add(skipped as u64, Relaxed);
            }
            return;
        }
        ops.push(Op::Upload {
            into,
            buffer,
            copies,
        });
    } else {
        ops.push(next);
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn only_adjacent_identical_source_ranges_for_the_same_subresource_fold() {
        let mut v = vec![(0, 512)];
        assert_eq!(
            extend_unique(&mut v, vec![(0, 512), (1, 512), (1, 1024), (0, 512)]),
            1
        );
        assert_eq!(v, [(0, 512), (1, 512), (1, 1024), (0, 512)]);
    }
    #[test]
    fn forecast_skips_inflight_shared_live_and_oversized_textures() {
        assert!(eligible(0, 1, 5, 5, 20, 20));
        for (u, r, f, b) in [
            (1, 1, 5, 20),
            (0, 2, 5, 20),
            (0, 1, 6, 20),
            (0, 1, 5, 21),
            (0, 1, 5, 0),
        ] {
            assert!(!eligible(u, r, f, 5, b, 20));
        }
    }
}
