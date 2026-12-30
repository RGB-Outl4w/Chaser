use super::*;
use crate::framewarp::tests::test_view;

mod reprojection;

const POSITION: [f64; 3] = [4200.0, -3000.0, 23.0];
const SIZE: [u32; 2] = [33, 19];
const SCALE: [f32; 2] = [1.0 / 1920.0, -1.0 / 1080.0];

/// Reference independent of the shader matrices. Construct a world ray from
/// the source camera axes and project it onto the destination camera axes.
fn project(from: &View, to: &View, [u, v]: [f64; 2]) -> [f64; 2] {
    let x = (u * 2.0 - 1.0) / from.to_clip[0][0];
    let y = (1.0 - v * 2.0) / from.to_clip[1][1];
    let ray =
        [0, 1, 2].map(|i| x * from.to_world[0][i] + y * from.to_world[1][i] - from.to_world[2][i]);
    let dot = |axis: usize| (0..3).map(|i| ray[i] * to.to_world[axis][i]).sum::<f64>();
    let w = -dot(2);
    [
        0.5 + 0.5 * dot(0) * to.to_clip[0][0] / w,
        0.5 - 0.5 * dot(1) * to.to_clip[1][1] / w,
    ]
}

#[test]
fn rotation_maps_both_directions_in_normalized_uv() {
    let view = test_view(POSITION, 0.0, 0.0);
    let target = test_view(POSITION, 0.019, 0.011);
    let cb = constants(&view, &target, SIZE, SCALE).unwrap();
    assert_eq!(cb.identity, 0);
    let map = |m: &[f32; 16], [u, v]: [f64; 2]| {
        let c = |i: usize| {
            (2.0 * u - 1.0) * f64::from(m[i])
                + (1.0 - 2.0 * v) * f64::from(m[i + 4])
                + f64::from(m[i + 12])
        };
        [0.5 + 0.5 * c(0) / c(3), 0.5 - 0.5 * c(1) / c(3)]
    };
    for uv in [[0.0, 0.0], [0.5, 0.5], [0.95, 0.07], [1.0, 1.0]] {
        let source = map(&cb.target_to_rendered, uv);
        let shown = map(&cb.rendered_to_target, uv);
        let round_trip = map(&cb.rendered_to_target, source);
        for i in 0..2 {
            assert!((source[i] - project(&target, &view, uv)[i]).abs() < 1e-6);
            assert!((shown[i] - project(&view, &target, uv)[i]).abs() < 1e-6);
            assert!((round_trip[i] - uv[i]).abs() < 1e-6);
        }
    }
    let [u, v] = map(&cb.target_to_rendered, [0.5, 0.5]);
    assert!(u > 0.5 && v < 0.5);
    assert_eq!(constants(&view, &view, SIZE, SCALE).unwrap().identity, 1);
}

#[test]
fn rejects_translation_projection_changes_invalid_scale_and_singular_views() {
    let view = test_view(POSITION, 0.0, 0.0);
    let rejected = |target: &View| constants(&view, target, SIZE, SCALE).is_none();
    let mut target = view;
    target.to_world[3][0] += 0.001;
    assert!(rejected(&target));
    let mut target = view;
    target.to_clip[0][0] *= 1.1;
    assert!(rejected(&target));
    let mut target = view;
    target.from_world[0][0] = f64::NAN;
    assert!(rejected(&target));
    assert!(rejected(&test_view(POSITION, 1.5, 0.0)));
    for bad in [0.0, f32::NAN, f32::INFINITY] {
        assert!(constants(&view, &view, SIZE, [1.0, bad]).is_none());
    }
}

#[test]
fn field_extent_and_root_layout() {
    assert_eq!(field_size([65, 37]), Some(SIZE));
    assert_eq!(field_size([1, 1]), Some([1, 1]));
    assert_eq!(field_size([1920, 1080]), Some([960, 540]));
    assert_eq!(field_size([0, 2]), None);
    assert_eq!(field_size([u32::MAX, 2]), None);
    assert_eq!(WORDS, 36);
    assert_eq!(std::mem::offset_of!(Constants, size), 128);
    assert_eq!(std::mem::offset_of!(Constants, identity), 136);
}

