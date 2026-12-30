//! Every pipeline the title creates, kept on disk as the title described
//! it with the containers of its shaders, so that the next start can make
//! the host pipeline of each before the title creates it (`make::listed`).
//!
//! The title creates its whole set while it loads, the same in every run:
//! some 60,000 in its first seconds, before its menu (54,474 vertex and
//! pixel pipelines, its 2,682 compute, 2,829 with a mesh stage), and some
//! 23,500 after the start is pressed, about 23 s before its world's first
//! frame (21,984 of them with a mesh stage: the world's materials); tens
//! more in minutes of play. It never says which of
//! them a place in the world draws with: its own are precompiled, so it
//! creates every permutation and binds what it needs. Compiled anew the
//! second batch takes minutes (3.5 of them on 32 threads) and
//! the title gives it 23 seconds; with this list they are compiled while
//! the menu shows.
//!
//! A record is one creation: its shaders by stage and container hash, then
//! the subobjects of its stream that the graphics state reads
//! (`GraphicsState::read`), as the title passed them, with an input
//! layout's elements and names written out in place of its pointers. A
//! record replayed goes through the same reading as the title's call, so
//! the list outlives a change to how those subobjects are read, and a
//! change to the translator. A subobject type the reading newly takes is
//! not in the records written before: the runs after such a change list
//! those creations again, and the files are then to be deleted for a run
//! to write anew.
//!
//! Three files beside the pipelines' blobs. [`FILE`]: [`TAG`], then each record
//! behind its length. [`SHADERS_FILE`]: the containers the records name.
//! [`QUADS_FILE`]: the keys of the pipelines a draw asked a quad mask
//! variant of, which the title says only at the draw ([`note_quad`]). A
//! run appends what the files lack; creations are told apart by the key a
//! title pipeline has across runs (`make::key_of`: the title's bytes can
//! differ in their padding). The creating thread only puts its record
//! aside ([`note`]); the files are read and written by whoever saves
//! ([`save`]: the blobs' writer, and the end). The first save indexes the
//! files a record at a time, keeping only their keys. A file's
//! reading ends at the first record that does not read (one a kill cut
//! short), and the next append writes over it.

use std::collections::{HashMap, HashSet};
use std::ffi::{CStr, CString};
use std::io::{self, BufRead, BufReader, BufWriter, Read, Seek, SeekFrom, Write};
use std::path::Path;
use std::sync::{Arc, Mutex};

use windows::Win32::Graphics::Direct3D12::*;
use windows::Win32::Graphics::Dxgi::Common::DXGI_FORMAT;
use windows::core::PCSTR;

use super::Shader;
use super::host::GraphicsState;

const FILE: &str = "created-pipelines.bin";
const TAG: &[u8; 8] = b"VICPSOS1";
/// The containers of the listed creations' shaders, each behind its length.
const SHADERS_FILE: &str = "created-shaders.bin";
const SHADERS_TAG: &[u8; 8] = b"VICPSHD1";
/// The keys of the pipelines a draw asked a quad mask variant of, a line each.
const QUADS_FILE: &str = "quad-pipelines.txt";
/// The keys of the pipelines actually drawn in earlier runs, a line each, so
/// the next launch preloads them into RAM during startup (`make::listed`).
const DRAWN_FILE: &str = "drawn-pipelines.txt";

/// The stages a record names, by their number in it.
const STAGES: [&str; 8] = ["vertex", "pixel", "domain", "hull", "geometry", "compute", "amplification", "mesh"];

/// The input layout's subobject type: the one whose data is pointers.
const INPUT_LAYOUT: u32 = 12;

/// One creation, taken down while the title's description is read.
pub(crate) struct Record {
    /// Per shader: its stage's number, then its container hash.
    shaders: Vec<u8>,
    count: u8,
    /// The subobjects of a stream, each as its type, its length and its
    /// data; `None` for a description that is no stream.
    state: Option<Vec<u8>>,
}

impl Record {
    pub(crate) fn new(stream: bool) -> Record {
        Record { shaders: Vec::new(), count: 0, state: stream.then(Vec::new) }
    }

    pub(crate) fn shader(&mut self, s: &Shader) {
        let (Some(stage), Ok(hash)) = (STAGES.iter().position(|&n| n == s.stage), u64::from_str_radix(&s.hash, 16))
        else {
            return;
        };
        self.shaders.push(stage as u8);
        self.shaders.extend_from_slice(&hash.to_le_bytes());
        self.count += 1;
    }

    /// Takes down a subobject the graphics state read.
    ///
    /// # Safety
    /// `at` points at a whole subobject of type `kind`, `size` bytes long.
    pub(crate) unsafe fn subobject(&mut self, kind: u32, at: *const u8, size: usize) {
        let Some(state) = &mut self.state else { return };
        let mut data = Vec::new();
        if kind == INPUT_LAYOUT {
            // SAFETY: an input layout's description lies at +8; its
            // elements and their names are the title's, alive for the call.
            unsafe {
                let layout = at.add(8).cast::<D3D12_INPUT_LAYOUT_DESC>().read_unaligned();
                if layout.pInputElementDescs.is_null() {
                    return;
                }
                let elements = std::slice::from_raw_parts(layout.pInputElementDescs, layout.NumElements as usize);
                data.extend_from_slice(&layout.NumElements.to_le_bytes());
                for e in elements {
                    let name = CStr::from_ptr(e.SemanticName.0.cast()).to_bytes();
                    data.extend_from_slice(&(name.len() as u32).to_le_bytes());
                    data.extend_from_slice(name);
                    for field in [
                        e.SemanticIndex,
                        e.Format.0 as u32,
                        e.InputSlot,
                        e.AlignedByteOffset,
                        e.InputSlotClass.0 as u32,
                        e.InstanceDataStepRate,
                    ] {
                        data.extend_from_slice(&field.to_le_bytes());
                    }
                }
            }
        } else {
            // SAFETY: the caller's subobject; its data begins at +4.
            data.extend_from_slice(unsafe { std::slice::from_raw_parts(at.add(4), size.saturating_sub(4)) });
        }
        state.extend_from_slice(&kind.to_le_bytes());
        state.extend_from_slice(&(data.len() as u32).to_le_bytes());
        state.extend_from_slice(&data);
    }

