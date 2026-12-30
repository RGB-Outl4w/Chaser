//! Chaser 10C. The observation path never removes a heap. The optional
//! policy still runs at the normal submission sweep, never on a frame tick.
use super::{Growth, Kind, POOLS, Pool, SPARE_IDLE_MS, pools, release};
use crate::cardmem::Figures;
use std::sync::{
    LazyLock,
    atomic::{AtomicU64, Ordering::Relaxed},
};

const CARD: [Kind; 3] = [Kind::Card, Kind::CardTilesFixed, Kind::CardGeometryTiles];
static PROBE: LazyLock<bool> =
    LazyLock::new(|| std::env::var("CHASER_HEAP_PROBE").as_deref() == Ok("1"));
static TRIM: LazyLock<bool> =
    LazyLock::new(|| std::env::var("CHASER_TRIM_CARD_SPARES").as_deref() == Ok("1"));
pub(crate) static ATTACHED: AtomicU64 = AtomicU64::new(0);

pub(crate) fn probe() -> bool {
    *PROBE
}

pub(super) fn track_fixed() -> bool {
    *TRIM || probe()
}

fn timeout(f: Figures, tight: bool) -> Option<u64> {
    if f.budget == 0 {
        None
    } else if f.used > f.budget {
        Some(1_000)
    } else if tight && f.used >= f.target() {
        Some(SPARE_IDLE_MS)
    } else {
        None
    }
}

fn eligible(growth: Growth, empty: bool, since: Option<u64>, now: u64, idle: u64) -> bool {
    empty && growth.allowed(now) && since.is_some_and(|start| now.saturating_sub(start) >= idle)
}

#[derive(Default)]
struct Sample {
    spare: u64,
    holes: u64,
    candidate: u64,
    slot: Option<usize>,
}

fn inspect(pool: &Pool, now: u64, idle: Option<u64>) -> Sample {
    let mut sample = Sample::default();
    for (i, slot) in pool.heaps.iter().enumerate() {
        let Some(h) = slot else { continue };
        if !h.empty() {
            sample.holes += h.free_bytes;
            continue;
        }
        sample.spare += h.size;
        if sample.slot.is_none()
            && idle.is_some_and(|ms| eligible(pool.growth, h.empty(), h.empty_since, now, ms))
        {
            sample.slot = Some(i);
            sample.candidate = h.size;
        }
    }
    sample
}

// A short budget crossing can fall entirely between two sweeps. Never
// block on the allocator or log from the origin frame's pressure callback.
static HOT: AtomicU64 = AtomicU64::new(0);
static OVER: AtomicU64 = AtomicU64::new(0);
static BUSY: AtomicU64 = AtomicU64::new(0);
static AVAILABLE: AtomicU64 = AtomicU64::new(0);
static PEAK: AtomicU64 = AtomicU64::new(0);

pub(crate) fn pressure(f: Figures) {
    if !probe() {
        return;
    }
    let Some(idle) = timeout(f, crate::cardmem::tight_budget()) else {
        return;
    };
    HOT.fetch_add(1, Relaxed);
    if f.used > f.budget {
        OVER.fetch_add(1, Relaxed);
    }
    let Ok(pools) = POOLS.try_lock() else {
        BUSY.fetch_add(1, Relaxed);
        return;
    };
    let now = crate::host::now_ms();
    let bytes = CARD
        .map(|kind| inspect(&pools[kind as usize], now, Some(idle)).candidate)
        .into_iter()
        .sum();
    drop(pools);
    if bytes != 0 {
        AVAILABLE.fetch_add(1, Relaxed);
        PEAK.fetch_max(bytes, Relaxed);
    }
}

