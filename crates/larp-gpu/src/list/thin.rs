//! List calls that only write down their arguments (`LARP_DEFER_LISTS=1`);
//! what they mean is worked out by threads of ours, beside the title's.
//!
//! Why: the title's render workers spend most of their time inside our
//! translation of its list calls. An xperf at a heavy spot (12/07,
//! larp-r4-720p): six recording threads about 55% busy each, 72% of their
//! time inside larp and the driver below it, 28% in the title's own code;
//! the title's submitting thread hands them a phase of work and waits for
//! all of them (66% of its time), so the frame is that loop, while the rest
//! of a 36-thread processor sits idle. On the console such a call writes a
//! few words into the list's memory and the card reads them when the list
//! runs. So it is here now: a call appends its arguments (and copies of what
//! they point at) to a stream of words; threads of ours run the stream, call
//! by call and in order, through the list methods there were before, on a
//! list of ours ([`Recording::back`]) the title never sees. They begin while
//! the title still records (every [`CHUNK`] words are handed over), many
//! lists at a time. A submission waits until its lists are translated
//! (`crate::queue` takes the lists of ours in their place).
//!
//! The design is ReVictory's thin lists (`victory_gpu::list::thin`), made
//! for larp's lists without its line of submissions: the title's submitting
//! thread waits at its submission, and translates the list itself if no
//! thread of ours has begun it.
//!
//! What may be looked at later than before, and why that is all right: all
//! that the console's card looks at when the list runs (descriptor heaps,
//! tables, constants, upload memory, indirect arguments) must stay as it is
//! until the list has run. What D3D12 reads at the call is copied at the
//! call: the arrays and structures passed, and the render target, depth and
//! clear views, whose slots may be written again right after. What the
//! title's thread told us just before the call (a table it filled,
//! `crate::tablefill::noted`; a root view's size, `crate::rootsize`) is
//! taken at the call. A rewrite of a global block's table, once a frame,
//! excludes draws taking snapshots of that table until the rewrite ends
//! ([`drain`]). The rewrite puts a null entry there for a moment.
//!
//! A method not written down here still works: its function reaches the
//! list through `with_state` / `host_list`, which wait until the stream so
//! far is translated and give it the list of ours ([`for_external`]).
//!
//! `LARP_DEFER_LISTS=auto`: lists are written down, and whether threads of
//! ours or the title's own translate them is tried and chosen while the
//! title runs ([`adapt`]).
//!
//! Translating threads: the logical processors less two, at most 8 (the
//! best of 4, 8, 16 and 32 at a heavy spot; more contend inside
//! translation).

use super::*;
use crate::host::{STREAM_TOPOLOGY, WorkerCpus};
use std::collections::VecDeque;
use std::sync::atomic::{AtomicBool, AtomicU64, AtomicUsize, Ordering::*};
use std::sync::{Arc, Condvar, Mutex, OnceLock};

use crate::draw::{IndexView, VertexView};
use windows::Win32::Foundation::RECT;
use windows::Win32::Graphics::Direct3D12::D3D12_VIEWPORT;

/// Words after which a stream is handed to the translating threads (384:
/// the best of 128, 384, 1024 and 4096 at a heavy spot).
const CHUNK: usize = 384;

fn chunk() -> usize {
    CHUNK
}

/// Translating threads with a lock of their own of each table ([`LOCKS`]);
/// more share the last.
const MOST_THREADS: usize = 32;

/// Whether list calls are only written down (`LARP_DEFER_LISTS=1`, with a
/// host device).
pub(crate) fn on() -> bool {
    static ON: OnceLock<bool> = OnceLock::new();
    *ON.get_or_init(|| {
        let asked = std::env::var("LARP_DEFER_LISTS").ok().map(|v| v.trim().to_ascii_lowercase());
        let auto = asked.as_deref() == Some("auto");
        // Default ON in VODKA (benchmarked +6.8% city FPS, 100% GPU util); opt out via `LARP_DEFER_LISTS=0`/`off`.
        let enabled = match asked.as_deref() {
            Some("0" | "off" | "false" | "no") => false,
            _ => true,
        };
        if !enabled {
            return false;
        }
        // Asked for but no host device yet: said, so a tester does not take a run without it
        // for one with it (jfm1894 on #3863; every caller today comes after the device).
        if crate::host::host().is_none() {
            tracing::warn!(asked = asked.as_deref(), "LARP_DEFER_LISTS asked for before the host device was made: off for this run");
            return false;
        }
        let _ = AUTO.set(auto);
        start();
        true
    })
}

mod adapt;

/// `LARP_DEFER_LISTS=auto` ([`adapt`]).
static AUTO: OnceLock<bool> = OnceLock::new();
/// Whether threads of ours translate what is handed over now (always with
/// `LARP_DEFER_LISTS=1`; as [`adapt`] decides with `auto`).
static DEFERRING: AtomicBool = AtomicBool::new(true);
static ADAPT: Mutex<Option<adapt::Adapt>> = Mutex::new(None);

fn deferring() -> bool {
    DEFERRING.load(Relaxed)
}

/// A frame the title presented (`crate::host`'s meter): with
/// `LARP_DEFER_LISTS=auto`, tells [`adapt`], which may switch who translates.
pub(crate) fn frame(now: std::time::Instant) {
    if !AUTO.get().copied().unwrap_or(false) {
        return;
    }
    let mut adapt = held(&ADAPT);
    let adapt = adapt.get_or_insert_with(|| {
        tracing::info!("deferred lists (auto): trying threads of ours and the title's own in turn");
        adapt::Adapt::new(now)
    });
    let verdict = adapt.frame(now, crate::draw::drawn());
    DEFERRING.store(adapt.defer(), Relaxed);
    if let Some(v) = verdict {
        tracing::info!(
            ours = v.defer,
            pairs = v.pairs,
            ours_better_in = v.wins,
            score_ours_over_titles = format_args!("{:.3}", v.ratio),
            "deferred lists (auto): {} translate for the next {} s",
            if v.defer { "threads of ours" } else { "the title's threads" },
            v.pause().as_secs(),
        );
    }
}

fn held<T>(m: &Mutex<T>) -> std::sync::MutexGuard<'_, T> {
    m.lock().unwrap_or_else(|e| e.into_inner())
}

/// Calls COM `IUnknown::AddRef` (vtable slot 1) on a non-null object pointer.
///
/// # Safety
/// `ptr` must be null or point to a live COM `Object` whose vtable slot 1 is `AddRef`.
#[inline]
unsafe fn com_add_ref(ptr: This) {
    if ptr.is_null() {
        return;
    }
    // SAFETY: every console/host COM object starts with a vtable pointer whose
    // slot 1 is `extern "system" fn(This) -> u32` (`AddRef`).
    let vtable = unsafe { (*ptr).table() };
    let add_ref: extern "system" fn(This) -> u32 = unsafe { std::mem::transmute(*vtable.add(1)) };
    add_ref(ptr);
}

/// Calls COM `IUnknown::Release` (vtable slot 2) on a non-null object pointer.
///
/// # Safety
/// `ptr` must match a prior [`com_add_ref`] call on a live COM `Object`.
#[inline]
unsafe fn com_release(ptr: This) {
    if ptr.is_null() {
        return;
    }
    let vtable = unsafe { (*ptr).table() };
    let release: extern "system" fn(This) -> u32 = unsafe { std::mem::transmute(*vtable.add(2)) };
    release(ptr);
}

fn release_refs(refs: Vec<usize>) {
    for ptr in refs {
        // SAFETY: every entry came from `Front::retain`, which called `com_add_ref`.
        unsafe { com_release(ptr as This) };
    }
}

const RETAIN_SLOTS: usize = 32;

/// Non-owning membership index. Pins move to Inner at each handover and
/// cannot be released while the front is still open. Never evict a key:
/// a collision or overflow must not acquire a second pin.
#[derive(Default)]
struct Retained {
    slots: [usize; RETAIN_SLOTS],
    overflow: Option<Box<crate::host::FastSet<usize>>>,
    overflow_active: bool,
}

impl Retained {
    #[inline]
    fn insert(&mut self, addr: usize) -> bool {
        debug_assert_ne!(addr, 0);
        if self.overflow_active {
            return self.overflow.as_mut().expect("active overflow set").insert(addr);
        }
        let start = addr >> 5;
        for i in 0..RETAIN_SLOTS {
            let slot = &mut self.slots[(start + i) & (RETAIN_SLOTS - 1)];
            if *slot == addr {
                return false;
            }
            if *slot == 0 {
                *slot = addr;
                return true;
            }
        }
        let set = self.overflow.get_or_insert_with(|| Box::new(crate::host::FastSet::default()));
        set.clear();
        set.extend(self.slots);
        set.insert(addr);
        self.overflow_active = true;
        true
    }

    #[inline]
    fn clear(&mut self) {
        self.slots = [0; RETAIN_SLOTS];
        self.overflow_active = false;
        if let Some(set) = &mut self.overflow {
            set.clear();
            if set.capacity() > 512 {
                self.overflow = None;
            }
        }
    }
}

/// What a title list keeps: the recording being written and its words not
/// handed over yet.
#[derive(Default)]
pub(super) struct Front {
    #[cfg(feature = "chaser")]
    recording_start: u64,
    #[cfg(feature = "chaser")]
    mask_pipeline: usize,
    recording: Option<Arc<Recording>>,
    words: Vec<u64>,
    /// COM objects (`Pipeline`, `Resource`, `Heap`, `Signature`, ...) referenced
    /// by `words` that have been `AddRef`d on the title thread and will move
    /// into [`Recording`]'s `inner.refs` at [`Self::hand_over`].
    refs: Vec<usize>,
    retained: Retained,
    closed: bool,
    submitted: bool,
    /// Blocks [`allocate_upload`] handed out while nothing was recorded (the
    /// list closed): kept until the next reset, as without the deferral.
    unrecorded: Vec<Vec<u8>>,
}

impl Drop for Front {
    fn drop(&mut self) {
        self.leave();
    }
}

impl Front {
    /// Pins a COM object pointer (`Pipeline`, `Resource`, `Heap`, `Signature`, ...)
    /// until this recording finishes translating or drops, preventing UAF on
    /// `larp-list-*` translator threads if the title frees the object early.
    #[inline]
    fn retain(&mut self, ptr: This) {
        if self.closed || self.recording.is_none() || ptr.is_null() {
            return;
        }
        let addr = ptr as usize;
        if !self.retained.insert(addr) {
            return;
        }
        // SAFETY: title is actively passing this COM pointer into a list call.
        unsafe { com_add_ref(ptr) };
        self.refs.push(addr);
    }

    /// Lets go of the recording there is: one never submitted is not run
    /// any further (its calls are passed over).
    fn leave(&mut self) {
        if let Some(recording) = self.recording.take()
            && !self.submitted
        {
            recording.abandoned.store(true, Release);
        }
        // Only this unfinished chunk is still ours. Handed-off chunks move
        // out of self.words and their uploads belong to the translator.
        for (op, args) in commands(&self.words) {
            if op == UPLOAD {
                // SAFETY: allocate_upload records each owned box exactly once.
                unsafe { drop(Box::from_raw(args[0] as *mut Upload)) };
            }
        }
        self.words.clear();
        self.retained.clear();
        let refs = std::mem::take(&mut self.refs);
        if !refs.is_empty() {
            release_refs(refs);
        }
    }

    /// Begins a recording, with `pipeline` bound.
    pub(super) fn begin(&mut self, kind: u32, pipeline: This) {
        self.leave();
        #[cfg(feature = "chaser")]
        { self.recording_start = crate::stages::now(); }
        let recording = Arc::new(Recording::new(kind));
        self.recording = Some(recording);
        self.unrecorded.clear();
        self.closed = false;
        self.submitted = false;
        self.retain(pipeline);
        #[cfg(feature = "chaser")]
        crate::pipeline::prefetch(pipeline);
        self.put(RESET, &[pipeline as u64]);
    }

    #[inline]
    fn put(&mut self, op: u64, args: &[u64]) {
        if self.closed || self.recording.is_none() {
            return;
        }
        #[cfg(feature = "chaser")]
        if op == RESET || op == Plain::SET_PIPELINE as u64 {
            // Both paths retain the pipeline before put. A chunk handoff moves
            // those references to the recording until CLOSE has been translated.
            self.mask_pipeline = args[0] as usize;
        } else if op == Plain::QUAD_MASK as u64 {
            crate::pipeline::recorded_mask(self.mask_pipeline as This, args[0]);
        }
        self.words.push(op | (args.len() as u64) << 16);
        self.words.extend_from_slice(args);
        if self.words.len() >= chunk() {
            self.hand_over();
        }
    }

    /// [`Self::put`] of some words and then the bytes of some things.
    fn put_with(&mut self, op: u64, args: &[u64], blobs: &[&[u8]]) {
        if self.closed || self.recording.is_none() {
            return;
        }
        let at = self.words.len();
        self.words.push(0);
        self.words.extend_from_slice(args);
        for blob in blobs {
            let from = self.words.len();
            self.words.resize(from + blob.len().div_ceil(8), 0);
            // SAFETY: the words just made hold the bytes; plain data.
            unsafe {
                std::ptr::copy_nonoverlapping(blob.as_ptr(), self.words.as_mut_ptr().add(from).cast(), blob.len())
            };
        }
        let len = (self.words.len() - at - 1) as u64;
        self.words[at] = op | len << 16;
        if self.words.len() >= chunk() {
            self.hand_over();
        }
    }

    fn hand_over(&mut self) {
        let Some(recording) = &self.recording else { return };
        if self.words.is_empty() {
            return;
        }
        let fresh = take_word_buf();
        let words = std::mem::replace(&mut self.words, fresh);
        let refs = std::mem::take(&mut self.refs);
        let schedule = {
            let mut inner = held(&recording.inner);
            if early_large() { recording.queued_words.fetch_add(words.len(), Relaxed); }
            inner.chunks.push(words);
            inner.advance(&recording.handed);
            if !refs.is_empty() {
                inner.refs.extend(refs);
            }
            let newly_scheduled = !std::mem::replace(&mut inner.scheduled, true);
            if newly_scheduled && let Some(t) = &mut inner.trace {
                t.queued = Some(std::time::Instant::now());
            }
            newly_scheduled
        };
        if !schedule {
            // A thread (of ours, or the title's) is on it and takes this
            // chunk too, in order.
            return;
        }
        // Not deferring: translated here, at once, as without the deferral
        // ([`adapt`]). Not while this thread rewrites a global table: the
        // translation would wait for the rewrite it is inside.
        if !deferring() && !REWRITING.get() {
            recording.clone().run_guarded();
            return;
        }
        held(&READY).push_back(recording.clone());
        WORK.notify_one();
    }

    fn close(&mut self) {
        if self.closed {
            return;
        }
        self.put(CLOSE, &[]);
        self.closed = true;
        self.hand_over();
        #[cfg(feature = "chaser")]
        crate::stages::close(self.recording_start);
    }
}

/// Streams' memory to use again.
static WORDS: Mutex<Pool> = Mutex::new(Pool::new());

/// The most bytes of streams [`WORDS`] keeps: a stream is usually made with
/// `chunk() + 256` words (5 KiB), so 1,024 of them are 5 MiB. Without a
/// ceiling in bytes, 1,024 streams grown to `16 * CHUNK` words would be kept
/// for good (48 MiB).
const POOL_BYTES: usize = 8 << 20;

/// Streams kept to use again, at most 1,024 and [`POOL_BYTES`].
struct Pool {
    streams: Vec<Vec<u64>>,
    bytes: usize,
}

impl Pool {
    const fn new() -> Self {
        Pool { streams: Vec::new(), bytes: 0 }
    }

    fn take(&mut self) -> Option<Vec<u64>> {
        let s = self.streams.pop()?;
        self.bytes -= s.capacity() * 8;
        Some(s)
    }

    /// Move a stream into the pool only if it fits.
    fn keep(&mut self, s: &mut Vec<u64>) {
        let bytes = s.capacity() * 8;
        if self.streams.len() < 1024 && s.capacity() <= 16 * CHUNK && self.bytes + bytes <= POOL_BYTES {
            s.clear();
            self.bytes += bytes;
            self.streams.push(std::mem::take(s));
        }
    }
}

/// Thread-local word-buffer cache so recording & translator threads recycle
/// 384-word chunks without hitting the global `WORDS` mutex on every hand-over.
const TLS_WORDS_MAX: usize = 8;
const TLS_WORDS_BATCH: usize = 4;

thread_local! {
    static TLS_WORDS: std::cell::RefCell<Vec<Vec<u64>>> = const { std::cell::RefCell::new(Vec::new()) };
}

fn take_word_buf() -> Vec<u64> {
    if let Ok(Some(buf)) = TLS_WORDS.try_with(|c| c.borrow_mut().pop()) {
        return buf;
    }
    let mut pulled = [const { None }; TLS_WORDS_BATCH];
    let mut n = 0;
    {
        let mut pool = held(&WORDS);
        while n < TLS_WORDS_BATCH {
            if let Some(s) = pool.take() {
                pulled[n] = Some(s);
                n += 1;
            } else {
                break;
            }
        }
    }
    if n == 0 {
        return Vec::with_capacity(chunk() + 256);
    }
    let first = pulled[0].take().unwrap();
    if n > 1 {
        let _ = TLS_WORDS.try_with(|c| {
            let mut local = c.borrow_mut();
            for slot in &mut pulled[1..n] {
                if let Some(s) = slot.take() {
                    local.push(s);
                }
            }
        });
    }
    first
}