    fn body(&self) -> Vec<u8> {
        let mut body = vec![self.count];
        body.extend_from_slice(&self.shaders);
        body.push(u8::from(self.state.is_some()));
        body.extend_from_slice(self.state.as_deref().unwrap_or_default());
        body
    }
}

/// This run's creations: their keys and their shaders' hashes, and what
/// of them is not looked up in the files yet (records by key, containers
/// by hash); and the pipelines a draw asked a quad mask variant of.
#[derive(Default)]
struct Noted {
    keys: HashSet<String>,
    fresh: Vec<(String, Vec<u8>)>,
    shaders: HashSet<String>,
    // The shared shader already owns its immutable container until the end of the run.
    fresh_shaders: Vec<Arc<Shader>>,
    quads: HashSet<String>,
    fresh_quads: Vec<String>,
    drawn: HashSet<String>,
    fresh_drawn: Vec<String>,
}

static NOTED: Mutex<Option<Noted>> = Mutex::new(None);

/// The title created the pipeline with `key`, described by `record`, of
/// `shaders`: put aside for the next save, with the containers of its
/// shaders, if this run has not seen the key. Nothing is kept without a
/// cache folder.
pub(crate) fn note(key: &str, record: &Record, shaders: &[Arc<Shader>]) {
    if super::blobs::dir().is_none() {
        return;
    }
    let mut noted = NOTED.lock().unwrap_or_else(|e| e.into_inner());
    let noted = noted.get_or_insert_with(Noted::default);
    if noted.keys.insert(key.to_owned()) {
        noted.fresh.push((key.to_owned(), record.body()));
        for s in shaders {
            if noted.shaders.insert(s.hash.clone()) {
                noted.fresh_shaders.push(Arc::clone(s));
            }
        }
    }
}

/// A draw asked for the quad mask variant of the pipeline with `key`.
pub(crate) fn note_quad(key: &str) {
    if super::blobs::dir().is_none() {
        return;
    }
    let mut noted = NOTED.lock().unwrap_or_else(|e| e.into_inner());
    let noted = noted.get_or_insert_with(Noted::default);
    if noted.quads.insert(key.to_owned()) {
        noted.fresh_quads.push(key.to_owned());
    }
}

/// A draw actually bound the graphics pipeline with `key`, so future runs
/// preload its host PSO into RAM during startup.
pub(crate) fn note_drawn(key: &str) {
    if super::blobs::dir().is_none() {
        return;
    }
    let mut noted = NOTED.lock().unwrap_or_else(|e| e.into_inner());
    let noted = noted.get_or_insert_with(Noted::default);
    if noted.drawn.insert(key.to_owned()) {
        noted.fresh_drawn.push(key.to_owned());
    }
}

/// Whether anything waits for a save.
pub(crate) fn waiting() -> bool {
    NOTED
        .lock()
        .unwrap_or_else(|e| e.into_inner())
        .as_ref()
        .is_some_and(|n| {
            !n.fresh.is_empty()
                || !n.fresh_shaders.is_empty()
                || !n.fresh_quads.is_empty()
                || !n.fresh_drawn.is_empty()
        })
}

/// The files as the saves of this run know them: the keys of the list's
/// records, the hashes of the stored containers, each file's length up to
/// its last whole record, and the pipelines with a quad mask variant.
struct Disk {
    keys: HashSet<String>,
    whole: u64,
    shaders: HashSet<String>,
    shaders_whole: u64,
    quads: HashSet<String>,
    drawn: HashSet<String>,
}

static DISK: Mutex<Option<Disk>> = Mutex::new(None);

const IO_BUFFER: usize = 1024 * 1024;

/// A missing file has no entries. Propagate other errors so a subsequent
/// save retries the scan before truncating either file.
fn index_file(path: &Path, tag: &[u8; 8], key: fn(&[u8]) -> Option<String>) -> io::Result<(HashSet<String>, u64)> {
    let file = match std::fs::File::open(path) {
        Ok(file) => file,
        Err(e) if e.kind() == io::ErrorKind::NotFound => return Ok((HashSet::new(), 0)),
        Err(e) => return Err(e),
    };
    index_records(BufReader::with_capacity(IO_BUFFER, file), tag, key)
}

/// Follow replay's stopping rules. Reuse storage for one record, growing
/// only with bytes actually read, even if the last length is torn.
fn index_records(
    mut input: impl Read,
    tag: &[u8; 8],
    key: fn(&[u8]) -> Option<String>,
) -> io::Result<(HashSet<String>, u64)> {
    let mut keys = HashSet::new();
    let mut body = Vec::new();
    input.by_ref().take(tag.len() as u64).read_to_end(&mut body)?;
    if body.as_slice() != tag {
        return Ok((keys, 0));
    }
    let mut whole = tag.len() as u64;
    loop {
        let mut len = [0; 4];
        match input.read_exact(&mut len) {
            Ok(()) => {}
            Err(e) if e.kind() == io::ErrorKind::UnexpectedEof => break,
            Err(e) => return Err(e),
        }
        let len = u64::from(u32::from_le_bytes(len));
        body.clear();
        if input.by_ref().take(len).read_to_end(&mut body)? as u64 != len {
            break;
        }
        let Some(key) = key(&body) else { break };
        keys.insert(key);
        whole += 4 + len;
    }
    Ok((keys, whole))
}

fn load_disk(dir: &Path) -> io::Result<Disk> {
    let (keys, whole) = index_file(&dir.join(FILE), TAG, |body| Some(listed(body)?.key()))?;
    let (shaders, shaders_whole) = index_file(&dir.join(SHADERS_FILE), SHADERS_TAG, |body| {
        Some(blake3::hash(body).to_hex()[..16].to_owned())
    })?;
    Ok(Disk {
        keys,
        whole,
        shaders,
        shaders_whole,
        quads: read_keys(&dir.join(QUADS_FILE)),
        drawn: read_keys(&dir.join(DRAWN_FILE)),
    })
}

