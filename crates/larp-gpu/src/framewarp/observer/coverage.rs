//! Shadow-only experiment. Origin, upscaler recording and native presentation
//! use different clocks. Carry each sample through the list submission.
use super::{EPOCH, Forecast, INPUTS, Instant, Mutex, Relaxed, Signals, View, edges};
use crate::{dlssfg::Dispatched, host::HostList, resource::HostTexture};
use std::sync::{Arc, LazyLock, Weak, atomic::AtomicU64};
use windows::core::Interface;

mod pair;

pub(super) fn enabled() -> bool {
    static ON: LazyLock<bool> =
        LazyLock::new(|| std::env::var("CHASER_WARP_COVERAGE").as_deref() == Ok("1"));
    *ON
}

/// A few adjacent frames of CPU evidence. The list-wide access flags include
/// transitions, so a shared list alone cannot certify pixel lineage.
static FIRST: LazyLock<Option<u64>> = LazyLock::new(|| {
    if !enabled() {
        return None;
    }
    std::env::var("CHASER_WARP_CHAIN_FIRST").ok()?.parse().ok()
});
static TRACE_SIZE: AtomicU64 = AtomicU64::new(0);

fn in_window(first: Option<u64>, frame: u64, length: u64) -> bool {
    first.is_some_and(|start| frame.checked_sub(start).is_some_and(|d| d < length))
}

pub(crate) fn chain(frame: u64) -> bool {
    in_window(*FIRST, frame, 8)
}

// Allow the last source to reach Present and sample the next completed
// fence without polling, waiting or changing the GPU's queue dependencies.
pub(crate) fn through_present(frame: u64) -> bool {
    in_window(*FIRST, frame, 10)
}

/// A size filter for the diagnostic, never evidence of a matching source.
pub(crate) fn trace_size() -> Option<[u32; 2]> {
    if !through_present(crate::frame::current()) {
        return None;
    }
    let size = TRACE_SIZE.load(Relaxed);
    (size != 0).then_some([(size >> 32) as u32, size as u32])
}

type Pad = [u32; 4]; // left, right, top, bottom in output pixels

// Use the actual projection. With positive homogeneous w the coordinate
// extrema lie at the four corners. Match the isolated gather's filter margin.
fn extent(v: &View, delta: [f64; 2], size: [u32; 2]) -> Option<Pad> {
    if size.contains(&0) || !delta.iter().all(|d| d.is_finite()) {
        return None;
    }
    if delta[0].hypot(delta[1]) < 1e-8 {
        return Some([0; 4]);
    }
    let target = super::super::orbit_view(v, delta[0], delta[1], 0.);
    let m = target.clip_to_clip_of(v);
    let [w, h] = size.map(f64::from);
    let mut pad = [0; 4];
    for x in [1. / w - 1., 1. - 1. / w] {
        for y in [1. / h - 1., 1. - 1. / h] {
            let c = |i: usize| x * m[0][i] + y * m[1][i] + m[3][i];
            let z = c(3);
            if !z.is_finite() || z <= 1e-6 {
                return None;
            }
            let u = (c(0) / z + 1.) * w * 0.5 - 0.5;
            let v = (1. - c(1) / z) * h * 0.5 - 0.5;
            for (p, g) in pad.iter_mut().zip([-u, u - w + 1., -v, v - h + 1.]) {
                if !g.is_finite() || g > 63. {
                    return None;
                }
                *p = (*p).max(((g + 0.01).ceil() as u32).next_multiple_of(8));
            }
        }
    }
    Some(pad)
}

#[derive(Clone, Copy)]
struct Plan {
    origin: u64,
    epoch: u64,
    size: [u32; 2],
    pad: Pad,
}

#[derive(Default)]
struct Planner {
    last: Option<Plan>,
    frozen: Option<(u64, Plan)>,
}

impl Planner {
    fn begin(&mut self, origin: u64, epoch: u64) {
        self.frozen = self
            .last
            .take()
            .filter(|p| {
                epoch & 1 != 0 && p.epoch == epoch && origin.checked_sub(p.origin) == Some(1)
            })
            .map(|p| (origin, p));
    }
    // A later release can veto presentation but cannot refund work
    // reserved at the beginning of this frame.
    fn take(&mut self, origin: u64, epoch: u64, size: [u32; 2]) -> Pad {
        self.frozen
            .take()
            .filter(|(id, p)| *id == origin && p.epoch == epoch && p.size == size)
            .map_or([0; 4], |(_, p)| p.pad)
    }
}

static PLANS: Mutex<Planner> = Mutex::new(Planner {
    last: None,
    frozen: None,
});

pub(crate) fn begin(origin: u64) {
    if enabled() {
        PLANS
            .lock()
            .unwrap_or_else(|e| e.into_inner())
            .begin(origin, EPOCH.load(Relaxed));
    }
}