fn give_back(streams: Vec<Vec<u64>>) {
    give_back_to(streams, &WORDS);
}

fn give_back_to(streams: Vec<Vec<u64>>, pool: &Mutex<Pool>) {
    if streams.is_empty() {
        return;
    }
    let mut streams = streams.into_iter();
    let kept_local = TLS_WORDS.try_with(|c| {
        let mut local = c.borrow_mut();
        while local.len() < TLS_WORDS_MAX {
            let Some(mut s) = streams.next() else { break };
            if s.capacity() <= 16 * CHUNK {
                s.clear();
                local.push(s);
            }
        }
    });
    if kept_local.is_ok() && streams.len() != 0 {
        let mut words = held(pool);
        // Leave rejected buffers in the iterator to be freed after unlocking.
        for s in streams.as_mut_slice() {
            words.keep(s);
        }
    }
}

/// Recordings with words to translate, waiting for a thread.
static READY: Mutex<VecDeque<Arc<Recording>>> = Mutex::new(VecDeque::new());
static WORK: Condvar = Condvar::new();

// Ordinary hand-offs stay FIFO. A worker draining a long background list
// checks for blocked submissions only between complete chunks (#811).
const WORKER_QUANTUM: usize = 4;
static SUBMITTING: std::sync::atomic::AtomicUsize = std::sync::atomic::AtomicUsize::new(0);

fn early_priority() -> bool {
    static ENABLED: OnceLock<bool> = OnceLock::new();
    *ENABLED.get_or_init(|| {
        // Opt in until matched captures demonstrate a benefit on real workloads.
        matches!(
            std::env::var("LARP_THIN_EARLY_PRIORITY").ok().as_deref().map(str::trim),
            Some("1" | "on" | "true")
        )
    })
}

struct Submission;

impl Submission {
    fn begin() -> Self {
        SUBMITTING.fetch_add(1, AcqRel);
        Self
    }
}

impl Drop for Submission {
    fn drop(&mut self) {
        SUBMITTING.fetch_sub(1, Release);
    }
}

fn take_required(ready: &mut VecDeque<Arc<Recording>>) -> Option<Arc<Recording>> {
    let index = ready.iter().position(|r| r.required.load(Acquire))?;
    ready.remove(index)
}

fn take_ready(ready: &mut VecDeque<Arc<Recording>>, submitting: bool) -> Option<Arc<Recording>> {
    if submitting && let Some(required) = take_required(ready) {
        return Some(required);
    }
    // With READY held, each speculative reordering owes the next pickup
    // to the front. Submission handoffs and demanded lists always win.
    static FRONT: AtomicBool = AtomicBool::new(false);
    if !submitting && early_large() && !FRONT.swap(false, Relaxed)
        && let Some(i) = early_pick(ready)
    {
        FRONT.store(true, Relaxed);
        return ready.remove(i);
    }
    ready.pop_front()
}

// Called with the current recording's inner lock, before taking its next
// chunk. The old owner stops translating it here. The new owner will see
// scheduled=true, the published back list and the remaining chunks in order.
fn handoff(
    ready: &mut VecDeque<Arc<Recording>>,
    current: &Arc<Recording>,
) -> Option<Arc<Recording>> {
    if current.required.load(Acquire) || current.waiters.load(Acquire) != 0 {
        return None;
    }
    let next = take_required(ready)?;
    ready.push_back(current.clone());
    Some(next)
}

/// Optional per-submission wall times. Worker activity can overlap every
/// interval. This cannot by itself attribute time to the GPU or driver.
fn trace_us() -> u64 {
    static US: OnceLock<u64> = OnceLock::new();
    *US.get_or_init(|| {
        std::env::var("LARP_THIN_TRACE_MS")
            .ok()
            .and_then(|raw| raw.trim().parse::<u64>().ok())
            .unwrap_or(0)
            .saturating_mul(1_000)
    })
}


/// Lists of ours no recording uses.
static BACKS: Mutex<Vec<usize>> = Mutex::new(Vec::new());

#[cfg(feature = "chaser")]
pub(crate) fn back_constants() -> Option<(usize, usize)> {
    let backs = BACKS.try_lock().ok()?;
    let mut buffers = 0;
    for &back in backs.iter() {
        // SAFETY: as in back_list, the cache owns these boxed lists exclusively
        // until removal under this lock. Nothing borrowed escapes the sample.
        let list = unsafe { &*(back as *const List) };
        for host in list.host.iter().chain(list.earlier.iter().map(|p| &p.host)) {
            buffers += usize::from(host.has_card_constants()?);
        }
    }
    Some((backs.len(), buffers))
}

/// A title list's calls, handed over in chunks, and the list of ours they
/// are made on.
pub(crate) struct Recording {
    kind: u32,
    inner: Mutex<Inner>,
    /// Translated to its end.
    done: AtomicBool,
    /// Set before submission closes this recording. A reset gets a fresh one.
    required: AtomicBool,
    tail_requested: AtomicBool,
    /// Number of threads currently waiting on [`Self::moved`]; avoids calling
    /// `Condvar::notify_all()` on every chunk when no submitter is waiting.
    waiters: std::sync::atomic::AtomicU32,
    /// Mirror of `inner.back` for lock-free reads once created.
    back_ptr: std::sync::atomic::AtomicUsize,
    /// Told when chunks are translated and when it is done.
    moved: Condvar,
    abandoned: AtomicBool,
    /// Chunks handed over, and translated.
    queued_words: AtomicUsize,
    handed: AtomicU64,
    translated: AtomicU64,
}

// Only allocated for LARP_THIN_TRACE_MS. Times span the recording's entire
// lifetime and overlap the submission, so they must never be added to it.
#[derive(Default, Clone, Copy)]
struct RecordingTrace {
    queued: Option<std::time::Instant>,
    finished: Option<std::time::Instant>,
    queue_us: u64,
    resumed: Option<std::time::Instant>,
    worker_gap_us: u64,
    inline_gap_us: u64,
    translate_us: u64,
    longest_chunk_us: u64,
    handoffs: usize,
}

impl RecordingTrace {
    fn resume(&mut self, now: std::time::Instant) {
        if let Some(queued) = self.queued.take() {
            self.queue_us += now.saturating_duration_since(queued).as_micros() as u64;
            self.resumed = Some(now);
        }
    }

    // Only the first translated chunk after a scheduled interval owns
    // the resume-to-translation gap, even if a drain translates more.
    fn started(&mut self, start: std::time::Instant, worker: bool) {
        if let Some(resumed) = self.resumed.take() {
            let gap = start.saturating_duration_since(resumed).as_micros() as u64;
            if worker {
                self.worker_gap_us += gap;
            } else {
                self.inline_gap_us += gap;
            }
        }
    }

    fn chunk(&mut self, us: u64) {
        self.translate_us += us;
        self.longest_chunk_us = self.longest_chunk_us.max(us);
    }
}

#[derive(Default)]
struct Inner {
    trace: Option<Box<RecordingTrace>>,
    /// Keep translated chunks in front of the pending ones. Commands can
    /// name places in their buffers until CLOSE.
    chunks: Vec<Vec<u64>>,
    finished: usize,
    /// COM objects (`This`) pinned via `AddRef` for the duration of this
    /// recording; released after `CLOSE` finishes translating or on `Drop`.
    refs: Vec<usize>,
    /// It is among [`READY`] or being translated.
    scheduled: bool,
    /// The list of ours (0: none yet).
    back: usize,
    /// External calls need intermediate progress. Submitters only need CLOSE.
    /// Registered and checked under the same lock as the translated count.
    progress_waiters: usize,
    /// That list was closed by the stream.
    closed: bool,
}

impl Inner {
    fn needs_wake(&self, closed: bool, waiters: &std::sync::atomic::AtomicU32) -> bool {
        self.progress_waiters != 0 || (closed && waiters.load(Acquire) != 0)
    }

    /// Only advance these counters under the recording lock. With writers
    /// serialized, a release store publishes the new count to waiters.
    fn advance(&mut self, count: &AtomicU64) {
        count.store(count.load(Relaxed).wrapping_add(1), Release);
    }

    fn has_pending(&self) -> bool {
        self.finished < self.chunks.len()
    }

    /// The one scheduled translator takes a chunk out while the front can
    /// append more. Moving the Vec leaves the command words at the same address.
    fn next_chunk(&mut self) -> Option<Vec<u64>> {
        self.chunks.get_mut(self.finished).map(std::mem::take)
    }

    fn finish_chunk(&mut self, words: Vec<u64>) {
        debug_assert!(self.chunks[self.finished].is_empty());
        self.chunks[self.finished] = words;
        self.finished += 1;
    }

    fn take_finished(&mut self) -> Vec<Vec<u64>> {
        let mut chunks = std::mem::take(&mut self.chunks);
        let finished = std::mem::take(&mut self.finished);
        // CLOSE normally ends the stream. Leave any later chunks queued.
        if finished < chunks.len() {
            self.chunks = chunks.split_off(finished);
        }
        chunks
    }

    fn take_all(&mut self) -> Vec<Vec<u64>> {
        let mut chunks = std::mem::take(&mut self.chunks);
        let finished = std::mem::take(&mut self.finished);
        if finished < chunks.len() {
            // As before, return pending buffers before translated ones. A
            // panicking translator has already dropped its in-flight buffer.
            chunks.rotate_left(finished);
            if chunks[0].is_empty() {
                chunks.remove(0);
            }
        }
        chunks
    }
}

impl Recording {
    fn new(kind: u32) -> Self {
        Recording {
            kind,
            inner: Mutex::new(Inner {
                trace: (trace_us() != 0).then(Box::<RecordingTrace>::default),
                ..Inner::default()
            }),
            done: AtomicBool::new(false),
            required: AtomicBool::new(false),
            tail_requested: AtomicBool::new(false),
            waiters: std::sync::atomic::AtomicU32::new(0),
            back_ptr: std::sync::atomic::AtomicUsize::new(0),
            moved: Condvar::new(),
            abandoned: AtomicBool::new(false),
            queued_words: AtomicUsize::new(0),
            handed: AtomicU64::new(0),
            translated: AtomicU64::new(0),
        }
    }

    fn done(&self) -> bool {
        self.done.load(Acquire)
    }

    /// The list of ours it went to (null: none yet).
    fn back(&self) -> This {
        let p = self.back_ptr.load(Acquire);
        if p != 0 {
            return p as This;
        }
        held(&self.inner).back as This
    }

    /// Takes it out of [`READY`] if no thread has taken it yet: the caller
    /// translates it ([`Self::run`]).
    fn claim(self: &Arc<Self>) -> bool {
        let mut ready = held(&READY);
        match ready.iter().position(|r| Arc::ptr_eq(r, self)) {
            Some(i) => {
                ready.remove(i);
                true
            }
            None => false,
        }
    }

    /// Waits until the chunks handed over so far are translated (and with
    /// `whole`, until it is done); translates it here if no thread of ours
    /// has taken it.
    fn wait(self: &Arc<Self>, whole: bool) {
        let target = self.handed.load(Acquire);
        loop {
            let finished = if whole { self.done() } else { self.translated.load(Acquire) >= target };
            if finished {
                return;
            }
            if self.claim() {
                self.run_guarded();
                continue;
            }
            let inner = held(&self.inner);
            let finished = if whole { self.done() } else { self.translated.load(Acquire) >= target };
            if finished {
                return;
            }
            // A claim can race the worker that takes the next chunk.
            self.wait_for_change(inner, whole, std::time::Duration::from_millis(2));
        }
    }

    fn wait_for_change(
        &self,
        mut inner: std::sync::MutexGuard<'_, Inner>,
        whole: bool,
        timeout: std::time::Duration,
    ) -> bool {
        if !whole {
            inner.progress_waiters += 1;
        }
        self.waiters.fetch_add(1, AcqRel);
        let (mut inner, result) = self.moved.wait_timeout(inner, timeout).unwrap_or_else(|e| e.into_inner());
        self.waiters.fetch_sub(1, Release);
        if !whole {
            inner.progress_waiters -= 1;
        }
        !result.timed_out()
    }

    fn run_guarded(self: &Arc<Self>) {
        // An inline caller must finish its work before returning.
        let _ = self.run_slice(false);
    }

    fn run_slice(self: &Arc<Self>, worker: bool) -> Option<Arc<Self>> {
        std::panic::catch_unwind(std::panic::AssertUnwindSafe(|| self.run(worker)))
            .unwrap_or_else(|_| crate::host::fail(format_args!("a thread that translates lists panicked")))
    }

    /// Translates what there is. Combines recording the previous chunk's
    /// completion with taking the next chunk under a single `self.inner` lock.
    fn run(self: &Arc<Self>, worker: bool) -> Option<Arc<Self>> {
        let mut tail = None;
        let allow_tail = worker && tail_enabled();
        let mut completed = 0usize;
        let mut prev: Option<(Vec<u64>, bool)> = None;
        let tracing = trace_us() != 0;
        let mut chunk_us = 0u64;
        let mut started = None;
        let mut back: This = std::ptr::null();
        loop {
            let (chunk, wake_done) = {
                let mut inner = held(&self.inner);
                if let Some((done_chunk, closed)) = prev.take() {
                    if let Some(t) = &mut inner.trace {
                        if let Some(start) = started.take() {
                            t.started(start, worker);
                        }
                        t.chunk(chunk_us);
                        if closed {
                            t.finished = Some(std::time::Instant::now());
                        }
                    }
                    inner.finish_chunk(done_chunk);
                    inner.advance(&self.translated);
                    // Waking a submitter for each chunk makes it rescan a
                    // batch that is still running. handoff() still checks
                    // every waiter, including those waiting for CLOSE.
                    let wake = inner.needs_wake(closed, &self.waiters);
                    if closed {
                        inner.closed = true;
                        let kept = inner.take_finished();
                        let next_chunk = inner.next_chunk();
                        let refs = if next_chunk.is_none() {
                            inner.scheduled = false;
                            std::mem::take(&mut inner.refs)
                        } else {
                            Vec::new()
                        };
                        self.done.store(true, Release);
                        drop(inner);
                        // Completion has already been published. A sleeping
                        // submitter need not wait for recycling or COM cleanup.
                        if wake {
                            self.moved.notify_all();
                        }
                        give_back(kept);
                        if !refs.is_empty() {
                            release_refs(refs);
                        }
                        (next_chunk?, false)
                    } else {
                        completed += 1;
                        if worker
                            && completed.is_multiple_of(WORKER_QUANTUM)
                            && inner.has_pending()
                            && !wake
                            && !self.required.load(Acquire)
                            && SUBMITTING.load(Acquire) != 0
                            && let Ok(mut ready) = READY.try_lock()
                            && let Some(next) = handoff(&mut ready, self)
                        {
                            // Exchange one active recording for one queued one.
                            // The number of runnable jobs has not changed.
                            if let Some(t) = &mut inner.trace {
                                t.queued = Some(std::time::Instant::now());
                                t.handoffs += 1;
                            }
                            return Some(next);
                        }
                        let next_chunk = inner.next_chunk();
                        if next_chunk.is_none() {
                            inner.scheduled = false;
                            drop(inner);
                            if wake {
                                self.moved.notify_all();
                            }
                            return None;
                        }
                        (next_chunk.unwrap(), wake)
                    }
                } else {
                    let Some(chunk) = inner.next_chunk() else {
                        inner.scheduled = false;
                        let wake = self.waiters.load(Acquire) != 0;
                        drop(inner);
                        if wake {
                            self.moved.notify_all();
                        }
                        return None;
                    };
                    if let Some(t) = &mut inner.trace {
                        t.resume(std::time::Instant::now());
                    }
                    if inner.back == 0 {
                        let b = back_list(self.kind) as usize;
                        inner.back = b;
                        self.back_ptr.store(b, Release);
                    }
                    back = inner.back as This;
                    (chunk, false)
                }
            };
            if wake_done {
                self.moved.notify_all();
            }
            // (A global table is read under [`reading`], at each draw.)
            started = tracing.then(std::time::Instant::now);
            // The owner raises itself, never a remote thread that may already
            // have changed jobs. A short last chunk can finish before the hint.
            if allow_tail && tail.is_none() && self.tail_requested.swap(false, Acquire)
                && !self.abandoned.load(Acquire)
            {
                tail = TailGuard::take();
            }
            let (_calls, closed) = translate(back, &chunk, &self.abandoned);
            if let Some(start) = started {
                chunk_us = start.elapsed().as_micros() as u64;
            }
            if early_large() {
                let _ = self.queued_words.fetch_update(Relaxed, Relaxed, |n| Some(n.saturating_sub(chunk.len())));
            }
            prev = Some((chunk, closed));
        }
    }
}

impl Drop for Recording {
    fn drop(&mut self) {
        let inner = self.inner.get_mut().unwrap_or_else(|e| e.into_inner());
        if inner.back != 0 {
            if !inner.closed {
                // Left in the middle.
                super::close(inner.back as This);
            }
            const BACKS_MOST: usize = 256;
            let keep = {
                let mut backs = held(&BACKS);
                (backs.len() < BACKS_MOST).then(|| backs.push(inner.back)).is_some()
            };
            if !keep {
                // SAFETY: `back_list` made it with `Box::into_raw`; nobody uses it.
                unsafe { drop(Box::from_raw(inner.back as *mut List)) };
            }
        }
        // A partial recording can still refer to its words while close flushes it.
        give_back(inner.take_all());
        let refs = std::mem::take(&mut inner.refs);
        if !refs.is_empty() {
            release_refs(refs);
        }
    }
}

