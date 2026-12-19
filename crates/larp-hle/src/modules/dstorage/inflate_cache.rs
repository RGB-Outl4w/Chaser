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
        let n = super::inflate_request(request, &compressed, &mut data)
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

const MAX_RECORD_BYTES: usize = 4 * MIB;

// A second buffered read can see the same bad file-cache page. Reopen the
// same file object for direct I/O only after a failed decode.
#[cold]
fn reopen_uncached(file: &std::fs::File) -> Option<std::fs::File> {
    use std::os::windows::io::{AsRawHandle, FromRawHandle};
    use windows_sys::Win32::Foundation::{GENERIC_READ, INVALID_HANDLE_VALUE};
    use windows_sys::Win32::Storage::FileSystem::{FILE_FLAG_NO_BUFFERING, FILE_SHARE_READ, ReOpenFile};

    // SAFETY: the request keeps the original handle live throughout the retry.
    let handle = unsafe {
        ReOpenFile(file.as_raw_handle(), GENERIC_READ, FILE_SHARE_READ, FILE_FLAG_NO_BUFFERING)
    };
    if handle.is_null() || handle == INVALID_HANDLE_VALUE {
        return None;
    }
    // SAFETY: ReOpenFile returned a new handle owned exclusively by this File.
    Some(unsafe { std::fs::File::from_raw_handle(handle) })
}

// Align the offset, transfer length and buffer for 512-byte and 4 KiB
// sectors. Volumes that reject this alignment take the buffered fallback.
#[cold]
fn read_aligned(reader: &std::fs::File, out: &mut [u8], offset: u64) -> Option<()> {
    use std::os::windows::fs::FileExt;

    const ALIGN: usize = 4096;
    if out.is_empty() || out.len() > MAX_RECORD_BYTES {
        return None;
    }
    let skip = (offset % ALIGN as u64) as usize;
    let start = offset - skip as u64;
    let end = skip.checked_add(out.len())?;
    let span = end.checked_next_multiple_of(ALIGN)?;
    if start.checked_add(span as u64)? > i64::MAX as u64 {
        return None;
    }

    let size = span.checked_add(ALIGN - 1)?;
    let mut bytes = Vec::<u8>::new();
    bytes.try_reserve_exact(size).ok()?;
    bytes.resize(size, 0);
    let pad = bytes.as_ptr().align_offset(ALIGN);
    let aligned = bytes.get_mut(pad..pad.checked_add(span)?)?;
    // EOF may cut off padding, but never publish a partial record.
    if reader.seek_read(aligned, start).ok()? < end {
        return None;
    }
    out.copy_from_slice(&aligned[skip..end]);
    Some(())
}

#[cold]
fn read_retry(file: &std::fs::File, out: &mut [u8], offset: u64) -> Result<(), (usize, HRESULT)> {
    if let Some(reader) = reopen_uncached(file)
        && read_aligned(&reader, out, offset).is_some()
    {
        return Ok(());
    }
    {
        use std::os::windows::fs::FileExt;
        let mut done = 0;
        super::read_parts(out, offset, |buf, at| {
            let n = file.seek_read(buf, at)?;
            done += n;
            Ok(n)
        }, release_decoded).map_err(|hr| (done, hr))
    }
}

/// Failed plain file reads only. Never extend a borrowed memory span.
#[cold]
pub(super) fn recover(request: &Request, source: &[u8], out: &mut [u8]) -> Result<usize, &'static str> {
    if request.options != ZLIB {
        return Err("no archive retry for a memory source");
    }
    let file = request.file_source().ok_or("no file for archive retry")?;
    // SAFETY: queued file requests keep the original file alive until completion.
    let entry = unsafe { &(*file).state };
    retry_archive(
        source,
        out,
        entry.id.as_ref().filter(|id| id.is_rpf()).map(|_| "archive.rpf"),
        request.offset,
        entry.length.or_else(|| entry.file.metadata().ok().map(|m| m.len())),
        |buf, at| read_retry(&entry.file, buf, at),
    )
}

