//! Synthetic horizontal camera translation. The two possible depths and a
//! single rigid foreground velocity are known here, never assumed in live play.
use super::*;

const PAD: usize = 64;
const WIDTH: usize = W + 2 * PAD;
const LAYER: usize = WIDTH * H;
const EDGE: usize = 24 * 480;

// The root constants are in far-plane texels. f=960, z=3/12, 0.1 m
// between poses gives exact 32/8 pixel disparities. No target color,
// target depth, edge position or target visibility is passed to the GPU.
const TRANSLATE: &str = r#"
cbuffer Scene : register(b0) {
    int target;
    int previous;
    uint useHistory;
    uint discontinuity;
    uint phase;
    int flow;
};
StructuredBuffer<float4> planes : register(t0);
RWStructuredBuffer<uint> result : register(u0);
static const uint pixels = 1920*1080;
groupshared uint missing;
groupshared uint rescued;

bool valid(float4 tap) {
    return tap.w==10 && ((tap.y==3 && tap.z==flow) || (tap.y==12 && tap.z==0));
}

float reprojection(int src, out bool history) {
    history = false;
    if (discontinuity || target < -16 || target > 16 || previous < -16 || previous > 16) return -1;
    if (flow < -8 || flow > 8 || abs(4*target-flow)>64) return -1;
    float4 front = planes[src + 4*target - flow];
    float4 rear = planes[src + target];
    if (!valid(front) || !valid(rear)) return -1;
    if (front.y==3) {
        // A foreground motion vector alone cannot prove correspondence.
        // Require an independent observation of the same surface one step ago.
        if (flow!=0) {
            int prior = src + 4*(target-previous) - 2*flow;
            if (!useHistory || (src>>11)!=(prior>>11)) return -1;
            float4 matchTap = planes[2048*1080 + prior];
            if (matchTap.w!=9 || matchTap.y!=3 || matchTap.z!=flow || matchTap.x!=front.x) return -1;
        }
        return front.x;
    }
    if (front.y!=12) return -1;
    if (rear.y==12) return rear.x;
    if (!useHistory || rear.y!=3) return -1;
    float4 old = planes[2048*1080 + src + target - previous];
    if (old.y!=12 || old.z!=0 || old.w!=9) return -1;
    history = true;
    return old.x;
}

// Dispatch boundaries are required. No thread group can publish a
// partially reconstructed frame before the other groups finish voting.
[numthreads(8,8,1)]
void main(uint3 id : SV_DispatchThreadID, uint lane : SV_GroupIndex) {
    int at = id.y * 1920 + id.x;
    int src = id.y * 2048 + id.x + 64;
    if (phase==0) {
        if (lane==0) { result[pixels]=0; result[pixels+1]=0; }
        return;
    }
    if (phase==1) {
        if (lane==0) { missing=0; rescued=0; }
        GroupMemoryBarrierWithGroupSync();
        bool old;
        float c = reprojection(src, old);
        result[at] = asuint(c);
        if (!isfinite(c) || c<0) InterlockedAdd(missing,1);
        else if (old) InterlockedAdd(rescued,1);
        GroupMemoryBarrierWithGroupSync();
        if (lane==0 && missing) InterlockedAdd(result[pixels],missing);
        if (lane==0 && rescued) InterlockedAdd(result[pixels+1],rescued);
        return;
    }
    // Ordinary scene on *any* miss. Composite the current HUD exactly once.
    float color = result[pixels] ? planes[src].x : asfloat(result[at]);
    int2 d = abs(int2(id.xy)-int2(960,540));
    if (min(d.x,d.y)<=1 && max(d.x,d.y)<=15) color=0.5*color+0.5;
    result[at] = asuint(color);
}
"#;

fn source(x: i32, y: i32, shift: i32, moving: bool, generation: i32) -> [f32; 4] {
    layer(x, y, shift, 0, i32::from(moving), generation)
}

fn layer(x: i32, y: i32, shift: i32, offset: i32, flow: i32, generation: i32) -> [f32; 4] {
    let front = (610..982).contains(&(x + 4 * shift - offset)) && (300..780).contains(&y);
    let u = x + if front { 4 * shift - offset } else { shift };
    // A nonuniform background makes stale or misregistered taps visible.
    let pattern = (13 * u + 7 * y).rem_euclid(73) as f32 / 256.;
    [
        pattern + if front { 0.5 } else { 0. },
        if front { 3. } else { 12. },
        if front { flow as f32 } else { 0. },
        generation as f32,
    ]
}

fn truth(x: i32, y: i32, shift: i32) -> f32 {
    composite(x, y, source(x, y, shift, false, 10)[0])
}

fn composite(x: i32, y: i32, mut c: f32) -> f32 {
    let (a, b) = ((x - 960).abs(), (y - 540).abs());
    if a.min(b) <= 1 && a.max(b) <= 15 {
        c = c * 0.5 + 0.5;
    }
    c
}

#[test]
fn visibility_compiles_and_history_is_directional() {
    host::compile(TRANSLATE, s!("main"), s!("cs_5_1")).unwrap();
    // Pixel exposed behind the near edge. The current view and a continuing
    // turn cannot see the background point. An opposite pose can.
    assert_eq!(source(960 + 8, 540, 0, false, 10)[1], 3.);
    assert_eq!(source(960 + 16, 540, -8, false, 9)[1], 3.);
    assert_eq!(source(960 - 8, 540, 16, false, 9)[1], 12.);
    assert_eq!(
        truth(960, 540, 8),
        0.5 + 0.5 * source(952, 540, 16, false, 9)[0]
    );
}