/// Writes `bodies`, each behind its length, at `whole` of the file at
/// `path` (behind `tag` in a new file); the file's length then.
fn append<'a>(path: &Path, whole: u64, tag: &[u8; 8], bodies: impl Iterator<Item = &'a [u8]>) -> std::io::Result<u64> {
    let mut file = std::fs::OpenOptions::new().create(true).truncate(false).write(true).open(path)?;
    file.set_len(whole)?;
    file.seek(SeekFrom::End(0))?;
    let mut out = BufWriter::with_capacity(IO_BUFFER, file);
    if whole == 0 {
        out.write_all(tag)?;
    }
    for body in bodies {
        let len = u32::try_from(body.len()).map_err(|_| std::io::ErrorKind::InvalidInput)?;
        out.write_all(&len.to_le_bytes())?;
        out.write_all(body)?;
    }
    out.flush()?;
    out.get_ref().sync_data()?;
    out.stream_position()
}

/// Keep the text lists streaming too. Repeated lines after a failed
/// append are harmless because the reader collects them into a set.
fn append_keys(path: &Path, keys: &[String]) -> io::Result<()> {
    let mut file = std::fs::OpenOptions::new().create(true).read(true).append(true).open(path)?;
    // A kill can cut the last line short: end it, so that the first key
    // written now is a line of its own and not the rest of that one.
    let torn = file.seek(SeekFrom::End(0))? > 0 && {
        file.seek(SeekFrom::End(-1))?;
        let mut last = [0];
        file.read_exact(&mut last)?;
        last != [b'\n']
    };
    let mut out = BufWriter::new(file);
    if torn {
        out.write_all(b"\n")?;
    }
    for key in keys {
        writeln!(out, "{key}")?;
    }
    out.flush()
}

fn read_keys(path: &Path) -> HashSet<String> {
    let Ok(file) = std::fs::File::open(path) else { return HashSet::new() };
    read_key_lines(BufReader::new(file))
}

// Adapted from hodenbaer #1521 (dd6bfd84), following HailLucifer666 #1090.
fn read_key_lines(mut reader: impl BufRead) -> HashSet<String> {
    // Both files contain the 32 lowercase hex digits of key_of or quad_key.
    // A corrupt line must neither end the scan at an invalid UTF-8 byte nor
    // grow the line buffer indefinitely. Accept LF, CRLF and a whole final
    // key without a terminator. Stop on a real read error.
    // Use one read bound. Only the prefix check below decides where a
    // text editor's UTF-8 signature is allowed.
    const BOM: &[u8] = b"\xef\xbb\xbf";
    const MAX_LINE: usize = BOM.len() + 32 + 2 + 1; // BOM, key, CRLF, overflow byte
    let mut first = true;
    let mut keys = HashSet::new();
    let mut buf = Vec::with_capacity(MAX_LINE);
    loop {
        buf.clear();
        let at_start = std::mem::take(&mut first);
        match (&mut reader).take(MAX_LINE as u64).read_until(b'\n', &mut buf) {
            Ok(0) | Err(_) => break,
            Ok(MAX_LINE) => {
                if !buf.ends_with(b"\n") && reader.skip_until(b'\n').is_err() {
                    break;
                }
                continue;
            }
            Ok(_) => {}
        }
        let buf = if at_start { buf.strip_prefix(BOM).unwrap_or(&buf) } else { &buf };
        let line = buf.strip_suffix(b"\r\n").or_else(|| buf.strip_suffix(b"\n")).unwrap_or(buf);
        if line.len() == 32 && line.iter().all(|b| matches!(b, b'0'..=b'9' | b'a'..=b'f')) {
            let key = std::str::from_utf8(line).expect("ASCII hex");
            if !keys.contains(key) {
                keys.insert(key.to_owned());
            }
        }
    }
    keys
}

/// Appends what was put aside and the files lack: the containers first,
/// so that the list names no shader the store has not. How many creations
/// it wrote and how many the list holds then; `None` with no cache folder
/// or nothing put aside. What a failed write leaves unwritten is put aside
/// again.
pub(crate) fn save() -> Option<std::io::Result<(usize, usize)>> {
    let dir = super::blobs::dir()?;
    // Held over the writes: one save at a time.
    let mut disk = DISK.lock().unwrap_or_else(|e| e.into_inner());
    let disk = match disk.as_mut() {
        Some(disk) => disk,
        None if !waiting() => return None,
        None => match load_disk(dir) {
            Ok(index) => disk.insert(index),
            Err(e) => return Some(Err(e)),
        },
    };
    let (fresh, fresh_shaders, fresh_quads, fresh_drawn) = {
        let mut noted = NOTED.lock().unwrap_or_else(|e| e.into_inner());
        let noted = noted.as_mut()?;
        (
            std::mem::take(&mut noted.fresh),
            std::mem::take(&mut noted.fresh_shaders),
            std::mem::take(&mut noted.fresh_quads),
            std::mem::take(&mut noted.fresh_drawn),
        )
    };
    if fresh.is_empty() && fresh_shaders.is_empty() && fresh_quads.is_empty() && fresh_drawn.is_empty() {
        return None;
    }
    let new_shaders: Vec<_> = fresh_shaders.into_iter().filter(|s| !disk.shaders.contains(&s.hash)).collect();
    let new: Vec<_> = fresh.into_iter().filter(|(key, _)| !disk.keys.contains(key)).collect();
    let new_quads: Vec<_> = fresh_quads.into_iter().filter(|key| !disk.quads.contains(key)).collect();
    let new_drawn: Vec<_> = fresh_drawn.into_iter().filter(|key| !disk.drawn.contains(key)).collect();
    let put_back = |new_shaders, new, new_quads: Vec<String>, new_drawn: Vec<String>| {
        if let Some(noted) = NOTED.lock().unwrap_or_else(|e| e.into_inner()).as_mut() {
            noted.fresh_shaders.extend::<Vec<_>>(new_shaders);
            noted.fresh.extend::<Vec<_>>(new);
            noted.fresh_quads.extend(new_quads);
            noted.fresh_drawn.extend(new_drawn);
        }
    };
    if !new_shaders.is_empty() {
        let bodies = new_shaders.iter().map(|s| s.container.as_slice());
        match append(&dir.join(SHADERS_FILE), disk.shaders_whole, SHADERS_TAG, bodies) {
            Ok(whole) => {
                disk.shaders_whole = whole;
                disk.shaders.extend(new_shaders.into_iter().map(|s| s.hash.clone()));
            }
            Err(e) => {
                put_back(new_shaders, new, new_quads, new_drawn);
                return Some(Err(e));
            }
        }
    }
    if !new.is_empty() {
        match append(&dir.join(FILE), disk.whole, TAG, new.iter().map(|(_, body)| body.as_slice())) {
            Ok(whole) => disk.whole = whole,
            Err(e) => {
                put_back(Vec::new(), new, new_quads, new_drawn);
                return Some(Err(e));
            }
        }
    }
    let count = new.len();
    disk.keys.extend(new.into_iter().map(|(key, _)| key));
    if !new_quads.is_empty() {
        match append_keys(&dir.join(QUADS_FILE), &new_quads) {
            Ok(()) => disk.quads.extend(new_quads),
            Err(e) => {
                put_back(Vec::new(), Vec::new(), new_quads, new_drawn);
                return Some(Err(e));
            }
        }
    }
    if !new_drawn.is_empty() {
        match append_keys(&dir.join(DRAWN_FILE), &new_drawn) {
            Ok(()) => disk.drawn.extend(new_drawn),
            Err(e) => {
                put_back(Vec::new(), Vec::new(), Vec::new(), new_drawn);
                return Some(Err(e));
            }
        }
    }
    Some(Ok((count, disk.keys.len())))
}