#[derive(Clone, Copy)]
struct Sample {
    list: u64,
    planes: Option<[usize; 3]>,
    origin: u64,
    epoch: u64,
    at: Instant,
    render: [u32; 2],
    output: [u32; 2],
    planned: Pad,
    input: Signals,
    motion: Option<(View, [f64; 2])>,
    reset: bool,
}
#[derive(Default)]
struct Pending {
    count: u32,
    sample: Option<(Sample, Instant)>,
    evidence: Evidence,
}
impl Pending {
    fn submit(&mut self, s: Sample) {
        self.count = self.count.saturating_add(1);
        self.sample = (self.count == 1).then_some((s, Instant::now()));
        WATCH.store(if self.count == 1 { s.list } else { 0 }, Relaxed);
    }
}
static PENDING: LazyLock<Mutex<Pending>> = LazyLock::new(|| Mutex::new(Pending::default()));
static WATCH: AtomicU64 = AtomicU64::new(0);

#[derive(Default)]
struct Evidence {
    submission: u64,
    sizes: [[u32; 2]; 3],
    output: Weak<HostTexture>,
    depth: Weak<HostTexture>,
    writes_output: bool,
    ambiguous: bool,
}

pub(crate) fn watching(list: u64) -> bool {
    list != 0 && WATCH.load(Relaxed) == list
}

// Called only for a native list selected for submission. Host callbacks also
// run on skipped lists. Weak identities prevent mistaken matches after reuse
// without keeping textures resident. This is not a GPU completion signal.
pub(crate) fn selected<'a>(
    list: u64,
    submission: u64,
    named: impl Iterator<Item = (&'a Arc<HostTexture>, bool)>,
) {
    let mut pending = PENDING.lock().unwrap_or_else(|e| e.into_inner());
    let Some((s, _)) = pending.sample.filter(|(s, _)| s.list == list) else {
        return;
    };
    let Some(ids) = s.planes else { return };
    let e = &mut pending.evidence;
    e.ambiguous |= e.submission != 0
        || ids.contains(&0)
        || ids[0] == ids[1]
        || ids[0] == ids[2]
        || ids[1] == ids[2];
    e.submission = submission;
    for (texture, write) in named {
        let Some(i) = ids
            .iter()
            .position(|&id| id == texture.texture.as_raw() as usize)
        else {
            continue;
        };
        e.ambiguous |= e.sizes[i] != [0; 2];
        // SAFETY: the list's named entry owns this resource during inspection.
        let desc = unsafe { texture.texture.GetDesc() };
        e.sizes[i] = [desc.Width as u32, desc.Height];
        if i == 2 {
            e.output = Arc::downgrade(texture);
            e.writes_output = write;
        } else if i == 1 {
            e.depth = Arc::downgrade(texture);
        }
    }
}

pub(super) fn record(
    list: &HostList,
    d: &Dispatched,
    at: Instant,
    origin: u64,
    epoch: u64,
    view: Option<View>,
    forecast: Option<&Forecast>,
) {
    if chain(origin) {
        use crate::stages::delivery::links::alias;
        let [w, h] = d.upscale;
        TRACE_SIZE.store((u64::from(w) << 32) | u64::from(h), Relaxed);
        let motion = crate::resource::host_copy_made(d.vectors);
        let vectors = motion.as_ref().map_or(0, |v| alias(v.texture.as_raw() as usize));
        let motion_size = motion.map_or([0; 2], |v| {
            // SAFETY: the snapshot holds the texture during GetDesc.
            let desc = unsafe { v.texture.GetDesc() };
            [desc.Width as u32, desc.Height]
        });
        if let Some(v) = view {
            tracing::info!(
                origin, list = list.id(), world = ?v.to_world, projection = ?v.to_clip,
                near = v.near, far = v.far, aspect = v.aspect, fov = v.fov,
                "Chaser native camera"
            );
        }
        let [color, depth, output] = d.dlss_planes.unwrap_or_default().map(alias);
        tracing::info!(
            origin, epoch, list = list.id(), color, depth, output, vectors, ?motion_size,
            jitter = ?d.jitter, scale = ?d.vectors_scale, reversed = d.depth_inverted,
            reset = d.reset, camera = view.is_some(), render = ?d.render, upscale = ?d.upscale,
            vectors_jittered = d.vectors_jittered, vectors_at_output = d.vectors_at_output,
            "Chaser native source"
        );
    }
    let input = forecast.map(|f| f.edges).unwrap_or_default();
    // A hypothetical midpoint of a 30 Hz step. No subsequent pose or
    // future display time participates in either decision.
    let motion = view
        .zip(forecast.filter(|f| f.eligible))
        .map(|(v, f)| (v, f.step.map(|r| r * f.gain * 0.5)));
    let planned = {
        let mut plans = PLANS.lock().unwrap_or_else(|e| e.into_inner());
        let planned = plans.take(origin, epoch, d.upscale);
        plans.last = motion
            .and_then(|(v, a)| extent(&v, a, d.upscale))
            .map(|pad| Plan {
                origin,
                epoch,
                size: d.upscale,
                pad,
            });
        planned
    };
    let s = Sample {
        list: list.id(),
        planes: d.dlss_planes,
        origin,
        epoch,
        at,
        render: d.render,
        output: d.upscale,
        planned,
        input,
        motion,
        reset: d.reset,
    };
    pair::observe(s);
    list.defer_host(move || PENDING.lock().unwrap_or_else(|e| e.into_inner()).submit(s));
}

