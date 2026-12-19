//! Short-lived working set for ordinary zlib requests. Changing the camera can
//! repeatedly request the same compressed blocks, even when the file data is
//! already in the OS cache. BCPack uses the separate persistent store.
use super::{HRESULT, MEMORY_SOURCE, Request, ZLIB};
use std::collections::{HashMap, VecDeque};
use std::sync::atomic::{AtomicU64, Ordering::Relaxed};
use std::sync::{Arc, Mutex, OnceLock};

const SHARDS: usize = 16;
const MIB: usize = 1 << 20;
const MAX_ENTRIES: usize = 4096;
// At most one extra allocation per shard (4 MiB total). A/B switch for
// the local profile, independent of the decoded cache's entry budget.
const MAX_SPARE: usize = 256 * 1024;

// Keep a bounded history instead of retaining the contents of every block
// crossed during a camera pan. Collisions only affect admission. A cache
// hit always requires the complete source identity and destination size.
#[derive(Default)]
struct Admission {
    tags: Vec<u32>,
}

impl Admission {
    fn repeated(&mut self, key: &Key) -> bool {
        use std::hash::{DefaultHasher, Hash, Hasher};
        const SLOTS: usize = 4096;
        if self.tags.is_empty() {
            if self.tags.try_reserve_exact(SLOTS).is_err() {
                return false;
            }
            self.tags.resize(SLOTS, 0);
        }
        let mut hash = DefaultHasher::new();
        key.hash(&mut hash);
        let bits = hash.finish();
        let tag = ((bits >> 32) as u32).max(1);
        std::mem::replace(&mut self.tags[bits as usize % SLOTS], tag) == tag
    }
}

fn recycle() -> bool {
    static ON: OnceLock<bool> = OnceLock::new();
    *ON.get_or_init(|| std::env::var("CHASER_ZLIB_RECYCLE").as_deref() == Ok("1"))
}

#[derive(Clone, Copy, Debug, PartialEq, Eq, Hash)]
enum Source {
    File {
        generation: u64,
        offset: u64,
        bytes: u32,
    },
    Memory([u8; 32]),
}

#[derive(Clone, Copy, Debug, PartialEq, Eq, Hash)]
struct Key {
    source: Source,
    size: u32,
}

#[derive(Default)]
struct Shard {
    admission: Admission,
    used: usize,
    order: VecDeque<Key>,
    data: HashMap<Key, (Arc<Vec<u8>>, bool)>,
    spare: Option<Vec<u8>>,
}

impl Shard {
    fn get(&mut self, key: &Key) -> Option<Arc<Vec<u8>>> {
        let (value, used) = self.data.get_mut(key)?;
        *used = true;
        Some(value.clone())
    }

    fn take_spare(&mut self, size: usize) -> Option<Vec<u8>> {
        if self.spare.as_ref()?.capacity() == size {
            self.spare.take()
        } else {
            None
        }
    }

    // Second chance for frequently zoomed assets. A scan of unrelated world
    // data should evict cold entries first. One order entry per live key.
    #[cfg(test)]
    fn insert(&mut self, key: Key, value: Arc<Vec<u8>>, budget: usize, reuse: bool) {
        self.insert_retiring(key, value, budget, reuse, &mut Vec::new());
    }

    fn insert_retiring(&mut self, key: Key, value: Arc<Vec<u8>>, budget: usize, reuse: bool, retired: &mut Vec<Arc<Vec<u8>>>) {
        let cost = value.capacity();
        if cost > budget || self.data.contains_key(&key) {
            return;
        }
        while self.used + cost > budget || self.order.len() >= MAX_ENTRIES {
            let Some(old) = self.order.pop_front() else {
                return;
            };
            if let Some((_, referenced)) = self.data.get_mut(&old)
                && std::mem::take(referenced)
            {
                self.order.push_back(old);
                continue;
            }
            if let Some((old, _)) = self.data.remove(&old) {
                self.used -= old.capacity();
                if reuse && old.capacity() <= MAX_SPARE && Arc::strong_count(&old) == 1 {
                    // Once removed, the only other owners can be readers.
                    if let Ok(buf) = Arc::try_unwrap(old) {
                        self.spare = Some(buf);
                    }
                } else if retired.len() < retired.capacity() {
                    // An allocation failure falls back to dropping here.
                    retired.push(old);
                }
            }
        }
        self.order.push_back(key);
        self.used += cost;
        self.data.insert(key, (value, false));
    }
}