#[test]
fn field_shader_compiles() {
    host::compile(SOURCE, s!("main"), s!("cs_5_1")).expect("distortion shader");
}

use crate::gpu_tests::nvidia_device;

fn half(bits: u16) -> f64 {
    let sign = if bits & 0x8000 == 0 { 1.0 } else { -1.0 };
    let mantissa = f64::from(bits & 0x3ff);
    match i32::from((bits >> 10) & 31) {
        0 => sign * mantissa * 2f64.powi(-24),
        31 => panic!("nonfinite field value {bits:#06x}"),
        exp => sign * (1024.0 + mantissa) * 2f64.powi(exp - 25),
    }
}

#[test]
#[ignore = "requires an NVIDIA D3D12 adapter"]
fn gpu_rotation_and_identity_match_reference() -> windows::core::Result<()> {
    if !crate::gpu_tests::isolated() {
        return Ok(());
    }
    exercise_field([65, 37], SIZE, false)
}

#[test]
#[ignore = "requires an NVIDIA D3D12 adapter"]
fn gpu_1080p_field_cost_and_coverage() -> windows::core::Result<()> {
    if !crate::gpu_tests::isolated() {
        return Ok(());
    }
    exercise_field([1920, 1080], [960, 540], true)
}

fn exercise_field(window: [u32; 2], size: [u32; 2], profile: bool) -> windows::core::Result<()> {
    use windows::core::Interface;

    let device = nvidia_device()?;
    let mut slot = None;
    Field::ensure(&mut slot, &device, window).expect("field creation");
    let field = slot.unwrap();
    assert_eq!(field.size, size);
    let view = test_view(POSITION, 0.0, 0.0);
    let targets = [test_view(POSITION, 0.019, 0.011), view];
    // SAFETY: the direct list, field, descriptors, allocator and readbacks all
    // live through the blocking fence wait. Each copy uses the device footprint.
    unsafe {
        let queue: ID3D12CommandQueue = device.CreateCommandQueue(&D3D12_COMMAND_QUEUE_DESC {
            Type: D3D12_COMMAND_LIST_TYPE_DIRECT,
            ..Default::default()
        })?;
        let fence: ID3D12Fence = device.CreateFence(0, D3D12_FENCE_FLAG_NONE)?;
        let kind = D3D12_COMMAND_LIST_TYPE_DIRECT;
        let allocator: ID3D12CommandAllocator = device.CreateCommandAllocator(kind)?;
        let list: ID3D12GraphicsCommandList =
            device.CreateCommandList(0, kind, &allocator, None)?;
        let mut footprint = D3D12_PLACED_SUBRESOURCE_FOOTPRINT::default();
        let mut bytes = 0;
        device.GetCopyableFootprints(
            &field.texture.GetDesc(),
            0,
            1,
            0,
            Some(&mut footprint),
            None,
            None,
            Some(&mut bytes),
        );
        let pitch = footprint.Footprint.RowPitch as usize;
        let [width, height] = size.map(|v| v as usize);
        assert_eq!(footprint.Offset, 0);
        assert!(pitch >= width * 8 && ((height - 1) * pitch + width * 8) as u64 <= bytes);
        // Isolated timestamp pairs cover only barriers, binding and field
        // generation. Copies and query resolution are outside these spans.
        const SAMPLES: u32 = 64;
        let mut heap: Option<ID3D12QueryHeap> = None;
        let mut times: Option<ID3D12Resource> = None;
        if profile {
            device.CreateQueryHeap(
                &D3D12_QUERY_HEAP_DESC {
                    Type: D3D12_QUERY_HEAP_TYPE_TIMESTAMP,
                    Count: SAMPLES * 2,
                    NodeMask: 0,
                },
                &mut heap,
            )?;
            let queries = heap.as_ref().unwrap();
            device.CreateCommittedResource(
                &D3D12_HEAP_PROPERTIES {
                    Type: D3D12_HEAP_TYPE_READBACK,
                    ..Default::default()
                },
                D3D12_HEAP_FLAG_NONE,
                &D3D12_RESOURCE_DESC {
                    Flags: D3D12_RESOURCE_FLAG_NONE,
                    ..crate::poolheap::buffer_desc(u64::from(SAMPLES) * 16)
                },
                D3D12_RESOURCE_STATE_COPY_DEST,
                None,
                &mut times,
            )?;
            for _ in 0..8 {
                assert!(field.record(&list, &view, &targets[0], SCALE));
            }
            for i in 0..SAMPLES {
                list.EndQuery(queries, D3D12_QUERY_TYPE_TIMESTAMP, i * 2);
                assert!(field.record(&list, &view, &targets[0], SCALE));
                list.EndQuery(queries, D3D12_QUERY_TYPE_TIMESTAMP, i * 2 + 1);
            }
            list.ResolveQueryData(
                queries,
                D3D12_QUERY_TYPE_TIMESTAMP,
                0,
                SAMPLES * 2,
                times.as_ref().unwrap(),
                0,
            );
        }
        let mut copies = Vec::new();
        for target in &targets {
            let mut buffer: Option<ID3D12Resource> = None;
            device.CreateCommittedResource(
                &D3D12_HEAP_PROPERTIES {
                    Type: D3D12_HEAP_TYPE_READBACK,
                    ..Default::default()
                },
                D3D12_HEAP_FLAG_NONE,
                &D3D12_RESOURCE_DESC {
                    Flags: D3D12_RESOURCE_FLAG_NONE,
                    ..crate::poolheap::buffer_desc(bytes)
                },
                D3D12_RESOURCE_STATE_COPY_DEST,
                None,
                &mut buffer,
            )?;
            let buffer = buffer.expect("readback buffer");
            assert!(field.record(&list, &view, target, SCALE));
            let dst = D3D12_TEXTURE_COPY_LOCATION {
                pResource: ManuallyDrop::new(Some(buffer.clone())),
                Type: D3D12_TEXTURE_COPY_TYPE_PLACED_FOOTPRINT,
                Anonymous: D3D12_TEXTURE_COPY_LOCATION_0 {
                    PlacedFootprint: footprint,
                },
            };
            let src = D3D12_TEXTURE_COPY_LOCATION {
                pResource: ManuallyDrop::new(Some(field.texture.clone())),
                Type: D3D12_TEXTURE_COPY_TYPE_SUBRESOURCE_INDEX,
                Anonymous: D3D12_TEXTURE_COPY_LOCATION_0 {
                    SubresourceIndex: 0,
                },
            };
            list.CopyTextureRegion(&dst, 0, 0, 0, &src, None);
            drop(ManuallyDrop::into_inner(dst.pResource));
            drop(ManuallyDrop::into_inner(src.pResource));
            copies.push(buffer);
        }
        list.Close()?;
        queue.ExecuteCommandLists(&[Some(list.cast()?)]);
        queue.Signal(&fence, 1)?;
        fence.SetEventOnCompletion(1, Default::default())?;
        assert_eq!(fence.GetCompletedValue(), 1, "D3D12 device removed");
        if let Some(times) = times {
            let hz = queue.GetTimestampFrequency()?;
            assert_ne!(hz, 0);
            let mut data = std::ptr::null_mut();
            times.Map(0, None, Some(&mut data))?;
            assert!(!data.is_null());
            let pairs = std::slice::from_raw_parts(data.cast::<[u64; 2]>(), SAMPLES as usize);
            let mut ticks: Vec<_> = pairs
                .iter()
                .map(|[a, b]| b.checked_sub(*a).unwrap())
                .collect();
            times.Unmap(0, Some(&D3D12_RANGE::default()));
            ticks.sort_unstable();
            let us = |i: usize| ticks[i] as f64 * 1e6 / hz as f64;
            assert!(us(31) > 0.);
            println!(
                "Chaser field 1080p samples={SAMPLES} median_us={:.3} p95_us={:.3} max_us={:.3} bytes={bytes}",
                us(31),
                us(60),
                us(63)
            );
        }
        for (target, buffer) in targets.iter().zip(copies) {
            let mut offsets = Vec::new();
            let mut outside = 0;
            let mut peak_pixels = 0f64;
            let mut data = std::ptr::null_mut();
            buffer.Map(0, None, Some(&mut data))?;
            assert!(!data.is_null());
            for y in 0..height {
                let row = std::slice::from_raw_parts(
                    data.cast::<u8>().add(y * pitch).cast::<u16>(),
                    width * 4,
                );
                for x in 0..width {
                    if profile {
                        offsets.push([half(row[x * 4]), half(row[x * 4 + 1])]);
                    }
                    let uv = [
                        (x as f64 + 0.5) / width as f64,
                        (y as f64 + 0.5) / height as f64,
                    ];
                    let rg = project(target, &view, uv);
                    let ba = project(&view, target, uv);
                    if rg.iter().any(|u| !(0.0..=1.0).contains(u)) {
                        outside += 1;
                    }
                    for i in 0..4 {
                        let value = half(row[x * 4 + i]);
                        if target.to_world == view.to_world {
                            assert_eq!(value, 0.0, "stale field at {x},{y} channel {i}");
                        } else {
                            let expected = [rg, ba][i / 2][i % 2] - uv[i % 2];
                            peak_pixels = peak_pixels
                                .max((expected - value).abs() * f64::from(window[i % 2]));
                            let tolerance = 3e-7 + expected.abs() / 1024.0;
                            assert!(
                                (expected - value).abs() <= tolerance,
                                "{x},{y} channel {i}: expected {expected}, read {value}"
                            );
                        }
                    }
                }
            }
            buffer.Unmap(0, Some(&D3D12_RANGE::default()));
            if profile {
                synthetic_scene(&offsets, window, &view, target);
            }
            if profile && target.to_world != view.to_world {
                assert!(outside > 0 && outside < width * height);
                println!(
                    "Chaser field 1080p outside={outside} samples={} peak_axis_error_px={peak_pixels:.5}",
                    width * height
                );
            }
        }
    }
    Ok(())
}