/// A list of ours, closed (opened by its stream's first call, a reset).
/// One kept is taken only if its host list is of the type `kind`'s queue
/// takes ([`super::compute_for`]).
fn back_list(kind: u32) -> This {
    let compute = super::compute_for(kind);
    let kept = {
        let mut backs = held(&BACKS);
        let at = backs.iter().rposition(|&back| {
            // SAFETY: a list of ours nobody uses.
            let host = unsafe { &(*(back as *const List)).host };
            host.as_ref().is_some_and(|host| host.compute == compute)
        });
        at.map(|at| backs.swap_remove(at))
    };
    if let Some(back) = kept {
        // SAFETY: a list of ours nobody uses.
        unsafe { (*(back as *mut List)).kind = kind };
        return back as This;
    }
    Box::into_raw(super::back_list_boxed(kind)).cast_const().cast()
}

thread_local! {
    /// This thread is one of ours that translates.
    static TRANSLATOR: std::cell::Cell<bool> = const { std::cell::Cell::new(false) };
}

fn opt_in_flag(asked: Option<&str>) -> bool {
    asked.map(str::trim).is_some_and(|v| {
        v == "1"
            || v.eq_ignore_ascii_case("on")
            || v.eq_ignore_ascii_case("true")
            || v.eq_ignore_ascii_case("yes")
    })
}
#[derive(Default)]
#[repr(align(64))]
struct StreamPressure {
    // Oldest queue timestamp in ms, urgent flag and depth (saturated at 16).
    reads: AtomicU64,
    detiles: AtomicUsize,
}
static STREAM: StreamPressure = StreamPressure { reads: AtomicU64::new(0), detiles: AtomicUsize::new(0) };
fn adaptive_shed() -> Option<&'static AdaptiveShed> {
    static SHED: OnceLock<Option<AdaptiveShed>> = OnceLock::new();
    SHED.get_or_init(|| {
        let enabled = opt_in_flag(std::env::var("LARP_THIN_ADAPTIVE_SHED").ok().as_deref());
        (enabled && early_priority()).then(AdaptiveShed::default)
    }).as_ref()
}

#[derive(Default)]
struct AdaptiveShed {
    // Low two bits: slots withheld, bit 2: rising, upper bits: next step in ms.
    state: AtomicU64,
    recovered: AtomicBool,
    // Count transitions, without a counter update for each sample or frame.
    steps: [AtomicU64; 2],
}

impl AdaptiveShed {
    const FIRST_MS: u64 = 8;
    const SECOND_MS: u64 = 24;
    const RECOVER_MS: u64 = 50;
    const RISING: u64 = 4;

    fn slots(&self) -> usize {
        (self.state.load(Acquire) & 3) as usize
    }

    fn observe(&self, bus: &StreamPressure) {
        if self.state.load(Acquire) == 0 && bus.reads.load(Acquire) == 0 && bus.detiles.load(Acquire) < 8 {
            return;
        }
        self.sample_with(bus, || stream_ms(std::time::Instant::now()));
    }

    #[cfg(test)]
    fn sample(&self, bus: &StreamPressure, now: u64) {
        self.sample_with(bus, || now);
    }

    // Use the existing queue snapshots, not the hysteretic boost or inline
    // policy. A direction change always starts a fresh dwell. Even if the
    // sampler was preempted, take at most one step per observation.
    fn sample_with(&self, bus: &StreamPressure, mut clock: impl FnMut() -> u64) {
        let mut old = self.state.load(Acquire);
        loop {
            // A competing step can complete while this thread is off CPU.
            // Its new dwell must never be armed with our preemption time.
            let now = clock();
            let (waiting, age, _, detiles) = bus.backlog(now);
            let busy = waiting >= 4 || age >= 12 || detiles >= 8;
            let slots = old & 3;
            let rising = old & Self::RISING != 0;
            let deadline = old >> 3;
            let next = if busy != rising {
                slots
            } else if deadline == 0 || now < deadline {
                return;
            } else if busy {
                slots + 1
            } else {
                slots - 1
            };
            let new = match (busy, next) {
                (false, 0) => 0,
                (false, _) => ((now + Self::RECOVER_MS) << 3) | next,
                (true, 0) => ((now + Self::FIRST_MS) << 3) | Self::RISING,
                (true, 1) => ((now + Self::SECOND_MS) << 3) | Self::RISING | 1,
                (true, _) => Self::RISING | 2,
            };
            match self.state.compare_exchange_weak(old, new, AcqRel, Acquire) {
                Ok(_) => {
                    if next < slots {
                        self.recovered.store(true, Release);
                    } else if next > slots {
                        self.steps[slots as usize].fetch_add(1, Relaxed);
                    }
                    return;
                }
                Err(actual) => old = actual,
            }
        }
    }

    fn wake_recovered(&self, wake: impl FnOnce()) {
        if self.recovered.load(Acquire) && self.recovered.swap(false, AcqRel) {
            wake();
        }
    }
}

fn stream_ms(at: std::time::Instant) -> u64 {
    static START: OnceLock<std::time::Instant> = OnceLock::new();
    at.saturating_duration_since(*START.get_or_init(|| at)).as_millis() as u64
}

impl StreamPressure {
    fn publish(&self, waiting: usize, oldest: u64, urgent: bool) {
        let reads = if waiting == 0 { 0 } else {
            (oldest << 6) | (u64::from(urgent) << 5) | waiting.min(16) as u64
        };
        self.reads.store(reads, Release);
    }

    fn backlog(&self, now: u64) -> (u64, u64, bool, usize) {
        let reads = self.reads.load(Acquire);
        let waiting = reads & 31;
        let age = if waiting != 0 { now.saturating_sub(reads >> 6) } else { 0 };
        (waiting, age, reads & 32 != 0, self.detiles.load(Acquire))
    }
}
pub(super) fn note_stream_pressure(waiting: usize, oldest: Option<std::time::Instant>, urgent: bool) -> bool {
    let Some(shed) = adaptive_shed() else { return false };
    STREAM.publish(waiting, stream_ms(oldest.unwrap_or_else(std::time::Instant::now)), urgent);
    shed.observe(&STREAM);
    shed.wake_recovered(|| WORK.notify_all());
    true
}

fn speculative_limit(static_cap: usize, n: usize, shed: usize) -> usize {
    if shed == 0 { return static_cap; }
    let pressure_cap = n.saturating_sub(shed).max(1);
    if static_cap == 0 { pressure_cap } else { pressure_cap.min(static_cap) }
}

fn translator_logical_for(cpus: WorkerCpus, fast_cores: bool) -> usize {
    if fast_cores { cpus.frame } else { cpus.unbound }
}

// Keep pool sizing and priority donations on the same budget as the workers
// spawned in start(). Only LARP_THIN_CORES=fast/pcores binds them.
fn translator_logical() -> usize {
    static LOGICAL: OnceLock<usize> = OnceLock::new();
    *LOGICAL.get_or_init(|| translator_logical_for(WorkerCpus::current(), fast_cores_enabled()))
}
fn fast_cores_enabled() -> bool {
    static ENABLED: OnceLock<bool> = OnceLock::new();
    *ENABLED.get_or_init(|| {
        matches!(
            std::env::var("LARP_THIN_CORES").ok().as_deref().map(str::trim),
            Some("1" | "fast" | "pcores" | "FAST" | "PCORES")
        )
    })
}

/// Called by thread placement before the first title list.
pub fn set_stream_topology(physical: usize, background: usize) {
    let _ = STREAM_TOPOLOGY.set((physical, background));
}

fn cap_16t() -> bool {
    static CAP: OnceLock<bool> = OnceLock::new();
    *CAP.get_or_init(|| opt_in_flag(std::env::var("LARP_THIN_CAP_16T").ok().as_deref()))
}

fn threads_for(logical: usize, physical: usize, explicit: Option<usize>, cap_16t: bool) -> usize {
    if let Some(n) = explicit.filter(|&n| n != 0) {
        n.min(MOST_THREADS)
    } else if logical <= 6 || (1..=4).contains(&physical) {
        2
    } else if logical <= 8 {
        3
    } else if cap_16t && logical <= 16 {
        // @amazedturnip (#3633): leave room beside the 7-8 recording
        // threads on 14-16T. Larger pools can already fit both sets of
        // eight, and a 12T pool still gets its usual six translators.
        (logical / 2).min(6)
    } else {
        (logical / 2).min(8)
    }
}

fn threads() -> usize {
    static COUNT: OnceLock<usize> = OnceLock::new();
    *COUNT.get_or_init(|| {
        let explicit = std::env::var("LARP_THIN_THREADS").ok().and_then(|s| s.trim().parse().ok());
        threads_for(translator_logical(), STREAM_TOPOLOGY.get().map_or(0, |t| t.0), explicit, cap_16t())
    })
}

fn early_large() -> bool {
    static ENABLED: OnceLock<bool> = OnceLock::new();
    *ENABLED.get_or_init(|| largest_first() && opt_in_flag(std::env::var("LARP_THIN_EARLY_LARGE").ok().as_deref()))
}

fn early_pick(ready: &VecDeque<Arc<Recording>>) -> Option<usize> {
    let mut best = None;
    let mut front = 0;
    let mut largest = 0;
    for (i, r) in ready.iter().take(8).enumerate() {
        if r.required.load(Acquire) || r.waiters.load(Acquire) != 0 { return None; }
        let words = r.queued_words.load(Relaxed);
        if i == 0 {
            front = words;
        } else if words >= 1536 && words / 2 >= front && words > largest && !r.abandoned.load(Acquire) {
            best = Some(i);
            largest = words;
        }
    }
    best
}

fn background_max() -> usize {
    static MAX: OnceLock<usize> = OnceLock::new();
    *MAX.get_or_init(|| {
        background_max_from(std::env::var("LARP_THIN_BACKGROUND_MAX").ok().as_deref(), early_priority())
    })
}

fn background_max_from(asked: Option<&str>, early_priority: bool) -> usize {
    let max = asked.and_then(|v| v.trim().parse::<usize>().ok()).unwrap_or(0);
    if early_priority { max } else { 0 }
}

/// With LARP_THIN_BACKGROUND_PHASE the cap only protects active title
/// recording work. Keep the fixed cap until the execution hook is installed.
struct Phase {
    recording: AtomicUsize,
    submitting: &'static AtomicUsize,
}

impl Phase {
    fn active(&self) -> bool {
        self.recording.load(Acquire) != 0 && self.submitting.load(Acquire) == 0
    }

    fn enter(&self, wake: impl Fn()) -> impl Drop {
        self.recording.fetch_add(1, AcqRel);
        RecordingTask { phase: self, wake }
    }
}

struct RecordingTask<'a, F: Fn()> {
    phase: &'a Phase,
    wake: F,
}

impl<F: Fn()> Drop for RecordingTask<'_, F> {
    fn drop(&mut self) {
        // Publish first. Whoever went to sleep under the old cap held
        // READY until parking, so this recount cannot miss that sleeper.
        if self.phase.recording.fetch_sub(1, AcqRel) == 1 {
            (self.wake)();
        }
    }
}

static BACKGROUND_PHASE: OnceLock<Phase> = OnceLock::new();

/// Whether the speculative cap needs the title recording hook.
pub fn background_phase_requested() -> bool {
    background_max() != 0 && std::env::var("LARP_THIN_BACKGROUND_PHASE").as_deref() == Ok("1")
}

/// Called only after placing the recording hook, before the title or translators run.
pub fn enable_background_phase() {
    BACKGROUND_PHASE.get_or_init(|| Phase { recording: AtomicUsize::new(0), submitting: &SUBMITTING });
}

fn background_phase() -> Option<&'static Phase> {
    BACKGROUND_PHASE.get()
}

/// Hold for the duration of a title recording task, irrespective of yield
/// suppression. With phase scheduling off there is no counter or queue access.
#[must_use]
pub fn enter_recording_task() -> Option<impl Drop> {
    background_phase().map(|phase| phase.enter(|| {
        let _queue = held(&READY);
        WORK.notify_all();
    }))
}

// Speculative workers are counted at queue pickup. Submitted work, in-flight
// owners and explicit progress waits never depend on the background limit.
static SPECULATIVE: AtomicUsize = AtomicUsize::new(0);

fn capped_pickup(ready: &mut VecDeque<Arc<Recording>>, submitting: bool,
                 max: usize, active: usize) -> Option<Arc<Recording>> {
    if max == 0 || submitting || active < max {
        return take_ready(ready, submitting);
    }
    let i = ready.iter().position(|r| r.required.load(Acquire) || r.waiters.load(Acquire) != 0)?;
    ready.remove(i)
}

fn start() {
    let n = threads();
    let boost_prio = super::translator_priority() > 0;
    let limit = background_max();
    let fast_cores = fast_cores_enabled();
    let shed = adaptive_shed();
    for i in 0..n {
        let worker = move || {
            TRANSLATOR.set(true);
            SHARD.set(i.min(MOST_THREADS - 1));
            if fast_cores {
                crate::host::frame_thread();
            }
            if boost_prio {
                crate::host::disable_thread_power_throttling();
                // SAFETY: plain call on our own translator thread.
                unsafe {
                    use windows::Win32::System::Threading::{
                        GetCurrentThread, SetThreadPriority, THREAD_PRIORITY_ABOVE_NORMAL,
                    };
                    let _ = SetThreadPriority(GetCurrentThread(), THREAD_PRIORITY_ABOVE_NORMAL);
                }
            }
            loop {
                let (mut recording, counted) = {
                    let mut ready = held(&READY);
                    loop {
                        // Give a late streaming worker a scheduling opportunity, at
                        // most once per pickup. Never hold the ready lock or delay
                        // work that a submission is waiting on.
                        if !ready.is_empty() && super::STREAM_BACKLOG.load(Acquire)
                            && SUBMITTING.load(Acquire) == 0
                            && ready.front().is_some_and(|r| !r.required.load(Acquire) && r.waiters.load(Acquire) == 0)
                        {
                            drop(ready);
                            std::thread::yield_now();
                            ready = held(&READY);
                        }
                        let submitting = SUBMITTING.load(Acquire) != 0;
                        if limit == 0 && shed.is_none() {
                            if let Some(r) = take_ready(&mut ready, submitting) {
                                break (r, false);
                            }
                        } else {
                            let cap = if background_phase().is_none_or(Phase::active) { limit } else { 0 };
                            let cap = if let Some(shed) = shed {
                                STREAM.detiles.store(crate::texevents::queued_detiles() as usize, Release);
                                shed.observe(&STREAM);
                                shed.wake_recovered(|| WORK.notify_all());
                                speculative_limit(cap, n, shed.slots())
                            } else { cap };
                            if let Some(r) = capped_pickup(&mut ready, submitting, cap, SPECULATIVE.load(Acquire)) {
                                let counted = !r.required.load(Acquire) && r.waiters.load(Acquire) == 0;
                                if counted { SPECULATIVE.fetch_add(1, AcqRel); }
                                break (r, counted);
                            }
                            if !ready.is_empty() {
                                // A waiter may join a queued recording without pushing
                                // another item. Bound the delay even without a signal.
                                ready = WORK.wait_timeout(ready, std::time::Duration::from_millis(1))
                                    .unwrap_or_else(|e| e.into_inner()).0;
                                continue;
                            }
                        }
                        ready = WORK.wait(ready).unwrap_or_else(|e| e.into_inner());
                    }
                };
                while let Some(next) = recording.run_slice(true) {
                    recording = next;
                }
                if counted {
                    let ready = held(&READY);
                    SPECULATIVE.fetch_sub(1, Release);
                    if !ready.is_empty() { WORK.notify_one(); }
                }
            }
        };
        // A draw can make the pipeline it needs on this thread (make_here).
        let thread = crate::pipeline::worker_builder().name(format!("larp-list-{i}"));
        if let Err(e) = thread.spawn(worker) {
            tracing::warn!(error = %e, "deferred lists: a thread less to translate them");
        } else {
            WORKERS_STARTED.fetch_add(1, Release);
        }
    }
    tracing::info!(
        threads = n,
        largest_first = largest_first(),
        priority = if boost_prio { "above_normal" } else { "normal" },
        cores = if fast_cores { "fast" } else { "all" },
        "deferred lists: list calls are written down and translated by threads of ours (LARP_DEFER_LISTS=1, or auto: as tried)"
    );
}

/// The front of a title list whose calls are written down.
fn front<'a>(this: This) -> &'a mut Front {
    // SAFETY: the title passes one of our lists; a list is recorded by one
    // thread at a time.
    unsafe { &mut (*this.cast_mut().cast::<List>()).thin }
}

/// Whether `this` is a title list whose calls are written down.
pub(crate) fn is_front(this: This) -> bool {
    if this.is_null() {
        return false;
    }
    // SAFETY: an object whose first field is its function table.
    let table = unsafe { this.cast::<*const ()>().read() };
    table == super::THIN_FUNCTIONS.0.as_ptr().cast() || table == super::NEWER_THIN_FUNCTIONS.0.as_ptr().cast()
}