/// True when this sweep replaces the ordinary policy.
pub(super) fn sweep() -> bool {
    let trim = *TRIM;
    if !trim && !probe() {
        return false;
    }
    let Some(f) = crate::cardmem::figures() else {
        return trim;
    };
    let idle = timeout(f, crate::cardmem::tight_budget());
    if idle.is_none() && !probe() {
        return trim;
    }
    let now = crate::host::now_ms();
    let taken = {
        let mut pools = pools();
        CARD.map(|kind| {
            let pool = &mut pools[kind as usize];
            let sample = inspect(pool, now, idle);
            // Removal and age validation share the same lock as take/put_back.
            let gone = if trim {
                sample.slot.and_then(|i| pool.heaps[i].take())
            } else {
                None
            };
            (kind, sample, gone)
        })
    };
    let mut released = 0;
    for (kind, sample, gone) in taken {
        if let Some(ref h) = gone {
            released += h.size;
        }
        release(kind, gone);
        if probe() {
            tracing::info!(
                frame = crate::frame::current(),
                ?kind,
                spare = sample.spare,
                holes = sample.holes,
                candidate = sample.candidate,
                "Chaser card heap"
            );
        }
    }
    if probe() {
        // Each attached list constants resource currently costs exactly 1 MiB.
        // Separate snapshots, never nest the two list locks or wait for either.
        let idle_lists = crate::list::idle_constants();
        let backs = crate::list::back_constants();
        crate::hostmem::bind::sample(crate::host::idle_scratch());
        crate::host::indirect_pool::sample();
        tracing::info!(
            frame = crate::frame::current(),
            trim,
            used = f.used,
            budget = f.budget,
            released,
            hot = HOT.swap(0, Relaxed),
            over = OVER.swap(0, Relaxed),
            busy = BUSY.swap(0, Relaxed),
            eligible = AVAILABLE.swap(0, Relaxed),
            peak = PEAK.swap(0, Relaxed),
            attached = ATTACHED.load(Relaxed),
            idle = idle_lists.map(|s| s.0),
            idle_bind = idle_lists.map(|s| s.1),
            backs = backs.map(|s| s.0),
            back_bind = backs.map(|s| s.1),
            "Chaser heap sweep"
        );
    }
    trim
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    #[ignore = "requires NVIDIA D3D12 and CHASER_TRIM_CARD_SPARES=1"]
    fn card_heap_reuse_clears_eligibility_on_hardware() -> windows::core::Result<()> {
        if !crate::gpu_tests::isolated() {
            return Ok(());
        }
        assert!(*TRIM);
        let device = crate::gpu_tests::nvidia_device()?;
        for kind in CARD {
            let size = super::super::heap_size_of(kind);
            let (heap, index, at) = super::super::take(&device, kind, 65536).unwrap();
            drop(heap);
            super::super::put_back(kind, index, at, 65536);
            let check = |delay| {
                let guard = pools();
                let pool = &guard[kind as usize];
                let start = pool.heaps[index].as_ref().unwrap().empty_since.unwrap();
                inspect(pool, start + delay, Some(1000)).candidate
            };
            assert_eq!(check(999), 0);
            assert_eq!(check(1000), size);
            let (heap, reused, at) = super::super::take(&device, kind, 65536).unwrap();
            assert_eq!(reused, index);
            {
                let guard = pools();
                let pool = &guard[kind as usize];
                assert!(pool.heaps[index].as_ref().unwrap().empty_since.is_none());
                let sample = inspect(pool, u64::MAX, Some(1000));
                assert_eq!(
                    (sample.spare, sample.holes, sample.slot),
                    (0, size - 65536, None)
                );
            }
            drop(heap);
            super::super::put_back(kind, index, at, 65536);
            assert_eq!(check(999), 0);
            let removed = {
                let mut guard = pools();
                let pool = &mut guard[kind as usize];
                let sample = inspect(pool, u64::MAX, Some(1000));
                pool.heaps[sample.slot.unwrap()].take()
            };
            release(kind, removed);
        }
        Ok(())
    }

    #[test]
    fn only_a_real_overrun_shortens_idle_time() {
        let mut f = Figures {
            budget: 0,
            system: 8 << 30,
            used: 1,
        };
        assert_eq!(timeout(f, true), None);
        f.budget = 6 << 30;
        f.used = f.target() - 1;
        assert_eq!(timeout(f, true), None);
        f.used += 1;
        assert_eq!(timeout(f, true), Some(5000));
        f.used = f.budget;
        assert_eq!(timeout(f, true), Some(5000));
        assert_eq!(timeout(f, false), None);
        f.used += 1;
        assert_eq!(timeout(f, false), Some(1000));
    }

    #[test]
    fn never_remove_a_reused_or_irreplaceable_spare() {
        for ms in [1000, 5000] {
            let now = ms + 42;
            assert!(!eligible(Growth::Ready, true, Some(42), now - 1, ms));
            assert!(eligible(Growth::Ready, true, Some(42), now, ms));
            assert!(!eligible(Growth::Ready, false, Some(42), now, ms));
            assert!(!eligible(Growth::Ready, true, None, now, ms));
            assert!(!eligible(Growth::Ready, true, Some(now + 1), now, ms));
            assert!(!eligible(Growth::Unsupported, true, Some(42), now, ms));
            assert!(!eligible(
                Growth::RetryAfter(now + 1),
                true,
                Some(42),
                now,
                ms
            ));
            assert!(eligible(Growth::RetryAfter(now), true, Some(42), now, ms));
        }
    }
}