/// One payload per cache record. Promote it on first use, then reuse the
/// shared shader for every pipeline naming that record. Offline name scans
/// never populate the process shader table.
pub(super) enum SavedShader {
    Raw(blake3::Hash, Vec<u8>),
    Shared(Arc<Shader>),
}

impl SavedShader {
    pub(super) fn bytes(&self) -> &[u8] {
        match self {
            Self::Raw(_, bytes) => bytes,
            Self::Shared(shader) => &shader.container,
        }
    }

    pub(super) fn resolve(&mut self, stage: &'static str) -> Arc<Shader> {
        match self {
            Self::Shared(shader) => shader.clone(),
            Self::Raw(hash, bytes) => {
                let shader = super::intern_shader(stage, *hash, std::mem::take(bytes).into());
                *self = Self::Shared(shader.clone());
                shader
            }
        }
    }
}

/// Read into the final allocations instead of first loading a second copy
/// of the whole file. A torn length must not trigger a multi-GiB allocation.
fn parse_shaders(mut input: impl Read) -> io::Result<(HashMap<String, SavedShader>, u64)> {
    let mut tag = [0; 8];
    match input.read_exact(&mut tag) {
        Ok(()) if &tag == SHADERS_TAG => {}
        Err(e) if e.kind() != io::ErrorKind::UnexpectedEof => return Err(e),
        _ => return Ok((HashMap::new(), 0)),
    }
    let mut whole = SHADERS_TAG.len() as u64;
    let mut records = Vec::new();
    loop {
        let mut len = [0; 4];
        match input.read_exact(&mut len) {
            Ok(()) => {}
            Err(e) if e.kind() == io::ErrorKind::UnexpectedEof => break,
            Err(e) => return Err(e),
        }
        let len = u32::from_le_bytes(len) as usize;
        let mut bytes = Vec::with_capacity(len.min(IO_BUFFER));
        if input.by_ref().take(len as u64).read_to_end(&mut bytes)? != len {
            break;
        }
        records.push((None, bytes));
        whole += 4 + len as u64;
    }

    // Hash disjoint batches in parallel, then publish in file order. Even
    // for duplicate short keys the last complete record still wins.
    let threads = std::thread::available_parallelism().map_or(1, |n| n.get()).min(8).min(records.len() / 64);
    let hash_batch = |batch: &mut [(Option<blake3::Hash>, Vec<u8>)]| {
        for (hash, bytes) in batch {
            *hash = Some(blake3::hash(bytes));
        }
    };
    if threads < 2 || whole < 256 * 1024 {
        hash_batch(&mut records);
    } else {
        let chunk = records.len().div_ceil(threads);
        std::thread::scope(|scope| {
            for batch in records.chunks_mut(chunk) {
                scope.spawn(move || hash_batch(batch));
            }
        });
    }
    let mut stored = HashMap::with_capacity(records.len());
    for (hash, bytes) in records {
        let hash = hash.expect("every complete record was hashed");
        stored.insert(hash.to_hex()[..16].to_owned(), SavedShader::Raw(hash, bytes));
    }
    Ok((stored, whole))
}

pub(super) fn containers() -> HashMap<String, SavedShader> {
    let Some(dir) = super::blobs::dir() else { return HashMap::new() };
    let Ok(file) = std::fs::File::open(dir.join(SHADERS_FILE)) else { return HashMap::new() };
    parse_shaders(BufReader::with_capacity(IO_BUFFER, file)).unwrap_or_default().0
}

/// The keys of the pipelines a draw of some run asked a quad mask variant
/// of.
pub(crate) fn quads() -> HashSet<String> {
    let Some(dir) = super::blobs::dir() else { return HashSet::new() };
    read_keys(&dir.join(QUADS_FILE))
}

/// The keys of the graphics pipelines actually drawn in earlier runs.
pub(crate) fn drawn(_catalog: Option<&[Listed]>) -> HashSet<String> {
    let Some(dir) = super::blobs::dir() else { return HashSet::new() };
    let history = read_keys(&dir.join(DRAWN_FILE));
    #[cfg(feature = "chaser")]
    if let Some(mode) = recent_mode() {
        let mut recent = std::fs::File::open(dir.join(RECENT_FILE))
            .ok()
            .and_then(|file| recent_keys(file, &history));
        if matches!(mode, Retention::Predictive) {
            let slow = std::env::var("CHASER_SLOW_KEYS").unwrap_or_default();
            // The title can reach the shared OnceLock before the listing worker.
            let owned;
            let catalog = match _catalog {
                Some(records) => records,
                None => {
                    owned = list();
                    &owned
                }
            };
            return predict(&history, recent.as_ref(), &slow, catalog);
        }
        let adaptive = matches!(mode, Retention::Adaptive);
        let count = recent.as_ref().map_or(0, HashSet::len);
        let mut added = 0;
        if adaptive && let Some(keys) = recent.as_mut() {
            let slow = std::env::var("CHASER_SLOW_KEYS").unwrap_or_default();
            added = retain_slow_draws(keys, &history, &slow);
        }
        tracing::info!(all = history.len(), recent = count, adaptive, added, "Chaser recent graphics preload");
        return recent.unwrap_or(history);
    }
    history
}

