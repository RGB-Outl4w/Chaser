//! Phase 10D. Standalone camera-only gather. Never modify the live viewport.
use super::*;
use windows::core::Interface;

mod visibility;

const W: usize = 1920;
const H: usize = 1080;
const SIZE_PX: [usize; 2] = [W, H];

fn pixel(from: &View, to: &View, x: usize, y: usize) -> [f64; 2] {
    let [u, v] = project(
        from,
        to,
        [(x as f64 + 0.5) / W as f64, (y as f64 + 0.5) / H as f64],
    );
    [u * W as f64 - 0.5, v * H as f64 - 0.5]
}

// For a positive denominator, the extrema of each projected coordinate
// occur at corners. Round outward for arithmetic error and the 2x2 filter.
fn extent(view: &View, target: &View, cut: bool) -> Option<[usize; 4]> {
    if cut {
        return None;
    }
    constants(view, target, [W as u32, H as u32], SCALE)?;
    if view.to_world == target.to_world {
        return Some([0; 4]);
    }
    let mut pad = [0; 4];
    for x in [0, W - 1] {
        for y in [0, H - 1] {
            let [u, v] = pixel(target, view, x, y);
            for (p, gap) in pad
                .iter_mut()
                .zip([-u, u - (W - 1) as f64, -v, v - (H - 1) as f64])
            {
                if !gap.is_finite() || gap > 63. {
                    return None;
                }
                *p = (*p).max(((gap + 0.01).ceil() as usize).next_multiple_of(8));
            }
        }
    }
    Some(pad)
}

// A late pose can only use coverage the renderer already supplied. Never
// move the viewport, extend the image with repeated pixels or crop it.
fn plan(view: &View, target: &View, cut: bool, available: [usize; 4]) -> Option<[u32; 20]> {
    let needed = extent(view, target, cut)?;
    if needed == [0; 4] || needed.iter().zip(available).any(|(&n, a)| n > a || a > 64) {
        return None;
    }
    let [l, r, t, b] = available;
    let mut words = [0; 20];
    words[..16].copy_from_slice(&projection(target, view)?.map(f32::to_bits));
    words[16..].copy_from_slice(&[l, t, W + l + r, H + t + b].map(|v| v as u32));
    Some(words)
}

#[test]
fn current_viewport_and_wrong_direction_hold_the_original_frame() {
    let a = test_view(POSITION, 0., 0.);
    let b = test_view(POSITION, 0.019, 0.011);
    for padding in [[0; 4], [48, 0, 0, 32], [0, 40, 32, 0], [0, 48, 24, 0]] {
        assert!(plan(&a, &b, false, padding).is_none());
    }
    assert!(plan(&a, &b, true, [64; 4]).is_none());
    assert!(plan(&a, &a, false, [64; 4]).is_none());
    let wide = plan(&a, &b, false, [64; 4]).unwrap();
    assert_eq!(&wide[16..], &[64, 64, 2048, 1208]);
}

#[test]
fn reject_cuts_translation_and_excess_motion() {
    let a = test_view(POSITION, 0., 0.);
    assert_eq!(extent(&a, &a, false), Some([0; 4]));
    assert!(extent(&a, &a, true).is_none());
    assert!(extent(&a, &test_view(POSITION, 0.2, 0.), false).is_none());
    assert!(extent(&a, &test_view([0.; 3], 0.01, 0.), false).is_none());
    let [l, r, t, b] = extent(&a, &test_view(POSITION, 0.019, 0.011), false).unwrap();
    assert_eq!([l, r, t, b], [0, 48, 32, 0]);
    assert_eq!(
        extent(&a, &test_view(POSITION, -0.019, -0.011), false),
        Some([r, l, b, t])
    );
}

// Best case for history: the scene is entirely static, no camera translation
// and all past pixels are valid. Even here, unseen rays cannot be recovered.
#[test]
fn history_coverage() {
    let view = test_view(POSITION, 0., 0.);
    for (yaw, pitch) in [(0.019, 0.011), (0.83_f64.to_radians(), 0.)] {
        let target = test_view(POSITION, yaw, pitch);
        let prior = [-2., 2.].map(|s| test_view(POSITION, s * yaw, s * pitch));
        let mut missing = 0;
        let mut rescued = [0; 2];
        for y in 0..H {
            for x in 0..W {
                if !covered(pixel(&target, &view, x, y), SIZE_PX, 0.) {
                    missing += 1;
                    for i in 0..2 {
                        rescued[i] +=
                            usize::from(covered(pixel(&target, &prior[i], x, y), SIZE_PX, 0.));
                    }
                }
            }
        }
        println!(
            "Chaser field yaw={yaw:.6} pitch={pitch:.6} missing={missing} history_continuing_reversing={rescued:?} margins={:?}",
            extent(&view, &target, false).unwrap()
        );
        assert!(missing > 0 && rescued[0] < missing && rescued[1] > rescued[0]);
    }
}

