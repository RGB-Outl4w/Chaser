//! Bound a debug-layer replay to a short frame window and one buffer size.
//! Only emits host object identities. Does not inspect or retain contents.
use super::{ID3D12Resource, Interface};
use std::sync::LazyLock;
use windows::Win32::Graphics::Direct3D12::*;

static CONFIG: LazyLock<Option<(u64, u64)>> = LazyLock::new(|| {
    if std::env::var("LARP_D3D12_DEBUG").as_deref() != Ok("1") {
        return None;
    }
    parse(&std::env::var("CHASER_API_AUDIT").ok()?)
});

fn parse(s: &str) -> Option<(u64, u64)> {
    let (a, b) = s.split_once(':')?;
    let (first, bytes) = (a.parse().ok()?, b.parse().ok()?);
    (bytes > 0).then_some((first, bytes))
}

// Zero uses the first upscaler feature as the anchor. Its frame varies
// substantially with debug-layer overhead.
static FIRST: std::sync::OnceLock<u64> = std::sync::OnceLock::new();
pub(crate) fn ready() {
    if matches!(*CONFIG, Some((0, _))) {
        FIRST.get_or_init(crate::frame::current);
    }
}

#[inline]
pub(crate) fn active() -> Option<u64> {
    let (first, bytes) = (*CONFIG)?;
    let first = if first == 0 { *FIRST.get()? } else { first };
    (crate::frame::current().wrapping_sub(first) < 96).then_some(bytes)
}

pub(crate) fn execute(queue: &ID3D12CommandQueue, lists: &[Option<ID3D12CommandList>]) {
    if active().is_some() {
        let ids: Vec<_> = lists
            .iter()
            .flatten()
            .map(|l| l.as_raw() as usize)
            .collect();
        tracing::info!(
            frame = crate::frame::current(),
            queue = queue.as_raw() as usize,
            ?ids,
            "Chaser API execute"
        );
    }
}

pub(super) fn legacy(
    resource: &ID3D12Resource,
    before: D3D12_RESOURCE_STATES,
    after: D3D12_RESOURCE_STATES,
) {
    if (before == D3D12_RESOURCE_STATE_UNORDERED_ACCESS
        || after == D3D12_RESOURCE_STATE_UNORDERED_ACCESS)
        && active().is_some()
    {
        // SAFETY: the caller holds the transition resource.
        let desc = unsafe { resource.GetDesc() };
        if desc.Dimension != D3D12_RESOURCE_DIMENSION_BUFFER {
            tracing::info!(
                frame = crate::frame::current(),
                raw = resource.as_raw() as usize,
                width = desc.Width,
                height = desc.Height,
                format = desc.Format.0,
                before = before.0,
                after = after.0,
                "Chaser API legacy"
            );
        }
    }
}

pub(crate) fn view_limit(device: &ID3D12Device) -> Option<u32> {
    let mut caps = D3D12_FEATURE_DATA_D3D12_OPTIONS19::default();
    // SAFETY: the feature tag, structure and size agree.
    unsafe {
        device.CheckFeatureSupport(
            D3D12_FEATURE_D3D12_OPTIONS19,
            (&raw mut caps).cast(),
            size_of_val(&caps) as u32,
        )
    }
    .ok()?;
    (caps.MaxViewDescriptorHeapSize != 0).then_some(caps.MaxViewDescriptorHeapSize)
}

