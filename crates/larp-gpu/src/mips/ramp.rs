//! A colour ramp's first CPU sample can otherwise force a graphics fence
//! after upload. Reuse the level-zero image produced by the detile worker.
use super::{
    CpuImage, D3D12_RESOURCE_DESC, D3D12_RESOURCE_DIMENSION_TEXTURE2D, level_image, record,
    with_mips,
};
use std::sync::{
    OnceLock,
    atomic::{AtomicUsize, Ordering::Relaxed},
};

const LIMIT: usize = 16 << 20;
const MAX_IMAGE: usize = 256 << 10;
static USED: AtomicUsize = AtomicUsize::new(0);

#[derive(Clone, Copy, PartialEq)]
enum Mode {
    Off,
    Verify,
    On,
}

fn mode() -> Mode {
    static MODE: OnceLock<Mode> = OnceLock::new();
    *MODE.get_or_init(|| match std::env::var("CHASER_RAMP_CACHE").as_deref() {
        Ok("verify") if cfg!(feature = "chaser") => Mode::Verify,
        Ok("1") if cfg!(feature = "chaser") => Mode::On,
        _ => Mode::Off,
    })
}

fn length(width: u32, height: u32) -> Option<usize> {
    let len = width.checked_mul(height)?.checked_mul(4)? as usize;
    (1..=MAX_IMAGE).contains(&len).then_some(len)
}

pub(super) fn candidate(
    desc: &D3D12_RESOURCE_DESC,
    layout: &larp_formats::texture::Layout,
) -> bool {
    use windows::Win32::Graphics::Dxgi::Common::*;
    mode() != Mode::Off
        && desc.Dimension == D3D12_RESOURCE_DIMENSION_TEXTURE2D
        && matches!(
            desc.Format,
            DXGI_FORMAT_R8G8B8A8_UNORM
                | DXGI_FORMAT_R8G8B8A8_TYPELESS
                | DXGI_FORMAT_R8G8B8A8_UNORM_SRGB
        )
        && desc.DepthOrArraySize == 1
        && desc.SampleDesc.Count == 1
        && layout.slices == 1
        && layout.desc.element_bytes == 4
        && desc.Width == u64::from(layout.desc.width)
        && desc.Height == layout.desc.height
        && length(layout.desc.width, layout.desc.height).is_some()
}

pub(super) struct Saved(CpuImage);

impl Saved {
    pub(super) fn new(width: u32, height: u32, bytes: Vec<u8>) -> Option<Self> {
        let len = length(width, height)?;
        if bytes.len() != len {
            return None;
        }
        USED.fetch_update(Relaxed, Relaxed, |n| {
            n.checked_add(len).filter(|v| *v <= LIMIT)
        })
        .ok()?;
        Some(Self(CpuImage {
            bytes: bytes.into(),
            width,
            height,
            depth: 1,
            row_bytes: width * 4,
            rows: height,
        }))
    }
}

impl Drop for Saved {
    fn drop(&mut self) {
        USED.fetch_sub(self.0.bytes.len(), Relaxed);
    }
}

fn identical(a: &CpuImage, b: &CpuImage) -> bool {
    a.width == b.width
        && a.height == b.height
        && a.depth == b.depth
        && a.rows == b.rows
        && a.row_bytes == b.row_bytes
        && a.bytes == b.bytes
}

/// Read a loaded colour ramp. Other consumers and GPU resource state are
/// unaffected. Verification always returns the original readback.
pub fn ramp_image(handle: u64) -> Option<CpuImage> {
    let mode = mode();
    if mode == Mode::Off {
        return level_image(handle, 0);
    }
    let saved = with_mips(|m| {
        let l = record(m, handle).ok()?.loaded.as_ref()?;
        if l.objects != 0 || l.row_epoch != 0 || !l.sent {
            return None;
        }
        Some(l.ramp.as_ref()?.0.clone())
    });
    if mode == Mode::On && saved.is_some() {
        static HITS: AtomicUsize = AtomicUsize::new(0);
        let hits = HITS.fetch_add(1, Relaxed) + 1;
        if hits.is_power_of_two() {
            tracing::info!(hits, retained = USED.load(Relaxed), "Chaser ramp cache");
        }
        return saved;
    }
    let original = level_image(handle, 0);
    if mode == Mode::Verify {
        let matched = saved
            .as_ref()
            .zip(original.as_ref())
            .is_some_and(|(a, b)| identical(a, b));
        tracing::info!(
            handle,
            cached = saved.is_some(),
            matched,
            width = original.as_ref().map_or(0, |i| i.width),
            height = original.as_ref().map_or(0, |i| i.height),
            retained = USED.load(Relaxed),
            "Chaser ramp check"
        );
        if saved.is_some() && !matched {
            tracing::warn!(handle, "Chaser ramp verification failed");
        }
    }
    original
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn bounded_level_zero_and_full_comparison() {
        assert_eq!(length(u32::MAX, 2), None);
        assert_eq!(length(256, 256), Some(MAX_IMAGE));
        assert_eq!(length(257, 256), None);
        assert!(Saved::new(2, 1, vec![1; 7]).is_none());
        let a = Saved::new(2, 1, vec![1; 8]).unwrap();
        let mut b = a.0.clone();
        assert!(identical(&a.0, &b));
        b.rows = 2;
        assert!(!identical(&a.0, &b));
        b.rows = 1;
        b.bytes = vec![2; 8].into();
        assert!(!identical(&a.0, &b));
    }
}
