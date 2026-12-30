//! Host copies of memory the GPU owns outside the title's alias pool
//! (`crate::shadow`'s owned copies), placed in heaps shared by many.
//! Chaser also places small, CPU-authored buffer objects here. Each keeps
//! its own resource and a fresh zeroed range for its entire lifetime.
//!
//! Each such copy was a committed buffer of its own. Making one is a call
//! into the kernel, 1 to 3 ms on an RTX 5060, on the title's render thread
//! that binds the view asking for it. A frame reset made about 210 of them
//! in one frame (190 to 370 ms of the reset's stall), and the world's entry
//! 2,320 (640 ms). Placing a buffer in a heap made already takes
//! microseconds.
//!
//! A copy is placed at the next free offset of the heap made last, and a
//! range is never placed twice: a heap is zeroed when it is made, so a copy
//! starts with zeroed bytes, as a committed buffer did. When a copy does not
//! fit, a new heap is made and the last one is let go here: each placed copy
//! holds its heap (`crate::poolheap::hold`), so a heap goes with the last
//! copy in it, after the card is done with that copy. A copy larger than
//! [`LARGEST`] is committed as before, and so is one whose heap or placement
//! the host refuses.
//!
//! **What heaps keep.** A copy that lives on keeps its whole heap, with the
//! ranges of copies gone before it. So the bytes of the copies alive
//! (`Counts::live`) and of the heaps they keep (`Counts::kept`) are
//! counted, and a heap is made only while the heaps kept, with it, stay
//! within twice the copies alive and [`SLACK`] ([`may_grow`]). Past that a
//! copy is committed on its own until copies are let go. So the heaps
//! kept never pass twice the most bytes of copies alive at once, the slack
//! and the heap being filled; a committed buffer each kept the bytes alive.

use std::sync::atomic::{AtomicU64, Ordering::Relaxed};
use std::sync::{Arc, Mutex};

#[cfg(feature = "chaser")]
pub(crate) mod startup;

use windows::Win32::Graphics::Direct3D12::{
    D3D12_HEAP_DESC, D3D12_HEAP_FLAG_ALLOW_ONLY_BUFFERS, D3D12_HEAP_PROPERTIES,
    D3D12_HEAP_TYPE_DEFAULT, ID3D12Heap,
};

/// The bytes of a heap.
const HEAP: u64 = 16 << 20;
/// The largest copy placed: one heap holds 16 of them at least.
const LARGEST: u64 = 1 << 20;
/// A buffer's placement alignment.
const ALIGN: u64 = 1 << 16;
/// What the heaps kept may hold past twice the copies alive.
const SLACK: u64 = 64 << 20;

/// The bytes of copies placed and alive, and of the heaps that hold them
/// (with the one placed in now).
#[derive(Default)]
struct Counts {
    live: AtomicU64,
    kept: AtomicU64,
}

static COUNTS: Counts = Counts {
    live: AtomicU64::new(0),
    kept: AtomicU64::new(0),
};

/// A heap's share of `Counts::kept`, given back when the last copy in it
/// and the heap's turn as the one placed in are over.
struct Book {
    counts: &'static Counts,
}

impl Drop for Book {
    fn drop(&mut self) {
        self.counts.kept.fetch_sub(HEAP, Relaxed);
    }
}

/// A copy's place: kept with the copy, it counts the copy's bytes as alive
/// and its heap as kept until the copy is let go.
pub(crate) struct Placed {
    book: Arc<Book>,
    bytes: u64,
}

impl Drop for Placed {
    fn drop(&mut self) {
        self.book.counts.live.fetch_sub(self.bytes, Relaxed);
    }
}

/// Where in a heap whose next free offset is `next` a buffer of `size`
/// bytes goes (the offset, and the next free one after it); `None` if it
/// does not fit.
fn fit(next: u64, size: u64) -> Option<(u64, u64)> {
    let at = next.checked_next_multiple_of(ALIGN)?;
    let end = at.checked_add(size.checked_next_multiple_of(ALIGN)?)?;
    (end <= HEAP).then_some((at, end))
}

/// Whether one more heap may be made for a copy of `size` bytes, with
/// `live` bytes of copies alive and `kept` bytes of heaps kept.
fn may_grow(live: u64, kept: u64, size: u64) -> bool {
    kept.saturating_add(HEAP)
        <= live
            .saturating_add(size)
            .saturating_mul(2)
            .saturating_add(SLACK)
}