const GATHER: &str = r#"
cbuffer Camera : register(b0) {
    row_major float4x4 to_source;
    uint2 origin;
    uint2 extent;
};
StructuredBuffer<float> scene : register(t0);
RWStructuredBuffer<float> outputImage : register(u0);
[numthreads(8,8,1)]
void main(uint3 id : SV_DispatchThreadID) {
    uint2 size = uint2(1920,1080);
    if (any(id.xy >= size)) return;
    float2 uv = (float2(id.xy)+0.5) / size;
    float4 clip = mul(float4(uv * float2(2,-2) + float2(-1,1),0,1), to_source);
    float2 p = (clip.xy/clip.w * float2(0.5,-0.5) + 0.5) * size - 0.5 + origin;
    uint dest = id.y * size.x + id.x;
    if (any(p < 0) || any(p > extent-1)) {
        outputImage[dest] = -1;
        return;
    }
    uint2 lo = (uint2)p, hi = min(lo+1, extent-1);
    // Use the very same texel origin for indexing and interpolation.
    // A separate frac(p) can round across an integer after adding origin.
    float2 f = saturate(p - float2(lo));
    float a = lerp(scene[lo.y*extent.x+lo.x], scene[lo.y*extent.x+hi.x], f.x);
    float b = lerp(scene[hi.y*extent.x+lo.x], scene[hi.y*extent.x+hi.x], f.x);
    float color = lerp(a,b,f.y);
    int2 d = abs(int2(id.xy) - int2(size/2));
    if (min(d.x,d.y)<=1 && max(d.x,d.y)<=15) color=0.5*color+0.5;
    outputImage[dest] = color;
}
"#;

#[test]
fn gather_compiles() {
    host::compile(GATHER, s!("main"), s!("cs_5_1")).unwrap();
}

fn buffer(
    device: &ID3D12Device,
    bytes: u64,
    heap: D3D12_HEAP_TYPE,
    state: D3D12_RESOURCE_STATES,
) -> windows::core::Result<ID3D12Resource> {
    let mut resource = None;
    let flags = if state == D3D12_RESOURCE_STATE_UNORDERED_ACCESS {
        D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS
    } else {
        D3D12_RESOURCE_FLAG_NONE
    };
    // SAFETY: all descriptors live through this synchronous allocation.
    unsafe {
        device.CreateCommittedResource(
            &D3D12_HEAP_PROPERTIES {
                Type: heap,
                ..Default::default()
            },
            D3D12_HEAP_FLAG_NONE,
            &D3D12_RESOURCE_DESC {
                Dimension: D3D12_RESOURCE_DIMENSION_BUFFER,
                Width: bytes,
                Height: 1,
                DepthOrArraySize: 1,
                MipLevels: 1,
                SampleDesc: DXGI_SAMPLE_DESC {
                    Count: 1,
                    Quality: 0,
                },
                Layout: D3D12_TEXTURE_LAYOUT_ROW_MAJOR,
                Flags: flags,
                ..Default::default()
            },
            state,
            None,
            &mut resource,
        )?;
    }
    Ok(resource.unwrap())
}

#[test]
#[ignore = "standalone NVIDIA D3D12 device"]
fn gpu_gather() -> windows::core::Result<()> {
    if !crate::gpu_tests::isolated() {
        return Ok(());
    }
    let (device, root, pso) = kernel(GATHER)?;
    let view = test_view(POSITION, 0., 0.);
    for (yaw, pitch) in [
        (0.019, 0.011),
        (-0.019, -0.011),
        (0.83_f64.to_radians(), 0.),
    ] {
        let target = test_view(POSITION, yaw, pitch);
        run(&device, &root, &pso, &view, &target)?;
    }
    Ok(())
}