// Keep the full cumulative list intact. The optional snapshot only influences
// startup residency, never whether a pipeline can be requested or built.
#[cfg(feature = "chaser")]
const RECENT_FILE: &str = "chaser-recent-draws.txt";
#[cfg(feature = "chaser")]
const RECENT_RANGE: std::ops::RangeInclusive<usize> = 128..=8192;

#[cfg(feature = "chaser")]
enum Retention {
    Recent,
    Adaptive,
    Predictive,
}

#[cfg(feature = "chaser")]
fn recent_mode() -> Option<Retention> {
    match std::env::var("CHASER_RECENT_PRELOAD").as_deref() {
        Ok("1") => Some(Retention::Recent),
        Ok("adaptive") => Some(Retention::Adaptive),
        Ok("predictive") => Some(Retention::Predictive),
        _ => None,
    }
}

// Model a fixed 400 MiB graphics preload allowance. A profile comparison
// averaged ~190 KiB per pipeline. Allow extra for driver variation. This
// bounds selections, not live driver allocations or on-demand builds.
#[cfg(feature = "chaser")]
const PREDICT_LIMIT: usize = (400 * 1024 * 1024) / (256 * 1024);

#[cfg(feature = "chaser")]
fn predict(
    history: &HashSet<String>,
    recent: Option<&HashSet<String>>,
    slow: &str,
    catalog: &[Listed],
) -> HashSet<String> {
    let mut selected = HashSet::new();
    retain_slow_draws(&mut selected, history, slow);
    let known = selected.len();
    let seed = recent.unwrap_or(history);
    let mut keys: Vec<_> = seed.iter().collect();
    keys.sort_unstable();
    for key in keys {
        if selected.len() >= PREDICT_LIMIT {
            break;
        }
        selected.insert(key.clone());
    }
    let base = selected.len();
    if recent.is_some() && base < PREDICT_LIMIT {
        // Count distinct recent draws sharing the same mesh graphics state.
        // Predict base variants only. Quad masks have separate demand.
        let mut families = HashMap::new();
        let mut seen = HashSet::new();
        for p in catalog {
            if !p.shaders.iter().any(|(s, _)| *s == "mesh") {
                continue;
            }
            let Some(g) = p.graphics() else { continue };
            if g.targets.NumRenderTargets == 0 {
                continue;
            }
            let key = super::make::key_of(p.shaders.iter().map(|(s, h)| (*s, h.as_str())), Some(&g));
            if !history.contains(&key) || !seen.insert(key.clone()) {
                continue;
            }
            let family = blake3::hash(g.describe().as_bytes());
            let (hits, variants) = families.entry(family).or_insert((0usize, Vec::new()));
            if seed.contains(&key) {
                *hits += 1;
            } else if !selected.contains(&key) {
                variants.push(key);
            }
        }
        fill_predictions(&mut selected, families.into_values());
    }
    tracing::info!(
        known, base, extra = selected.len() - base, limit = PREDICT_LIMIT,
        fallback = recent.is_none(), "Chaser predictive graphics preload"
    );
    selected
}

#[cfg(feature = "chaser")]
fn fill_predictions(selected: &mut HashSet<String>, families: impl Iterator<Item = (usize, Vec<String>)>) {
    let mut ranked: Vec<_> = families
        .filter(|(hits, _)| *hits > 0)
        .flat_map(|(hits, keys)| keys.into_iter().map(move |key| (std::cmp::Reverse(hits), key)))
        .collect();
    ranked.sort_unstable();
    for (_, key) in ranked {
        if selected.len() >= PREDICT_LIMIT {
            break;
        }
        selected.insert(key);
    }
}

// Launcher ranks measured waits longest first. Only promote keys from this
// profile's actual graphics draw history. Compute has its own resident set.
#[cfg(feature = "chaser")]
fn retain_slow_draws(recent: &mut HashSet<String>, history: &HashSet<String>, slow: &str) -> usize {
    let before = recent.len();
    for key in slow.split_whitespace().take(super::make::startup::MAX_SLOW) {
        if history.contains(key) && !recent.contains(key) {
            recent.insert(key.to_owned());
        }
    }
    recent.len() - before
}

#[cfg(feature = "chaser")]
fn recent_keys(input: impl Read, history: &HashSet<String>) -> Option<HashSet<String>> {
    let mut text = String::new();
    let max = RECENT_RANGE.end() * 33;
    input.take(max as u64 + 1).read_to_string(&mut text).ok()?;
    if text.len() > max || !text.ends_with('\n') {
        return None;
    }
    let mut keys = HashSet::new();
    for key in text.lines() {
        if !history.contains(key) || !keys.insert(key.to_owned()) {
            return None;
        }
    }
    RECENT_RANGE.contains(&keys.len()).then_some(keys)
}

#[cfg(feature = "chaser")]
pub(super) fn save_recent() {
    if recent_mode().is_none() {
        return;
    }
    let Some(dir) = super::blobs::dir() else { return };
    let mut keys = {
        let noted = NOTED.lock().unwrap_or_else(|e| e.into_inner());
        let Some(noted) = noted.as_ref() else { return };
        if !RECENT_RANGE.contains(&noted.drawn.len()) {
            return;
        }
        noted.drawn.iter().cloned().collect::<Vec<_>>()
    };
    keys.sort_unstable();
    let tmp = dir.join(format!("chaser-recent-{}.tmp", std::process::id()));
    let write = || -> io::Result<()> {
        let mut file = std::fs::File::create_new(&tmp)?;
        let result = file.write_all((keys.join("\n") + "\n").as_bytes());
        drop(file);
        let result = result.and_then(|_| std::fs::rename(&tmp, dir.join(RECENT_FILE)));
        if result.is_err() {
            let _ = std::fs::remove_file(&tmp);
        }
        result
    };
    if let Err(error) = write() {
        tracing::warn!(%error, "Chaser could not save recent graphics preload");
    }
}