/// The list of ours to use for `this` now, for a call made outside the
/// stream (a method not written down, an upscaler's or a ray tracing
/// build's recording): what was handed over before is translated first, so
/// the call takes its place in order. `this` itself if it is not a title
/// list written down; null if it has no recording.
pub(crate) fn for_external(this: This) -> This {
    if !is_front(this) {
        return this;
    }
    let front = front(this);
    front.hand_over();
    let Some(recording) = front.recording.clone() else {
        return std::ptr::null();
    };
    recording.wait(false);
    recording.back()
}

/// The list a submission of `this` will name in its place ([`submitted`]):
/// the list of ours of its recording so far (no wait), else `this`.
pub(crate) fn submitted_as(this: This) -> This {
    if !is_front(this) {
        return this;
    }
    match &front(this).recording {
        Some(recording) => recording.back(),
        None => this,
    }
}

fn largest_first() -> bool {
    static ENABLED: OnceLock<bool> = OnceLock::new();
    *ENABLED.get_or_init(|| {
        matches!(
            std::env::var("LARP_THIN_LARGEST_FIRST").ok().as_deref().map(str::trim),
            Some("1" | "on" | "true")
        )
    })
}

// Adapted from Tequila v0.2.0. Only reorder translation work, never the
// submission slots. Cache each key once as workers advance during the sort.
fn promote_pending(
    pending: &mut [Arc<Recording>],
    queue: &Mutex<VecDeque<Arc<Recording>>>,
    by_size: bool,
) -> Option<Arc<Recording>> {
    if by_size && pending.len() > 1 {
        pending.sort_by_cached_key(|r| {
            std::cmp::Reverse(r.handed.load(Relaxed).saturating_sub(r.translated.load(Relaxed)))
        });
    }
    let mut promoted = smallvec::SmallVec::<[Arc<Recording>; 8]>::new();
    let mut ready = held(queue);
    if ready.is_empty() {
        return None;
    }
    for rec in pending {
        if !rec.done()
            && let Some(pos) = ready.iter().position(|r| Arc::ptr_eq(r, rec))
            && let Some(r) = ready.remove(pos)
        {
            promoted.push(r);
        }
    }
    let mut ordered = promoted.into_iter();
    let first = ordered.next();
    for r in ordered.rev() {
        ready.push_front(r);
    }
    first
}

static WORKERS_STARTED: AtomicUsize = AtomicUsize::new(0);

/// A submission pinned independently of the title's lists. The title may
/// reset or free a front as soon as we have closed it. Only the FIFO worker
/// may take its back. No borrowed pointers cross the handoff.
pub(crate) struct Translation {
    recordings: Vec<Arc<Recording>>,
    _priority: Option<Submission>,
}

impl Translation {
    pub(crate) fn defer(lists: &[This]) -> Option<Self> {
        Self::close(lists, WORKERS_STARTED.load(Acquire))
    }

    fn close(lists: &[This], workers: usize) -> Option<Self> {
        if workers == 0 || lists.is_empty() || rewriting() {
            return None;
        }
        // Reject the whole batch before touching a single recording. A
        // repeated or direct list takes the synchronous path after a drain.
        let mut recordings = Vec::with_capacity(lists.len());
        for (i, &list) in lists.iter().enumerate() {
            if !is_front(list) || lists[..i].contains(&list) {
                return None;
            }
            let front = front(list);
            if front.submitted {
                return None;
            }
            recordings.push(Arc::clone(front.recording.as_ref()?));
        }
        let mut priority = None;
        for (&list, recording) in lists.iter().zip(&recordings) {
            if early_priority() && !recording.done() {
                priority.get_or_insert_with(Submission::begin);
                recording.required.store(true, Release);
            }
            let front = front(list);
            front.close();
            front.submitted = true;
        }
        if priority.is_some() {
            let _queue = held(&READY);
            WORK.notify_all();
        }
        Some(Self { recordings, _priority: priority })
    }

    /// Keep every backing list pinned through detach, including after a
    /// simultaneous reset. Claim queued recordings before waiting for them.
    pub(crate) fn finish<T>(self, take: impl FnOnce(&[This]) -> T) -> T {
        let mut lists = Vec::with_capacity(self.recordings.len());
        for recording in &self.recordings {
            recording.wait(true);
            let back = recording.back();
            if !back.is_null() {
                lists.push(back);
            }
        }
        take(&lists)
    }
}

#[cfg(test)]
mod translation_checks {
    use super::*;

    #[test]
    fn in_flight_translation_keeps_its_order_across_resets() {
        let mut lists = [upload_tests::closed_list(), upload_tests::closed_list()];
        let jobs = [Arc::new(Recording::new(0)), Arc::new(Recording::new(0))];
        let mut backs = Vec::new();
        let mut fronts = Vec::new();
        for (list, job) in lists.iter_mut().zip(&jobs) {
            let back = Box::into_raw(upload_tests::closed_list()) as usize;
            backs.push(back);
            job.back_ptr.store(back, Release);
            let mut inner = held(&job.inner);
            inner.back = back;
            inner.scheduled = true;
            inner.chunks.push(vec![CLOSE]);
            inner.advance(&job.handed);
            list.object = Object::new(&NEWER_THIN_FUNCTIONS);
            list.thin.recording = Some(job.clone());
            fronts.push(std::ptr::from_mut(&mut **list).cast() as This);
        }
        let batch = Translation::close(&fronts, 2).unwrap();
        for list in &mut lists { list.thin.leave(); }
        let (tx, rx) = std::sync::mpsc::channel();
        let owner = std::thread::spawn(move || {
            batch.finish(|lists| tx.send(lists.iter().map(|&l| l as usize).collect::<Vec<_>>()).unwrap());
        });
        assert!(jobs[1].run(false).is_none());
        assert!(rx.try_recv().is_err());
        assert!(jobs[0].run(false).is_none());
        assert_eq!(rx.recv_timeout(std::time::Duration::from_secs(5)).unwrap(), backs);
        owner.join().unwrap();
        for job in &jobs {
            let back = std::mem::take(&mut held(&job.inner).back);
            job.back_ptr.store(0, Release);
            // SAFETY: synthetic CPU-only back lists never enter the device pool.
            unsafe { drop(Box::from_raw(back as *mut List)) };
        }
    }

    #[test]
    fn only_a_complete_unsubmitted_batch_is_handed_over() {
        let mut list = upload_tests::closed_list();
        list.object = Object::new(&NEWER_THIN_FUNCTIONS);
        let rec = Arc::new(Recording::new(0));
        rec.done.store(true, Release);
        list.thin.recording = Some(rec.clone());
        let this = std::ptr::from_mut(&mut *list).cast() as This;
        assert!(Translation::close(&[this], 0).is_none());
        assert!(Translation::close(&[this, std::ptr::null()], 1).is_none());
        assert!(Translation::close(&[this, this], 1).is_none());
        assert!(!list.thin.submitted);
        let batch = Translation::close(&[this], 1).unwrap();
        assert!(list.thin.submitted);
        assert!(Translation::close(&[this], 1).is_none());
        let weak = Arc::downgrade(&rec);
        drop(rec);
        list.thin.leave();
        std::thread::spawn(move || {
            batch.finish(|backs| {
                assert!(backs.is_empty());
                assert!(!weak.upgrade().unwrap().abandoned.load(Acquire));
            });
        }).join().unwrap();
    }
}

/// The lists of ours for the title lists of a submission, in order, each
/// translated to its end (lists not written down as they are).
///
/// Batch-aware submission drain (VODKA Wave 8): closes and marks every front
/// list in the batch upfront, promotes still-queued recordings of this
/// blocking submission to the front of [`READY`] ahead of next-frame lists,
/// and lets the submitting thread steal & translate any queued recording in
/// the batch before ever sleeping on a condvar.
pub(crate) fn submitted(lists: &[This]) -> Vec<This> {
    let thin_t0 = std::time::Instant::now();
    let threshold = trace_us();
    let measure = cfg!(feature = "chaser") || threshold != 0;
    let mut priority = None;
    let mut inline_us = 0u64;
    let mut sleep_us = 0u64;
    let mut inline_lists = 0usize;
    let mut waits = 0usize;
    let mut out = Vec::with_capacity(lists.len());
    let mut slots: Vec<Option<Arc<Recording>>> = Vec::with_capacity(lists.len());
    let mut pending: Vec<Arc<Recording>> = Vec::new();
    for &l in lists {
        if !is_front(l) {
            out.push(l);
            slots.push(None);
            continue;
        }
        let front = front(l);
        // Workers may take work while this loop closes the rest of the batch.
        if early_priority() && let Some(r) = &front.recording && !r.done() {
            priority.get_or_insert_with(Submission::begin);
            r.required.store(true, Release);
        }
        front.close();
        front.submitted = true;
        if let Some(recording) = front.recording.clone() {
            if !recording.done() {
                pending.push(recording.clone());
            }
            out.push(std::ptr::null());
            slots.push(Some(recording));
        }
    }
    if priority.is_some() && (background_max() != 0 || adaptive_shed().is_some()) && !pending.is_empty() {
        let _queue = held(&READY);
        WORK.notify_all();
    }
    let closed_us = if threshold != 0 { thin_t0.elapsed().as_micros() as u64 } else { 0 };
    let incomplete = pending.len();
    if !pending.is_empty() {
        let mut run_inline = |rec: Arc<Recording>| {
            let start = measure.then(std::time::Instant::now);
            rec.run_guarded();
            if let Some(start) = start {
                inline_us += start.elapsed().as_micros() as u64;
                inline_lists += 1;
            }
        };
        // Claim the first queued recording and leave the rest for workers.
        if let Some(rec) = promote_pending(&mut pending, &READY, largest_first()) {
            run_inline(rec);
        }
        // Drain all remaining incomplete recordings: prefer stealing any
        // queued item in this batch over sleeping on an in-flight item.
        loop {
            pending.retain(|r| !r.done());
            if pending.is_empty() {
                break;
            }
            let claimed = {
                let mut ready = held(&READY);
                let mut found = None;
                for rec in &pending {
                    if let Some(pos) = ready.iter().position(|r| Arc::ptr_eq(r, rec)) {
                        found = ready.remove(pos);
                        break;
                    }
                }
                found
            };
            if let Some(rec) = claimed {
                run_inline(rec);
                continue;
            }
            // All remaining recordings are actively running on `larp-list-*`
            // threads; wait briefly on the first one.
            let target = &pending[0];
            // Chaser counts contention on the inner lock as part of waiting.
            let start = measure.then(std::time::Instant::now);
            let inner = held(&target.inner);
            if !target.done() {
                if !target.wait_for_change(inner, true, std::time::Duration::from_millis(1))
                    && tail_enabled() && pending.len() == 1 && target.required.load(Acquire)
                {
                    target.tail_requested.store(true, Release);
                }
                waits += 1;
            }
            if let Some(start) = start {
                sleep_us += start.elapsed().as_micros() as u64;
            }
        }
    }
    drop(priority);
    #[cfg(feature = "chaser")]
    crate::stages::thin(inline_us, sleep_us);
    #[cfg(feature = "chaser")]
    if incomplete != 0 && thin_t0.elapsed() >= std::time::Duration::from_millis(25) {
        tracing::info!(
            frame = crate::frame::current(),
            incomplete,
            local_translation_us = inline_us,
            worker_wait_us = sleep_us,
            "Chaser command list stages"
        );
    }
    let last_done = if threshold != 0 && thin_t0.elapsed().as_micros() >= u128::from(threshold) {
        slots.iter().flatten().filter_map(|r| {
            let t = *held(&r.inner).trace.as_deref()?;
            let finished = t.finished?;
            (finished >= thin_t0).then_some((finished, t, r.translated.load(Acquire)))
        }).max_by_key(|(finished, _, _)| *finished)
    } else {
        None
    };
    let mut final_out = Vec::with_capacity(out.len());
    for (i, slot) in slots.into_iter().enumerate() {
        match slot {
            None => final_out.push(out[i]),
            Some(recording) => {
                let back = recording.back();
                if !back.is_null() {
                    final_out.push(back);
                }
            }
        }
    }
    let total_us = thin_t0.elapsed().as_micros() as u64;
    crate::host::note_hitch_us(crate::host::HITCH_THIN_WAIT, total_us);
    if threshold != 0 && total_us >= threshold {
        tracing::info!(
            total_us, closed_us, inline_us, sleep_us, inline_lists, waits, incomplete,
            lists = lists.len(),
            other_us = total_us.saturating_sub(closed_us + inline_us + sleep_us),
            "deferred lists: submission time on the calling thread"
        );
        if let Some((finished, t, chunks)) = last_done {
            tracing::info!(
                finished_after_submit_us = finished.duration_since(thin_t0).as_micros() as u64,
                queue_us = t.queue_us,
                worker_resume_gap_us = t.worker_gap_us,
                inline_resume_gap_us = t.inline_gap_us,
                translate_us = t.translate_us,
                longest_chunk_us = t.longest_chunk_us,
                handoffs = t.handoffs, chunks,
                "deferred lists: lifetime of the last recording to finish in this batch"
            );
        }
    }
    final_out
}

/// Before the title rewrites a global block's table (once a frame): while the
/// returned guard lives, each persistent table this thread writes is kept from
/// the draws being translated, from its first write on ([`table_writing`]).
/// The caller lets one rewrite run at a time (the front end's lock): a rewrite
/// takes tables' locks in the order it writes them. (Waiting first for
/// everything handed over to be translated cost the title's threads ~119 ms a
/// frame at a heavy spot.)
pub(crate) fn drain() -> Option<Rewriting> {
    on().then(Rewriting::begin)
}

/// The title's persistent tables: 62 global blocks, two frame halves each. A
/// set of them is a `u128`; more tables would share locks.
const TABLES: usize = 128;

/// Per persistent table, a lock per translating thread (and one for the
/// others), each on its own cache line: a draw being translated reads a table
/// under its thread's ([`reading`]); a rewrite takes them all. With one lock
/// for all tables every draw stayed out of any rewrite: in a trace of a heavy
/// spot, seven or eight of eight translating threads stood at it a quarter of
/// the time a submission waited for them. A draw holds one table's lock at a
/// time and waits for no other, so a rewrite may take them in any order.
#[repr(align(64))]
struct Shard(std::sync::RwLock<()>);
const SHARDS: usize = MOST_THREADS + 1;
static LOCKS: [[Shard; SHARDS]; TABLES] = [const { [const { Shard(std::sync::RwLock::new(())) }; SHARDS] }; TABLES];

/// The locks a table has in use: one for each translating thread and one for
/// the others.
fn lanes() -> usize {
    static LANES: OnceLock<usize> = OnceLock::new();
    *LANES.get_or_init(|| threads().min(MOST_THREADS) + 1)
}

thread_local! {
    /// This thread's lock of each table.
    static SHARD: std::cell::Cell<usize> = const { std::cell::Cell::new(MOST_THREADS) };
    /// A rewrite is under way on this thread (what it hands over then goes to
    /// threads of ours, whatever [`adapt`] says), the tables it has locked,
    /// and their locks.
    static REWRITING: std::cell::Cell<bool> = const { std::cell::Cell::new(false) };
    static LOCKED: std::cell::Cell<u128> = const { std::cell::Cell::new(0) };
    static HELD: std::cell::RefCell<Vec<std::sync::RwLockWriteGuard<'static, ()>>> =
        const { std::cell::RefCell::new(Vec::new()) };
}

/// A rewrite of a global table under way on this thread (not `Send`: the locks
/// it takes are the thread's).
pub(crate) struct Rewriting {
    raised: Option<LocalRaise>,
    tracked: bool,
    _local: std::marker::PhantomData<*const ()>,
}

fn tail_enabled() -> bool {
    static TAIL: OnceLock<bool> = OnceLock::new();
    *TAIL.get_or_init(|| opt_in_flag(std::env::var("LARP_THIN_TAIL_BOOST").ok().as_deref())
        && early_priority() && super::translator_priority() > 0)
}

/// Title table writers must never be starved by the translator waiting on them.
/// A writer arriving during a grant matches it before taking a table lane.
#[derive(Default)]
struct TailGate {
    writers: AtomicUsize,
    occupied: AtomicBool,
}

static TAIL_GATE: TailGate = TailGate {
    writers: AtomicUsize::new(0),
    occupied: AtomicBool::new(false),
};

impl TailGate {
    fn claim(&self) -> bool {
        if self.occupied.compare_exchange(false, true, SeqCst, SeqCst).is_err() { return false; }
        if self.writers.load(SeqCst) != 0 {
            self.occupied.store(false, SeqCst);
            return false;
        }
        true
    }
}

struct LocalRaise(i32, std::marker::PhantomData<*const ()>);

impl LocalRaise {
    fn begin() -> Option<Self> {
        use windows_sys::Win32::System::Threading::*;
        // SAFETY: this thread only. Save the actual previous priority, including
        // a higher audio priority, and never lower it for a temporary raise.
        unsafe {
            let thread = GetCurrentThread();
            let old = GetThreadPriority(thread);
            if old >= THREAD_PRIORITY_HIGHEST || SetThreadPriority(thread, THREAD_PRIORITY_HIGHEST) == 0 {
                return None;
            }
            Some(Self(old, std::marker::PhantomData))
        }
    }
}

impl Drop for LocalRaise {
    fn drop(&mut self) {
        use windows_sys::Win32::System::Threading::*;
        // SAFETY: the guard cannot leave the thread on which it was created.
        unsafe {
            let thread = GetCurrentThread();
            if GetThreadPriority(thread) == THREAD_PRIORITY_HIGHEST && SetThreadPriority(thread, self.0) == 0 {
                tracing::warn!("list translator could not restore its thread priority");
            }
        }
    }
}

