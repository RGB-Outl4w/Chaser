//! Windows launcher inventory. No swap chain, runtime hooks or profile writes.
use windows::Win32::Foundation::LUID;
use windows::Win32::Graphics::Direct3D::D3D_FEATURE_LEVEL_12_0;
use windows::Win32::Graphics::Direct3D12::*;
use windows::Win32::Graphics::Dxgi::Common::DXGI_COLOR_SPACE_RGB_FULL_G2084_NONE_P2020;
use windows::Win32::Graphics::Dxgi::*;
use windows::core::{Interface, Result};

pub(crate) fn luid(id: LUID) -> u64 {
    (u64::from(id.HighPart as u32) << 32) | u64::from(id.LowPart)
}

fn parse_luid(value: &str) -> Option<LUID> {
    let n: u64 = value.parse().ok()?;
    Some(LUID {
        LowPart: n as u32,
        HighPart: (n >> 32) as i32,
    })
}

pub(crate) fn requested_adapter() -> Result<Option<IDXGIAdapter1>> {
    let Some(value) = std::env::var_os("CHASER_ADAPTER_LUID") else {
        return Ok(None);
    };
    let id = parse_luid(&value.to_string_lossy()).ok_or_else(|| {
        windows::core::Error::new(DXGI_ERROR_INVALID_CALL, "invalid render adapter identifier")
    })?;
    // SAFETY: resolve only this boot's explicit LUID. No silent fallback on removal.
    unsafe {
        CreateDXGIFactory2::<IDXGIFactory4>(DXGI_CREATE_FACTORY_FLAGS(0))?
            .EnumAdapterByLuid(id)
            .map(Some)
    }
}

fn label(wide: &[u16]) -> String {
    String::from_utf16_lossy(wide)
        .trim_end_matches('\0')
        .replace(['|', '\n', '\r'], " ")
}

/// Machine-readable, versioned rows consumed locally by the portable UI.
/// The output adapter owns a display. It need not own the render device.
pub fn hardware() -> Result<()> {
    println!("hardware|1|{}", is_x86_feature_detected!("avx2") as u8);
    // SAFETY: DXGI owns all returned interfaces. Each feature query writes to
    // an initialized structure for its feature, with its exact byte size.
    unsafe {
        let factory = CreateDXGIFactory2::<IDXGIFactory4>(DXGI_CREATE_FACTORY_FLAGS(0))?;
        let mut default: Option<ID3D12Device> = None;
        let _ = D3D12CreateDevice(None, D3D_FEATURE_LEVEL_12_0, &mut default);
        let primary = default.as_ref().map(|d| luid(d.GetAdapterLuid()));
        for index in 0.. {
            let Ok(a) = factory.EnumAdapters1(index) else {
                break;
            };
            let d = a.GetDesc1()?;
            if d.Flags & DXGI_ADAPTER_FLAG_SOFTWARE.0 as u32 != 0 {
                continue;
            }
            let id = luid(d.AdapterLuid);
            let default = u8::from(primary == Some(id));
            let (mut ready, mut uma, mut dxr, mut sm) = (0, -1, 0, 0);
            let mut device: Option<ID3D12Device> = None;
            if D3D12CreateDevice(&a, D3D_FEATURE_LEVEL_12_0, &mut device).is_ok()
                && let Some(dev) = device
            {
                let mut arch = D3D12_FEATURE_DATA_ARCHITECTURE::default();
                if dev
                    .CheckFeatureSupport(
                        D3D12_FEATURE_ARCHITECTURE,
                        (&raw mut arch).cast(),
                        size_of_val(&arch) as u32,
                    )
                    .is_ok()
                {
                    uma = i32::from(arch.UMA.as_bool());
                }
                let mut rt = D3D12_FEATURE_DATA_D3D12_OPTIONS5::default();
                if dev
                    .CheckFeatureSupport(
                        D3D12_FEATURE_D3D12_OPTIONS5,
                        (&raw mut rt).cast(),
                        size_of_val(&rt) as u32,
                    )
                    .is_ok()
                {
                    dxr = rt.RaytracingTier.0;
                }
                let mut model = D3D12_FEATURE_DATA_SHADER_MODEL {
                    HighestShaderModel: D3D_SHADER_MODEL_6_6,
                };
                if dev
                    .CheckFeatureSupport(
                        D3D12_FEATURE_SHADER_MODEL,
                        (&raw mut model).cast(),
                        size_of_val(&model) as u32,
                    )
                    .is_ok()
                {
                    sm = model.HighestShaderModel.0;
                }
                let mut caps = D3D12_FEATURE_DATA_D3D12_OPTIONS12::default();
                ready = i32::from(
                    dev.CheckFeatureSupport(
                        D3D12_FEATURE_D3D12_OPTIONS12,
                        (&raw mut caps).cast(),
                        size_of_val(&caps) as u32,
                    )
                    .is_ok()
                        && caps.EnhancedBarriersSupported.as_bool()
                        && dev.cast::<ID3D12Device10>().is_ok(),
                );
            }
            let mut local = DXGI_QUERY_VIDEO_MEMORY_INFO::default();
            if let Ok(a3) = a.cast::<IDXGIAdapter3>() {
                let _ = a3.QueryVideoMemoryInfo(0, DXGI_MEMORY_SEGMENT_GROUP_LOCAL, &mut local);
            }
            println!(
                "gpu|{id}|{}|{}|{}|{}|{uma}|{ready}|{dxr}|{sm}|{default}|{}",
                d.VendorId,
                d.DeviceId,
                d.DedicatedVideoMemory,
                local.Budget,
                label(&d.Description)
            );
            for n in 0.. {
                let Ok(out) = a.EnumOutputs(n) else { break };
                let Ok(desc) = out.GetDesc() else { continue };
                if !desc.AttachedToDesktop.as_bool() {
                    continue;
                }
                let hdr = out
                    .cast::<IDXGIOutput6>()
                    .and_then(|o| o.GetDesc1())
                    .is_ok_and(|o| o.ColorSpace == DXGI_COLOR_SPACE_RGB_FULL_G2084_NONE_P2020);
                println!("output|{id}|{}|{}", label(&desc.DeviceName), u8::from(hdr));
            }
        }
    }
    Ok(())
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn adapter_ids_are_boot_local_and_lossless() {
        for n in [0, 1, 1 << 32, 1 << 63, u64::MAX] {
            assert_eq!(luid(parse_luid(&n.to_string()).unwrap()), n);
        }
        assert!(parse_luid("bad").is_none());
        assert_eq!(label(&[65, 124, 10, 0]), "A  ");
    }
}