fn run(
    device: &ID3D12Device,
    root: &ID3D12RootSignature,
    pso: &ID3D12PipelineState,
    view: &View,
    target: &View,
) -> windows::core::Result<()> {
    let pad @ [left, right, top, bottom] = extent(view, target, false).unwrap();
    let (width, height) = (W + left + right, H + top + bottom);
    let words = plan(view, target, false, pad).expect("synthetic scene has the requested coverage");
    let mut input = vec![0.; width * height];
    for (i, p) in input.iter_mut().enumerate() {
        *p = scene(
            (i % width) as f64 - left as f64,
            (i / width) as f64 - top as f64,
        ) as f32;
    }
    let (output, median, p95) = dispatch(device, root, pso, &words, &input, false)?;
    let mut peak = 0f64;
    let mut bad = 0;
    for (i, &sample) in output.iter().enumerate() {
        let (x, y) = (i % W, i / W);
        let truth = composite(pixel(target, view, x, y), [x, y], SIZE_PX, f64::INFINITY);
        let err = (sample as f64 - truth).abs();
        peak = peak.max(err);
        if !sample.is_finite() || sample < 0. || err > 0.001 {
            if bad < 3 {
                println!(
                    "Chaser field mismatch at {x},{y} uv_px={:?} sample={sample} truth={truth}",
                    pixel(target, view, x, y)
                );
            }
            bad += 1;
        }
    }
    println!(
        "Chaser field gather pad={pad:?} extra={} bad={bad} peak={peak:.6} median_us={:.3} p95_us={:.3}",
        width * height - W * H,
        median,
        p95
    );
    assert_eq!(bad, 0);
    Ok(())
}

fn kernel(
    shader: &str,
) -> windows::core::Result<(ID3D12Device, ID3D12RootSignature, ID3D12PipelineState)> {
    let device = nvidia_device()?;
    let root = host::root_signature_from_params(
        &device,
        &[
            host::root_param_constants(0, 20),
            host::root_param_descriptor(D3D12_ROOT_PARAMETER_TYPE_SRV, 0),
            host::root_param_descriptor(D3D12_ROOT_PARAMETER_TYPE_UAV, 0),
        ],
    )?;
    let code = host::compile(shader, s!("main"), s!("cs_5_1"))?;
    let desc = D3D12_COMPUTE_PIPELINE_STATE_DESC {
        pRootSignature: ManuallyDrop::new(Some(root.clone())),
        CS: D3D12_SHADER_BYTECODE {
            pShaderBytecode: code.as_ptr().cast(),
            BytecodeLength: code.len(),
        },
        ..Default::default()
    };
    // SAFETY: root and bytecode live through pipeline creation.
    let pso = unsafe { device.CreateComputePipelineState::<ID3D12PipelineState>(&desc) };
    drop(ManuallyDrop::into_inner(desc.pRootSignature));
    let pso = pso?;
    Ok((device, root, pso))
}

