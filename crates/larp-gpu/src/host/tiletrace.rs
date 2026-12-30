//! Opt-in CPU submission audit and a separate queue ordering trial.
//! A COPY fence value is predicted at record
//! time, then checked against the signal and completion at the next mapping.
//! Do not turn an unsignalled write into a wait or keep any resource alive.
use super::{Host, ID3D12Resource, Interface};
use std::collections::BTreeMap;
use std::sync::atomic::Ordering::{Acquire, Relaxed};
use std::sync::{Mutex, OnceLock};

#[derive(Default, Clone, Copy)]
struct Write {
    id: u64,
    class: usize,
    fence: u64,
    submit: u64,
    start: u64,
    end: u64,
    copies: u64,
    gpu: [u64; 2],
    gpu_begin: u64,
    gpu_end: u64,
}

static WRITES: Mutex<BTreeMap<usize, Write>> = Mutex::new(BTreeMap::new());

#[inline]
pub(crate) fn enabled() -> bool {
    static ON: OnceLock<bool> = OnceLock::new();
    *ON.get_or_init(|| {
        std::env::var("CHASER_TILE_TRACE").as_deref() == Ok("1")
            && std::env::var("LARP_D3D12_DEBUG").as_deref() == Ok("1")
    })
}

#[inline]
pub(crate) fn ordered() -> bool {
    static ON: OnceLock<bool> = OnceLock::new();
    *ON.get_or_init(|| enabled() && std::env::var("CHASER_TILE_ORDER").as_deref() == Ok("1"))
}

#[inline]
pub(crate) fn graphics() -> bool {
    // Both earlier and later mappings must be ordered with geometry uploads.
    // Keep them on the same queue, except for the debug-layer comparison.
    !ordered()
}

// A mapping is a write to the reserved resource, even when the previous
// copy targeted a different tile. Grouping by byte intersection is unsafe.
// Only prior writes to the actual geometry buffers in this send matter.
fn last_writer(records: &BTreeMap<usize, Write>, targets: impl Iterator<Item = usize>) -> u64 {
    targets
        .filter_map(|raw| records.get(&raw))
        .filter(|w| w.class == crate::sparse::Class::Geometry as usize)
        .map(|w| w.fence)
        .max()
        .unwrap_or(0)
}

pub(crate) fn before(host: &Host, targets: impl Iterator<Item = usize>) {
    let value = last_writer(&WRITES.lock().unwrap_or_else(|e| e.into_inner()), targets);
    if value == 0 {
        return;
    }
    // The submission lock serializes COPY and mapping calls. The list
    // containing this write was executed before we entered sparse::send.
    if value > host.copy_sent.load(Acquire) {
        host.signal_copies();
    }
    if value > host.copy_sent.load(Acquire) {
        super::fail(format_args!(
            "no COPY signal for geometry mapping fence {value}"
        ));
    }
    host.wait_copies(crate::queues::GRAPHICS, value);
}

pub(crate) fn register(resource: &ID3D12Resource, id: u64, class: usize) {
    if !enabled() && !(ordered() && class == crate::sparse::Class::Geometry as usize) {
        return;
    }
    let raw = resource.as_raw() as usize;
    if enabled() {
        super::name(resource, || format!("sparse {class}/{id}"));
    }
    WRITES.lock().unwrap_or_else(|e| e.into_inner()).insert(
        raw,
        Write {
            id,
            class,
            ..Default::default()
        },
    );
    if enabled() {
        tracing::info!(raw, id, class, "Chaser sparse resource");
    }
}

pub(crate) fn unregister(resource: &ID3D12Resource) {
    if enabled() || ordered() {
        WRITES
            .lock()
            .unwrap_or_else(|e| e.into_inner())
            .remove(&(resource.as_raw() as usize));
    }
}

pub(super) fn write(host: &Host, dst: &ID3D12Resource, submit: u64, at: u64, len: u64) {
    let raw = dst.as_raw() as usize;
    let mut records = WRITES.lock().unwrap_or_else(|e| e.into_inner());
    if let Some(w) = records.get_mut(&raw) {
        w.fence = host.copy_sent.load(Acquire) + 1;
        w.submit = submit;
        w.start = at;
        w.end = at + len;
        w.copies += 1;
    }
}

/// Inspect only new validation messages for this call. The normal host drain
/// still owns the queue. A concurrent drain can leave the call unresolved.
pub(crate) fn cursor(host: &Host) -> Option<(u64, u64)> {
    if !enabled() {
        return None;
    }
    // SAFETY: queries on the host's live debug queue and fence before the actual API call.
    host.messages.as_ref().map(|q| unsafe {
        (
            q.GetNumStoredMessages(),
            host.copy_fence.GetCompletedValue(),
        )
    })
}

pub(crate) fn conflicts(host: &Host, start: u64, resource: &ID3D12Resource) -> bool {
    reported(
        host,
        start,
        resource.as_raw() as usize,
        "UpdateTileMappings",
    )
}