/// The heap placed in now, and its next free offset.
struct Now<H> {
    heap: H,
    next: u64,
    book: Arc<Book>,
}

/// The heaps copies are placed in, of `H` (a host heap; a stand-in in the
/// tests).
struct Slabs<H> {
    counts: &'static Counts,
    now: Option<Now<H>>,
}

impl<H: Clone> Slabs<H> {
    /// A heap and an offset in it, never placed before, for a buffer of
    /// `size` bytes, made by `make` if the last does not hold it; `None`
    /// for a copy to commit on its own.
    fn place(&mut self, size: u64, make: impl FnOnce() -> Option<H>) -> Option<(H, u64, Placed)> {
        self.place_retiring(size, make, drop)
    }

    fn place_retiring(
        &mut self,
        size: u64,
        make: impl FnOnce() -> Option<H>,
        retire: impl FnOnce(H),
    ) -> Option<(H, u64, Placed)> {
        if size == 0 || size > LARGEST {
            return None;
        }
        let bytes = size.next_multiple_of(ALIGN);
        let counts = self.counts;
        if let Some(n) = self.now.as_mut()
            && let Some((at, end)) = fit(n.next, bytes)
        {
            n.next = end;
            counts.live.fetch_add(bytes, Relaxed);
            let placed = Placed {
                book: n.book.clone(),
                bytes,
            };
            return Some((n.heap.clone(), at, placed));
        }
        // Release the allocator's book before testing growth, as before.
        // Copies retain their own references. Only the heap release can move.
        if let Some(old) = self.now.take() {
            retire(old.heap);
            drop(old.book);
        }
        if !may_grow(counts.live.load(Relaxed), counts.kept.load(Relaxed), bytes) {
            return None;
        }
        let heap = make()?;
        counts.kept.fetch_add(HEAP, Relaxed);
        let book = Arc::new(Book { counts });
        let (at, end) = fit(0, bytes)?;
        counts.live.fetch_add(bytes, Relaxed);
        let placed = Placed {
            book: book.clone(),
            bytes,
        };
        self.now = Some(Now {
            heap: heap.clone(),
            next: end,
            book,
        });
        Some((heap, at, placed))
    }
}

// The two heap types have different budgets and mapping requirements.
// Do not let system memory occupancy prevent a VRAM allocation or vice
// versa. A slab never reuses a range, so a partial copy still starts zeroed.
static SHARED_COUNTS: Counts = Counts {
    live: AtomicU64::new(0),
    kept: AtomicU64::new(0),
};
static SLABS: Mutex<Slabs<ID3D12Heap>> = Mutex::new(Slabs { counts: &COUNTS, now: None });
static SHARED: Mutex<Slabs<ID3D12Heap>> = Mutex::new(Slabs { counts: &SHARED_COUNTS, now: None });

fn place_in<H: Clone>(
    slabs: &Mutex<Slabs<H>>,
    size: u64,
    make: impl FnOnce() -> Option<H>,
    shared: bool,
) -> Option<(H, u64, Placed)> {
    #[cfg(feature = "chaser")]
    {
        static UNLOCK: std::sync::LazyLock<bool> =
            std::sync::LazyLock::new(|| std::env::var("CHASER_SLAB_UNLOCK").as_deref() == Ok("1"));
        let probe = crate::heaps::trial::probe();
        if *UNLOCK || probe {
            return measured_place(slabs, size, make, shared, *UNLOCK, probe);
        }
    }
    #[cfg(not(feature = "chaser"))]
    let _ = shared;
    slabs.lock().unwrap_or_else(|e| e.into_inner()).place(size, make)
}