// A trailer read or size check can fail after the first decode error.
// Only a terminal decoder error can diagnose the record's contents.
#[derive(Debug, PartialEq, Eq)]
enum RetryError {
    Decode(&'static str),
    Other(&'static str),
}

impl From<&'static str> for RetryError {
    fn from(why: &'static str) -> Self {
        Self::Other(why)
    }
}

impl RetryError {
    fn reason(&self) -> &'static str {
        match *self {
            Self::Decode(why) | Self::Other(why) => why,
        }
    }
}

fn finish_record(source: &mut Vec<u8>, out: &mut [u8], tail: &[u8]) -> Result<usize, RetryError> {
    let tail = &tail[..tail.len().min(4)];
    if source.len() > MAX_RECORD_BYTES - tail.len() {
        return Err(RetryError::Other("record size outside archive retry limits"));
    }
    // A normal Vec growth here can double the buffer for just four bytes.
    source.try_reserve_exact(tail.len()).map_err(|_| "no memory for retry")?;
    source.extend_from_slice(tail);
    let n = super::inflate_zlib(source, out).map_err(|_| RetryError::Decode("invalid zlib stream"))?;
    if n != out.len() {
        return Err(RetryError::Other("completed record did not fill destination"));
    }
    Ok(n)
}

// #820: distinguish transient reads from a reproducibly invalid stream.
// Bypass the pool of reopened handles. Only a complete, checksum-verified
// zlib stream can turn a failed request into a successful one.
#[cold]
fn retry_archive(
    source: &[u8],
    output: &mut [u8],
    archive: Option<&str>,
    offset: u64,
    length: Option<u64>,
    mut read: impl FnMut(&mut [u8], u64) -> Result<(), (usize, HRESULT)>,
) -> Result<usize, &'static str> {
    // Uncached requests can have much larger destinations. Bound both
    // scratch buffers before rereading, even for a tiny compressed record.
    if source.is_empty() || source.len() > MAX_RECORD_BYTES || output.len() > MAX_RECORD_BYTES {
        return Err("record size outside archive retry limits");
    }
    let mut fresh = Vec::new();
    fresh.try_reserve_exact(source.len()).map_err(|_| "no memory for retry")?;
    fresh.resize(source.len(), 0);
    // An I/O error can itself be ERROR_INVALID_DATA. Never interpret it as
    // a decoder failure or try adding a trailer to a partially read buffer.
    let mut read_part = |buf: &mut [u8], at, part| {
        read(buf, at).map_err(|(done, hr)| {
            tracing::warn!(
                archive, offset, part, at, requested = buf.len(), read = done,
                retry_hr = format_args!("{:#010x}", hr as u32),
                "dstorage: archive retry read failed"
            );
            "archive retry read failed"
        })
    };
    read_part(&mut fresh, offset, "record")?;
    let read_len = fresh.len();
    let changed = source != fresh;
    // Leave the first decoder's partial writes intact if either retry fails.
    let mut decoded = Vec::new();
    decoded.try_reserve_exact(output.len()).map_err(|_| "no memory for retry")?;
    decoded.resize(output.len(), 0);
    let mut trailer_read = 0;
    let result = super::inflate_zlib(&fresh, &mut decoded).or_else(|_| {
        let why = "invalid zlib stream";
        // #827: some 64 KiB RPF records omit the end of the four-byte
        // Adler-32 trailer from source_size. Never read beyond EOF.
        if output.len() != 65536 || !archive.is_some_and(|name| name.ends_with(".rpf")) {
            return Err(RetryError::Decode(why));
        }
        let at = offset.checked_add(source.len() as u64).ok_or("record offset overflow")?;
        let available = length.ok_or("archive length unknown")?.saturating_sub(at);
        let tail = available.min(4) as usize;
        if tail == 0 {
            return Err(RetryError::Decode(why));
        }
        let mut extra = [0; 4];
        read_part(&mut extra[..tail], at, "trailer")?;
        trailer_read = tail;
        finish_record(&mut fresh, &mut decoded, &extra[..tail])
    });
    tracing::warn!(
        archive, offset, requested = source.len(), read = read_len, trailer_read,
        changed, written = result.as_ref().ok().copied(),
        recovered = result.is_ok(), reason = result.as_ref().err().map(RetryError::reason),
        "dstorage: retried archive read with zlib-rs"
    );
    let n = result.map_err(|error| match error {
        RetryError::Decode(_) if !changed && source.iter().all(|&byte| byte == 0) => {
            "archive record was all zeros on both reads"
        }
        _ => error.reason(),
    })?;
    output[..n].copy_from_slice(&decoded[..n]);
    Ok(n)
}

