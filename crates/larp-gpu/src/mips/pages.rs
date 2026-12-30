//! Large read-pool misses can spend an entire frame clearing storage that
//! DirectStorage is about to overwrite. Commit zero-filled pages on demand.
//! The pool still owns and accounts for the complete size class.
use std::sync::{
    OnceLock,
    atomic::{AtomicU64, Ordering::Relaxed},
};
use std::time::Instant;
use windows_sys::Win32::System::Memory::{
    MEM_COMMIT, MEM_RELEASE, MEM_RESERVE, PAGE_READWRITE, VirtualAlloc, VirtualFree,
};

const MIN: usize = 128 << 10;
static MISSES: AtomicU64 = AtomicU64::new(0);
static BYTES: AtomicU64 = AtomicU64::new(0);
static NANOS: AtomicU64 = AtomicU64::new(0);
static FALLBACKS: AtomicU64 = AtomicU64::new(0);

// One allocator per size class for the lifetime of the process. A failed
// page allocation must never put a heap pointer into a page-backed class.
pub(super) fn manages(cap: usize) -> bool {
    static ON: OnceLock<bool> = OnceLock::new();
    cap >= MIN && *ON.get_or_init(|| std::env::var("CHASER_MIP_PAGES").as_deref() == Ok("1"))
}

pub(super) fn allocate(cap: usize) -> Option<*mut u8> {
    // SAFETY: a new private mapping, committed and initially zero. The OS
    // allocation granularity exceeds MEMORY_ALIGN. No existing mapping is changed.
    let p = unsafe {
        VirtualAlloc(
            std::ptr::null(),
            cap,
            MEM_RESERVE | MEM_COMMIT,
            PAGE_READWRITE,
        )
    };
    (!p.is_null()).then_some(p.cast())
}

/// # Safety
/// `at` is the base of a live page allocation with no remaining users.
pub(super) unsafe fn release(at: *mut u8) {
    // SAFETY: the caller holds the last reference, and MEM_RELEASE takes size zero.
    let ok = unsafe { VirtualFree(at.cast(), 0, MEM_RELEASE) };
    debug_assert_ne!(ok, 0);
}

pub(super) struct Miss(usize, Instant);
impl Miss {
    pub(super) fn start(cap: usize) -> Option<Self> {
        (cap >= MIN).then(|| Self(cap, Instant::now()))
    }
}
impl Drop for Miss {
    fn drop(&mut self) {
        let elapsed = self.1.elapsed().as_nanos() as u64;
        MISSES.fetch_add(1, Relaxed);
        BYTES.fetch_add(self.0 as u64, Relaxed);
        NANOS.fetch_add(elapsed, Relaxed);
    }
}
pub(super) fn fallback() {
    FALLBACKS.fetch_add(1, Relaxed);
}

pub(crate) fn report(frame: u64) {
    if frame % 300 != 0 || MISSES.load(Relaxed) == 0 {
        return;
    }
    tracing::info!(
        frame,
        pages = manages(MIN),
        misses = MISSES.swap(0, Relaxed),
        bytes = BYTES.swap(0, Relaxed),
        alloc_us = NANOS.swap(0, Relaxed) / 1000,
        fallbacks = FALLBACKS.swap(0, Relaxed),
        "Chaser mip read allocations"
    );
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn fresh_mip_pages_are_zero_aligned_and_writable_through_the_last_byte() {
        let p = allocate(MIN).unwrap();
        assert_eq!(p as usize % super::super::MEMORY_ALIGN, 0);
        // SAFETY: this test is the only owner of the full mapping until release.
        unsafe {
            let bytes = std::slice::from_raw_parts_mut(p, MIN);
            assert!(bytes.iter().all(|&b| b == 0));
            bytes.fill(0x5a);
            assert_eq!(bytes[MIN - 1], 0x5a);
            release(p);
        }
    }

    #[test]
    fn large_read_keeps_its_class_until_the_last_storage_request() {
        assert!(!manages(MIN / 2));
        let m = super::super::Memory::for_read(MIN - 1);
        let held = m.clone();
        drop(m);
        // SAFETY: the only surviving reference simulates the final storage worker.
        unsafe { std::ptr::write_bytes(held.at, 0xa5, held.len) };
        drop(held);
        let next = super::super::Memory::for_read(MIN);
        assert!(next.cap >= MIN);
        // SAFETY: overwrite the full request before detiling, including padding.
        unsafe {
            std::ptr::write_bytes(next.at, 0x3c, MIN);
            assert!(next.bytes().iter().all(|&b| b == 0x3c));
        }
    }
}
