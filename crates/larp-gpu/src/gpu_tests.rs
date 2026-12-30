//! GPU probes that must enable D3D12 validation before creating any device.

/// Enabling the debug layer after a shared device exists removes it. Re-run
/// exactly this test in a fresh process (adapted from VODKA #1496).
pub(crate) fn isolated() -> bool {
    const CHILD: &str = "LARP_GPU_TEST_CHILD";
    let thread = std::thread::current();
    let name = thread.name().expect("named test");
    if std::env::var(CHILD).as_deref() == Ok(name) {
        return true;
    }
    let output = std::process::Command::new(std::env::current_exe().unwrap())
        .args(["--ignored", "--exact", name, "--nocapture"])
        .env(CHILD, name)
        .output()
        .expect("start isolated GPU test");
    let stdout = String::from_utf8_lossy(&output.stdout);
    // A filter matching zero tests also succeeds.
    assert!(
        output.status.success() && stdout.contains("1 passed;"),
        "{name} ({}):\n{stdout}{}",
        output.status,
        String::from_utf8_lossy(&output.stderr)
    );
    // Keep measurements visible with --nocapture even in the isolated child.
    for line in stdout.lines().filter(|line| line.starts_with("Chaser field ") || line.starts_with("Chaser probe ")) {
        println!("{line}");
    }
    false
}

#[cfg(feature = "chaser")]
pub(crate) fn nvidia_device() -> windows::core::Result<windows::Win32::Graphics::Direct3D12::ID3D12Device> {
    vendor_device(0x10de)
}

#[cfg(feature = "chaser")]
pub(crate) fn vendor_device(vendor: u32) -> windows::core::Result<windows::Win32::Graphics::Direct3D12::ID3D12Device> {
    use windows::Win32::Graphics::Direct3D::D3D_FEATURE_LEVEL_12_0;
    use windows::Win32::Graphics::Dxgi::*;
    use windows::Win32::Graphics::Direct3D12::D3D12CreateDevice;

    // SAFETY: DXGI supplies live adapters. Create a standalone device without
    // host initialization, profile updates, NGX or Streamline.
    unsafe {
        let factory = CreateDXGIFactory2::<IDXGIFactory4>(DXGI_CREATE_FACTORY_FLAGS(0))?;
        for i in 0.. {
            let adapter = factory.EnumAdapters1(i)?;
            let desc = adapter.GetDesc1()?;
            if desc.VendorId != vendor || desc.Flags & DXGI_ADAPTER_FLAG_SOFTWARE.0 as u32 != 0 {
                continue;
            }
            let name = String::from_utf16_lossy(&desc.Description);
            eprintln!("GPU probe on {}", name.trim_end_matches('\0'));
            let mut device = None;
            D3D12CreateDevice(&adapter, D3D_FEATURE_LEVEL_12_0, &mut device)?;
            return device.ok_or_else(windows::core::Error::empty);
        }
    }
    unreachable!()
}
