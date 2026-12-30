//! Optional RT sparse mapping ownership trial and submission trace.
use super::{
    Host, HostList, ID3D12CommandQueue, ID3D12Device, ID3D12Fence, ID3D12Resource, Interface,
};
use crate::queues::{COMPUTE, GRAPHICS};
use std::sync::OnceLock;
use std::sync::atomic::{AtomicU64, Ordering};
use windows::Win32::Graphics::Direct3D12::*;

pub(super) struct Bridge {
    ready: ID3D12Fence,
    mapped: ID3D12Fence,
    next: AtomicU64,
}

impl Bridge {
    fn new(device: &ID3D12Device) -> windows::core::Result<Self> {
        // SAFETY: two device-local fences, each with a single signalling queue.
        unsafe {
            Ok(Self {
                ready: device.CreateFence(0, D3D12_FENCE_FLAG_NONE)?,
                mapped: device.CreateFence(0, D3D12_FENCE_FLAG_NONE)?,
                next: AtomicU64::new(1),
            })
        }
    }
}

fn enabled() -> bool {
    static ON: OnceLock<bool> = OnceLock::new();
    *ON.get_or_init(|| std::env::var("CHASER_RT_COMPUTE_TILES").as_deref() == Ok("1"))
}

pub(crate) fn route(host: &Host) -> bool {
    enabled()
        && crate::queues::async_compute()
        && host.signalled[COMPUTE].load(Ordering::Acquire) != 0
}

/// Called under the submission lock, inside tiles_send. Graphics owns the
/// original send and retirement point. Put only RT mappings between the two
/// signals. Neither queue ever waits on a signal that hasn't been submitted.
pub(crate) fn on_compute(host: &Host, update: impl FnOnce(&ID3D12CommandQueue)) {
    let g = &host.queues[GRAPHICS];
    let c = &host.queues[COMPUTE];
    let bridge = host
        .rt_bridge
        .get_or_init(|| match Bridge::new(&host.device) {
            Ok(b) => {
                tracing::info!("Chaser RT sparse mappings on compute");
                Some(b)
            }
            Err(e) => {
                tracing::warn!(error = %e, "Chaser RT mapping fences unavailable, using graphics");
                None
            }
        });
    let Some(b) = bridge else { return update(g) };
    let _guard = super::QUEUE_ORDER.lock().unwrap_or_else(|e| e.into_inner());
    let value = b.next.fetch_add(1, Ordering::Relaxed);
    // SAFETY: live queues and dedicated monotonic fences. The graphics
    // wait also covers later graphics uses and the normal sends_signal.
    let submit = || unsafe {
        g.Signal(&b.ready, value)?;
        c.Wait(&b.ready, value)?;
        update(c);
        c.Signal(&b.mapped, value)?;
        g.Wait(&b.mapped, value)
    };
    if let Err(e) = submit() {
        super::fail(format_args!("RT sparse mapping queue handoff failed ({e})"));
    }
}

pub(crate) fn tracing_enabled() -> bool {
    static ON: OnceLock<bool> = OnceLock::new();
    *ON.get_or_init(|| {
        std::env::var("CHASER_RT_RANGES").as_deref() == Ok("1")
            && std::env::var("LARP_D3D12_DEBUG").as_deref() == Ok("1")
    })
}

pub(super) fn observe(
    device: &ID3D12Device,
    graphics: &ID3D12CommandQueue,
    compute: &ID3D12CommandQueue,
) {
    if !tracing_enabled() {
        return;
    }
    let Ok(info) = device.cast::<ID3D12InfoQueue1>() else {
        return;
    };
    let mut cookie = 0;
    // SAFETY: callback is static for this process and holds no context or
    // device references. It never calls D3D or alters validation messages.
    let registered = unsafe {
        info.RegisterMessageCallback(
            Some(message),
            D3D12_MESSAGE_CALLBACK_FLAG_NONE,
            std::ptr::null_mut(),
            &mut cookie,
        )
    }
    .is_ok();
    tracing::info!(
        graphics = graphics.as_raw() as usize,
        compute = compute.as_raw() as usize,
        registered,
        "RT queues"
    );
}