fn reported(host: &Host, start: u64, raw: usize, op: &str) -> bool {
    use windows::Win32::Graphics::Direct3D12::D3D12_MESSAGE;
    let Some(queue) = &host.messages else {
        return false;
    };
    let address = format!("0x{raw:016X}");
    // SAFETY: as in Host::log_messages, each record is read into an aligned
    // buffer sized by GetMessage. Never clear or acknowledge any messages.
    unsafe {
        for i in start..queue.GetNumStoredMessages() {
            let mut size = 0;
            if queue.GetMessage(i, None, &mut size).is_err() || size < size_of::<D3D12_MESSAGE>() {
                continue;
            }
            let mut data = vec![0u64; size.div_ceil(8)];
            let ptr = data.as_mut_ptr().cast::<D3D12_MESSAGE>();
            if queue.GetMessage(i, Some(ptr), &mut size).is_ok() && (*ptr).ID.0 == 1047 {
                let text =
                    std::slice::from_raw_parts((*ptr).pDescription, (*ptr).DescriptionByteLength);
                let text = String::from_utf8_lossy(text);
                if text.contains(op) && text.contains(&address) {
                    return true;
                }
            }
        }
    }
    false
}

pub(crate) fn declared(list: &super::HostList, buffer: &ID3D12Resource, at: u64, len: u64) {
    if enabled() {
        list.deferred()
            .piece_writes
            .push((buffer.as_raw() as usize, at, at.saturating_add(len)));
    }
}

pub(super) fn published(queue: usize, fence: u64, ranges: &[(usize, u64, u64)]) {
    let mut records = WRITES.lock().unwrap_or_else(|e| e.into_inner());
    for &(raw, start, end) in ranges {
        if let Some(w) = records.get_mut(&raw) {
            w.gpu[queue] = fence;
            w.gpu_begin = start;
            w.gpu_end = end;
        }
    }
}

pub(super) fn sending(host: &Host) -> (u64, u64, [u64; 2]) {
    // SAFETY: sample only live objects on this device.
    unsafe {
        (
            host.messages
                .as_ref()
                .map_or(u64::MAX, |q| q.GetNumStoredMessages()),
            host.tiles_fence.GetCompletedValue(),
            std::array::from_fn(|i| host.fences[i].GetCompletedValue()),
        )
    }
}

pub(super) fn sent(host: &Host, (at, mapped, done): (u64, u64, [u64; 2]), submit: u64) {
    let records = WRITES.lock().unwrap_or_else(|e| e.into_inner());
    for (&raw, w) in records
        .iter()
        .filter(|(_, w)| w.submit == submit && w.copies != 0)
    {
        let conflict = reported(host, at, raw, "ExecuteCommandLists");
        tracing::info!(
            raw,
            submit,
            id = w.id,
            conflict,
            begin = w.start,
            end = w.end,
            graphics = w.gpu[crate::queues::GRAPHICS],
            gfx_done = done[crate::queues::GRAPHICS],
            compute = w.gpu[crate::queues::COMPUTE],
            compute_done = done[crate::queues::COMPUTE],
            last_begin = w.gpu_begin,
            last_end = w.gpu_end,
            mapped,
            tiles = host.tiles_sent.load(Relaxed),
            ordered = host.tiles_waited.load(Relaxed),
            "Chaser reverse copy"
        );
    }
}

pub(crate) fn mapping(
    host: &Host,
    resource: &ID3D12Resource,
    first: u32,
    count: u32,
    unmap: bool,
    conflict: bool,
    done: u64,
) {
    let raw = resource.as_raw() as usize;
    let write = WRITES
        .lock()
        .unwrap_or_else(|e| e.into_inner())
        .get(&raw)
        .copied();
    let Some(w) = write else {
        tracing::warn!(raw, "Chaser missing mapping owner");
        return;
    };
    let waited =
        host.copy_waited.lock().unwrap_or_else(|e| e.into_inner())[crate::queues::GRAPHICS];
    tracing::info!(
        raw,
        id = w.id,
        class = w.class,
        first,
        count,
        unmap,
        conflict,
        writes = w.copies,
        last_begin = w.start,
        last_end = w.end,
        submit = w.submit,
        writer = w.fence,
        sent = host.copy_sent.load(Acquire),
        waited,
        done,
        tiles = host.tiles_sent.load(Relaxed),
        ordered = host.tiles_waited.load(Relaxed),
        "Chaser sparse mapping"
    );
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::sparse::Class;

    #[test]
    fn only_a_targeted_geometry_writer_orders_mapping() {
        let w = |class: Class, fence| Write {
            class: class as usize,
            fence,
            ..Default::default()
        };
        let mut r = BTreeMap::from([
            (1, w(Class::Geometry, 534)),
            (2, w(Class::Geometry, 551)),
            (3, w(Class::Geometry, 632)),
            (4, w(Class::Positions, 701)),
        ]);
        assert_eq!(last_writer(&r, [1, 4, 9].into_iter()), 534);
        assert_eq!(last_writer(&r, [2, 1, 2].into_iter()), 551);
        assert_eq!(last_writer(&r, [4, 9].into_iter()), 0);
        r.insert(1, w(Class::Geometry, 0));
        assert_eq!(last_writer(&r, [1].into_iter()), 0);
    }
}