#[cfg(feature = "chaser")]
fn measured_place<H: Clone>(
    slabs: &Mutex<Slabs<H>>,
    size: u64,
    make: impl FnOnce() -> Option<H>,
    shared: bool,
    unlock: bool,
    probe: bool,
) -> Option<(H, u64, Placed)> {
    use std::time::Instant;
    let start = probe.then(Instant::now);
    let mut gone = None;
    let mut release_ns = None;
    let mut release = |heap: H| {
        let at = probe.then(Instant::now);
        drop(heap);
        release_ns = at.map(|t| t.elapsed().as_nanos() as u64);
    };
    let mut guard = slabs.lock().unwrap_or_else(|e| e.into_inner());
    let acquired = probe.then(Instant::now);
    let result = guard.place_retiring(size, make, |heap| {
        if unlock { gone = Some(heap); } else { release(heap); }
    });
    drop(guard);
    let held_ns = acquired.map(|t| t.elapsed().as_nanos() as u64);
    if let Some(heap) = gone {
        release(heap);
    }
    if let (Some(t), Some(lock)) = (start, acquired) {
        let wait_ns = lock.duration_since(t).as_nanos() as u64;
        if release_ns.is_some() || wait_ns >= 50_000 {
            tracing::info!(frame = crate::frame::current(), shared, unlock, wait_ns, held_ns,
                release_ns, placed = result.is_some(), "Chaser slab placement");
        }
    }
    result
}

/// A fresh range for an owned copy, or None to commit on its own.
pub(crate) fn place(size: u64) -> Option<(ID3D12Heap, u64, Placed)> {
    place_in(&SLABS, size, || make(false), false)
}

/// Adapted from larpcity/larp#5400. Retain the heap on the resource
/// itself before publishing it, including when it is a staging buffer
/// whose lifetime can extend past the shadow's.
pub(crate) fn shadow_buffer(size: u64, shared: bool) -> Option<(windows::Win32::Graphics::Direct3D12::ID3D12Resource, Placed)> {
    #[cfg(feature = "chaser")]
    if !shared {
        static UPLOAD: std::sync::OnceLock<bool> = std::sync::OnceLock::new();
        if !*UPLOAD.get_or_init(|| crate::enabled_by_default("CHASER_UPLOAD_SLAB")) {
            return None;
        }
    }
    static ON: std::sync::OnceLock<bool> = std::sync::OnceLock::new();
    if size == 0 || size > LARGEST || !crate::perf_flags::env_bool(&ON, "LARP_SHADOW_SLABS", "pool small shadow buffers") {
        return None;
    }
    #[cfg(feature = "chaser")]
    if !shared && let Some(fresh) = startup::take_uploaded(size) {
        return Some(fresh);
    }
    let (heap, offset, placed) = if shared {
        place_in(&SHARED, size, || make(true), true)?
    } else {
        place(size)?
    };
    let buffer = crate::host::host()?.uav_buffer_from(&heap, offset, size)?;
    if !crate::poolheap::hold(&buffer, &heap) {
        return None;
    }
    crate::host::note_buffer(if shared { "shared" } else { "unordered access" }, &buffer, size);
    Some((buffer, placed))
}

fn properties(shared: bool) -> D3D12_HEAP_PROPERTIES {
    use windows::Win32::Graphics::Direct3D12::{
        D3D12_CPU_PAGE_PROPERTY_WRITE_BACK, D3D12_HEAP_TYPE_CUSTOM, D3D12_MEMORY_POOL_L0,
    };
    if shared {
        D3D12_HEAP_PROPERTIES {
            Type: D3D12_HEAP_TYPE_CUSTOM,
            CPUPageProperty: D3D12_CPU_PAGE_PROPERTY_WRITE_BACK,
            MemoryPoolPreference: D3D12_MEMORY_POOL_L0,
            ..Default::default()
        }
    } else {
        D3D12_HEAP_PROPERTIES { Type: D3D12_HEAP_TYPE_DEFAULT, ..Default::default() }
    }
}

fn make(shared: bool) -> Option<ID3D12Heap> {
    make_heap(
        shared,
        D3D12_HEAP_FLAG_ALLOW_ONLY_BUFFERS,
        crate::hostmem::Pool::Copies,
    )
}