#[cfg(test)]
mod tests {
    use super::*;
    use super::super::INVALID_DATA;
    fn compressed(len: usize) -> Vec<u8> {
        let mut output = vec![0; zlib_rs::compress_bound(len)];
        let (stream, code) =
            zlib_rs::compress_slice(&mut output, &vec![0x33; len], Default::default());
        assert_eq!(code, zlib_rs::ReturnCode::Ok);
        stream.to_vec()
    }
    #[test]
    fn aligned_retry_requires_the_record_but_not_sector_padding_at_eof() {
        let path = std::env::temp_dir().join(format!("larp-aligned-{}.rpf", std::process::id()));
        let bytes: Vec<u8> = (0..4133).map(|i| (i % 251) as u8).collect();
        std::fs::write(&path, &bytes).unwrap();
        // Exercise the same range calculations even without direct I/O support.
        let file = std::fs::File::open(&path).unwrap();
        for at in [0, 4093, 4096, 4097] {
            let mut buf = vec![0; bytes.len() - at];
            assert_eq!(read_aligned(&file, &mut buf, at as u64), Some(()));
            assert_eq!(buf, bytes[at..]);
        }
        let eof = bytes.len() as u64;
        for at in [eof - 1, eof, eof + 1, i64::MAX as u64 - 16, u64::MAX] {
            let mut buf = [0xa5; 16];
            assert_eq!(read_aligned(&file, &mut buf, at), None);
            assert_eq!(buf, [0xa5; 16]);
        }
        assert_eq!(read_aligned(&file, &mut [], 0), None);
        assert_eq!(read_aligned(&file, &mut vec![0; MAX_RECORD_BYTES + 1], 4095), None);
        // A short direct read falls back to the original reader's byte count.
        let mut buf = [0xa5; 2];
        assert_eq!(read_retry(&file, &mut buf, eof - 1), Err((1, super::super::END_OF_FILE)));
        assert_eq!(buf, [bytes[bytes.len() - 1], 0xa5]);
        drop(file);
        std::fs::remove_file(path).unwrap();
    }

    #[test]
    fn denied_direct_reopen_retries_on_the_original_handle() {
        use std::os::windows::fs::OpenOptionsExt;

        let path = std::env::temp_dir().join(format!("larp-buffered-{}.rpf", std::process::id()));
        std::fs::write(&path, b"prefix-record").unwrap();
        let file = std::fs::OpenOptions::new().read(true).share_mode(0).open(&path).unwrap();
        assert!(reopen_uncached(&file).is_none());
        let mut buf = [0; 6];
        assert_eq!(read_retry(&file, &mut buf, 7), Ok(()));
        assert_eq!(&buf, b"record");
        drop(file);
        std::fs::remove_file(path).unwrap();
    }