// Same GPU clock and fenced readback. The visibility test times all three
// passes, including both synchronization barriers and the full-frame selection.
fn dispatch(
    device: &ID3D12Device,
    root: &ID3D12RootSignature,
    pso: &ID3D12PipelineState,
    words: &[u32; 20],
    input: &[f32],
    visibility: bool,
) -> windows::core::Result<(Vec<f32>, f64, f64)> {
    const N: u32 = 64;
    let bytes = std::mem::size_of_val(input) as u64;
    let output_words = W * H + if visibility { 2 } else { 0 };
    let image_bytes = (output_words * 4) as u64;
    let upload = buffer(
        device,
        bytes,
        D3D12_HEAP_TYPE_UPLOAD,
        D3D12_RESOURCE_STATE_GENERIC_READ,
    )?;
    let src = buffer(
        device,
        bytes,
        D3D12_HEAP_TYPE_DEFAULT,
        D3D12_RESOURCE_STATE_COPY_DEST,
    )?;
    let output = buffer(
        device,
        image_bytes,
        D3D12_HEAP_TYPE_DEFAULT,
        D3D12_RESOURCE_STATE_UNORDERED_ACCESS,
    )?;
    let rb = buffer(
        device,
        image_bytes,
        D3D12_HEAP_TYPE_READBACK,
        D3D12_RESOURCE_STATE_COPY_DEST,
    )?;
    let times = buffer(
        device,
        u64::from(N) * 16,
        D3D12_HEAP_TYPE_READBACK,
        D3D12_RESOURCE_STATE_COPY_DEST,
    )?;
    // SAFETY: each buffer is sized above, the upload is unmapped before
    // submission, and every GPU reference lives until the blocking fence.
    unsafe {
        let mut ptr = std::ptr::null_mut();
        upload.Map(0, Some(&D3D12_RANGE::default()), Some(&mut ptr))?;
        std::ptr::copy_nonoverlapping(input.as_ptr(), ptr.cast::<f32>(), input.len());
        upload.Unmap(0, None);
        let kind = D3D12_COMMAND_LIST_TYPE_DIRECT;
        let queue: ID3D12CommandQueue = device.CreateCommandQueue(&D3D12_COMMAND_QUEUE_DESC {
            Type: kind,
            ..Default::default()
        })?;
        let fence: ID3D12Fence = device.CreateFence(0, D3D12_FENCE_FLAG_NONE)?;
        let alloc: ID3D12CommandAllocator = device.CreateCommandAllocator(kind)?;
        let list: ID3D12GraphicsCommandList = device.CreateCommandList(0, kind, &alloc, None)?;
        let mut queries: Option<ID3D12QueryHeap> = None;
        device.CreateQueryHeap(
            &D3D12_QUERY_HEAP_DESC {
                Type: D3D12_QUERY_HEAP_TYPE_TIMESTAMP,
                Count: N * 2,
                NodeMask: 0,
            },
            &mut queries,
        )?;
        let queries = queries.unwrap();
        list.CopyResource(&src, &upload);
        list.ResourceBarrier(&[transition(
            &src,
            D3D12_RESOURCE_STATE_COPY_DEST,
            D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE,
        )]);
        for i in 0..N + 8 {
            if i >= 8 {
                list.EndQuery(&queries, D3D12_QUERY_TYPE_TIMESTAMP, (i - 8) * 2);
            }
            list.SetComputeRootSignature(root);
            list.SetPipelineState(pso);
            list.SetComputeRoot32BitConstants(0, 20, words.as_ptr().cast(), 0);
            list.SetComputeRootShaderResourceView(1, src.GetGPUVirtualAddress());
            list.SetComputeRootUnorderedAccessView(2, output.GetGPUVirtualAddress());
            if visibility {
                // In this list the output is the only UAV. A global UAV
                // barrier imposes order without changing its resource state.
                let order = D3D12_RESOURCE_BARRIER {
                    Type: D3D12_RESOURCE_BARRIER_TYPE_UAV,
                    ..Default::default()
                };
                list.SetComputeRoot32BitConstant(0, 0, 4);
                list.Dispatch(1, 1, 1);
                list.ResourceBarrier(std::slice::from_ref(&order));
                list.SetComputeRoot32BitConstant(0, 1, 4);
                list.Dispatch((W / 8) as u32, (H / 8) as u32, 1);
                list.ResourceBarrier(std::slice::from_ref(&order));
                list.SetComputeRoot32BitConstant(0, 2, 4);
            }
            list.Dispatch((W / 8) as u32, (H / 8) as u32, 1);
            list.ResourceBarrier(&[transition(
                &output,
                D3D12_RESOURCE_STATE_UNORDERED_ACCESS,
                D3D12_RESOURCE_STATE_COPY_SOURCE,
            )]);
            if i >= 8 {
                list.EndQuery(&queries, D3D12_QUERY_TYPE_TIMESTAMP, (i - 8) * 2 + 1);
            }
            if i + 1 < N + 8 {
                list.ResourceBarrier(&[transition(
                    &output,
                    D3D12_RESOURCE_STATE_COPY_SOURCE,
                    D3D12_RESOURCE_STATE_UNORDERED_ACCESS,
                )]);
            }
        }
        list.CopyResource(&rb, &output);
        list.ResolveQueryData(&queries, D3D12_QUERY_TYPE_TIMESTAMP, 0, 2 * N, &times, 0);
        list.Close()?;
        queue.ExecuteCommandLists(&[Some(list.cast()?)]);
        queue.Signal(&fence, 1)?;
        fence.SetEventOnCompletion(1, Default::default())?;
        assert_eq!(fence.GetCompletedValue(), 1);
        times.Map(0, None, Some(&mut ptr))?;
        let hz = queue.GetTimestampFrequency()? as f64;
        let mut ticks: Vec<_> = std::slice::from_raw_parts(ptr.cast::<[u64; 2]>(), N as usize)
            .iter()
            .map(|[a, b]| b.checked_sub(*a).unwrap())
            .collect();
        times.Unmap(0, Some(&D3D12_RANGE::default()));
        ticks.sort_unstable();
        let us = |i: usize| ticks[i] as f64 * 1e6 / hz;
        assert!(us(31) > 0.);
        rb.Map(0, None, Some(&mut ptr))?;
        let data = std::slice::from_raw_parts(ptr.cast::<f32>(), output_words).to_vec();
        rb.Unmap(0, Some(&D3D12_RANGE::default()));
        Ok((data, us(31), us(60)))
    }
}