fn make_heap(
    shared: bool,
    flags: windows::Win32::Graphics::Direct3D12::D3D12_HEAP_FLAGS,
    pool: crate::hostmem::Pool,
) -> Option<ID3D12Heap> {
    let host = crate::host::host()?;
    let counts = if shared { &SHARED_COUNTS } else { &COUNTS };
    let desc = D3D12_HEAP_DESC {
        SizeInBytes: HEAP,
        Properties: properties(shared),
        Alignment: 0,
        Flags: flags,
    };
    let mut heap: Option<ID3D12Heap> = None;
    // SAFETY: plain creation.
    let made = unsafe { host.device.CreateHeap(&desc, &mut heap) };
    let Some(heap) = made.as_ref().ok().and(heap) else {
        static SAID: [std::sync::Once; 2] = [const { std::sync::Once::new() }; 2];
        SAID[usize::from(shared)].call_once(|| {
            tracing::warn!(error = ?made.err(), shared, "host copies: no heap to place them in: each is made on its own (said once)")
        });
        return None;
    };
    crate::hostmem::heap(pool, &heap);
    if flags != D3D12_HEAP_FLAG_ALLOW_ONLY_BUFFERS {
        crate::host::name(&heap, || "Chaser small texture objects".to_owned());
        return Some(heap);
    }
    crate::host::name(&heap, || if shared { "shared buffer copies".to_owned() } else { "GPU buffer copies".to_owned() });
    tracing::debug!(
        shared,
        live_mb = counts.live.load(Relaxed) >> 20,
        kept_mb = (counts.kept.load(Relaxed) + HEAP) >> 20,
        "host copies: a heap made for buffer copies"
    );
    Some(heap)
}

// Separate from buffers and streamed textures. Never put another resource
// in an old range, even if creation failed. Stop after four heaps for the
// entire process. Each successful resource holds its own heap reference.
#[cfg(feature = "chaser")]
pub(crate) fn texture(
    desc: &windows::Win32::Graphics::Direct3D12::D3D12_RESOURCE_DESC,
) -> Option<(ID3D12Heap, u64)> {
    use windows::Win32::Graphics::Direct3D12::D3D12_HEAP_FLAG_ALLOW_ONLY_NON_RT_DS_TEXTURES;
    static ENABLED: std::sync::OnceLock<bool> = std::sync::OnceLock::new();
    if !*ENABLED.get_or_init(|| std::env::var("CHASER_TEXTURE_SLAB").is_ok_and(|v| v == "1"))
        || !texture_candidate(desc.Flags.0, desc.SampleDesc.Count, desc.Width, desc.Height)
    {
        return None;
    }
    let host = crate::host::host()?;
    // SAFETY: this is the unmodified host description without cast formats.
    let info = unsafe {
        host.device
            .GetResourceAllocationInfo(0, std::slice::from_ref(desc))
    };
    if info.Alignment != ALIGN || !(1..=LARGEST).contains(&info.SizeInBytes) {
        return None;
    }
    static TEXTURES: Mutex<(Option<ID3D12Heap>, u64, u64)> = Mutex::new((None, HEAP, 0));
    let mut state = TEXTURES.lock().unwrap_or_else(|e| e.into_inner());
    let (heap, next, made) = &mut *state;
    if fit(*next, info.SizeInBytes).is_none() {
        if *made >= 4 || !crate::cardmem::may_grow(HEAP) {
            return None;
        }
        *heap = Some(make_heap(
            false,
            D3D12_HEAP_FLAG_ALLOW_ONLY_NON_RT_DS_TEXTURES,
            crate::hostmem::Pool::Textures,
        )?);
        *made += 1;
        *next = 0;
    }
    let (offset, end) = fit(*next, info.SizeInBytes)?;
    *next = end;
    Some((heap.clone()?, offset))
}

#[cfg(feature = "chaser")]
fn texture_candidate(flags: i32, samples: u32, width: u64, height: u32) -> bool {
    // Ordinary textures and UAVs only. Leave RT/DS initialization and MSAA
    // alignment to the committed path. Reject large surfaces before querying.
    matches!(flags, 0 | 4) && samples == 1 && width.saturating_mul(u64::from(height)) <= LARGEST
}

#[cfg(all(test, feature = "chaser"))]
#[test]
fn small_texture_candidates_exclude_special_layouts() {
    assert!(texture_candidate(0, 1, 128, 128));
    assert!(texture_candidate(4, 1, 512, 512));
    for flags in [1, 2, 5, 6, 8, 32] {
        assert!(!texture_candidate(flags, 1, 64, 64));
    }
    assert!(!texture_candidate(0, 4, 64, 64));
    assert!(!texture_candidate(0, 1, u64::MAX, 2));
}

#[cfg(test)]
mod tests {
    use super::*;

