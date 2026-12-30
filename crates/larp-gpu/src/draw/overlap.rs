//! D3D12 message 1378. One direct pass writes to a full-size color view
//! and a smaller scene depth view. Neither attachment can be dropped.
//! Bound the raster area for just that draw, preserving viewport scaling.

use super::{State, This};
use windows::Win32::Foundation::RECT;
use windows::Win32::Graphics::Direct3D12::*;

impl State {
    pub(super) fn overlap_scissor(&self) -> Option<RECT> {
        let ([color], [view], [viewport], [rect]) = (
            self.targets.as_slice(),
            self.target_views.as_slice(),
            self.viewports.as_slice(),
            self.scissors.as_slice(),
        ) else {
            return None;
        };
        if self.depth == 0
            || view.desc()?.ViewDimension != D3D12_RTV_DIMENSION_TEXTURE2D
            || self.depth_view?.depth_desc()?.ViewDimension != D3D12_DSV_DIMENSION_TEXTURE2D
        {
            return None;
        }
        let color = crate::resource::host_made(*color as This)?;
        let depth = crate::resource::host_made(self.depth as This)?;
        // SAFETY: both resources belong to the views of this prepared draw.
        let (color, depth) = unsafe { (color.GetDesc(), depth.GetDesc()) };
        joint_area(viewport, rect, &color, &depth)
    }
}

fn joint_area(
    viewport: &D3D12_VIEWPORT,
    rect: &RECT,
    color: &D3D12_RESOURCE_DESC,
    depth: &D3D12_RESOURCE_DESC,
) -> Option<RECT> {
    let plain = |d: &D3D12_RESOURCE_DESC| {
        d.Dimension == D3D12_RESOURCE_DIMENSION_TEXTURE2D
            && d.MipLevels == 1
            && d.DepthOrArraySize == 1
            && d.SampleDesc.Count == 1
    };
    if !plain(color)
        || !plain(depth)
        || depth.Width == 0
        || depth.Height == 0
        || depth.Width >= color.Width
        || depth.Height >= color.Height
        || viewport.TopLeftX != 0.0
        || viewport.TopLeftY != 0.0
        || viewport.Width != color.Width as f32
        || viewport.Height != color.Height as f32
        || rect.left != 0
        || rect.top != 0
        || u64::try_from(rect.right).ok()? != color.Width
        || u32::try_from(rect.bottom).ok()? != color.Height
    {
        return None;
    }
    Some(RECT {
        left: 0,
        top: 0,
        right: depth.Width as i32,
        bottom: depth.Height as i32,
    })
}

#[cfg(test)]
mod tests {
    use super::*;
    use windows::Win32::Graphics::Dxgi::Common::DXGI_SAMPLE_DESC;

    fn target(w: u64, h: u32) -> D3D12_RESOURCE_DESC {
        D3D12_RESOURCE_DESC {
            Dimension: D3D12_RESOURCE_DIMENSION_TEXTURE2D,
            Width: w,
            Height: h,
            DepthOrArraySize: 1,
            MipLevels: 1,
            SampleDesc: DXGI_SAMPLE_DESC {
                Count: 1,
                Quality: 0,
            },
            ..Default::default()
        }
    }

    #[test]
    fn restricts_only_full_color_draws_with_smaller_plain_depth() {
        let v = D3D12_VIEWPORT {
            Width: 1920.0,
            Height: 1080.0,
            MaxDepth: 1.0,
            ..Default::default()
        };
        let r = RECT {
            left: 0,
            top: 0,
            right: 1920,
            bottom: 1080,
        };
        let c = target(1920, 1080);
        let d = target(1280, 720);
        let clipped = joint_area(&v, &r, &c, &d).unwrap();
        assert_eq!(
            (clipped.left, clipped.top, clipped.right, clipped.bottom),
            (0, 0, 1280, 720)
        );
        assert_eq!(
            (r.right, r.bottom, v.Width, v.Height),
            (1920, 1080, 1920.0, 1080.0)
        );
        assert!(joint_area(&v, &r, &c, &c).is_none());
        assert!(joint_area(&v, &r, &c, &target(960, 1080)).is_none());
        assert!(joint_area(&v, &r, &c, &target(1280, 1200)).is_none());
        assert!(joint_area(&v, &r, &c, &D3D12_RESOURCE_DESC { MipLevels: 2, ..d }).is_none());
        assert!(
            joint_area(
                &v,
                &r,
                &D3D12_RESOURCE_DESC {
                    DepthOrArraySize: 2,
                    ..c
                },
                &d
            )
            .is_none()
        );
        assert!(joint_area(&v, &RECT { left: 8, ..r }, &c, &d).is_none());
        assert!(joint_area(&v, &clipped, &c, &d).is_none());
        assert!(joint_area(&D3D12_VIEWPORT { TopLeftY: 8.0, ..v }, &r, &c, &d).is_none());
    }
}