unsafe extern "system" fn message(
    _: D3D12_MESSAGE_CATEGORY,
    severity: D3D12_MESSAGE_SEVERITY,
    id: D3D12_MESSAGE_ID,
    desc: windows::core::PCSTR,
    _: *mut std::ffi::c_void,
) {
    if severity.0 <= D3D12_MESSAGE_SEVERITY_ERROR.0 {
        tracing::info!(code = id.0, level = severity.0, "RT validation error");
    }
    if id.0 == 1047 && !desc.is_null() {
        // SAFETY: D3D provides a terminated string for the callback duration.
        let text = unsafe { std::ffi::CStr::from_ptr(desc.as_ptr().cast()) }.to_string_lossy();
        tracing::info!("RT conflict {text}");
    }
}

pub(super) type Range = (usize, &'static str, u64, u64);

pub(crate) fn write(
    list: &HostList,
    buffer: &ID3D12Resource,
    gpu: u64,
    len: u64,
    kind: &'static str,
) {
    if !tracing_enabled() {
        return;
    }
    // SAFETY: the recorder holds this destination buffer during recording.
    let base = unsafe { buffer.GetGPUVirtualAddress() };
    let mut deferred = list.deferred();
    if kind == "uav" && deferred.rt_ranges.last().is_some_and(|r| r.1 == "uav") {
        return;
    }
    deferred.rt_ranges.push((
        buffer.as_raw() as usize,
        kind,
        gpu.saturating_sub(base),
        len,
    ));
}

pub(super) fn submit(
    host: &Host,
    queue: usize,
    runs: &[&HostList],
    submission: u64,
    submitted: &[u64; 2],
) {
    if !tracing_enabled() {
        return;
    }
    let mut data = String::new();
    for list in runs {
        if !list.rt_write.load(Ordering::Relaxed) && !list.rt_read.load(Ordering::Relaxed) {
            continue;
        }
        use std::fmt::Write;
        for &(raw, kind, offset, len) in &list.deferred().rt_ranges {
            let _ = write!(data, "{raw:x}:{kind}:{offset:x}:{len:x},");
        }
    }
    if data.is_empty() {
        return;
    }
    let waited = host.waited.lock().unwrap_or_else(|e| e.into_inner())[queue];
    // SAFETY: plain queries on this device's fences.
    let done = unsafe { host.fences[1 - queue].GetCompletedValue() };
    tracing::info!(
        queue,
        submission,
        own = submitted[queue],
        other = submitted[1 - queue],
        waited,
        done,
        "RT writes {data}"
    );
}

pub(crate) fn mapping(
    host: &Host,
    queue: &ID3D12CommandQueue,
    buffer: &ID3D12Resource,
    class: usize,
    offset: u64,
    len: u64,
    unmap: bool,
) {
    if !tracing_enabled() {
        return;
    }
    let q = usize::from(queue.as_raw() == host.queues[COMPUTE].as_raw());
    let raw = buffer.as_raw() as usize;
    tracing::info!(
        raw,
        class,
        q,
        offset,
        len,
        unmap,
        g = host.signalled[GRAPHICS].load(Ordering::Acquire),
        c = host.signalled[COMPUTE].load(Ordering::Acquire),
        "RT mapping"
    );
}

pub(crate) fn track_uav() -> bool {
    static ON: OnceLock<bool> = OnceLock::new();
    *ON.get_or_init(|| std::env::var("CHASER_RT_ORDER_UAV").as_deref() == Ok("1"))
}

pub(crate) fn reserve_bytes(size: u64, option: Option<&str>) -> u64 {
    match option.and_then(|s| s.parse::<u64>().ok()) {
        Some(mib @ 1..=128) => (mib << 20).min(size),
        _ => 0,
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn resident_range_is_opt_in_and_cannot_exceed_the_pool_or_trial_budget() {
        let full = 512 << 20;
        for option in [
            None,
            Some("0"),
            Some("129"),
            Some("-1"),
            Some("on"),
            Some("18446744073709551615"),
        ] {
            assert_eq!(reserve_bytes(full, option), 0);
        }
        assert_eq!(reserve_bytes(full, Some("128")), 128 << 20);
        assert_eq!(reserve_bytes(1 << 20, Some("128")), 1 << 20);
    }
}