#[test]
#[ignore = "standalone NVIDIA D3D12 device"]
fn gpu_rigid_foreground() -> windows::core::Result<()> {
    if !crate::gpu_tests::isolated() {
        return Ok(());
    }
    let (device, root, pipeline) = kernel(TRANSLATE)?;
    let mut input = vec![0.; 8 * LAYER];
    // Flow is a single signed current velocity in pixels per sample.
    // Neither the edge nor the target visibility is provided to the shader.
    for (label, target, previous, flow, accept) in [
        ("moving-right", 8i32, 16, 6i32, true),
        ("against", 8, 16, -6, true),
        ("moving-left", -8, -16, -6, true),
        ("camera-stopped", 0, -16, 8, true),
        ("same-side", 8, -8, 6, false),
        ("bad-vector", 8, 16, 6, false),
        ("bad-prior", 8, 16, 6, false),
        ("old-pose", 8, 16, 6, false),
        ("guard-band", 16, 16, -6, false),
    ] {
        for (i, dst) in input.chunks_exact_mut(4).enumerate() {
            let x = (i % WIDTH) as i32 - PAD as i32;
            let y = ((i / WIDTH) % H) as i32;
            let sample = if i < LAYER {
                layer(x, y, 0, 0, flow, 10)
            } else {
                let offset = if label == "old-pose" { 0 } else { -flow };
                layer(x, y, previous, offset, flow, 9)
            };
            dst.copy_from_slice(&sample);
        }
        let at = 540 * WIDTH + PAD + 760;
        if label == "bad-vector" {
            input[4 * at + 2] = f32::NAN;
        } else if label == "bad-prior" {
            input[4 * (LAYER + at) + 3] = 8.;
        }
        let mut words = [0; 20];
        words[..3].copy_from_slice(&[target as u32, previous as u32, 1]);
        words[5] = flow as u32;
        let (output, median, p95) = dispatch(&device, &root, &pipeline, &words, &input, true)?;
        let missing = output[W * H].to_bits() as usize;
        let rescued = output[W * H + 1].to_bits() as usize;
        let mut wrong = 0;
        for (i, &pixel) in output[..W * H].iter().enumerate() {
            let (x, y) = ((i % W) as i32, (i / W) as i32);
            let expected = if accept {
                composite(x, y, layer(x, y, target, flow, flow, 11)[0])
            } else {
                truth(x, y, 0)
            };
            wrong += usize::from(!pixel.is_finite() || pixel != expected);
        }
        println!(
            "Chaser rigid visibility {label} missing={missing} rescued={rescued} wrong={wrong} median_us={median:.3} p95_us={p95:.3}"
        );
        assert_eq!((missing == 0, wrong), (accept, 0), "{label}");
        if accept {
            assert_eq!(rescued, (3 * target - flow).unsigned_abs() as usize * 480);
        }
    }
    Ok(())
}

#[test]
#[ignore = "standalone NVIDIA D3D12 device"]
fn gpu_visibility() -> windows::core::Result<()> {
    if !crate::gpu_tests::isolated() {
        return Ok(());
    }
    let (device, root, pipeline) = kernel(TRANSLATE)?;
    let mut input = vec![0.; 8 * LAYER];
    for (label, target, previous, history, generation, moving, cut, missing) in [
        ("stop", 0, 16, true, 9, false, false, 0),
        ("current", 8, 16, false, 9, false, false, EDGE),
        ("continue", 8, -8, true, 9, false, false, EDGE),
        ("reverse", 8, 16, true, 9, false, false, 0),
        ("reverse-left", -8, -16, true, 9, false, false, 0),
        ("stale", 8, 16, true, 8, false, false, EDGE),
        ("moving", 8, 16, true, 9, true, false, (372 + 24) * 480),
        ("cut", 8, 16, true, 9, false, true, W * H),
        ("outside", 17, 16, true, 9, false, false, W * H),
        ("one-stale", 8, 16, true, 9, false, false, 1),
    ] {
        for (i, dst) in input.chunks_exact_mut(4).enumerate() {
            let x = (i % WIDTH) as i32 - PAD as i32;
            let y = ((i / WIDTH) % H) as i32;
            let s = if i < LAYER {
                source(x, y, 0, moving, 10)
            } else {
                source(x, y, previous, moving, generation)
            };
            dst.copy_from_slice(&s);
        }
        if label == "one-stale" {
            // One near-plane tap at the right edge, beyond every rear tap.
            let texel = 104 * WIDTH + PAD + W + 12;
            input[4 * texel + 3] = 0.;
        }
        let mut words = [0; 20];
        words[..4].copy_from_slice(&[target as u32, previous as u32, history as u32, cut as u32]);
        let (output, median, p95) = dispatch(&device, &root, &pipeline, &words, &input, true)?;
        // Readback only audits the GPU's decision after composition.
        let absent = output[W * H].to_bits() as usize;
        let rescued = output[W * H + 1].to_bits() as usize;
        let accept = absent == 0;
        let mut wrong = 0;
        for (i, &pixel) in output[..W * H].iter().enumerate() {
            let display = if missing == 0 { target } else { 0 };
            let expected = truth((i % W) as i32, (i / W) as i32, display);
            wrong += usize::from(!pixel.is_finite() || pixel != expected);
        }
        println!(
            "Chaser field visibility {label} missing={absent} rescued={rescued} wrong={wrong} accept={accept} median_us={median:.3} p95_us={p95:.3}"
        );
        assert_eq!((absent, wrong), (missing, 0), "{label}");
        assert_eq!(
            rescued,
            if (accept || label == "one-stale") && target != 0 {
                EDGE
            } else {
                0
            },
            "{label}"
        );
    }
    Ok(())
}