/// One creation read back from the file.
pub(crate) struct Listed {
    /// Stage and container hash, as `Shader` has them.
    pub(crate) shaders: Vec<(&'static str, String)>,
    /// A stream's subobjects, type and data; `None` if it was no stream.
    state: Option<Vec<(u32, Vec<u8>)>>,
}

impl Listed {
    /// The graphics state the title's call made of these subobjects.
    pub(crate) fn graphics(&self) -> Option<Box<GraphicsState>> {
        let mut graphics = Box::new(GraphicsState::default());
        for (kind, data) in self.state.as_ref()? {
            if *kind == INPUT_LAYOUT {
                let Some((names, elements)) = input_layout(data) else { continue };
                let layout =
                    D3D12_INPUT_LAYOUT_DESC { pInputElementDescs: elements.as_ptr(), NumElements: elements.len() as u32 };
                let mut subobject = [0u64; 3];
                subobject[0] = u64::from(*kind);
                // SAFETY: the layout fits at +8 of the 24 bytes; the state
                // copies the elements and their names (`names` and
                // `elements` live until after the call).
                unsafe {
                    subobject.as_mut_ptr().cast::<u8>().add(8).cast::<D3D12_INPUT_LAYOUT_DESC>().write_unaligned(layout);
                    graphics.read(*kind, subobject.as_ptr().cast());
                }
                drop(names);
            } else {
                // The type, then the data as the title had it at +4; the
                // room of the largest subobject, so a short record reads
                // zeros.
                let mut subobject = [0u8; 4 + 336];
                subobject[..4].copy_from_slice(&kind.to_le_bytes());
                let len = data.len().min(336);
                subobject[4..4 + len].copy_from_slice(&data[..len]);
                // SAFETY: a whole subobject of any type the state reads.
                unsafe { graphics.read(*kind, subobject.as_ptr()) };
            }
        }
        Some(graphics)
    }

    /// The key the title pipeline has across runs (`make::key_of`).
    pub(crate) fn key(&self) -> String {
        super::make::key_of(self.shaders.iter().map(|(stage, hash)| (*stage, hash.as_str())), self.graphics().as_deref())
    }
}

/// An input layout's names and elements from a record's data.
fn input_layout(data: &[u8]) -> Option<(Vec<CString>, Vec<D3D12_INPUT_ELEMENT_DESC>)> {
    let mut at = Reader(data);
    let count = at.u32()?;
    let mut names = Vec::new();
    let mut fields = Vec::new();
    for _ in 0..count {
        let len = at.u32()? as usize;
        names.push(CString::new(at.bytes(len)?).ok()?);
        fields.push([at.u32()?, at.u32()?, at.u32()?, at.u32()?, at.u32()?, at.u32()?]);
    }
    let elements = names
        .iter()
        .zip(fields)
        .map(|(name, f)| D3D12_INPUT_ELEMENT_DESC {
            SemanticName: PCSTR(name.as_ptr().cast()),
            SemanticIndex: f[0],
            Format: DXGI_FORMAT(f[1] as i32),
            InputSlot: f[2],
            AlignedByteOffset: f[3],
            InputSlotClass: D3D12_INPUT_CLASSIFICATION(f[4] as i32),
            InstanceDataStepRate: f[5],
        })
        .collect();
    Some((names, elements))
}

struct Reader<'a>(&'a [u8]);

impl<'a> Reader<'a> {
    fn bytes(&mut self, len: usize) -> Option<&'a [u8]> {
        let (taken, rest) = self.0.split_at_checked(len)?;
        self.0 = rest;
        Some(taken)
    }

    fn u8(&mut self) -> Option<u8> {
        self.bytes(1).map(|b| b[0])
    }

    fn u32(&mut self) -> Option<u32> {
        self.bytes(4).and_then(|b| b.try_into().ok()).map(u32::from_le_bytes)
    }

    fn u64(&mut self) -> Option<u64> {
        self.bytes(8).and_then(|b| b.try_into().ok()).map(u64::from_le_bytes)
    }
}

/// One record's body.
fn listed(body: &[u8]) -> Option<Listed> {
    let mut at = Reader(body);
    let mut shaders = Vec::new();
    for _ in 0..at.u8()? {
        let stage = *STAGES.get(usize::from(at.u8()?))?;
        shaders.push((stage, format!("{:016x}", at.u64()?)));
    }
    let state = match at.u8()? {
        0 => None,
        _ => {
            let mut state = Vec::new();
            while !at.0.is_empty() {
                let kind = at.u32()?;
                let len = at.u32()? as usize;
                state.push((kind, at.bytes(len)?.to_vec()));
            }
            Some(state)
        }
    };
    Some(Listed { shaders, state })
}

/// The records of a file's bytes, and the length up to the last whole one
/// (0 for a file of another tag, or none).
fn parse(bytes: &[u8]) -> (Vec<Listed>, u64) {
    let mut records = Vec::new();
    if !bytes.starts_with(TAG) {
        return (records, 0);
    }
    let mut at = Reader(&bytes[TAG.len()..]);
    let mut whole = TAG.len();
    while let Some(record) = at.u32().and_then(|len| Some((len, at.bytes(len as usize)?))).and_then(|(len, body)| {
        listed(body).map(|l| (len, l))
    }) {
        whole += 4 + record.0 as usize;
        records.push(record.1);
    }
    (records, whole as u64)
}

/// Every creation the file holds; empty with no cache
/// folder or no file.
pub(crate) fn list() -> Vec<Listed> {
    let Some(dir) = super::blobs::dir() else { return Vec::new() };
    parse(&std::fs::read(dir.join(FILE)).unwrap_or_default()).0
}

#[cfg(test)]
mod tests {
    #[cfg(feature = "chaser")]
    #[test]
    fn prediction_caps_large_sessions_and_keeps_known_waits() {
        let history: std::collections::HashSet<_> = (0..2000).map(|i| format!("{i:032x}")).collect();
        let slow = format!("{:032x}", 1999);
        for recent in [None, Some(&history)] {
            let got = super::predict(&history, recent, &format!("unknown {slow}"), &[]);
            assert_eq!(got.len(), super::PREDICT_LIMIT);
            assert!(got.contains(&slow) && got.is_subset(&history));
        }
    }

    #[cfg(feature = "chaser")]
    #[test]
    fn prediction_prefers_frequent_states_with_stable_ties() {
        let mut keys: std::collections::HashSet<_> = (0..super::PREDICT_LIMIT - 2).map(|i| i.to_string()).collect();
        super::fill_predictions(&mut keys, [
            (0, vec!["unused".into()]), (2, vec!["b".into(), "a".into()]), (3, vec!["z".into()]),
        ].into_iter());
        assert_eq!(keys.len(), super::PREDICT_LIMIT);
        assert!(keys.contains("z") && keys.contains("a"));
    }