thread_local! {
    static RETIRED: std::cell::RefCell<Vec<Arc<Vec<u8>>>> = const { std::cell::RefCell::new(Vec::new()) };
}

fn reserve_output(
    data: &mut Vec<u8>,
    size: usize,
    mut reserve: impl FnMut(&mut Vec<u8>, usize) -> Result<(), std::collections::TryReserveError>,
    release: impl FnOnce(),
) -> Result<(), HRESULT> {
    let extra = size.saturating_sub(data.len());
    if reserve(data, extra).is_err() {
        release();
        reserve(data, extra).map_err(|_| super::E_OUTOFMEMORY)?;
    }
    Ok(())
}

fn budget_mb(ram: Option<u64>) -> usize {
    match ram {
        Some(48..) => 768,
        Some(24..) => 512,
        Some(15..) => 192,
        _ => 0,
    }
}

fn budget() -> (usize, bool) {
    static POLICY: OnceLock<(usize, bool)> = OnceLock::new();
    *POLICY.get_or_init(|| {
        let repeated = cfg!(feature = "chaser") && std::env::var("CHASER_ZLIB_REPEAT").as_deref() == Ok("1");
        let mb = std::env::var("LARP_INFLATE_CACHE_MB")
            .ok()
            .and_then(|s| s.parse::<usize>().ok())
            .unwrap_or_else(|| budget_mb(super::total_ram_gib()))
            .min(2048);
        let mb = if repeated { mb.min(128) } else { mb };
        tracing::info!(mb, repeated, "dstorage: decoded zlib working set");
        (mb * MIB / SHARDS, repeated)
    })
}

static CACHE: OnceLock<[Mutex<Shard>; SHARDS]> = OnceLock::new();

fn release_shard(bucket: &Mutex<Shard>) {
    // Drop cache ownership outside the lock. A reader still holds its own Arc.
    let old = std::mem::take(&mut *bucket.lock().unwrap_or_else(|e| e.into_inner()));
    drop(old);
}

pub(super) fn release_decoded() {
    if let Some(shards) = CACHE.get() {
        for bucket in shards {
            release_shard(bucket);
        }
    }
}

fn shard(key: &Key) -> &'static Mutex<Shard> {
    let shards = CACHE.get_or_init(|| std::array::from_fn(|_| Mutex::default()));
    let seed = match key.source {
        Source::File {
            generation, offset, ..
        } => offset ^ generation.wrapping_mul(0x9e3779b97f4a7c15),
        Source::Memory(bytes) => u64::from_le_bytes(bytes[..8].try_into().unwrap()),
    };
    &shards[(seed.wrapping_mul(0x9e3779b97f4a7c15) >> 60) as usize]
}

fn count(hit: bool, size: usize, memory: bool, recycled: bool) {
    static REPORT: OnceLock<bool> = OnceLock::new();
    if !*REPORT.get_or_init(|| std::env::var("LARP_INFLATE_STATS").as_deref() == Ok("1")) {
        return;
    }
    static REQUESTS: AtomicU64 = AtomicU64::new(0);
    static MEMORY: AtomicU64 = AtomicU64::new(0);
    static HITS: AtomicU64 = AtomicU64::new(0);
    static BYTES: AtomicU64 = AtomicU64::new(0);
    static RECYCLED: AtomicU64 = AtomicU64::new(0);
    static SAVED: AtomicU64 = AtomicU64::new(0);
    if recycled {
        RECYCLED.fetch_add(1, Relaxed);
        SAVED.fetch_add(size as u64, Relaxed);
    }
    if hit {
        HITS.fetch_add(1, Relaxed);
        BYTES.fetch_add(size as u64, Relaxed);
    }
    if memory {
        MEMORY.fetch_add(1, Relaxed);
    }
    let requests = REQUESTS.fetch_add(1, Relaxed) + 1;
    if requests % 1024 == 0 {
        // Diagnostic only. Do not hold a shard across another lock or
        // queue a worker behind a decoder just to report cache occupancy.
        let retained = CACHE.get().and_then(|shards| {
            shards.iter().try_fold(0usize, |total, shard| Some(total + shard.try_lock().ok()?.used))
        });
        tracing::info!(
            requests,
            retained_kib = retained.map(|bytes| bytes >> 10),
            memory = MEMORY.load(Relaxed),
            hits = HITS.load(Relaxed),
            reused_mb = BYTES.load(Relaxed) >> 20,
            recycled = RECYCLED.load(Relaxed),
            recycled_mb = SAVED.load(Relaxed) >> 20,
            "dstorage: zlib reuse"
        );
    }
}