    fn counts() -> &'static Counts {
        Box::leak(Box::default())
    }

    #[cfg(feature = "chaser")]
    #[test]
    fn displaced_heap_drops_outside_lock_on_success_failure_and_refusal() {
        #[derive(Clone)]
        struct Heap(Option<Arc<dyn Fn()>>);
        impl Drop for Heap {
            fn drop(&mut self) {
                if let Some(check) = self.0.take() { check(); }
            }
        }
        for (make_ok, deny) in [(true, false), (false, false), (true, true)] {
            let c = counts();
            let slabs = Arc::new(Mutex::new(Slabs::<Heap> { counts: c, now: None }));
            let weak = Arc::downgrade(&slabs);
            let drops = Arc::new(AtomicU64::new(0));
            let seen = drops.clone();
            let old = Heap(Some(Arc::new(move || {
                assert!(weak.upgrade().unwrap().try_lock().is_ok());
                seen.fetch_add(1, Relaxed);
            })));
            c.kept.store(if deny { SLACK + HEAP } else { HEAP }, Relaxed);
            slabs.lock().unwrap().now = Some(Now {
                heap: old, next: HEAP, book: Arc::new(Book { counts: c }),
            });
            let result = measured_place(&slabs, ALIGN, || {
                assert!(!deny);
                assert_eq!(c.kept.load(Relaxed), 0);
                make_ok.then_some(Heap(None))
            }, false, true, false);
            assert_eq!(result.is_some(), make_ok && !deny);
            assert_eq!(drops.load(Relaxed), 1);
            drop(slabs);
            if result.is_some() {
                assert_eq!(c.kept.load(Relaxed), HEAP);
                assert_eq!(c.live.load(Relaxed), ALIGN);
            }
            drop(result);
            assert_eq!(c.live.load(Relaxed), 0);
            assert_eq!(c.kept.load(Relaxed), if deny { SLACK } else { 0 });
        }
    }

    #[test]
    fn dropped_or_failed_placements_never_recycle_bytes() {
        let c = counts();
        let mut slabs = Slabs::<u32> {
            counts: c,
            now: None,
        };
        assert!(slabs.place(ALIGN, || None).is_none());
        assert_eq!(c.kept.load(Relaxed), 0);
        let first = slabs.place(ALIGN, || Some(7)).unwrap();
        drop(first);
        assert_eq!(c.live.load(Relaxed), 0);
        let second = slabs.place(ALIGN, || unreachable!()).unwrap();
        assert_eq!((second.0, second.1), (7, ALIGN));
        drop((slabs, second));
        assert_eq!(c.kept.load(Relaxed), 0);
    }

    #[test]
    fn shared_placements_match_the_committed_buffer_mapping_and_have_their_own_budget() {
        use windows::Win32::Graphics::Direct3D12::*;
        let shared = properties(true);
        assert_eq!(shared.Type, D3D12_HEAP_TYPE_CUSTOM);
        assert_eq!(shared.CPUPageProperty, D3D12_CPU_PAGE_PROPERTY_WRITE_BACK);
        assert_eq!(shared.MemoryPoolPreference, D3D12_MEMORY_POOL_L0);
        assert_eq!(properties(false).Type, D3D12_HEAP_TYPE_DEFAULT);
        assert!(!std::ptr::eq(&COUNTS, &SHARED_COUNTS));
        assert!(shadow_buffer(0, true).is_none());
        assert!(shadow_buffer(LARGEST + 1, false).is_none());
    }

    #[test]
    fn copies_are_placed_one_after_another_on_64_kib() {
        assert_eq!(fit(0, 1), Some((0, ALIGN)));
        assert_eq!(fit(ALIGN, 3 * ALIGN), Some((ALIGN, 4 * ALIGN)));
        assert_eq!(fit(ALIGN + 1, ALIGN), Some((2 * ALIGN, 3 * ALIGN)));
    }

    #[test]
    fn a_copy_that_does_not_fit_asks_for_a_new_heap() {
        assert_eq!(fit(HEAP - ALIGN, ALIGN), Some((HEAP - ALIGN, HEAP)));
        assert_eq!(fit(HEAP - ALIGN, ALIGN + 1), None);
        assert_eq!(fit(HEAP, 1), None);
        assert_eq!(fit(u64::MAX - 1, ALIGN), None);
    }

    #[test]
    fn the_largest_copy_fits_a_fresh_heap_many_times() {
        const { assert!(LARGEST <= HEAP / 16) };
        assert_eq!(fit(0, LARGEST), Some((0, LARGEST)));
    }

    #[test]
    fn copies_and_heaps_are_counted_until_let_go() {
        let c = counts();
        let mut slabs = Slabs::<u32> {
            counts: c,
            now: None,
        };
        let a = slabs.place(1, || Some(1)).unwrap();
        let b = slabs.place(ALIGN + 1, || unreachable!()).unwrap();
        assert_eq!((a.0, a.1, b.0, b.1), (1, 0, 1, ALIGN));
        assert_eq!(
            (c.live.load(Relaxed), c.kept.load(Relaxed)),
            (3 * ALIGN, HEAP)
        );
        assert!(slabs.place(LARGEST + 1, || unreachable!()).is_none());
        drop((a, b));
        assert_eq!(c.live.load(Relaxed), 0);
        // The heap placed in now is still kept.
        assert_eq!(c.kept.load(Relaxed), HEAP);
        slabs.now = None;
        assert_eq!(c.kept.load(Relaxed), 0);
    }

    /// Places 200,000 copies of 64 KiB, the `n`th let go `life(n)` copies
    /// later (never for `None`), and checks after each that the heaps kept
    /// stay within twice the most copies alive so far, the slack and the
    /// heap being filled. Returns the copies placed, those left to commit,
    /// and the bytes of copies alive and of heaps kept at the end.
    fn churn(life: impl Fn(u32) -> Option<u32>) -> (u32, u32, u64, u64) {
        let c = counts();
        let mut slabs = Slabs::<u32> {
            counts: c,
            now: None,
        };
        let mut alive: std::collections::BTreeMap<u32, Vec<Placed>> = Default::default();
        let mut forever = Vec::new();
        let (mut placed, mut committed, mut most) = (0, 0, 0);
        for n in 0..200_000u32 {
            alive.remove(&n);
            match slabs.place(ALIGN, || Some(n)) {
                Some((_, _, p)) => {
                    placed += 1;
                    match life(n) {
                        Some(l) => alive.entry(n + l.max(1)).or_default().push(p),
                        None => forever.push(p),
                    }
                }
                None => committed += 1,
            }
            let (live, kept) = (c.live.load(Relaxed), c.kept.load(Relaxed));
            most = most.max(live);
            assert!(
                kept <= 2 * most + SLACK + HEAP,
                "kept {kept} most alive {most} at {n}"
            );
        }
        (
            placed,
            committed,
            c.live.load(Relaxed),
            c.kept.load(Relaxed),
        )
    }

    /// Copies let go after a few hundred others, as a frame's are: all are
    /// placed.
    #[test]
    fn short_lived_copies_are_all_placed() {
        let (placed, committed, _, kept) = churn(|n| Some(200 + n % 300));
        assert_eq!((placed, committed), (200_000, 0));
        // The copies of about two heaps alive at the end.
        assert!(kept <= 3 * HEAP, "kept {kept}");
    }

    /// Lifetimes from one copy to about 100,000, spread: the heaps kept stay
    /// within the bound, and every copy is placed or committed.
    #[test]
    fn staggered_lifetimes_stay_within_the_bound() {
        let (placed, committed, _, _) = churn(|n| Some(n.wrapping_mul(2_654_435_761) % 100_000));
        assert_eq!(placed + committed, 200_000);
    }

    /// One copy in seven kept for good pins every heap: past the bound the
    /// rest are committed on their own, and the heaps kept stay within it.
    #[test]
    fn copies_kept_for_good_fall_back_to_their_own_buffers() {
        let (placed, committed, _, _) = churn(|n| (n % 7 != 0).then_some(300));
        assert!(
            placed > 0 && committed > 0,
            "placed {placed} committed {committed}"
        );
    }
}

/// Count physical card slabs only. Shared-memory heaps are not a second
/// change to the dedicated adapter budget.
pub(crate) fn stats() -> (u64, u64) {
    (COUNTS.live.load(Relaxed), reserved())
}

pub(crate) fn reserved() -> u64 {
    COUNTS.kept.load(Relaxed)
}