// CPU reference only. Reconstruct the measured half-resolution RG field at
// output pixel centers, with clamped field taps but no clamping of scene UVs.
fn source_pixel(field: &[[f64; 2]], size: [usize; 2], x: usize, y: usize) -> [f64; 2] {
    let [w, h] = size;
    let taps = |p: usize, n: usize| {
        let u = (p as f64 * 0.5 - 0.25).clamp(0., (n - 1) as f64);
        let a = u as usize;
        (a, (a + 1).min(n - 1), u - a as f64)
    };
    let (a, b, fx) = taps(x, w / 2);
    let (c, d, fy) = taps(y, h / 2);
    [0, 1].map(|i| {
        let row = |j| {
            let base: usize = j * (w / 2);
            field[base + a][i] * (1. - fx) + field[base + b][i] * fx
        };
        [x, y][i] as f64 + (row(c) * (1. - fy) + row(d) * fy) * size[i] as f64
    })
}

fn covered([u, v]: [f64; 2], [w, h]: [usize; 2], pad: f64) -> bool {
    u >= -pad && v >= -pad && u <= (w - 1) as f64 + pad && v <= (h - 1) as f64 + pad
}

// A high-contrast procedural scene that also defines ground truth beyond
// the viewport. The HUD is a translucent cross in display coordinates.
fn scene(u: f64, v: f64) -> f64 {
    let texel = |x: i32, y: i32| {
        if x.rem_euclid(43) == 0 {
            1.
        } else {
            ((x >> 4 ^ y >> 4) & 1) as f64 * 0.75
        }
    };
    let (x, y) = (u.floor() as i32, v.floor() as i32);
    let (fx, fy) = (u - x as f64, v - y as f64);
    let row = |j| texel(x, j) * (1. - fx) + texel(x + 1, j) * fx;
    row(y) * (1. - fy) + row(y + 1) * fy
}