    #[cfg(feature = "chaser")]
    #[test]
    fn adaptive_only_promotes_bounded_known_draws() {
        let keys: Vec<_> = (0..200).map(|i| format!("{i:032x}")).collect();
        let history = keys.iter().cloned().collect();
        let mut recent = std::collections::HashSet::from([keys[199].clone()]);
        let slow = format!("unknown {} {} {}", keys[0], keys[0], keys[199]);
        assert_eq!(super::retain_slow_draws(&mut recent, &history, &slow), 1);
        assert_eq!(super::retain_slow_draws(&mut recent, &history, ""), 0);
        assert_eq!(super::retain_slow_draws(&mut recent, &history, &keys.join(" ")), 191);
        assert!(!recent.contains(&keys[192]));
        assert!(recent.contains(&keys[199]));
        assert!(!recent.contains("unknown"));
    }
    #[cfg(feature = "chaser")]
    #[test]
    fn recent_preload_requires_complete_known_draws() {
        let keys: Vec<_> = (0..129).map(|i| format!("{i:032x}")).collect();
        let history = keys.iter().cloned().collect();
        let text = keys[..128].join("\n") + "\n";
        assert_eq!(super::recent_keys(text.as_bytes(), &history).unwrap().len(), 128);
        for bad in [text.trim_end().to_owned(), text[33..].to_owned(), format!("{text}{}\n", keys[0]),
            format!("{text}{:032x}\n", 999), text.repeat(65)] {
            assert!(super::recent_keys(bad.as_bytes(), &history).is_none());
        }
    }
    use super::*;

    #[test]
    fn replay_promotes_once_without_copying_or_changing_identity() {
        let body = b"unique-replay-test-container-01";
        let mut bytes = SHADERS_TAG.to_vec();
        for _ in 0..2 {
            bytes.extend_from_slice(&(body.len() as u32).to_le_bytes());
            bytes.extend_from_slice(body);
        }
        let (mut saved, end) = parse_shaders(bytes.as_slice()).unwrap();
        assert_eq!(end, bytes.len() as u64);
        assert_eq!(saved.len(), 1);
        let hash = blake3::hash(body).to_hex();
        let entry = saved.get_mut(&hash[..16]).unwrap();
        let ptr = entry.bytes().as_ptr();
        let first = entry.resolve("pixel");
        assert_eq!(first.container.as_ptr(), ptr);
        assert_eq!(entry.bytes(), body);
        assert!(Arc::ptr_eq(&first, &entry.resolve("pixel")));
        assert!(Arc::ptr_eq(&first, &super::super::shader("pixel", body)));
    }

    #[test]
    fn replay_rejects_bad_tags_and_incomplete_records() {
        for bytes in [b"".as_slice(), b"NOTVALID", b"VICPSHD"] {
            let (records, end) = parse_shaders(bytes).unwrap();
            assert!(records.is_empty());
            assert_eq!(end, 0);
        }
        for tail in [b"\x01\x00".as_slice(), b"\xff\xff\xff\xffabc"] {
            let mut bytes = SHADERS_TAG.to_vec();
            bytes.extend_from_slice(tail);
            let (records, end) = parse_shaders(bytes.as_slice()).unwrap();
            assert!(records.is_empty());
            assert_eq!(end, 8);
        }
    }

    #[test]
    fn saving_indexes_the_same_complete_shaders_as_replay() {
        for (count, len) in [(2, 8), (256, 2048)] {
            let mut bytes = SHADERS_TAG.to_vec();
            for i in 0..count {
                bytes.extend_from_slice(&(len as u32).to_le_bytes());
                bytes.extend_from_slice(&vec![i as u8; len]);
            }
            let whole = bytes.len() as u64;
            bytes.extend_from_slice(&[255, 255, 255, 255, 1, 2]);
            let (keys, saved) = index_records(bytes.as_slice(), SHADERS_TAG, |body| {
                Some(blake3::hash(body).to_hex()[..16].to_owned())
            }).unwrap();
            let (replay, read) = parse_shaders(bytes.as_slice()).unwrap();
            assert_eq!((saved, read), (whole, whole));
            assert_eq!((keys.len(), replay.len()), (count, count));
            for i in 0..count {
                let body = vec![i as u8; len];
                let hash = blake3::hash(&body).to_hex();
                assert!(keys.contains(&hash[..16]));
                assert_eq!(replay[&hash[..16]].bytes(), body);
            }
        }
    }

    #[test]
    fn saving_stops_at_the_same_invalid_pipeline_as_replay() {
        let mut bytes = TAG.to_vec();
        for body in [Record::new(false).body(), vec![1, 255], Record::new(true).body()] {
            bytes.extend_from_slice(&(body.len() as u32).to_le_bytes());
            bytes.extend_from_slice(&body);
        }
        let (records, whole) = parse(&bytes);
        let (keys, saved) = index_records(bytes.as_slice(), TAG, |body| Some(listed(body)?.key())).unwrap();
        assert_eq!(records.len(), 1);
        assert_eq!(keys, HashSet::from([records[0].key()]));
        assert_eq!(saved, whole);
    }

    #[test]
    fn pipeline_hints_accept_a_utf8_signature_only_at_byte_zero() {
        let a = "0123456789abcdef0123456789abcdef";
        let b = "fedcba9876543210fedcba9876543210";
        for ending in ["", "\n", "\r\n"] {
            let text = format!("\u{feff}{a}{ending}");
            let reader = BufReader::with_capacity(1, text.as_bytes());
            assert_eq!(read_key_lines(reader), HashSet::from([a.to_owned()]));
        }
        for prefix in ["", "\u{feff}", "\u{feff}\u{feff}"] {
            let text = format!("{prefix}{a}0\n\u{feff}{a}\n{b}");
            assert_eq!(read_key_lines(text.as_bytes()), HashSet::from([b.to_owned()]));
        }
    }

    #[test]
    fn embedded_signatures_reject_only_the_affected_hint() {
        let a = "0123456789abcdef0123456789abcdef";
        let b = "fedcba9876543210fedcba9876543210";
        let c = "11111111111111111111111111111111";
        for bad in [format!("\u{feff}{b}"), format!("{}\u{feff}{}", &b[..16], &b[16..])] {
            let text = format!("{a}\r\n{bad}\r\n{c}");
            assert_eq!(read_key_lines(text.as_bytes()), HashSet::from([a.to_owned(), c.to_owned()]));
        }
    }