thread_local! {
    static TAIL_RAISE: std::cell::Cell<Option<LocalRaise>> = const { std::cell::Cell::new(None) };
}

/// Compiling on a translator must not inherit its temporary tail boost.
/// Do not touch the independent guard of a title table writer. Retain the
/// exclusive permit until this recording ends, even if lowering failed.
pub(crate) fn inline_compile() {
    drop(TAIL_RAISE.take());
}

struct TailGuard(std::marker::PhantomData<*const ()>);

impl TailGuard {
    fn take() -> Option<Self> {
        if !TAIL_GATE.claim() { return None; }
        let guard = Self(std::marker::PhantomData);
        TAIL_RAISE.set(Some(LocalRaise::begin()?));
        Some(guard)
    }
}

impl Drop for TailGuard {
    fn drop(&mut self) {
        inline_compile();
        TAIL_GATE.occupied.store(false, SeqCst);
    }
}

#[test]
fn inline_compile_returns_only_the_translator_donation() {
    std::thread::spawn(|| {
        use windows_sys::Win32::System::Threading::*;
        // SAFETY: this test worker is never a title thread.
        let current = || unsafe { GetThreadPriority(GetCurrentThread()) };
        let old = current();
        TAIL_RAISE.set(LocalRaise::begin());
        inline_compile();
        assert_eq!(current(), old);
        inline_compile();
        assert_eq!(current(), old);
        let unrelated = LocalRaise::begin();
        let during = current();
        inline_compile();
        assert_eq!(current(), during);
        drop(unrelated);
        assert_eq!(current(), old);
    }).join().unwrap();
}

#[test]
fn tail_priority_is_exclusive_and_respects_title_writers() {
    let gate = TailGate::default();
    assert!(gate.claim());
    assert!(!gate.claim());
    gate.writers.fetch_add(1, SeqCst);
    assert!(gate.occupied.load(SeqCst));
    gate.occupied.store(false, SeqCst);
    assert!(!gate.claim());
    gate.writers.fetch_sub(1, SeqCst);
    assert!(gate.claim());
}

#[test]
fn a_local_priority_guard_restores_the_original_worker_level() {
    std::thread::spawn(|| {
        use windows_sys::Win32::System::Threading::*;
        // SAFETY: priority of this short-lived fixture worker.
        let current = || unsafe { GetThreadPriority(GetCurrentThread()) };
        let old = current();
        let priority = LocalRaise::begin();
        if priority.is_some() {
            assert_eq!(current(), THREAD_PRIORITY_HIGHEST);
        }
        drop(priority);
        assert_eq!(current(), old);
    }).join().unwrap();
}

impl Rewriting {
    fn begin() -> Self {
        REWRITING.set(true);
        let tracked = tail_enabled();
        let raised = if tracked {
            TAIL_GATE.writers.fetch_add(1, SeqCst);
            if TAIL_GATE.occupied.load(SeqCst) { LocalRaise::begin() } else { None }
        } else { None };
        Rewriting { raised, tracked, _local: std::marker::PhantomData }
    }
}

impl Drop for Rewriting {
    fn drop(&mut self) {
        REWRITING.set(false);
        LOCKED.set(0);
        HELD.with_borrow_mut(Vec::clear);
        drop(self.raised.take());
        if self.tracked { TAIL_GATE.writers.fetch_sub(1, SeqCst); }
    }
}

/// Whether this thread is rewriting a global table.
pub(crate) fn rewriting() -> bool {
    REWRITING.get()
}

/// Persistent table `i` is about to be written on this thread: in a rewrite,
/// no draw reads it until the rewrite ends.
pub(crate) fn table_writing(i: u32) {
    if i as usize >= TABLES {
        // Tables past the locks' count share them (more waiting, no lock missed): said once.
        static SAID: std::sync::Once = std::sync::Once::new();
        SAID.call_once(|| tracing::info!(table = i, locks = TABLES, "deferred lists: a table past the lock count; it shares a lock"));
    }
    let table = i as usize % TABLES;
    if !REWRITING.get() || LOCKED.get() >> table & 1 != 0 {
        return;
    }
    HELD.with_borrow_mut(|held| {
        let shards = &LOCKS[table][..lanes()];
        // Grow before taking the first lane so allocation never stalls
        // readers behind a partially acquired table.
        held.reserve(shards.len());
        held.extend(shards.iter().map(|s| s.0.write().unwrap_or_else(|e| e.into_inner())));
    });
    LOCKED.set(LOCKED.get() | 1 << table);
}

/// Protect a draw's snapshot of table `i` and its write count. Descriptor
/// construction can proceed from those words after releasing this guard.
pub(crate) fn reading(i: u32) -> Option<std::sync::RwLockReadGuard<'static, ()>> {
    if !on() {
        return None;
    }
    let lane = SHARD.get().min(lanes() - 1);
    Some(LOCKS[i as usize % TABLES][lane].0.read().unwrap_or_else(|e| e.into_inner()))
}

// ---------------------------------------------------------------------------
// The words of a call.

/// An argument as a word.
trait Word: Copy {
    fn word(self) -> u64;
    fn unword(w: u64) -> Self;
    /// Retain any COM object pointer carried by this argument.
    #[inline]
    fn retain(self, _front: &mut Front) {}
}
macro_rules! words {
    ($($t:ty),*) => { $(impl Word for $t {
        #[inline]
        fn word(self) -> u64 { self as u64 }
        #[inline]
        fn unword(w: u64) -> Self { w as $t }
    })* };
}
words!(u8, u32, i32, u64);
impl Word for This {
    #[inline]
    fn word(self) -> u64 {
        self as u64
    }
    #[inline]
    fn unword(w: u64) -> Self {
        w as This
    }
    #[inline]
    fn retain(self, front: &mut Front) {
        front.retain(self);
    }
}
impl Word for f32 {
    #[inline]
    fn word(self) -> u64 {
        u64::from(self.to_bits())
    }
    #[inline]
    fn unword(w: u64) -> Self {
        f32::from_bits(w as u32)
    }
}

/// The methods whose arguments are all plain values: the one the title
/// calls, and the call made of it later.
macro_rules! plain {
    ($($op:ident $name:ident = $was:path, ($($a:ident: $t:ty),*);)*) => {
        #[allow(clippy::upper_case_acronyms, non_camel_case_types)]
        #[repr(u64)]
        enum Plain { $($op),* , END }
        #[cfg(feature = "chaser")]
        fn operation_name(op: u64) -> &'static str {
            match op {
                $(n if n == Plain::$op as u64 => stringify!($op),)*
                RESET => "RESET",
                CLOSE => "CLOSE",
                UPLOAD => "UPLOAD",
                BARRIER | BARRIER_GROUPS => "BARRIER",
                TARGETS => "TARGETS",
                CLEAR_RTV | CLEAR_DSV => "CLEAR",
                COPY_TEXTURE | COPY_TEXTURE_SNAPSHOT => "COPY_TEXTURE",
                TABLE => "TABLE",
                _ => "STATE",
            }
        }
        $(extern "system" fn $name(this: This $(, $a: $t)*) {
            let f = front(this);
            $(Word::retain($a, f);)*
            f.put(Plain::$op as u64, &[$(Word::word($a)),*]);
        })*
        /// Whether `op` was one of them; made on `list`.
        #[inline]
        fn run_plain(op: u64, list: This, w: &[u64]) -> bool {
            match op {
                $(n if n == Plain::$op as u64 => {
                    let mut words = w.iter();
                    $(let $a: $t = Word::unword(words.next().copied().unwrap_or(0));)*
                    let _ = words;
                    let _ = $was(list $(, $a)*);
                })*
                _ => return false,
            }
            true
        }
    };
}

plain! {
    TOPOLOGY topology = state::topology, (v: u32);
    STENCIL_REF stencil_ref = state::stencil_ref, (v: u32);
    DEPTH_BOUNDS depth_bounds = state::depth_bounds, (min: f32, max: f32);
    QUAD_MASK quad_mask = state::quad_mask, (mask: u64);
    COMPUTE_CONSTANT compute_constant = state::compute_constant, (slot: u32, value: u32, offset: u32);
    GRAPHICS_CONSTANT graphics_constant = state::graphics_constant, (slot: u32, value: u32, offset: u32);
    COMPUTE_VIEW compute_view = state::compute_view, (slot: u32, address: u64);
    GRAPHICS_VIEW graphics_view = state::graphics_view, (slot: u32, address: u64);
    SET_PIPELINE record_pipeline = super::set_pipeline, (pipeline: This);
    DRAW draw = state::draw, (vertices: u32, instances: u32, first: u32, first_instance: u32);
    DRAW_INDEXED draw_indexed = state::draw_indexed, (indices: u32, instances: u32, first: u32, base: i32, first_instance: u32);
    DISPATCH dispatch = state::dispatch, (x: u32, y: u32, z: u32);
    DISPATCH_X dispatch_x = super::dispatch_x, (x: u32, y: u32, z: u32, flags: u32);
    DISPATCH_MESH dispatch_mesh = state::dispatch_mesh, (x: u32, y: u32, z: u32);
    DISPATCH_MESH_X dispatch_mesh_x = state::dispatch_mesh_x, (x: u32, flags: u64, indirect: u64, payload: u64);
    COPY_BUFFER copy_buffer_region = super::copy_buffer_region, (dst: This, dst_offset: u64, src: This, src_offset: u64, len: u64);
    COPY_RESOURCE copy_resource = super::copy_resource, (dst: This, src: This);
    COPY_RESOURCE_X copy_resource_x = super::copy_resource_x, (dst: This, src: This, flags: u32);
    COPY_MEMORY copy_memory = super::copy_memory, (dst: u64, src: u64, len: u64, flags: u32);
    RESOLVE resolve = super::resolve, (dst: This, dst_sub: u32, src: This, src_sub: u32, format: u32);
    BEGIN_QUERY begin_query = super::begin_query, (heap: This, kind: u32, index: u32);
    END_QUERY end_query = super::end_query, (heap: This, kind: u32, index: u32);
    RESOLVE_QUERIES resolve_queries = super::resolve_queries, (heap: This, kind: u32, first: u32, count: u32, buffer: This, offset: u64);
    EXECUTE_INDIRECT execute_indirect = super::execute_indirect, (signature: This, max: u32, arguments: This, offset: u64, count: This, count_offset: u64);
    WRITE32 write32 = super::write32, (address: u64, value: u32, flush: u32, flags: u32);
    WRITE64 write64 = super::write64, (address: u64, value: u64, flush: u32, flags: u32);
    WAIT_VALUE wait_value = super::wait_value, (address: u64, comparison: u32, reference: u32, mask: u32, flags: u32);
    WAIT_VALUE64 wait_value64 = super::wait_value64, (address: u64, comparison: u32, reference: u64, flags: u32);
    SYNC_CACHE sync_cache = super::sync_cache, (flags: u32, control: u32, address: u64, size: u64);
    SYNC_WAIT sync_wait = super::sync_wait, (flags: u32, control: u32, address: u64, size: u64);
}

extern "system" fn set_pipeline(this: This, pipeline: This) {
    #[cfg(feature = "chaser")]
    crate::pipeline::prefetch(pipeline);
    record_pipeline(this, pipeline);
}

const fn after(n: u64) -> u64 {
    Plain::END as u64 + n
}
const RESET: u64 = after(0);
const CLOSE: u64 = after(1);
const UPLOAD: u64 = after(2);
const BARRIER: u64 = after(3);
const BARRIER_GROUPS: u64 = after(4);
const VIEWPORTS: u64 = after(5);
const SCISSORS: u64 = after(6);
const BLEND_FACTOR: u64 = after(7);
const HEAPS: u64 = after(8);
const COMPUTE_CONSTANTS: u64 = after(9);
const GRAPHICS_CONSTANTS: u64 = after(10);
const INDEX_BUFFER: u64 = after(11);
const VERTEX_BUFFERS: u64 = after(12);
const TARGETS: u64 = after(13);
const CLEAR_RTV: u64 = after(14);
const CLEAR_DSV: u64 = after(15);
const COPY_TEXTURE: u64 = after(16);
const COPY_TEXTURE_SNAPSHOT: u64 = after(22);
const TABLE: u64 = after(17);
const ROOT_VIEW: u64 = after(18);
// after(19) .. after(21): UAV clears and discards, recorded where the list has them (not in this line:
// its list table leaves those methods unimplemented, so they are not written down).

fn inline_texture_bytes(w: &[u64], len: u64) -> Option<&[u8]> {
    if len == 0 || len > super::MAX_HAIR_SNAPSHOT_BYTES || w.len() != (len as usize).div_ceil(8) {
        return None;
    }
    // SAFETY: all words are initialized and contain exactly this payload plus any padding.
    Some(unsafe { std::slice::from_raw_parts(w.as_ptr().cast(), len as usize) })
}

#[test]
fn recorded_hair_bytes_survive_source_reuse_and_ignore_padding() {
    use super::{HairSnapshot, snapshot_hair_bytes, MAX_HAIR_SNAPSHOT_BYTES};
    let mut buffer = [1u8; 13];
    assert!(matches!(snapshot_hair_bytes(buffer.as_ptr(), MAX_HAIR_SNAPSHOT_BYTES + 1), HairSnapshot::Unavailable));
    let HairSnapshot::Captured(copy) = snapshot_hair_bytes(buffer.as_ptr(), 13) else { panic!() };
    buffer.fill(3);
    let mut words = [0u64; 2];
    // SAFETY: the two words hold 16 bytes.
    unsafe { std::ptr::copy_nonoverlapping(copy.as_ptr(), words.as_mut_ptr().cast(), copy.len()) };
    drop(copy);
    assert_eq!(inline_texture_bytes(&words, 13).unwrap(), &[1; 13]);
    assert!(inline_texture_bytes(&words, 17).is_none());
    assert!(inline_texture_bytes(&words, 8).is_none());
    assert!(inline_texture_bytes(&[], 0).is_none());
}

/// The bytes of `count` things at `items` (none if null).
fn bytes_of<'a, T>(items: *const T, count: usize) -> &'a [u8] {
    if items.is_null() || count == 0 {
        return &[];
    }
    // SAFETY: the title passes `count` items.
    unsafe { std::slice::from_raw_parts(items.cast(), count * size_of::<T>()) }
}

/// Where the things are in a stream (null for none).
fn at<T>(w: &[u64], from: usize, count: usize) -> *const T {
    if count == 0 || from >= w.len() { std::ptr::null() } else { w[from..].as_ptr().cast() }
}

/// [`at`] where an empty array is not null.
fn at_or<T>(w: &[u64], from: usize) -> *const T {
    // SAFETY: at most one past the end.
    unsafe { w.as_ptr().add(from.min(w.len())).cast() }
}

/// A render target or depth view's record: as large as `RtvRecord` (the
/// title's view slots are 128 bytes apart).
const RECORD: usize = size_of::<crate::descriptor::RtvRecord>().div_ceil(8);
fn record(handle: u64) -> [u64; RECORD] {
    let mut words = [0u64; RECORD];
    if handle != 0 {
        // SAFETY: a view slot the title passes (larger than a record).
        unsafe {
            std::ptr::copy_nonoverlapping(
                handle as *const u8,
                words.as_mut_ptr().cast(),
                size_of::<crate::descriptor::RtvRecord>(),
            )
        };
    }
    words
}

// ---------------------------------------------------------------------------
// The methods that write their calls down.

extern "system" fn list_close(this: This) -> HRESULT {
    front(this).close();
    S_OK
}
extern "system" fn list_reset(this: This, allocator: This, pipeline: This) -> HRESULT {
    if allocator.is_null() {
        return E_INVALIDARG;
    }
    // SAFETY: the title passes one of our lists.
    let kind = unsafe { (*this.cast::<List>()).kind };
    front(this).begin(kind, pipeline);
    S_OK
}
extern "system" fn list_reset_x(this: This, allocator: This, pipeline: This, _flags: u32) -> HRESULT {
    list_reset(this, allocator, pipeline)
}

/// A block handed out by [`allocate_upload`]: ours until the list of ours
/// takes it (its stream's `UPLOAD`).
struct Upload {
    block: Vec<u8>,
    place: u64,
    size: u64,
    #[cfg(test)]
    _lifetime: Option<Arc<()>>,
}

/// As [`super::allocate_upload`]: the block is made now (the title writes
/// it at once); the list of ours keeps it and its state is told its range
/// in order.
extern "system" fn allocate_upload(this: This, size: u32, alignment: u32) -> *mut u8 {
    let (size, align) = (u64::from(size), (alignment as usize).max(16));
    let Some(len) = usize::try_from(size).ok().and_then(|s| s.checked_add(align)) else {
        return std::ptr::null_mut();
    };
    if this.is_null() || !align.is_power_of_two() {
        return std::ptr::null_mut();
    }
    let f = front(this);
    let mut block = vec![0u8; len];
    let start = block.as_mut_ptr();
    // SAFETY: the offset is below `align`, so `size` bytes fit after it.
    let place = unsafe { start.add(start.align_offset(align)) };
    if f.closed || f.recording.is_none() {
        // Not null: without the deferral a block is handed out whatever the
        // list's state, and the title reads through what it is given.
        f.unrecorded.push(block);
        return place;
    }
    // (Moving the vector keeps its heap block where it is.)
    let upload = Box::new(Upload {
        block,
        place: place as u64,
        size,
        #[cfg(test)]
        _lifetime: None,
    });
    f.put(UPLOAD, &[Box::into_raw(upload) as u64]);
    place
}