/// File reads are stable for the life of the open, read-only, FILE_SHARE_READ
/// handle. A new open always receives a fresh generation, even at the same
/// path and object address. Memory sources can be overwritten between reads.
pub(super) fn serve(request: &Request) -> Option<Result<Arc<Vec<u8>>, HRESULT>> {
    let (limit, repeated) = budget();
    serve_with_policy(request, limit, repeated)
}

#[cfg(test)]
fn serve_with_limit(request: &Request, limit: usize) -> Option<Result<Arc<Vec<u8>>, HRESULT>> {
    serve_with_policy(request, limit, false)
}

fn serve_with_policy(request: &Request, limit: usize, repeated: bool) -> Option<Result<Arc<Vec<u8>>, HRESULT>> {
    if request.options != ZLIB && request.options != (ZLIB | MEMORY_SOURCE) {
        return None;
    }
    let size = request.destination_size;
    if !(4096..=4 * 1024 * 1024).contains(&size)
        || size as usize > limit
        || request.source_size == 0
        || request.source.is_null()
    {
        return None;
    }
    let memory = request.options & MEMORY_SOURCE != 0;
    let source = if memory {
        // SAFETY: request validation and lifetime are the same as read_source.
        let bytes = unsafe {
            std::slice::from_raw_parts(request.source.cast::<u8>(), request.source_size as usize)
        };
        Source::Memory(*blake3::hash(bytes).as_bytes())
    } else {
        // SAFETY: file reference is held by this worker until completion.
        let file = unsafe { &*request.source.cast::<super::Instance<super::File>>() };
        Source::File {
            generation: file.state.generation,
            offset: request.offset,
            bytes: request.source_size,
        }
    };
    let key = Key { source, size };
    let bucket = shard(&key);
    let reuse = recycle();
    let (hit, spare, keep) = {
        let mut shard = bucket.lock().unwrap_or_else(|e| e.into_inner());
        let hit = shard.get(&key);
        let spare = if reuse && hit.is_none() { shard.take_spare(size as usize) } else { None };
        let keep = !repeated || hit.is_some() || shard.admission.repeated(&key);
        (hit, spare, keep)
    };
    count(hit.is_some(), size as usize, memory, spare.is_some());
    if let Some(data) = hit {
        return Some(Ok(data));
    }
    // No lock held during I/O, decoding or copying to the title. Cache only
    // successful results, and never remember uninitialised destination tails.
    Some((|| {
        let compressed = super::unpacked_source(request, 0)?;
        // A successful inflate replaces every byte of its returned prefix.
        // Resize outside the lock and expose only that prefix, even on a
        // short decode. On failure the entire buffer is discarded.
        let mut data = spare.unwrap_or_default();
        reserve_output(&mut data, size as usize, Vec::try_reserve_exact, release_decoded)
            .map_err(|hr| super::fail(request, hr, "allocating zlib output"))?;
        data.resize(size as usize, 0);
        let n = super::inflate(&compressed, &mut data)
            .map_err(|hr| super::fail(request, hr, "zlib"))?;
        data.truncate(n);

        let decoded = Arc::new(data);
        if !keep {
            // Return the same decoded prefix to the destination writer. Its
            // last reader releases the allocation without a cache reference.
            return Ok(decoded);
        }
        RETIRED.with_borrow_mut(|retired| {
            let _ = retired.try_reserve_exact(MAX_ENTRIES);
            bucket.lock().unwrap_or_else(|e| e.into_inner())
                .insert_retiring(key, decoded.clone(), limit, reuse, retired);
            retired.clear();
        });
        Ok(decoded)
    })())
}

