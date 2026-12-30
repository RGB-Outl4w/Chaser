//! Diagnostic breakdown of the existing Bind account. A second private key
//! follows the final resource release, even across deferred GPU holds.
use super::{BYTES, Pool, attach};
use crate::heaps::trial::probe;
use std::sync::atomic::{AtomicU64, Ordering::Relaxed};
use windows::Win32::Graphics::Direct3D12::{D3D12_HEAP_PROPERTIES, ID3D12Resource};
use windows::core::GUID;

const KEY: GUID = GUID::from_u128(0xacd1d0ed_5391_4fa5_a460_925f2324f297);
#[derive(Clone, Copy)]
pub(crate) enum Owner {
    Chunk,
    Oversize,
    Descriptor,
    Directory,
    Indirect,
    Budget,
    Constants,
    Copy,
}
const N: usize = Owner::Copy as usize + 1;
static LIVE: [[AtomicU64; N]; 2] = [const { [const { AtomicU64::new(0) }; N] }; 2];
static MISSED: AtomicU64 = AtomicU64::new(0);
static CREATED: AtomicU64 = AtomicU64::new(0);

impl Owner {
    pub(crate) fn track(self, buffer: &ID3D12Resource) {
        if !probe() {
            return;
        }
        let mut heap = D3D12_HEAP_PROPERTIES::default();
        // SAFETY: plain queries of the newly allocated live buffer.
        if unsafe { buffer.GetHeapProperties(Some(&mut heap), None) }.is_err() {
            MISSED.fetch_add(1, Relaxed);
            return;
        }
        // SAFETY: the same live buffer. Both committed and placed buffers
        // in Bind use 64 KiB accounting units.
        let bytes = unsafe { buffer.GetDesc() }
            .Width
            .max(1)
            .next_multiple_of(64 << 10);
        let counter = &LIVE[super::place_of(&heap) as usize][self as usize];
        if attach(buffer, &KEY, counter, bytes).is_err() {
            MISSED.fetch_add(1, Relaxed);
        }
        if matches!(self, Self::Chunk) {
            CREATED.fetch_add(1, Relaxed);
        }
    }
}

// One observation per finished chunk, including a partial final chunk.
// Bytes consumed include alignment padding. Never touch the mapped data.
static USED: [AtomicU64; 4] = [const { AtomicU64::new(0) }; 4];
static CAPACITY: AtomicU64 = AtomicU64::new(0);
static OCCUPIED: AtomicU64 = AtomicU64::new(0);
pub(crate) fn finished(used: u64, capacity: u64) {
    if !probe() {
        return;
    }
    let bin = [64 << 10, 256 << 10, 1 << 20].partition_point(|&n| n < used);
    USED[bin].fetch_add(1, Relaxed);
    CAPACITY.fetch_add(capacity, Relaxed);
    OCCUPIED.fetch_add(used, Relaxed);
}

pub(crate) fn sample(idle: Option<[u64; 2]>) {
    let frame = crate::frame::current();
    for (place, counters) in LIVE.iter().enumerate() {
        let total = BYTES[Pool::Bind as usize][place].load(Relaxed);
        let [
            chunks,
            oversize,
            descriptor,
            directory,
            indirect,
            budget,
            constants,
            copy,
        ] = std::array::from_fn(|i| counters[i].load(Relaxed));
        // Independent atomics can race creation or retirement. Expose both
        // totals so the reader can check coverage instead of forcing a match.
        tracing::info!(
            frame,
            place,
            total,
            chunks,
            idle = idle.map(|a| a[place]),
            oversize,
            descriptor,
            directory,
            indirect,
            budget,
            constants,
            copy,
            missed = MISSED.load(Relaxed),
            "Chaser bind owners"
        );
    }
    let [tiny, small, medium, large] = std::array::from_fn(|i| USED[i].load(Relaxed));
    tracing::info!(
        frame,
        tiny,
        small,
        medium,
        large,
        occupied = OCCUPIED.load(Relaxed),
        capacity = CAPACITY.load(Relaxed),
        created = CREATED.load(Relaxed),
        "Chaser scratch use"
    );
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    #[ignore = "requires NVIDIA D3D12 and CHASER_HEAP_PROBE=1"]
    fn survives_clone_and_releases_both_accounts() -> windows::core::Result<()> {
        if !crate::gpu_tests::isolated() {
            return Ok(());
        }
        assert!(probe());
        let device = crate::gpu_tests::nvidia_device()?;
        use windows::Win32::Graphics::Direct3D12::*;
        let total = &BYTES[Pool::Bind as usize][0];
        let tracked = &LIVE[0][Owner::Indirect as usize];
        let resource = crate::heaps::buffer(
            &device,
            crate::heaps::Kind::Card,
            Pool::Bind,
            65537,
            D3D12_RESOURCE_STATE_COMMON,
            D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS,
        )
        .unwrap();
        Owner::Indirect.track(&resource);
        let kept = resource.clone();
        drop(resource);
        assert_eq!(
            (total.load(Relaxed), tracked.load(Relaxed)),
            (131072, 131072)
        );
        drop(kept);
        assert_eq!((total.load(Relaxed), tracked.load(Relaxed)), (0, 0));
        Ok(())
    }
}