extern "system" fn barrier(this: This, count: u32, barriers: *const Barrier) -> u32 {
    if !barriers.is_null() {
        let f = front(this);
        // SAFETY: the title passes `count` barriers.
        let slice = unsafe { std::slice::from_raw_parts(barriers, count as usize) };
        for b in slice {
            f.retain(b.first);
            if b.kind == 1 {
                f.retain(b.second as This);
            }
        }
        f.put_with(BARRIER, &[u64::from(count)], &[bytes_of(barriers, count as usize)]);
    }
    0
}

/// `D3D12_BARRIER_GROUP` as the title builds it (`crate::barriers`): its
/// records' size by kind (global, texture, buffer).
#[repr(C)]
#[derive(Clone, Copy)]
struct Group {
    kind: u32,
    count: u32,
    records: *const u8,
}
const _: () = assert!(size_of::<Group>() == 16);
fn group_record_size(kind: u32) -> Option<usize> {
    match kind {
        0 => Some(16),
        1 => Some(64),
        2 => Some(40),
        _ => None,
    }
}
/// The most groups and records a call has (as `crate::barriers` reads them).
const MOST_GROUPS: u32 = 256;
const MOST_RECORDS: u32 = 1024;

/// The groups and their records copied: `(count, carried)`, then per group
/// its kind and count, then the records. Not carried (a group of a kind
/// unknown, too many): null groups, which `crate::barriers` takes as a full
/// barrier.
extern "system" fn barrier_groups(this: This, count: u32, groups: *const u8) {
    let carried = !groups.is_null() && count > 0 && count <= MOST_GROUPS && {
        // SAFETY: the title passes `count` groups.
        let gs = unsafe { std::slice::from_raw_parts(groups.cast::<Group>(), count as usize) };
        gs.iter().all(|g| {
            group_record_size(g.kind).is_some() && (g.count == 0 || (!g.records.is_null() && g.count <= MOST_RECORDS))
        })
    };
    if !carried {
        front(this).put(BARRIER_GROUPS, &[u64::from(count), 0]);
        return;
    }
    // SAFETY: as above.
    let gs = unsafe { std::slice::from_raw_parts(groups.cast::<Group>(), count as usize) };
    let f = front(this);
    let mut heads: Vec<u64> = Vec::with_capacity(gs.len());
    let mut blobs: Vec<&[u8]> = Vec::with_capacity(gs.len());
    for g in gs {
        heads.push(u64::from(g.kind) | u64::from(g.count) << 32);
        let size = group_record_size(g.kind).unwrap_or(0);
        let bytes = bytes_of(g.records, size * g.count as usize);
        // Retain every `ID3D12Resource*` referenced by texture (offset 24, stride 64)
        // or buffer (offset 16, stride 40) barrier records.
        let res_off = match g.kind {
            1 => Some(24usize),
            2 => Some(16usize),
            _ => None,
        };
        if let Some(off) = res_off
            && size >= off + size_of::<usize>()
        {
            for rec in bytes.chunks_exact(size) {
                let raw = usize::from_ne_bytes(rec[off..off + size_of::<usize>()].try_into().unwrap());
                f.retain(raw as This);
            }
        }
        blobs.push(bytes);
    }
    let mut args = vec![u64::from(count), 1];
    args.extend_from_slice(&heads);
    f.put_with(BARRIER_GROUPS, &args, &blobs);
}

extern "system" fn viewports(this: This, count: u32, items: *const D3D12_VIEWPORT) {
    let count = if items.is_null() { 0 } else { count };
    front(this).put_with(VIEWPORTS, &[u64::from(count)], &[bytes_of(items, count as usize)]);
}
extern "system" fn scissors(this: This, count: u32, items: *const RECT) {
    let count = if items.is_null() { 0 } else { count };
    front(this).put_with(SCISSORS, &[u64::from(count)], &[bytes_of(items, count as usize)]);
}
extern "system" fn blend_factor(this: This, factor: *const [f32; 4]) {
    let given = !factor.is_null();
    front(this).put_with(BLEND_FACTOR, &[u64::from(given)], &[bytes_of(factor, usize::from(given))]);
}
extern "system" fn heaps(this: This, count: u32, items: *const This) {
    let count = if items.is_null() { 0 } else { count };
    let f = front(this);
    if count > 0 {
        // SAFETY: the title passes `count` descriptor heap pointers.
        for &heap in unsafe { std::slice::from_raw_parts(items, count as usize) } {
            f.retain(heap);
        }
    }
    f.put_with(HEAPS, &[u64::from(count)], &[bytes_of(items, count as usize)]);
}
fn constants(this: This, op: u64, slot: u32, count: u32, values: *const u32, offset: u32) {
    let count = if values.is_null() { 0 } else { count };
    front(this).put_with(
        op,
        &[u64::from(slot) | u64::from(offset) << 32, u64::from(count)],
        &[bytes_of(values, count as usize)],
    );
}
extern "system" fn compute_constants(this: This, slot: u32, count: u32, values: *const u32, offset: u32) {
    constants(this, COMPUTE_CONSTANTS, slot, count, values, offset);
}
extern "system" fn graphics_constants(this: This, slot: u32, count: u32, values: *const u32, offset: u32) {
    constants(this, GRAPHICS_CONSTANTS, slot, count, values, offset);
}

/// A table bound: with the layout of the fill this thread made just before
/// (`crate::tablefill::noted`, taken now: it is this thread's).
fn bind_table(this: This, compute: bool, slot: u32, handle: u64) {
    let noted = crate::tablefill::noted(handle);
    front(this).put(
        TABLE,
        &[u64::from(compute) | u64::from(noted.is_some()) << 1 | u64::from(slot) << 32, handle, noted.unwrap_or(0)],
    );
}
extern "system" fn compute_table(this: This, slot: u32, handle: u64) {
    bind_table(this, true, slot, handle);
}
extern "system" fn graphics_table(this: This, slot: u32, handle: u64) {
    bind_table(this, false, slot, handle);
}

/// A root shader resource or unordered access view: with the size the
/// engine's setter stored on this thread (`crate::rootsize`, taken now).
fn root_view(this: This, compute: bool, uav: bool, slot: u32, address: u64) {
    let size = state::root_size(compute, uav, slot, address);
    front(this).put(ROOT_VIEW, &[u64::from(compute) | u64::from(slot) << 32, address, size]);
}
extern "system" fn compute_srv(this: This, slot: u32, address: u64) {
    root_view(this, true, false, slot, address);
}
extern "system" fn graphics_srv(this: This, slot: u32, address: u64) {
    root_view(this, false, false, slot, address);
}
extern "system" fn compute_uav(this: This, slot: u32, address: u64) {
    root_view(this, true, true, slot, address);
}
extern "system" fn graphics_uav(this: This, slot: u32, address: u64) {
    root_view(this, false, true, slot, address);
}

extern "system" fn index_buffer(this: This, view: *const IndexView) {
    let given = !view.is_null();
    front(this).put_with(INDEX_BUFFER, &[u64::from(given)], &[bytes_of(view, usize::from(given))]);
}
extern "system" fn vertex_buffers(this: This, start: u32, count: u32, views: *const VertexView) {
    let given = !views.is_null();
    front(this).put_with(
        VERTEX_BUFFERS,
        &[u64::from(start) | u64::from(count) << 32, u64::from(given)],
        &[bytes_of(views, if given { count as usize } else { 0 })],
    );
}
extern "system" fn targets(this: This, count: u32, handles: *const u64, one_range: i32, depth: *const u64) {
    let count = if handles.is_null() { 0 } else { (count as usize).min(8) };
    // SAFETY: the title passes a handle or null.
    let depth = unsafe { depth.as_ref() }.copied().unwrap_or(0);
    let mut records = [0u64; RECORD * 9];
    let mut present = 0u64;
    for i in 0..count {
        // SAFETY: the title passes `count` handles, or the first of a range
        // of views 128 bytes apart.
        let handle = unsafe { if one_range != 0 { *handles + 128 * i as u64 } else { *handles.add(i) } };
        present |= u64::from(handle != 0) << i;
        records[i * RECORD..(i + 1) * RECORD].copy_from_slice(&record(handle));
    }
    records[count * RECORD..(count + 1) * RECORD].copy_from_slice(&record(depth));
    let records = &records[..(count + 1) * RECORD];
    front(this).put_with(
        TARGETS,
        &[count as u64, present, u64::from(depth != 0)],
        &[bytes_of(records.as_ptr(), records.len())],
    );
}
extern "system" fn clear_rtv(this: This, handle: u64, color: *const [f32; 4], count: u32, rects: *const Rect) {
    if handle == 0 || color.is_null() {
        return;
    }
    let count = if rects.is_null() { 0 } else { count };
    let view = record(handle);
    front(this).put_with(
        CLEAR_RTV,
        &[u64::from(count)],
        &[bytes_of(view.as_ptr(), RECORD), bytes_of(color, 1), bytes_of(rects, count as usize)],
    );
}
extern "system" fn clear_dsv(
    this: This,
    handle: u64,
    flags: u32,
    depth: f32,
    stencil: u8,
    count: u32,
    rects: *const Rect,
) {
    if handle == 0 {
        return;
    }
    let count = if rects.is_null() { 0 } else { count };
    let view = record(handle);
    front(this).put_with(
        CLEAR_DSV,
        &[u64::from(count), u64::from(flags) | u64::from(stencil) << 32, Word::word(depth)],
        &[bytes_of(view.as_ptr(), RECORD), bytes_of(rects, count as usize)],
    );
}
extern "system" fn copy_texture_region(
    this: This,
    dst: *const CopyLocation,
    x: u32,
    y: u32,
    z: u32,
    src: *const CopyLocation,
    source_box: *const [u32; 6],
) {
    if dst.is_null() || src.is_null() {
        return;
    }
    let f = front(this);
    // SAFETY: checked non-null; the title passes copy locations.
    unsafe {
        f.retain((*dst).resource);
        f.retain((*src).resource);
    }
    let boxed = !source_box.is_null();
    let xy = u64::from(x) | u64::from(y) << 32;
    let flags = u64::from(z) | u64::from(boxed) << 32;
    let locations = [bytes_of(dst, 1), bytes_of(src, 1), bytes_of(source_box, usize::from(boxed))];
    // SAFETY: both copy locations were retained above and are valid for this call.
    match unsafe { super::snapshot_hair_footprint(&*dst, &*src) } {
        super::HairSnapshot::Unavailable => {}
        super::HairSnapshot::NotApplicable => f.put_with(COPY_TEXTURE, &[xy, flags], &locations),
        super::HairSnapshot::Captured(data) => {
            // Inline bytes travel with the command and are also reclaimed on abandonment.
            let words = 4 + 2 * size_of::<CopyLocation>().div_ceil(8) + 3 * usize::from(boxed);
            if f.words.try_reserve(words + data.len().div_ceil(8)).is_err() {
                tracing::warn!("hair tables: no room for recorded texture copy");
                return;
            }
            f.put_with(
                COPY_TEXTURE_SNAPSHOT,
                &[xy, flags, data.len() as u64],
                &[locations[0], locations[1], locations[2], &data],
            );
        }
    }
}
#[allow(clippy::too_many_arguments)] // the method's own arguments
extern "system" fn copy_texture_region_x(
    this: This,
    dst: *const CopyLocation,
    x: u32,
    y: u32,
    z: u32,
    src: *const CopyLocation,
    source_box: *const [u32; 6],
    _flags: u32,
) {
    copy_texture_region(this, dst, x, y, z, src, source_box);
}

// ---------------------------------------------------------------------------
// The calls made of the words.

// Per-operation timestamps are only for explicit GPU timing runs. Use a
// guard so the early exits in the command decoder are covered too.
#[cfg(feature = "chaser")]
struct OpTimer(u64, std::time::Instant);

#[cfg(all(test, feature = "chaser"))]
#[test]
fn timing_distinguishes_plain_and_variable_commands() {
    assert_eq!(operation_name(Plain::DRAW_INDEXED as u64), "DRAW_INDEXED");
    assert_eq!(operation_name(COPY_TEXTURE), "COPY_TEXTURE");
    assert_eq!(operation_name(CLOSE), "CLOSE");
}

#[cfg(feature = "chaser")]
impl Drop for OpTimer {
    fn drop(&mut self) {
        let us = self.1.elapsed().as_micros() as u64;
        if us >= 10_000 {
            tracing::info!(
                frame = crate::frame::current(),
                op = self.0,
                name = operation_name(self.0),
                us,
                worker = std::thread::current().name().unwrap_or("title"),
                "Chaser slow list operation"
            );
        }
    }
}

/// Both translation and abandonment must skip complete payloads, including
/// inline data that happens to look like an upload command.
#[inline]
fn commands(mut stream: &[u64]) -> impl Iterator<Item = (u64, &[u64])> {
    std::iter::from_fn(move || {
        let (&header, rest) = stream.split_first()?;
        let (args, next) = rest.split_at(((header >> 16) as usize).min(rest.len()));
        stream = next;
        Some((header & 0xffff, args))
    })
}

/// Makes the calls of a stream on `list`: how many, and whether the last
/// one closed it. A recording let go of passes its calls over (all but
/// its reset and close, and the upload blocks it took).
fn translate(list: This, stream: &[u64], abandoned: &AtomicBool) -> (u64, bool) {
    let (mut calls, mut closed) = (0, false);
    let mut skip = abandoned.load(Acquire);
    #[cfg(feature = "chaser")]
    let profile = crate::cardzones::times();
    for (op, w) in commands(stream) {
        #[cfg(feature = "chaser")]
        let _timer = profile.then(|| OpTimer(op, std::time::Instant::now()));
        calls += 1;
        if calls % 64 == 0 {
            skip = abandoned.load(Acquire);
        }
        if op == UPLOAD {
            // SAFETY: made by `allocate_upload`, named once.
            let Upload { block, place, size, .. } = *unsafe { Box::from_raw(w[0] as *mut Upload) };
            // SAFETY: a list of ours, which this thread translates.
            let back = unsafe { &mut *list.cast_mut().cast::<List>() };
            back.uploads.lock().unwrap_or_else(|e| e.into_inner()).push(block);
            if back.host.is_some() && !skip {
                back.state.lock().unwrap_or_else(|e| e.into_inner()).upload_block(place, size);
            }
            continue;
        }
        if skip && op != CLOSE && op != RESET {
            continue;
        }
        if run_plain(op, list, w) {
            continue;
        }
        let n = w.first().map_or(0, |&n| n as usize);
        match op {
            RESET => {
                // (Only whether there is an allocator is looked at.)
                let allocator: This = std::ptr::NonNull::<u64>::dangling().as_ptr().cast_const().cast();
                super::reset(list, allocator, w[0] as This);
            }
            CLOSE => {
                super::close(list);
                closed = true;
            }
            BARRIER => {
                super::barrier(list, n as u32, at_or(w, 1));
            }
            BARRIER_GROUPS => {
                let carried = w.get(1) == Some(&1);
                if !carried {
                    super::barrier_groups(list, n as u32, std::ptr::null());
                    continue;
                }
                let mut groups: Vec<Group> = Vec::with_capacity(n);
                let mut from = 2 + n;
                for k in 0..n {
                    let head = w[2 + k];
                    let (kind, count) = (head as u32, (head >> 32) as u32);
                    let bytes = group_record_size(kind).unwrap_or(0) * count as usize;
                    groups.push(Group { kind, count, records: at(w, from, bytes) });
                    from += bytes.div_ceil(8);
                }
                super::barrier_groups(list, n as u32, groups.as_ptr().cast());
            }
            VIEWPORTS => state::viewports(list, n as u32, at(w, 1, n)),
            SCISSORS => state::scissors(list, n as u32, at(w, 1, n)),
            BLEND_FACTOR => state::blend_factor(list, at(w, 1, n)),
            HEAPS => state::heaps(list, n as u32, at(w, 1, n)),
            COMPUTE_CONSTANTS => {
                state::compute_constants(list, w[0] as u32, w[1] as u32, at(w, 2, w[1] as usize), (w[0] >> 32) as u32)
            }
            GRAPHICS_CONSTANTS => {
                state::graphics_constants(list, w[0] as u32, w[1] as u32, at(w, 2, w[1] as usize), (w[0] >> 32) as u32)
            }
            TABLE => {
                let (compute, noted, slot) = (w[0] & 1 != 0, w[0] & 2 != 0, (w[0] >> 32) as u32);
                let (handle, layout) = (w[1], noted.then_some(w[2]));
                with_state(list, |_, s| s.set_table_noted(compute, slot, handle, layout));
            }
            ROOT_VIEW => {
                let (compute, slot) = (w[0] & 1 != 0, (w[0] >> 32) as u32);
                let (address, size) = (w[1], w[2]);
                with_state(list, |_, s| s.set_view(compute, slot, address, size));
            }
            INDEX_BUFFER => state::index_buffer(list, at(w, 1, n)),
            VERTEX_BUFFERS => {
                let views = if w[1] != 0 { at_or(w, 2) } else { std::ptr::null() };
                state::vertex_buffers(list, w[0] as u32, (w[0] >> 32) as u32, views);
            }
            TARGETS => {
                let mut handles = [0u64; 8];
                let place = |k: usize| w[3 + k * RECORD..].as_ptr() as u64;
                for (k, h) in handles.iter_mut().enumerate().take(n) {
                    if w[1] >> k & 1 != 0 {
                        *h = place(k);
                    }
                }
                let depth = if w[2] != 0 { place(n) } else { 0 };
                state::targets(list, n as u32, handles.as_ptr(), 0, &depth);
            }
            CLEAR_RTV => {
                super::clear_rtv(list, w[1..].as_ptr() as u64, at_or(w, 1 + RECORD), n as u32, at(w, 1 + RECORD + 2, n));
            }
            CLEAR_DSV => {
                super::clear_dsv(
                    list,
                    w[3..].as_ptr() as u64,
                    w[1] as u32,
                    Word::unword(w[2]),
                    (w[1] >> 32) as u8,
                    n as u32,
                    at(w, 3 + RECORD, n),
                );
            }
            COPY_TEXTURE | COPY_TEXTURE_SNAPSHOT => {
                let step = size_of::<CopyLocation>().div_ceil(8);
                let Some(&flags) = w.get(1) else { continue };
                let boxed = (flags >> 32) as usize;
                let start = if op == COPY_TEXTURE_SNAPSHOT { 3 } else { 2 };
                let end = start + 2 * step + 3 * boxed;
                if boxed > 1 || w.len() < end {
                    continue;
                }
                let snapshot = if op == COPY_TEXTURE_SNAPSHOT {
                    let Some(data) = inline_texture_bytes(&w[end..], w[2]) else { continue };
                    Some(data)
                } else {
                    None
                };
                super::copy_texture_region_snapshot(
                    list,
                    at_or(w, start),
                    w[0] as u32,
                    (w[0] >> 32) as u32,
                    flags as u32,
                    at_or(w, start + step),
                    at(w, start + 2 * step, boxed),
                    snapshot,
                );
            }
            _ => {}
        }
    }
    (calls, closed)
}