#[cfg(test)]
mod tests {
    use super::*;
    fn key(i: u64) -> Key {
        Key {
            source: Source::File {
                generation: i,
                offset: 0,
                bytes: 4,
            },
            size: 8,
        }
    }
    #[test]
    fn eviction_releases_buffers_after_unlock_and_retry_is_bounded() {
        let bucket = Mutex::new(Shard::default());
        let data = Arc::new(vec![1; 8]);
        let weak = Arc::downgrade(&data);
        let mut retired = Vec::with_capacity(2);
        {
            let mut shard = bucket.lock().unwrap();
            shard.insert(key(1), data, 8, false);
            shard.insert_retiring(key(2), Arc::new(vec![2; 8]), 8, false, &mut retired);
            assert!(weak.upgrade().is_some());
        }
        retired.clear();
        assert!(weak.upgrade().is_none());

        for fail in [false, true] {
            let mut tries = 0;
            let mut releases = 0;
            let result = reserve_output(&mut Vec::new(), 8, |buf, n| {
                tries += 1;
                buf.try_reserve_exact(if tries == 1 || fail { usize::MAX } else { n })
            }, || releases += 1);
            assert_eq!(result.is_err(), fail);
            assert_eq!((tries, releases), (2, 1));
        }
    }

    #[test]
    fn pressure_release_leaves_readers_alive_and_resets_the_clock() {
        let mut shard = Shard::default();
        shard.insert(key(1), Arc::new(vec![7; 8]), 16, true);
        let held = shard.get(&key(1)).unwrap();
        shard.spare = Some(vec![1; 8]);
        let bucket = Mutex::new(shard);
        release_shard(&bucket);
        assert_eq!(&**held, &[7; 8]);
        assert_eq!(Arc::strong_count(&held), 1);
        let mut empty = bucket.into_inner().unwrap();
        assert!(empty.data.is_empty() && empty.order.is_empty() && empty.spare.is_none());
        assert_eq!(empty.used, 0);
        empty.insert(key(1), Arc::new(vec![9; 8]), 16, true);
        assert_eq!(&**empty.get(&key(1)).unwrap(), &[9; 8]);
    }

    #[test]
    fn clock_keeps_hot_entries_and_active_copies_survive_eviction() {
        let mut cache = Shard::default();
        for i in 0..2 {
            cache.insert(key(i), Arc::new(vec![i as u8; 8]), 16, true);
        }
        let hold = cache.get(&key(0)).unwrap();
        cache.insert(key(2), Arc::new(vec![2; 8]), 16, true);
        assert!(cache.get(&key(1)).is_none());
        assert!(cache.get(&key(0)).is_some());
        for i in 3..9 {
            cache.insert(key(i), Arc::new(vec![i as u8; 8]), 16, true);
        }
        assert_eq!(hold.as_slice(), &[0; 8]);
        assert_eq!(cache.used, 16);
    }
    #[test]
    fn concurrent_misses_cannot_double_charge_or_override_a_value() {
        let mut cache = Shard::default();
        for _ in 0..4 {
            cache.insert(key(1), Arc::new(vec![3; 8]), 8, false);
        }
        assert_eq!((cache.used, cache.order.len()), (8, 1));
        assert!(cache.get(&key(2)).is_none());
        assert!(cache.get(&Key { size: 7, ..key(1) }).is_none());
        cache.insert(key(3), Arc::new(vec![0; 9]), 8, false);
        assert!(cache.get(&key(1)).is_some());
        assert_eq!(budget_mb(Some(8)), 0);
    }

    #[test]
    fn recycling_requires_unique_ownership_and_exact_capacity() {
        let mut cache = Shard::default();
        let held = Arc::new(vec![7; 8]);
        cache.insert(key(1), held.clone(), 8, true);
        let next = Arc::new(vec![3; 8]);
        let ptr = next.as_ptr();
        cache.insert(key(2), next, 8, true);
        assert!(cache.take_spare(8).is_none());
        cache.insert(key(3), Arc::new(vec![4; 8]), 8, true);
        assert!(cache.take_spare(4).is_none());
        let mut spare = cache.take_spare(8).unwrap();
        assert_eq!(spare.as_ptr(), ptr);
        spare.fill(9);
        assert_eq!(held.as_slice(), &[7; 8]);
        assert!(cache.take_spare(8).is_none());
        assert_eq!(cache.used, 8);
        cache.insert(key(4), Arc::new(vec![5; 8]), 8, false);
        assert!(cache.spare.is_none());
        cache.insert(key(5), Arc::new(vec![6; MAX_SPARE + 1]), MAX_SPARE + 1, false);
        cache.insert(key(6), Arc::new(vec![7; 8]), 8, true);
        assert!(cache.spare.is_none());
    }

