//! Explicit opt-in only. Create PSOs without submitting work or opening the game cache.
use super::{PACK, Plan, SUFFIXES, load};
use std::{fs, path::Path, process::Command, time::SystemTime};
use windows::Win32::Graphics::{Direct3D12::*, Dxgi::*};

fn compile(src: &Path, dest: &Path) {
    let output = Command::new(std::env::var_os("DXC").unwrap_or_else(|| "dxc.exe".into()))
        .args([
            "-nologo",
            "-T",
            "cs_6_6",
            "-E",
            "main",
            "-HV",
            "2021",
            "-O3",
            "-Qstrip_reflect",
        ])
        .arg(src)
        .arg("-Fo")
        .arg(dest)
        .output()
        .expect("Set DXC to the installed x64 Windows SDK dxc.exe");
    assert!(
        output.status.success(),
        "{}: {}",
        src.display(),
        String::from_utf8_lossy(&output.stderr)
    );
}

fn pipeline(device: &ID3D12Device, bytes: &[u8], plan: Option<&Plan>, sampler_count: u32) {
    // Placeholder samplers only verify register coverage. No dispatch.
    let samplers = (0..sampler_count)
        .map(|reg| D3D12_STATIC_SAMPLER_DESC {
            Filter: D3D12_FILTER_MIN_MAG_MIP_LINEAR,
            AddressU: D3D12_TEXTURE_ADDRESS_MODE_CLAMP,
            AddressV: D3D12_TEXTURE_ADDRESS_MODE_CLAMP,
            AddressW: D3D12_TEXTURE_ADDRESS_MODE_CLAMP,
            ComparisonFunc: D3D12_COMPARISON_FUNC_ALWAYS,
            MaxLOD: f32::MAX,
            MaxAnisotropy: 1,
            ShaderRegister: reg,
            ShaderVisibility: D3D12_SHADER_VISIBILITY_ALL,
            ..Default::default()
        })
        .collect::<Vec<_>>();
    super::compute::create(device, bytes, plan, &samplers).unwrap();
}

#[test]
#[ignore = "requires Windows SDK DXC and a hardware D3D12 device"]
fn promoted_and_ordinary_compute_pipelines() {
    let host = crate::host::host().expect("D3D12 host");
    let device = &host.device;
    // SAFETY: the factory resolves the actual D3D12 device LUID, independent of adapter order.
    let desc = unsafe {
        let factory: IDXGIFactory4 = CreateDXGIFactory2(DXGI_CREATE_FACTORY_FLAGS(0)).unwrap();
        let adapter: IDXGIAdapter1 = factory.EnumAdapterByLuid(device.GetAdapterLuid()).unwrap();
        adapter.GetDesc1().unwrap()
    };
    assert_eq!(desc.Flags & DXGI_ADAPTER_FLAG_SOFTWARE.0 as u32, 0);
    let nvidia = desc.VendorId == 0x10de;
    let name = String::from_utf16_lossy(&desc.Description);
    let scratch = std::env::temp_dir().join(format!(
        "chaser-10c4-{}-{}",
        std::process::id(),
        SystemTime::now()
            .duration_since(SystemTime::UNIX_EPOCH)
            .unwrap()
            .as_nanos()
    ));
    fs::create_dir(&scratch).unwrap();
    eprintln!(
        "{} {:04x}:{:04x} scratch {}",
        name.trim_end_matches('\0'),
        desc.VendorId,
        desc.DeviceId,
        scratch.display()
    );
    let pack = scratch.join("shader-replace");
    fs::create_dir(&pack).unwrap();
    let shaders = std::path::PathBuf::from(
        std::env::var_os("CHASER_SHADER_ROOT").expect("set CHASER_SHADER_ROOT"),
    );
    let declarations = Path::new(env!("CARGO_MANIFEST_DIR")).join("../../shaders/chaser-bindings");
    for c in PACK {
        let name = format!("{}.compute.dxil", c.hash);
        let ordinary = scratch.join(&name);
        let promoted = pack.join(&name);
        let source = shaders.join("chaser-bindings").join(&name);
        let sidecar = declarations.join(&name);
        compile(
            &shaders.join("replace").join(&name).with_extension("hlsl"),
            &ordinary,
        );
        compile(&source.with_extension("hlsl"), &promoted);
        for ext in SUFFIXES {
            fs::copy(sidecar.with_extension(ext), promoted.with_extension(ext)).unwrap();
        }
        let (_, original) = load(&ordinary).unwrap();
        let fallback = || (original.bytes.clone(), None);
        assert_eq!(c.select(false, nvidia, &pack, &original), fallback());
        let (file, plan) = c.load(&pack).unwrap();
        let mut wrong = file.bindings.clone();
        let t = wrong
            .iter_mut()
            .find(|b| b.space == 2 && b.kind == 3)
            .unwrap();
        t.shape = if t.shape == 2 { 10 } else { 2 };
        assert!(plan.validate(&wrong, c.samplers).is_err());
        let mut wrong = file.bindings.clone();
        let b = wrong
            .iter_mut()
            .find(|b| b.space == 1 && b.kind == 2)
            .unwrap();
        b.lower = 140;
        b.upper = 140;
        assert!(plan.validate(&wrong, c.samplers).is_err());
        let (chosen, selection) = c.select(true, nvidia, &pack, &original);
        assert_eq!(selection.as_ref(), Some(&plan));
        assert_eq!(chosen, file.bytes);
        assert_ne!(chosen, original.bytes);
        super::vsh5::exercise(&chosen, &plan);
        pipeline(device, &original.bytes, None, c.samplers);
        pipeline(device, &chosen, Some(&plan), c.samplers);
        eprintln!(
            "{} {} DWORDs, {} -> {} DXIL bytes, both PSOs accepted",
            c.hash,
            plan.cost(),
            original.bytes.len(),
            chosen.len()
        );
        // Damage only this test's private staging directory.
        for ext in SUFFIXES {
            let path = promoted.with_extension(ext);
            fs::remove_file(&path).unwrap();
            assert_eq!(c.select(true, nvidia, &pack, &original), fallback());
            fs::write(&path, "0 0 0 wrong-register\n").unwrap();
            assert_eq!(c.select(true, nvidia, &pack, &original), fallback());
            fs::copy(sidecar.with_extension(ext), path).unwrap();
        }
        fs::remove_file(&promoted).unwrap();
        assert_eq!(c.select(true, nvidia, &pack, &original), fallback());
        fs::copy(&ordinary, &promoted).unwrap();
        assert_eq!(c.select(true, nvidia, &pack, &original), fallback());
        assert!(c.load(&pack).err().unwrap().contains("PSV"));
    }
    fs::remove_dir_all(scratch).unwrap();
}