/// The table of a list whose calls are written down: that of the others
/// with the methods that record replaced (slots as in [`super::METHODS`]).
pub(super) const fn table(newer: bool) -> [*const (); 160] {
    let mut f = super::list_table(newer);
    let mut i = 0;
    while i < MINE.len() {
        let (slot, method) = MINE[i];
        f[if newer { newer_slot(slot) } else { slot }] = method;
        i += 1;
    }
    if newer {
        f[142] = quad_mask as *const ();
        f[146] = barrier_groups as *const ();
        f[148] = allocate_upload as *const ();
    }
    f
}

const MINE: [(usize, *const ()); 56] = [
    (9, list_close as *const ()),
    (10, list_reset as *const ()),
    (12, draw as *const ()),
    (13, draw_indexed as *const ()),
    (14, dispatch as *const ()),
    (15, copy_buffer_region as *const ()),
    (16, copy_texture_region as *const ()),
    (17, copy_resource as *const ()),
    (19, resolve as *const ()),
    (20, topology as *const ()),
    (21, viewports as *const ()),
    (22, scissors as *const ()),
    (23, blend_factor as *const ()),
    (24, stencil_ref as *const ()),
    (25, set_pipeline as *const ()),
    (26, barrier as *const ()),
    (28, begin_query as *const ()),
    (29, end_query as *const ()),
    (30, resolve_queries as *const ()),
    (32, heaps as *const ()),
    (35, compute_table as *const ()),
    (36, graphics_table as *const ()),
    (37, compute_constant as *const ()),
    (38, graphics_constant as *const ()),
    (39, compute_constants as *const ()),
    (40, graphics_constants as *const ()),
    (41, compute_view as *const ()),
    (42, graphics_view as *const ()),
    (43, compute_srv as *const ()),
    (44, graphics_srv as *const ()),
    (45, compute_uav as *const ()),
    (46, graphics_uav as *const ()),
    (47, index_buffer as *const ()),
    (48, vertex_buffers as *const ()),
    (50, targets as *const ()),
    (51, clear_dsv as *const ()),
    (52, clear_rtv as *const ()),
    (59, execute_indirect as *const ()),
    (60, copy_memory as *const ()),
    (68, depth_bounds as *const ()),
    (69, write32 as *const ()),
    (70, write64 as *const ()),
    (71, wait_value as *const ()),
    (72, wait_value64 as *const ()),
    (78, dispatch_x as *const ()),
    (83, copy_texture_region_x as *const ()),
    (84, copy_resource_x as *const ()),
    (98, dispatch_mesh_x as *const ()),
    (127, dispatch_mesh as *const ()),
    (129, sync_cache as *const ()),
    (130, sync_wait as *const ()),
    (137, list_reset_x as *const ()),
    // (Kept as they are, written here so the table says so: they do not
    // touch the list.)
    (33, super::ignored_state as *const ()),
    (34, super::ignored_state as *const ()),
    (73, super::ignored_state as *const ()),
    (124, super::ignored_state as *const ()),
];

#[cfg(test)]
mod scheduler_tests {
    use super::*;

    #[cfg(feature = "chaser")]
    #[test]
    fn mask_observation_tracks_only_the_current_open_recording() {
        let mut f = Front::default();
        f.begin(0, std::ptr::null());
        f.mask_pipeline = 1;
        f.put(Plain::SET_PIPELINE as u64, &[0]);
        assert_eq!(f.mask_pipeline, 0);
        f.mask_pipeline = 1;
        f.begin(0, std::ptr::null());
        assert_eq!(f.mask_pipeline, 0);
        f.closed = true;
        f.put(Plain::SET_PIPELINE as u64, &[1]);
        assert_eq!(f.mask_pipeline, 0);
    }

    #[test]
    fn only_background_work_obeys_the_opt_in_phase_cap() {
        assert_eq!(background_max_from(Some("2"), false), 0);
        assert_eq!(background_max_from(Some("2"), true), 2);
        let mut ready = VecDeque::from([job(false), job(true), job(false)]);
        ready[2].waiters.store(1, Release);
        assert!(capped_pickup(&mut ready, false, 1, 1).unwrap().required.load(Acquire));
        assert_eq!(capped_pickup(&mut ready, false, 1, 1).unwrap().waiters.load(Acquire), 1);
        assert!(capped_pickup(&mut ready, false, 1, 1).is_none());
        assert!(capped_pickup(&mut ready, true, 1, 1).is_some());
    }

    fn job(required: bool) -> Arc<Recording> {
        let r = Arc::new(Recording::new(0));
        r.required.store(required, Release);
        r
    }

    #[test]
    fn frame_pool_sizing_honours_physical_cores_and_overrides() {
        for (logical, physical, expected, capped) in [
            (6, 6, 2, 2), (8, 4, 2, 2), (8, 8, 3, 3), (10, 5, 5, 5), (12, 6, 6, 6),
            (14, 7, 7, 6), (15, 0, 7, 6), (16, 8, 8, 6), (16, 4, 2, 2), (17, 0, 8, 8),
            (24, 12, 8, 8), (32, 16, 8, 8),
        ] {
            for (cap, count) in [(false, expected), (true, capped)] {
                assert_eq!(threads_for(logical, physical, None, cap), count);
                assert_eq!(threads_for(logical, physical, Some(0), cap), count);
                for n in [1, 7, 8, 12, usize::MAX] {
                    assert_eq!(threads_for(logical, physical, Some(n), cap), n.min(MOST_THREADS));
                }
            }
        }
        assert_eq!(cap_16t(), opt_in_flag(std::env::var("LARP_THIN_CAP_16T").ok().as_deref()));
    }

    #[test]
    fn adaptive_shedding_needs_sustained_backlog_and_recovers_one_slot_at_a_time() {
        for (waiting, age, detiles) in [(4, 0u64, 0), (1, 12, 0), (0, 0, 8)] {
            let shed = AdaptiveShed::default();
            let bus = StreamPressure::default();
            let check = |ms: u64, slots: usize| {
                shed.sample(&bus, age + ms);
                assert_eq!(shed.slots(), slots, "reads={waiting} age={age} detiles={detiles} at {ms}");
            };
            let pressure = |on| {
                bus.publish(if on { waiting } else { 0 }, 0, false);
                bus.detiles.store(if on { detiles } else { 0 }, Release);
            };
            pressure(true);
            check(0, 0);
            check(7, 0);
            pressure(false);
            check(8, 0);
            pressure(true);
            check(9, 0);
            check(16, 0);
            check(17, 1);
            check(40, 1);
            check(41, 2);
            pressure(false);
            check(50, 2);
            check(99, 2);
            pressure(true);
            check(100, 2);
            pressure(false);
            check(101, 2);
            shed.wake_recovered(|| panic!("a short lull cannot free a slot"));
            check(151, 1);
            let mut wakes = 0;
            shed.wake_recovered(|| wakes += 1);
            shed.wake_recovered(|| wakes += 1);
            assert_eq!(wakes, 1);
            check(200, 1);
            check(201, 0);
            shed.wake_recovered(|| wakes += 1);
            assert_eq!(wakes, 2);
            }
    }

    #[test]
    fn adaptive_samples_racing_on_an_aged_read_take_only_one_step() {
        let bus = StreamPressure::default();
        let shed = AdaptiveShed::default();
        bus.publish(1, 1, false);
        shed.sample(&bus, 12);
        shed.sample(&bus, 13);
        assert_eq!(shed.slots(), 0);
        let race = |now, expected| {
            std::thread::scope(|scope| {
                for _ in 0..8 {
                    scope.spawn(|| shed.sample(&bus, now));
                }
            });
            assert_eq!(shed.slots(), expected);
        };
        race(100, 1);
        race(124, 2);
        assert_eq!(shed.steps.each_ref().map(|n| n.load(Relaxed)), [1, 1]);
        bus.publish(0, 0, false);
        shed.sample(&bus, 125);
        race(500, 1);
        race(550, 0);
    }

    #[test]
    fn racing_pressure_samples_start_recovery_from_the_fresh_clock() {
        let bus = StreamPressure::default();
        let shed = AdaptiveShed::default();
        bus.publish(4, 0, false);
        shed.sample(&bus, 0);
        let mut preempted = false;
        shed.sample_with(&bus, || {
            if !std::mem::replace(&mut preempted, true) {
                // Between reading the state and seeing an empty queue, a
                // different sampler withheld a slot and the reads drained.
                shed.sample(&bus, 8);
                bus.publish(0, 0, false);
                2
            } else {
                25
            }
        });
        shed.sample(&bus, 74);
        assert_eq!(shed.slots(), 1);
        shed.sample(&bus, 75);
        assert_eq!(shed.slots(), 0);
    }


    #[test]
    fn early_selection_is_bounded_and_never_steals_from_a_waiter() {
        let q = VecDeque::from_iter((0..10).map(|_| job(false)));
        q[0].queued_words.store(1024, Relaxed);
        q[1].queued_words.store(2000, Relaxed);
        q[2].queued_words.store(2048, Relaxed);
        q[8].queued_words.store(65536, Relaxed);
        assert_eq!(early_pick(&q), Some(2));
        q[3].waiters.store(1, Release);
        assert_eq!(early_pick(&q), None);
        q[3].waiters.store(0, Release);
        q[2].abandoned.store(true, Release);
        assert_eq!(early_pick(&q), None);
        assert_eq!(speculative_limit(0, 8, 2), 6);
        assert_eq!(speculative_limit(4, 8, 2), 4);
        assert_eq!(speculative_limit(0, 1, 2), 1);
    }

    #[test]
    fn promotion_orders_only_pending_work_and_claims_each_recording_once() {
        let [small, big, tie, running, other] = std::array::from_fn(|_| job(false));
        small.handed.store(10, Release);
        small.translated.store(9, Release);
        big.handed.store(5, Release);
        tie.handed.store(7, Release);
        tie.translated.store(2, Release);
        running.handed.store(20, Release);
        let slots = [small.clone(), big.clone(), running.clone(), tie.clone(), big.clone()];
        for by_size in [false, true] {
            let mut pending = slots.clone();
            let queue = Mutex::new(VecDeque::from([other.clone(), tie.clone(), small.clone(), big.clone()]));
            let first = promote_pending(&mut pending, &queue, by_size).unwrap();
            let expected = if by_size { [&big, &tie, &small] } else { [&small, &big, &tie] };
            assert!(Arc::ptr_eq(&first, expected[0]));
            let ready = held(&queue);
            assert_eq!(ready.len(), 3);
            assert!(Arc::ptr_eq(&ready[0], expected[1]));
            assert!(Arc::ptr_eq(&ready[1], expected[2]));
            assert!(Arc::ptr_eq(&ready[2], &other));
        }
    }

    #[test]
    fn submission_waits_for_close_but_external_calls_see_each_chunk() {
        let rec = job(false);
        let mut inner = held(&rec.inner);
        assert!(!inner.needs_wake(true, &rec.waiters));
        rec.waiters.store(1, Release);
        assert!(!inner.needs_wake(false, &rec.waiters));
        assert!(inner.needs_wake(true, &rec.waiters));
        inner.progress_waiters += 1;
        rec.waiters.fetch_add(1, AcqRel);
        assert!(inner.needs_wake(false, &rec.waiters));
        assert!(inner.needs_wake(true, &rec.waiters));
        inner.progress_waiters -= 1;
        rec.waiters.fetch_sub(1, Release);
        assert!(!inner.needs_wake(false, &rec.waiters));
        assert!(inner.needs_wake(true, &rec.waiters));
    }

    #[test]
    fn partial_and_close_waiters_are_notified_before_timeout() {
        let rec = job(false);
        // Exercise the real worker with a CPU-only back list. A live D3D
        // list must be reset before CLOSE, which this fixture never submits.
        let back = Box::into_raw(super::upload_tests::closed_list()) as usize;
        held(&rec.inner).back = back;
        rec.back_ptr.store(back, Release);
        for whole in [false, true] {
            {
                let mut inner = held(&rec.inner);
                inner.scheduled = true;
                inner.chunks.push(if whole { vec![CLOSE] } else { vec![] });
                inner.advance(&rec.handed);
            }
            std::thread::scope(|scope| {
                let (tx, rx) = std::sync::mpsc::channel();
                let r = &rec;
                let waiter = scope.spawn(move || {
                    let mut inner = held(&r.inner);
                    tx.send(()).unwrap();
                    while if whole { !r.done() } else { r.translated.load(Acquire) == 0 } {
                        assert!(r.wait_for_change(inner, whole, std::time::Duration::from_secs(5)));
                        inner = held(&r.inner);
                    }
                });
                rx.recv().unwrap();
                // The worker cannot acquire the lock until registration.
                assert!(rec.run(false).is_none());
                waiter.join().unwrap();
            });
            assert_eq!(rec.done(), whole);
            assert_eq!(rec.waiters.load(Acquire), 0);
            assert_eq!(held(&rec.inner).progress_waiters, 0);
        }
        let back = std::mem::take(&mut held(&rec.inner).back);
        rec.back_ptr.store(0, Release);
        // SAFETY: the scoped workers have joined. Reclaim the test fixture
        // here so the CPU-only list never enters the device recycling pool.
        unsafe { drop(Box::from_raw(back as *mut List)) };
    }

    #[test]
    fn early_priority_is_stable_and_normal_work_stays_fifo() {
        let [a, b, c, d] = [job(false), job(true), job(false), job(true)];
        let mut queue = VecDeque::from([a.clone(), b.clone(), c.clone(), d.clone()]);
        let mut fifo = queue.clone();
        for expected in [&b, &d, &a, &c] {
            assert!(Arc::ptr_eq(&take_ready(&mut queue, true).unwrap(), expected));
        }
        assert!(queue.is_empty());
        for expected in [&a, &b, &c, &d] {
            assert!(Arc::ptr_eq(&take_ready(&mut fifo, false).unwrap(), expected));
        }
    }

    #[test]
    fn handoff_only_exchanges_a_background_job_for_a_required_one() {
        let active = job(false);
        let other = job(false);
        let urgent = job(true);
        let mut queue = VecDeque::from([other.clone()]);
        let mut inner = held(&active.inner);
        inner.scheduled = true;
        inner.chunks.extend([vec![0], vec![11], vec![22]]);
        let first = inner.next_chunk().unwrap();
        inner.finish_chunk(first);
        assert!(inner.has_pending());
        assert!(handoff(&mut queue, &active).is_none());
        queue.push_back(urgent.clone());
        active.waiters.store(1, Release);
        assert!(handoff(&mut queue, &active).is_none());
        active.waiters.store(0, Release);
        active.required.store(true, Release);
        assert!(handoff(&mut queue, &active).is_none());
        active.required.store(false, Release);
        assert!(Arc::ptr_eq(&handoff(&mut queue, &active).unwrap(), &urgent));
        assert_eq!(queue.len(), 2);
        assert!(Arc::ptr_eq(&queue[0], &other));
        assert!(Arc::ptr_eq(&queue[1], &active));
        assert!(inner.scheduled);
        drop(inner);
        let resumed = queue.pop_back().unwrap();
        let mut inner = held(&resumed.inner);
        for value in [11, 22] {
            let next = inner.next_chunk().unwrap();
            assert_eq!(next, [value]);
            inner.finish_chunk(next);
        }
        assert!(!inner.has_pending());
        assert_eq!(inner.take_finished(), [vec![0], vec![11], vec![22]]);
    }