    #[test]
    fn repeated_decode_matches_bytes_and_never_reuses_a_mutated_memory_source() {
        // Two equal-size compressed streams at the same address, shorter than
        // the destination. A cache hit must not change either written length.
        let mut src: [u8; 28] = [
            120, 156, 237, 193, 1, 13, 0, 0, 0, 194, 160, 108, 239, 95, 202, 30, 14, 40, 0, 0, 0,
            160, 115, 3, 255, 173, 16, 61,
        ];
        let mut req = Request {
            options: ZLIB | MEMORY_SOURCE,
            source: src.as_ptr().cast(),
            offset: 0,
            source_size: src.len() as u32,
            destination_size: 8192,
            intermediate_size: 0,
            destination: std::ptr::null_mut(),
            _page_offset: 0,
            tag: 0,
            name: std::ptr::null(),
        };
        assert!(serve_with_limit(&req, 0).is_none());
        let bucket = shard(&Key {
            source: Source::Memory(*blake3::hash(&src).as_bytes()),
            size: req.destination_size,
        });
        if recycle() {
            bucket.lock().unwrap().spare = Some(vec![0xcc; 8192]);
        }
        let first = serve_with_limit(&req, MIB).unwrap().unwrap();
        if recycle() {
            assert!(bucket.lock().unwrap().spare.is_none());
        }
        let again = serve_with_limit(&req, MIB).unwrap().unwrap();
        assert!(Arc::ptr_eq(&first, &again));
        assert_eq!(first.as_slice(), &[0x41; 4096]);
        src.copy_from_slice(&[
            120, 156, 237, 193, 1, 13, 0, 0, 0, 194, 160, 110, 239, 31, 202, 30, 14, 40, 0, 0, 0,
            160, 115, 3, 15, 60, 32, 61,
        ]);
        req.source = src.as_ptr().cast();
        let changed = serve_with_policy(&req, MIB, true).unwrap().unwrap();
        assert_eq!(changed.as_slice(), &[0x42; 4096]);
        assert_eq!(Arc::strong_count(&changed), 1);
        let twice = serve_with_policy(&req, MIB, true).unwrap().unwrap();
        let third = serve_with_policy(&req, MIB, true).unwrap().unwrap();
        assert_eq!(changed, twice);
        assert!(!Arc::ptr_eq(&changed, &twice));
        assert!(Arc::ptr_eq(&twice, &third));
        assert!(serve_with_policy(&req, 0, true).is_none());
        req.options |= super::super::BCPACK;
        assert!(serve_with_limit(&req, MIB).is_none());
    }

    #[test]
    fn scan_history_is_bounded_and_only_admits_repeats() {
        let mut history = Admission::default();
        let first = key(1);
        assert!(!history.repeated(&first));
        assert!(!history.repeated(&key(2)));
        assert!(history.repeated(&first));
        for i in 3..100_000 {
            history.repeated(&key(i));
        }
        assert_eq!(history.tags.len(), 4096);
        let mut fresh = Shard::default();
        assert!(!fresh.admission.repeated(&first));
        assert!(fresh.data.is_empty());
    }

    #[test]
    fn source_ranges_and_output_limits_distinguish_entries() {
        let original = key(1);
        let mut other = original;
        if let Source::File { ref mut offset, .. } = other.source {
            *offset = 65536;
        }
        assert_ne!(original, other);
        if let Source::File {
            ref mut offset,
            ref mut bytes,
            ..
        } = other.source
        {
            *offset = 0;
            *bytes += 1;
        }
        assert_ne!(original, other);
        assert_ne!(original, key(2));
    }
}
