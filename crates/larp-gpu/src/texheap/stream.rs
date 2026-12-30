//! Short diagnostic traces only. Keep the allocator callbacks bounded and
//! never call the logger or the driver under an allocator or scratch lock.
use std::hash::{BuildHasher, RandomState};
use std::sync::{LazyLock, Mutex};

static PROBE: LazyLock<bool> = LazyLock::new(|| std::env::var("CHASER_STREAM_PROBE").as_deref() == Ok("1"));
static IDS: LazyLock<RandomState> = LazyLock::new(RandomState::new);

pub(crate) fn enabled() -> bool {
    *PROBE
}

// (frame, operation, opaque block id, bytes). A new block starts a new
// lifetime even when a driver recycles an address in the very same frame.
type Block = (u64, u32, u64, u64);
// (frame, outcome, requested bytes, occupied before append, age in frames).
type Request = (u64, &'static str, u64, u64, u64);

#[derive(Default)]
struct Batch {
    blocks: Vec<Block>,
    requests: Vec<Request>,
    lost: usize,
}

const LIMIT: usize = 8192;
static EVENTS: LazyLock<Mutex<Batch>> = LazyLock::new(|| Mutex::new(Batch::default()));

fn record(write: impl FnOnce(&mut Batch)) {
    let mut batch = EVENTS.lock().unwrap_or_else(|e| e.into_inner());
    if batch.blocks.len() + batch.requests.len() < LIMIT {
        write(&mut batch);
    } else {
        batch.lost = batch.lost.saturating_add(1);
    }
}

// 0/1 = D3D12MA block creation / Release call, 2/3 = first / last
// tracked piece, 4 = successful relocation out of this block. Only the
// numeric identity crosses the boundary. Never dereference or retain it.
#[unsafe(no_mangle)]
extern "C" fn chaser_texture_block(event: u32, heap: usize, bytes: u64) {
    if enabled() {
        let id = IDS.hash_one(heap);
        record(|b| b.blocks.push((crate::frame::current(), event, id, bytes)));
    }
}

pub(crate) fn moved(source: u64, bytes: u64) {
    chaser_texture_block(4, source as usize, bytes);
}

pub(crate) fn request(outcome: &'static str, bytes: u64, occupied: u64, age: u64) {
    if enabled() {
        record(|b| b.requests.push((crate::frame::current(), outcome, bytes, occupied, age)));
    }
}

pub(crate) fn report(frame: u64) {
    if !enabled() {
        return;
    }
    let batch = std::mem::take(&mut *EVENTS.lock().unwrap_or_else(|e| e.into_inner()));
    if batch.lost != 0 {
        tracing::warn!(frame, lost = batch.lost, "Chaser stream overflow");
    }
    for blocks in batch.blocks.chunks(64) {
        tracing::info!(frame, ?blocks, "Chaser texture blocks");
    }
    for requests in batch.requests.chunks(64) {
        tracing::info!(frame, ?requests, "Chaser detile requests");
    }
}