fn composite(source: [f64; 2], pixel: [usize; 2], size: [usize; 2], pad: f64) -> f64 {
    let [x, y] = pixel;
    let [u, v] = if covered(source, size, pad) {
        source
    } else {
        [x as f64, y as f64]
    };
    let (dx, dy) = (x.abs_diff(size[0] / 2), y.abs_diff(size[1] / 2));
    let color = scene(u, v);
    if dx.min(dy) <= 1 && dx.max(dy) <= 15 {
        color * 0.5 + 0.5
    } else {
        color
    }
}

#[test]
fn hud_is_applied_once_after_sampling_and_bad_taps_fall_back() {
    let size = [96, 64];
    let zero = vec![[0., 0.]; 48 * 32];
    assert_eq!(source_pixel(&zero, size, 95, 63), [95., 63.]);
    assert_eq!(composite([0., 0.], [1, 1], size, 0.), 1.);
    assert_eq!(composite([1., 1.], [48, 32], size, 0.), 0.5);
    for bad in [
        [f64::NAN, 1.],
        [95.01, 1.],
        [1., -0.01],
        [1., f64::INFINITY],
    ] {
        assert_eq!(composite(bad, [1, 1], size, 0.), 0.);
    }
}

fn synthetic_scene(field: &[[f64; 2]], window: [u32; 2], view: &View, target: &View) {
    let size @ [w, h] = window.map(|v| v as usize);
    let mut missing = [0usize; 4];
    let mut visible = 0;
    let mut taper_error = 0;
    let mut envelope = [0usize; 4];
    let mut worst_step = 0f64;
    let mut above = vec![[0.; 2]; w];
    let mut peak = 0f64;
    for y in 0..h {
        let mut left = [0.; 2];
        for (x, previous) in above.iter_mut().enumerate() {
            let src = source_pixel(field, size, x, y);
            assert!(src.iter().all(|v| v.is_finite()));
            let uv = [(x as f64 + 0.5) / w as f64, (y as f64 + 0.5) / h as f64];
            let exact = project(target, view, uv);
            for i in 0..2 {
                peak = peak.max((src[i] + 0.5 - exact[i] * size[i] as f64).abs());
            }
            for (count, pad) in missing.iter_mut().zip([0., 16., 32., 64.]) {
                *count += usize::from(!covered(src, size, pad));
            }
            let guarded = composite(src, [x, y], size, 0.);
            let truth = composite(src, [x, y], size, f64::INFINITY);
            visible += usize::from((guarded - truth).abs() > 0.1);
            for i in 0..2 {
                envelope[2 * i] = envelope[2 * i].max((-src[i]).ceil() as usize);
                let over = src[i] - (size[i] - 1) as f64;
                envelope[2 * i + 1] = envelope[2 * i + 1].max(over.ceil() as usize);
            }
            // A continuous alternative to the hard seam. Measure how much
            // adjacent pixels disagree about displacement near the border.
            let edge = x.min(w - 1 - x).min(y.min(h - 1 - y));
            let t = (edge as f64 / 96.).min(1.);
            let weight = t * t * (3. - 2. * t);
            let delta = [0, 1].map(|i| (src[i] - [x, y][i] as f64) * weight);
            let tapered = [x as f64 + delta[0], y as f64 + delta[1]];
            assert!(covered(tapered, size, 0.));
            for i in 0..2 {
                worst_step = worst_step
                    .max((delta[i] - left[i]).abs())
                    .max((delta[i] - previous[i]).abs());
            }
            left = delta;
            *previous = delta;
            taper_error += usize::from((composite(tapered, [x, y], size, 0.) - truth).abs() > 0.1);
        }
    }
    println!(
        "Chaser field margins_lrtb={envelope:?} taper_error_gt_0.1={taper_error} max_delta_step={worst_step:.5}"
    );
    println!(
        "Chaser field synthetic {w}x{h} missing_0_16_32_64={missing:?} fallback_error_gt_0.1={visible} peak_px={peak:.5}"
    );
    assert!(peak < 0.15);
    if target.to_world == view.to_world {
        assert_eq!(missing, [0; 4]);
        assert_eq!(visible, 0);
        assert_eq!(taper_error, 0);
        assert_eq!(worst_step, 0.);
    } else {
        assert!(visible > 0 && visible <= missing[0]);
        assert!(missing.windows(2).all(|p| p[0] >= p[1]));
        assert_eq!(missing[3], 0);
        assert!(worst_step < 1.);
    }
}