pub(crate) fn tiled(device: &ID3D12Device, desc: &D3D12_RESOURCE_DESC) -> Option<bool> {
    let mut caps = D3D12_FEATURE_DATA_FORMAT_SUPPORT {
        Format: desc.Format,
        ..Default::default()
    };
    // SAFETY: the feature tag, structure and size agree.
    unsafe {
        device.CheckFeatureSupport(
            D3D12_FEATURE_FORMAT_SUPPORT,
            (&raw mut caps).cast(),
            size_of_val(&caps) as u32,
        )
    }
    .ok()?;
    Some(caps.Support2.contains(D3D12_FORMAT_SUPPORT2_TILED))
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    #[ignore = "isolated D3D12 host and one synthetic submission"]
    fn mapping_survives_until_its_fence() -> windows::core::Result<()> {
        use super::super::{FINISHED, RETIRED, STARTED, bury, host};
        use std::sync::atomic::Ordering::{Acquire, Release};
        use windows::Win32::Graphics::Dxgi::Common::DXGI_SAMPLE_DESC;
        if !crate::gpu_tests::isolated() {
            return Ok(());
        }
        let h = host().expect("D3D12");
        let retired = || {
            RETIRED
                .lock()
                .unwrap()
                .iter()
                .map(|(i, _)| *i)
                .collect::<Vec<_>>()
        };
        let mut resource: Option<ID3D12Resource> = None;
        let mut heap: Option<ID3D12Heap> = None;
        // SAFETY: single tile buffer and a matching device-local heap.
        unsafe {
            h.device.CreateReservedResource(
                &D3D12_RESOURCE_DESC {
                    Dimension: D3D12_RESOURCE_DIMENSION_BUFFER,
                    Width: 65536,
                    Height: 1,
                    DepthOrArraySize: 1,
                    MipLevels: 1,
                    SampleDesc: DXGI_SAMPLE_DESC {
                        Count: 1,
                        Quality: 0,
                    },
                    Layout: D3D12_TEXTURE_LAYOUT_ROW_MAJOR,
                    ..Default::default()
                },
                D3D12_RESOURCE_STATE_COMMON,
                None,
                &mut resource,
            )?;
            h.device.CreateHeap(
                &D3D12_HEAP_DESC {
                    SizeInBytes: 65536,
                    Alignment: 65536,
                    Properties: D3D12_HEAP_PROPERTIES {
                        Type: D3D12_HEAP_TYPE_DEFAULT,
                        ..Default::default()
                    },
                    Flags: D3D12_HEAP_FLAG_ALLOW_ONLY_BUFFERS,
                },
                &mut heap,
            )?;
        }
        let (r, heap) = (resource.unwrap(), heap.unwrap());
        assert!(crate::poolheap::map(&r, &heap, &[0]));
        assert!(retired().is_empty());
        assert_eq!(STARTED.swap(1, Release), 0);
        crate::poolheap::send(h);
        bury(0);
        let held = retired();
        let during = crate::poolheap::mapping_counters();
        // Keep the test's own references until the real mapping signal,
        // including when the candidate is absent.
        let fence = h.tiles_sent.load(Acquire);
        assert!(fence > 0);
        // SAFETY: valid fence and null event wait for the queued signal.
        unsafe {
            h.tiles_fence
                .SetEventOnCompletion(fence, Default::default())?;
            h.device.GetDeviceRemovedReason()?;
        }
        drop((r, heap));
        FINISHED.store(1, Release);
        bury(1);
        assert!(retired().is_empty());
        assert_eq!(held, vec![1]);
        assert_eq!(during, (65536, 65536));
        assert_eq!(crate::poolheap::mapping_counters(), (0, 65536));
        Ok(())
    }

    #[test]
    #[ignore = "isolated D3D12 query on the selected physical adapters"]
    fn device_caps() -> windows::core::Result<()> {
        use windows::Win32::Graphics::Dxgi::Common::*;
        if !crate::gpu_tests::isolated() {
            return Ok(());
        }
        for vendor in [0x10de, 0x1002] {
            let device = crate::gpu_tests::vendor_device(vendor)?;
            let depth = D3D12_RESOURCE_DESC {
                Format: DXGI_FORMAT_R32G8X24_TYPELESS,
                ..Default::default()
            };
            let color = D3D12_RESOURCE_DESC {
                Format: DXGI_FORMAT_R8G8B8A8_UNORM,
                ..Default::default()
            };
            let (d, c, max) = (
                tiled(&device, &depth),
                tiled(&device, &color),
                view_limit(&device),
            );
            assert!(d.is_some() && c.is_some());
            println!("Chaser probe vendor={vendor:x} depth={d:?} color={c:?} max={max:?}");
        }
        Ok(())
    }

    #[test]
    fn replay_needs_explicit_window_and_nonempty_size() {
        assert_eq!(parse("300:512"), Some((300, 512)));
        for s in ["1", "-1:2", "7:0", "7:2:4", ""] {
            assert_eq!(parse(s), None);
        }
    }
}