    #[test]
    fn malformed_pipeline_hints_cannot_hide_later_drawn_or_quad_keys() -> io::Result<()> {
        let nonce = std::time::UNIX_EPOCH.elapsed().unwrap().as_nanos();
        let path = std::env::temp_dir().join(format!("larp-hints-{}-{nonce}", std::process::id()));
        let a = "0123456789abcdef0123456789abcdef";
        let b = "fedcba9876543210fedcba9876543210";
        let mut bytes = format!("{a}\r\n{a}\nshort\n{}\n", a.to_uppercase()).into_bytes();
        bytes.extend([0xff, b'\n']);
        bytes.extend(std::iter::repeat_n(b'1', 64 * 1024));
        bytes.extend_from_slice(format!("{a}\n{a}{b}\n{b}").as_bytes());
        std::fs::write(&path, &bytes)?;
        let keys = read_keys(&path);
        assert_eq!(std::fs::read(&path)?, bytes);
        std::fs::remove_file(path)?;
        assert!(keys.contains(b), "a valid final line after invalid UTF-8 was lost");
        assert_eq!(keys, HashSet::from([a.to_owned(), b.to_owned()]));
        Ok(())
    }

    #[test]
    fn text_keys_append_once_per_line_and_read_as_a_set() -> io::Result<()> {
        let nonce = std::time::UNIX_EPOCH.elapsed().unwrap().as_nanos();
        let path = std::env::temp_dir().join(format!("larp-keys-{}-{nonce}", std::process::id()));
        let one = format!("{:032x}", 1);
        let two = format!("{:032x}", 2);
        append_keys(&path, &[one.clone(), two.clone()])?;
        append_keys(&path, std::slice::from_ref(&one))?;
        assert_eq!(std::fs::read_to_string(&path)?, format!("{one}\n{two}\n{one}\n"));
        assert_eq!(read_keys(&path), HashSet::from([one, two]));
        std::fs::remove_file(path)
    }

    #[test]
    fn a_key_appended_after_a_torn_last_line_is_read_back() -> io::Result<()> {
        let nonce = std::time::UNIX_EPOCH.elapsed().unwrap().as_nanos();
        let path = std::env::temp_dir().join(format!("larp-keys-torn-{}-{nonce}", std::process::id()));
        let whole = "0123456789abcdef0123456789abcdef".to_owned();
        let next = "fedcba9876543210fedcba9876543210".to_owned();
        append_keys(&path, &[whole.clone()])?;
        // A kill or power loss cut the second key's line short: no newline ends the file.
        std::fs::OpenOptions::new().append(true).open(&path)?.write_all(b"00112233445566")?;
        // The next run reads the list, then appends what it lacks.
        let before = read_keys(&path);
        assert!(before.contains(&whole));
        assert!(!before.contains(&next));
        append_keys(&path, &[next.clone()])?;
        let after = read_keys(&path);
        let bytes = std::fs::read(&path)?;
        std::fs::remove_file(&path)?;
        assert!(after.contains(&whole), "the whole line before the torn one is lost");
        assert!(
            after.contains(&next),
            "the key saved after a torn last line is not read back; the file is {:?}",
            String::from_utf8_lossy(&bytes)
        );
        Ok(())
    }

    #[cfg(windows)]
    #[test]
    fn an_unreadable_cache_is_not_treated_as_empty() -> std::io::Result<()> {
        use std::os::windows::fs::OpenOptionsExt;

        let nonce = std::time::UNIX_EPOCH.elapsed().unwrap().as_nanos();
        let dir = std::env::temp_dir().join(format!("larp-locked-{}-{nonce}", std::process::id()));
        std::fs::create_dir(&dir)?;
        assert_eq!(load_disk(&dir)?.shaders_whole, 0);
        let shader = dir.join(SHADERS_FILE);
        let pipeline = dir.join(FILE);
        let shaders_whole = append(&shader, 0, SHADERS_TAG, [b"first".as_slice()].into_iter())?;
        let body = Record::new(false).body();
        let whole = append(&pipeline, 0, TAG, [body.as_slice()].into_iter())?;
        for path in [&pipeline, &shader] {
            let lock = std::fs::OpenOptions::new().read(true).share_mode(0).open(path)?;
            assert!(load_disk(&dir).is_err());
            drop(lock);
            let disk = load_disk(&dir)?;
            assert_eq!((disk.whole, disk.shaders_whole), (whole, shaders_whole));
            assert_eq!((disk.keys.len(), disk.shaders.len()), (1, 1));
        }
        std::fs::remove_file(shader)?;
        std::fs::remove_file(pipeline)?;
        std::fs::remove_dir(dir)
    }

    #[test]
    fn append_replaces_an_incomplete_tail_and_writes_the_tag_once() -> std::io::Result<()> {
        let nonce = std::time::UNIX_EPOCH.elapsed().unwrap().as_nanos();
        let dir = std::env::temp_dir().join(format!("larp-created-{}-{nonce}", std::process::id()));
        std::fs::create_dir(&dir)?;
        let path = dir.join(SHADERS_FILE);
        let large = vec![3; 2 * 1024 * 1024];
        let whole = append(&path, 0, SHADERS_TAG, [large.as_slice()].into_iter())?;
        let mut expected = SHADERS_TAG.to_vec();
        expected.extend_from_slice(&(large.len() as u32).to_le_bytes());
        expected.extend_from_slice(&large);
        assert_eq!(whole, expected.len() as u64);
        std::fs::OpenOptions::new().append(true).open(&path)?.write_all(&[20, 0, 0, 0, 1, 2, 3, 4])?;
        let indexed = load_disk(&dir)?;
        assert_eq!(indexed.shaders_whole, whole);
        assert_eq!(indexed.shaders.len(), 1);
        let end = append(&path, indexed.shaders_whole, SHADERS_TAG, [b"ok".as_slice()].into_iter())?;
        expected.extend_from_slice(&[2, 0, 0, 0, b'o', b'k']);
        assert_eq!(end, expected.len() as u64);
        assert_eq!(std::fs::read(&path)?, expected);
        std::fs::remove_file(path)?;
        std::fs::remove_dir(dir)
    }
}