pub(crate) fn present(frame: u64, size: [u32; 2], shown: &HostTexture) {
    if !enabled() {
        return;
    }
    let pending = {
        let mut p = PENDING.lock().unwrap_or_else(|e| e.into_inner());
        WATCH.store(0, Relaxed);
        std::mem::take(&mut *p)
    };
    let Some((s, deferred)) = pending.sample else {
        tracing::info!(frame, count = pending.count, "Chaser warp unmatched");
        return;
    };
    let now = Instant::now();
    let epoch = EPOCH.load(Relaxed);
    let token = crate::frame::current();
    let late = edges(now, token, epoch);
    pair::report(
        frame,
        s,
        now,
        token,
        epoch,
        late,
        size,
        shown,
        &pending.evidence,
    );
    let fresh = {
        let inputs = INPUTS.lock().unwrap_or_else(|e| e.into_inner());
        match late.source {
            1 => inputs.pads[1]
                .last
                .is_some_and(|(t, ..)| t > s.at && t <= now),
            2 => inputs
                .mouse
                .is_some_and(|(t, _, moved)| moved && t > s.at && t <= now),
            _ => false,
        }
    };
    let age_us = now.saturating_duration_since(s.at).as_micros() as u64;
    // Split the CPU observation interval at deferred host work. Neither
    // endpoint is a GPU timestamp or a display completion signal.
    let to_host_us = deferred.saturating_duration_since(s.at).as_micros() as u64;
    let mut need = [0; 4];
    let status = if s.reset {
        "reset"
    } else if size != s.output {
        "size"
    } else if epoch != s.epoch || epoch & 1 == 0 {
        "focus"
    } else if age_us > 55_000 || token.checked_sub(s.origin).is_none_or(|n| n > 1) {
        "stale"
    } else if let Some((v, a)) = s.motion {
        if !late.eligible(Some(s.input)) {
            "edge"
        } else if let Some(pad) = extent(&v, a.map(|r| r * late.gain(Some(s.input))), size) {
            need = pad;
            if need == [0; 4] { "still" } else { "request" }
        } else {
            "limit"
        }
    } else {
        "hold"
    };
    // Host::present copies the complete base plane to an equal-size back
    // buffer. There is no extra rendered rectangle on this path.
    tracing::info!(frame,origin=s.origin,token,age_us,to_host_us,motion=u8::from(s.motion.is_some()),
        render=?s.render,output=?s.output,scene=?size,
        planned=?s.planned,need=?need,fresh=u8::from(fresh),status,"Chaser warp coverage");
}

#[cfg(test)]
mod tests {
    use super::*;
    const SIZE: [u32; 2] = [1920, 1080];

    #[test]
    fn trace_tail_cannot_start_a_new_source_or_wrap() {
        assert!(!in_window(None, 0, 8));
        assert!(!in_window(Some(10), 9, 8));
        assert!(in_window(Some(10), 17, 8));
        assert!(!in_window(Some(10), 18, 8));
        assert!(in_window(Some(10), 19, 10));
        assert!(!in_window(Some(10), 20, 10));
        assert!(!in_window(Some(u64::MAX), 0, 8));
    }
    #[test]
    fn projection_matches_gather() {
        let v = super::super::super::tests::test_view([4200., -3000., 23.], 0., 0.);
        assert_eq!(extent(&v, [0.019, 0.011], SIZE), Some([0, 48, 32, 0]));
        assert_eq!(extent(&v, [-0.019, -0.011], SIZE), Some([48, 0, 0, 32]));
        assert_eq!(extent(&v, [0., 0.], SIZE), Some([0; 4]));
        assert_eq!(extent(&v, [0.2, 0.], SIZE), None);
        assert_eq!(extent(&v, [f64::NAN, 0.], SIZE), None);
    }
    #[test]
    fn late_hold_keeps_the_frozen_reservation() {
        let mut planner = Planner::default();
        planner.last = Some(Plan {
            origin: 1,
            epoch: 1,
            size: SIZE,
            pad: [24, 0, 8, 8],
        });
        planner.begin(2, 1);
        planner.last = None;
        assert_eq!(planner.take(2, 1, SIZE), [24, 0, 8, 8]);
    }

    #[test]
    fn never_use_same_frame_forecast_or_cross_focus_and_size_changes() {
        let old = Plan {
            origin: 4,
            epoch: 1,
            size: SIZE,
            pad: [0, 32, 8, 8],
        };
        for (frame, epoch, size, ok) in [
            (5, 1, SIZE, true),
            (4, 1, SIZE, false),
            (6, 1, SIZE, false),
            (5, 3, SIZE, false),
            (5, 1, [1280, 720], false),
        ] {
            let mut p = Planner {
                last: Some(old),
                frozen: None,
            };
            p.begin(frame, epoch);
            p.last = Some(Plan {
                pad: [64; 4],
                ..old
            });
            assert_eq!(
                p.take(frame, epoch, size),
                if ok { old.pad } else { [0; 4] }
            );
            assert_eq!(p.take(frame, epoch, size), [0; 4]);
        }
    }
}