    #[test]
    #[ignore = "requires a Windows volume supporting unbuffered reads"]
    fn direct_retry_verifies_a_record_across_sectors_and_releases_handles() {
        let record = compressed(262144);
        let mut bad = record.clone();
        *bad.last_mut().unwrap() ^= 1;
        let mut out = vec![0; 262144];
        assert!(super::super::inflate_zlib(&bad, &mut out).is_err());
        out.fill(0xa5);

        let path = std::env::temp_dir().join(format!("larp-direct-{}.rpf", std::process::id()));
        let mut bytes = vec![0x42; 4093];
        bytes.extend_from_slice(&record);
        std::fs::write(&path, &bytes).unwrap();
        let file = std::fs::File::open(&path).unwrap();
        let eof = bytes.len() as u64;
        let n = retry_archive(&bad, &mut out, Some("test.rpf"), 4093, Some(eof), |buf, at| {
            let reader = reopen_uncached(&file).unwrap();
            read_aligned(&reader, buf, at).ok_or((0, INVALID_DATA))
        });
        assert_eq!(n, Ok(out.len()));
        assert!(out.iter().all(|&byte| byte == 0x33));

        // FILE_SHARE_READ excludes deletion while any reopened handle lives.
        let reader = reopen_uncached(&file).unwrap();
        assert_eq!(read_aligned(&reader, &mut [0; 2], eof - 1), None);
        assert!(std::panic::catch_unwind(move || {
            let _reader = reader;
            panic!("unwind during retry");
        }).is_err());
        drop(file);
        std::fs::remove_file(path).unwrap();
    }

    #[test]
    fn short_archive_trailer_requires_checksum_and_exact_length() {
        // zlib-compressed 4096 x 'A'.
        let data = [
            120, 156, 237, 193, 1, 13, 0, 0, 0, 194, 160, 108, 239, 95, 202, 30, 14, 40, 0, 0, 0,
            160, 115, 3, 255, 173, 16, 61,
        ];
        for missing in 1..=5 {
            let (head, tail) = data.split_at(data.len() - missing);
            let mut out = vec![0; 4096];
            let result = finish_record(&mut head.to_vec(), &mut out, tail);
            if missing == 5 {
                assert!(result.is_err());
            } else {
                assert_eq!(result.unwrap(), 4096);
                assert!(out.iter().all(|&b| b == b'A'));
            }
            assert!(finish_record(&mut head.to_vec(), &mut out, &[0; 4]).is_err());
            assert!(finish_record(&mut head.to_vec(), &mut [0; 4097], tail).is_err());
        }
    }

    #[test]
    fn oversized_retry_is_skipped_before_rereading_or_writing() {
        let mut oversized = vec![0xa5; MAX_RECORD_BYTES + 1];
        let mut small = [0x33; 16];
        assert_eq!(
            retry_archive(&small, &mut oversized, None, 0, None, |_, _| panic!("unexpected reread")),
            Err("record size outside archive retry limits")
        );
        assert_eq!(
            retry_archive(&oversized, &mut small, None, 0, None, |_, _| panic!("unexpected reread")),
            Err("record size outside archive retry limits")
        );
        assert!(oversized.iter().all(|&b| b == 0xa5));
        assert_eq!(small, [0x33; 16]);

        oversized.truncate(MAX_RECORD_BYTES);
        assert_eq!(
            finish_record(&mut oversized, &mut small, &[0; 4]),
            Err(RetryError::Other("record size outside archive retry limits"))
        );
        assert_eq!(oversized.len(), MAX_RECORD_BYTES);
    }

    #[test]
    fn file_retry_requires_a_complete_valid_stream() {
        let good = [
            120, 156, 237, 193, 1, 13, 0, 0, 0, 194, 160, 108, 239, 95, 202, 30, 14, 40, 0, 0, 0,
            160, 115, 3, 255, 173, 16, 61,
        ];
        let mut bad = good;
        bad[27] ^= 1;
        let mut output = vec![0; 8192];
        assert!(super::super::inflate(&bad, &mut output).is_err());
        let retry = retry_archive(&bad, &mut output, None, 123, None, |buf, _| {
            buf.copy_from_slice(&bad);
            Ok(())
        });
        assert_eq!(retry, Err("invalid zlib stream"));
        output.fill(0xa5);
        let n = retry_archive(&bad, &mut output, Some("test.rpf"), 123, None, |buf, _| {
            buf.copy_from_slice(&good);
            Ok(())
        })
        .unwrap();
        assert_eq!(n, 4096);
        assert_eq!(&output[..n], &[0x41; 4096]);
        assert!(output[n..].iter().all(|&b| b == 0xa5));
    }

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