    #[test]
    fn queue_time_counts_only_scheduled_intervals() {
        use std::time::{Duration, Instant};
        let start = Instant::now();
        let mut t = RecordingTrace { queued: Some(start), ..Default::default() };
        t.resume(start + Duration::from_micros(75));
        t.resume(start + Duration::from_micros(100));
        t.started(start + Duration::from_micros(110), true);
        t.chunk(22);
        t.started(start + Duration::from_micros(150), true);
        t.chunk(49);
        t.queued = Some(start + Duration::from_micros(200));
        t.resume(start + Duration::from_micros(250));
        t.started(start + Duration::from_micros(260), false);
        assert_eq!((t.worker_gap_us, t.inline_gap_us), (35, 10));
        assert_eq!((t.queue_us, t.translate_us, t.longest_chunk_us), (125, 71, 49));
    }
}

#[cfg(test)]
mod pool_tests {
    use super::*;

    #[test]
    fn the_pool_keeps_at_most_its_bytes() {
        let mut pool = Pool::new();
        // 1,024 streams grown to the most a stream may be kept at: 48 MiB
        // without the ceiling.
        for _ in 0..1024 {
            pool.keep(&mut Vec::with_capacity(16 * CHUNK));
        }
        assert!(pool.bytes <= POOL_BYTES, "{} bytes kept", pool.bytes);
        assert_eq!(pool.bytes, pool.streams.iter().map(|s| s.capacity() * 8).sum::<usize>());
        // Bigger than a stream is kept at: freed.
        let before = pool.streams.len();
        let mut pool2 = Pool::new();
        pool2.keep(&mut Vec::with_capacity(16 * CHUNK + 1));
        assert!(pool2.streams.is_empty() && pool2.bytes == 0);
        // Taking gives the bytes back, and room for another.
        let mut s = pool.take().expect("a stream kept");
        assert!(s.is_empty());
        assert_eq!(pool.streams.len(), before - 1);
        assert_eq!(pool.bytes, pool.streams.iter().map(|s| s.capacity() * 8).sum::<usize>());
        pool.keep(&mut s);
        assert_eq!(pool.streams.len(), before);
        assert!(pool.bytes <= POOL_BYTES);
    }

    #[test]
    fn only_accepted_streams_transfer_their_storage() {
        let mut pool = Pool::new();
        let mut oversized = vec![7; 16 * CHUNK + 1];
        pool.keep(&mut oversized);
        assert_eq!(oversized.len(), 16 * CHUNK + 1);

        let mut reused = vec![9; CHUNK];
        let storage = reused.as_ptr();
        pool.keep(&mut reused);
        assert_eq!(reused.capacity(), 0);
        let buffer = pool.take().unwrap();
        assert_eq!(buffer.as_ptr(), storage);
        assert!(buffer.is_empty());
        assert_eq!(pool.bytes, 0);
    }

    #[test]
    fn streams_fill_local_slots_before_the_shared_pool_and_skip_oversized_buffers() {
        std::thread::spawn(|| {
            let mut streams = vec![vec![1; 16 * CHUNK + 1], vec![2; CHUNK]];
            let first = streams[1].as_ptr();
            streams.extend((1..TLS_WORDS_MAX).map(|_| vec![3; CHUNK]));
            let shared = Mutex::new(Pool::new());
            let a = vec![4; CHUNK];
            let b = vec![5; 2 * CHUNK];
            let storage = [a.as_ptr(), b.as_ptr()];
            let bytes = (a.capacity() + b.capacity()) * 8;
            streams.extend([a, vec![6; 16 * CHUNK + 1], b]);

            give_back_to(streams, &shared);
            TLS_WORDS.with_borrow(|local| {
                assert_eq!(local.len(), TLS_WORDS_MAX);
                assert_eq!(local[0].as_ptr(), first);
                assert!(local.iter().all(Vec::is_empty));
            });
            let mut pool = shared.into_inner().unwrap();
            assert_eq!(pool.streams.len(), 2);
            assert_eq!(pool.bytes, bytes);
            for ptr in storage.into_iter().rev() {
                let stream = pool.take().unwrap();
                assert!(stream.is_empty());
                assert_eq!(stream.as_ptr(), ptr);
            }
            assert_eq!(pool.bytes, 0);
        })
        .join()
        .unwrap();
    }

    #[test]
    fn streams_of_the_usual_size_are_kept_as_before() {
        let mut pool = Pool::new();
        for _ in 0..2000 {
            pool.keep(&mut Vec::with_capacity(chunk() + 256));
        }
        // The count, not the bytes, is what stops them (5 MiB < 8 MiB).
        assert_eq!(pool.streams.len(), 1024);
        let mut extra = vec![42; CHUNK];
        pool.keep(&mut extra);
        assert_eq!(extra.len(), CHUNK);
        assert!(pool.bytes <= POOL_BYTES);
        while pool.take().is_some() {}
        assert_eq!(pool.bytes, 0);
    }
}

#[cfg(test)]
mod table_tests {
    use super::*;

    /// Methods of the list table that a list written down may keep as they
    /// are: they do not touch the list's host side, or only for PIX (a
    /// front list has no host list, so its markers are logged only).
    fn kept_as_is() -> [*const (); 6] {
        [
            super::super::list_query as *const (),
            super::super::list_release as *const (),
            object::parent_device as *const (),
            super::super::list_type as *const (),
            super::super::ignored_state as *const (),
            super::super::driver_hint as *const (),
        ]
    }

    /// Every method the list table implements is written down by a list
    /// whose calls are written down, or is one of [`kept_as_is`]: a method
    /// added to the table later and not written down would reach the front
    /// list, which has no host list, and its call would be lost.
    #[test]
    fn every_implemented_list_method_is_written_down_or_kept_on_purpose() {
        let missing = object::d3d12_object(object::missing_table::<LIST, 160>());
        let kept = kept_as_is();
        for newer in [false, true] {
            let plain = super::super::list_table(newer);
            let thin = table(newer);
            for slot in 0..160 {
                if plain[slot] == missing[slot] {
                    assert_eq!(thin[slot], missing[slot], "slot {slot} (newer {newer}) is new in the thin table only");
                    continue;
                }
                if kept.contains(&plain[slot]) {
                    continue;
                }
                assert_ne!(
                    thin[slot], plain[slot],
                    "slot {slot} (newer {newer}): implemented by the list table but not written down (thin::MINE)"
                );
            }
        }
    }
}

#[cfg(test)]
mod chunk_tests {
    use super::*;

    #[test]
    fn appending_during_translation_preserves_order_and_word_addresses() {
        let mut inner = Inner::default();
        inner.chunks.push(vec![0]);
        let first = inner.next_chunk().unwrap();
        let words = first.as_ptr();
        for i in 1..=128 {
            inner.chunks.push(vec![i]);
        }
        inner.finish_chunk(first);
        for i in 1..=128 {
            let next = inner.next_chunk().unwrap();
            assert_eq!(next, [i]);
            inner.finish_chunk(next);
        }
        assert!(inner.next_chunk().is_none());
        let slots = inner.chunks.as_ptr();
        let kept = inner.take_finished();
        assert_eq!(kept.as_ptr(), slots);
        assert_eq!(kept.len(), 129);
        assert_eq!(kept[0].as_ptr(), words);
        assert_eq!(kept[128], [128]);
        assert!(inner.chunks.is_empty());
        assert_eq!(inner.finished, 0);
    }

    #[test]
    fn close_recycles_only_the_completed_prefix() {
        let mut inner = Inner::default();
        inner.chunks.extend([vec![1], vec![2], vec![3]]);
        let first = inner.next_chunk().unwrap();
        inner.finish_chunk(first);
        assert_eq!(inner.take_finished(), [vec![1]]);
        let second = inner.next_chunk().unwrap();
        assert_eq!(second, [2]);
        inner.finish_chunk(second);
        inner.chunks.push(vec![4]);
        assert_eq!(inner.take_all(), [vec![3], vec![4], vec![2]]);
    }

    #[test]
    fn drop_skips_the_slot_of_a_lost_chunk() {
        let mut inner = Inner::default();
        inner.chunks.extend([vec![1], vec![2], vec![3]]);
        let first = inner.next_chunk().unwrap();
        inner.finish_chunk(first);
        drop(inner.next_chunk().unwrap());
        assert_eq!(inner.take_all(), [vec![3], vec![1]]);
    }

    #[test]
    fn hand_over_counts_nonempty_chunks_across_a_pause() {
        let mut front = Front::default();
        front.begin(0, std::ptr::null());
        let recording = front.recording.clone().unwrap();
        // Reserve the job here so no global worker races either drain.
        held(&recording.inner).scheduled = true;
        let words = front.words.as_ptr();
        front.hand_over();
        front.hand_over();
        assert_eq!(recording.handed.load(Acquire), 1);
        assert!(recording.run(true).is_none());
        assert_eq!(recording.translated.load(Acquire), 1);
        assert!(!recording.done());
        {
            let mut inner = held(&recording.inner);
            assert!(!inner.scheduled && !inner.has_pending());
            assert_eq!(inner.finished, 1);
            assert_eq!(inner.chunks[0].as_ptr(), words);
            assert_eq!(inner.chunks[0][0] & 0xffff, RESET);
            inner.scheduled = true;
        }
        front.close();
        front.close();
        assert_eq!(recording.handed.load(Acquire), 2);
        assert_eq!(recording.translated.load(Acquire), 1);
        assert!(recording.run(false).is_none());
        assert_eq!(recording.translated.load(Acquire), 2);
        assert!(recording.done());
        let inner = held(&recording.inner);
        assert!(inner.closed && !inner.scheduled);
        assert!(inner.chunks.is_empty());
        assert_eq!(inner.finished, 0);
    }
}

#[cfg(test)]
mod table_lock_tests {
    use super::*;

    /// No lock of table `i` is held for writing.
    fn free(i: usize) -> bool {
        LOCKS[i][..lanes()].iter().all(|s| s.0.try_read().is_ok())
    }

    #[test]
    fn a_rewrite_covers_the_inline_lane_and_every_worker_until_drop() {
        const TABLE: usize = 23;
        let rewrite = Rewriting::begin();
        table_writing(TABLE as u32);
        table_writing(TABLE as u32);
        assert_eq!(HELD.with_borrow(Vec::len), lanes());
        for shard in &LOCKS[TABLE][..lanes()] {
            assert!(matches!(shard.0.try_read(), Err(std::sync::TryLockError::WouldBlock)));
        }
        drop(rewrite);
        assert!(free(TABLE));
        assert!(HELD.with_borrow(Vec::is_empty));
    }

    #[test]
    fn a_rewrite_keeps_draws_from_the_tables_it_writes_and_no_others() {
        // Outside a rewrite nothing is taken.
        table_writing(6);
        assert!(free(6));
        let rewrite = Rewriting::begin();
        assert!(free(6) && free(9));
        table_writing(6);
        table_writing(6);
        assert!(!free(6) && free(9));
        // A second table of the same rewrite (a block's setter binding another).
        table_writing(9);
        assert!(!free(6) && !free(9));
        drop(rewrite);
        assert!(free(6) && free(9) && !rewriting());
    }
}

#[cfg(test)]
mod upload_tests {
    use super::super::*;

    pub(super) fn closed_list() -> Box<List> {
        let mut list = Box::new(List {
            object: Object::new(&NEWER_LIST_FUNCTIONS),
            kind: 0,
            put: [0; 5],
            reserved: [0; 64],
            graphics_root_headers: [0; 128],
            compute_root_headers: [0; 128],
            pipeline_shadow: [0; 8],
            newer: [0; 256],
            uploads: Default::default(),
            host: None,
            state: Default::default(),
            earlier: Vec::new(),
            gate: Vec::new(),
            taken: std::sync::atomic::AtomicBool::new(false),
            worked: std::sync::atomic::AtomicBool::new(false),
            syncs: std::sync::atomic::AtomicU32::new(0),
            thin: thin::Front::default(),
        });
        list.thin.closed = true;
        list
    }

    /// A list closed (or never recorded) still gets a block, aligned and
    /// kept until its next reset, as without the deferral: the title reads
    /// through the pointer it is given.
    #[test]
    fn a_closed_list_still_gets_an_upload_block() {
        let mut list = closed_list();
        let this: This = (&raw mut *list).cast_const().cast();
        let place = super::allocate_upload(this, 100, 256);
        assert!(!place.is_null());
        assert_eq!(place as usize % 256, 0);
        // SAFETY: 100 bytes were handed out.
        unsafe { std::ptr::write_bytes(place, 0xab, 100) };
        assert_eq!(list.thin.unrecorded.len(), 1);
        assert!(list.thin.words.is_empty(), "nothing is written down on a closed list");
    }

    #[test]
    fn reset_and_drop_release_only_unhanded_uploads() {
        use super::{Front, Upload, UPLOAD, RESET};
        use std::sync::Arc;

        let owners = Arc::new(());
        let record = |front: &mut Front| {
            let upload = Box::new(Upload {
                block: vec![0; 64],
                place: 0,
                size: 64,
                _lifetime: Some(owners.clone()),
            });
            front.put(UPLOAD, &[Box::into_raw(upload) as u64]);
        };
        let mut front = Front::default();
        front.begin(0, std::ptr::null());
        record(&mut front);
        // A payload can look like an upload header. Only visit command boundaries.
        front.put(RESET, &[UPLOAD | (1 << 16), 0]);
        record(&mut front);
        assert_eq!(Arc::strong_count(&owners), 3);
        front.begin(0, std::ptr::null());
        assert_eq!(Arc::strong_count(&owners), 1);
        record(&mut front);
        drop(front);
        assert_eq!(Arc::strong_count(&owners), 1);
    }

    #[test]
    fn a_worker_still_owns_uploads_after_the_front_is_dropped() {
        let mut list = closed_list();
        list.thin.begin(0, std::ptr::null());
        let recording = list.thin.recording.clone().unwrap();
        super::held(&recording.inner).scheduled = true;
        let this: This = (&raw mut *list).cast_const().cast();
        let place = super::allocate_upload(this, 64, 16);
        assert!(!place.is_null());
        list.thin.hand_over();
        drop(list);
        // No worker was scheduled. Only this drain can take the upload.
        assert!(recording.run(false).is_none());
        assert_eq!(recording.translated.load(std::sync::atomic::Ordering::Acquire), 1);
        let back = recording.back();
        assert!(!back.is_null());
        // SAFETY: recording owns the back list and the only drain has returned.
        let back = unsafe { &*back.cast::<List>() };
        let blocks = super::held(&back.uploads);
        assert!(blocks.iter().any(|block| {
            let range = block.as_ptr_range();
            range.contains(&place.cast_const()) && range.end as usize - place as usize >= 64
        }));
    }

    #[test]
    fn retain_set_survives_collisions_overflow_and_reset() {
        let mut set = super::Retained::default();
        for count in [1, 32, 33, 64, 800, 33] {
            for i in 1..=count {
                assert!(set.insert(i * 4096));
            }
            for i in (1..=count).rev() {
                assert!(!set.insert(i * 4096));
            }
            set.clear();
        }
    }

    #[test]
    fn deferred_recording_pins_com_objects_until_drop() {
        use std::sync::atomic::{AtomicBool, Ordering};
        #[repr(C)]
        struct Dummy {
            object: Object,
            dropped: *const AtomicBool,
        }
        impl Drop for Dummy {
            fn drop(&mut self) {
                unsafe { (*self.dropped).store(true, Ordering::SeqCst) };
            }
        }
        extern "system" fn dummy_release(this: This) -> u32 {
            object::release_boxed::<Dummy>(this)
        }
        static DUMMY_TABLE: Table<8> = {
            let mut f = object::missing_table::<{ object::PIPELINE }, 8>();
            f[2] = dummy_release as *const ();
            Table(f)
        };

        let dropped = AtomicBool::new(false);
        let dummy = Box::into_raw(Box::new(Dummy {
            object: Object::new(&DUMMY_TABLE),
            dropped: &dropped,
        }))
        .cast_const()
        .cast::<Object>();
        object::add_ref(dummy); // title's initial ref = 1

        let mut list = closed_list();
        let this: This = (&raw mut *list).cast_const().cast();
        // Closed list must not retain.
        list.thin.retain(dummy);
        assert!(list.thin.refs.is_empty());

        // Begin a recording and bind `dummy` as pipeline.
        list.thin.begin(0, dummy);
        // Repeated consecutive bind is deduplicated (still 1 retained ref).
        super::set_pipeline(this, dummy);
        assert_eq!(list.thin.refs.len(), 1);

        // Interleaving another COM object cannot acquire a second pin.
        let other_dropped = AtomicBool::new(false);
        let other = Box::into_raw(Box::new(Dummy {
            object: Object::new(&DUMMY_TABLE), dropped: &other_dropped,
        })).cast_const().cast::<Object>();
        object::add_ref(other);
        list.thin.retain(other);
        list.thin.retain(dummy);
        assert_eq!(list.thin.refs.len(), 2);
        assert_eq!(dummy_release(other), 1);

        // Simulate title releasing its own reference while the deferred recording is still live!
        assert_eq!(dummy_release(dummy), 1);
        assert!(!dropped.load(Ordering::SeqCst), "recording must keep COM object alive");

        // Leaving/dropping the recording must release the pinned ref and free `Dummy`.
        list.thin.leave();
        assert!(other_dropped.load(Ordering::SeqCst));
        assert!(dropped.load(Ordering::SeqCst), "pinned COM object must be released when recording ends");
    }
}
