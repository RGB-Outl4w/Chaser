//! Independent, fail-closed checks for a two-observation angular midpoint.
//! No texture is sampled and this code cannot request a presentation change.
use super::{Evidence, HostTexture, Instant, Mutex, Sample, Signals, View, extent};
use crate::framewarp::{observed_camera_delta, orbit_view};

#[derive(Default)]
struct Recent {
    prior: Option<Sample>,
    last: Option<Sample>,
    duplicate: bool,
}

impl Recent {
    fn push(&mut self, s: Sample) {
        let repeated = self.last.is_some_and(|p| p.origin == s.origin);
        self.prior = if repeated || self.duplicate {
            None
        } else {
            self.last
        };
        self.duplicate = repeated;
        self.last = Some(s);
    }

    fn next(&self, source: Sample, token: u64, now: Instant) -> Option<Sample> {
        let p = self.prior?;
        let n = self.last?;
        (p.origin == source.origin
            && p.at == source.at
            && p.list == source.list
            && n.origin == token
            && token.checked_sub(source.origin) == Some(1)
            && source.at < n.at
            && n.at <= now
            && n.list != source.list)
            .then_some(n)
    }
}

static RECENT: Mutex<Recent> = Mutex::new(Recent {
    prior: None,
    last: None,
    duplicate: false,
});

pub(super) fn observe(s: Sample) {
    RECENT.lock().unwrap_or_else(|e| e.into_inner()).push(s);
}

fn rotation_only(v: &View, n: &View, a: [f64; 2], travel: f64) -> &'static str {
    if v.to_clip != n.to_clip {
        return "projection";
    }
    if !travel.is_finite() || travel > 1e-5 {
        return "translation";
    }
    if !a[0].hypot(a[1]).is_finite() || a[0].hypot(a[1]) > 2f64.to_radians() {
        return "angle";
    }
    let target = orbit_view(v, a[0], a[1], 0.);
    for i in 0..3 {
        for j in 0..3 {
            if (target.to_world[i][j] - n.to_world[i][j]).abs() > 1e-5 {
                return "roll";
            }
        }
    }
    "rotation"
}

fn fits(capacity: [u32; 2], requested: [u32; 2]) -> bool {
    !requested.contains(&0) && capacity[0] >= requested[0] && capacity[1] >= requested[1]
}

fn binding(s: Sample, e: &Evidence, same: bool, alive: bool) -> &'static str {
    if e.submission == 0 {
        return "unconfirmed";
    }
    if e.ambiguous
        || !e.writes_output
        || !fits(e.sizes[0], s.render)
        || !fits(e.sizes[1], s.render)
        || !fits(e.sizes[2], s.output)
    {
        return "resources";
    }
    if !same {
        return "other_scene";
    }
    if !alive {
        return "expired_depth";
    }
    "same"
}

#[allow(clippy::too_many_arguments)]
pub(super) fn report(
    frame: u64,
    s: Sample,
    now: Instant,
    token: u64,
    epoch: u64,
    late: Signals,
    size: [u32; 2],
    shown: &HostTexture,
    e: &Evidence,
) {
    let Some((v, forecast)) = s.motion else {
        return;
    };
    let next = RECENT
        .lock()
        .unwrap_or_else(|e| e.into_inner())
        .next(s, token, now);
    let same = std::ptr::eq(e.output.as_ptr(), shown);
    let alive = e.depth.strong_count() != 0;
    let bound = binding(s, e, same, alive);
    let age = now.saturating_duration_since(s.at).as_micros() as u64;
    let mut newer_us = 0u64;
    let mut geometry = "unknown";
    let mut travel_micro_units = 0u64;
    let mut midpoint_udeg = 0u64;
    let mut error_udeg = 0u64;
    let mut border = None;
    let guard = if s.reset || epoch != s.epoch || epoch & 1 == 0 || size != s.output {
        "source"
    } else if let Some(n) = next {
        newer_us = now.duration_since(n.at).as_micros() as u64;
        if n.reset
            || n.epoch != epoch
            || n.render != s.render
            || n.output != s.output
            || !(16000..=55000).contains(&n.at.duration_since(s.at).as_micros())
        {
            "discontinuity"
        } else if let Some((nv, _)) = n.motion {
            let (x, y, travel) = observed_camera_delta(&v, &nv);
            let half = [x * 0.5, y * 0.5];
            let gain = late.gain(Some(s.input));
            geometry = rotation_only(&v, &nv, [x, y], travel);
            travel_micro_units = (travel * 1e6).round() as u64;
            midpoint_udeg = (half[0].hypot(half[1]).to_degrees() * 1e6).round() as u64;
            error_udeg = ((forecast[0] * gain - half[0])
                .hypot(forecast[1] * gain - half[1])
                .to_degrees()
                * 1e6)
                .round() as u64;
            // Keep the angular footprint diagnostic even when translation or
            // source age vetoes the pair. It cannot certify disocclusion.
            border = extent(&v, half, size);
            if !n.input.eligible(Some(s.input)) || !late.eligible(Some(n.input)) {
                "input"
            } else if age > 55000 {
                "stale"
            } else {
                "current"
            }
        } else {
            "no_motion"
        }
    } else {
        "missing"
    };
    tracing::info!(frame, origin=s.origin, list=s.list, submission=e.submission, planes=?e.sizes,
        same=u8::from(same), depth_alive=u8::from(alive), bound, guard, geometry, newer_us,
        travel_micro_units, midpoint_udeg, error_udeg, valid=u8::from(border.is_some()),
        border=?border.unwrap_or_default(), "Chaser warp pair");
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::framewarp::tests::test_view;
    use std::time::Duration;

    fn sample() -> Sample {
        Sample {
            list: 15,
            origin: 1,
            epoch: 1,
            at: Instant::now(),
            render: [1280, 720],
            output: [1920, 1080],
            reset: false,
            planned: [0; 4],
            input: Signals::default(),
            motion: None,
            planes: Some([1, 2, 3]),
        }
    }

    #[test]
    fn only_a_unique_consecutive_recording_before_copy_counts() {
        let s = sample();
        let n = Sample {
            origin: 2,
            list: 20,
            at: s.at + Duration::from_millis(33),
            ..s
        };
        let mut history = Recent::default();
        history.push(s);
        history.push(n);
        assert!(history.next(s, 2, n.at).is_some());
        assert!(history.next(s, 3, n.at).is_none());
        assert!(history.next(s, 2, s.at).is_none());
        assert!(history.next(Sample { list: 7, ..s }, 2, n.at).is_none());
        history.push(n);
        assert!(history.next(s, 2, n.at).is_none());
        history.push(Sample {
            origin: 3,
            list: 22,
            at: n.at + Duration::from_millis(33),
            ..n
        });
        assert!(
            history
                .next(n, 3, n.at + Duration::from_millis(56))
                .is_none()
        );
    }

    #[test]
    fn output_identity_and_live_depth_are_independent_requirements() {
        let s = sample();
        let mut e = Evidence::default();
        assert_eq!(binding(s, &e, true, true), "unconfirmed");
        e.submission = 99;
        e.sizes = [s.render, s.render, s.output];
        assert_eq!(binding(s, &e, true, true), "resources");
        e.writes_output = true;
        assert_eq!(binding(s, &e, false, true), "other_scene");
        assert_eq!(binding(s, &e, true, false), "expired_depth");
        assert_eq!(binding(s, &e, true, true), "same");
        e.sizes[1][0] -= 1;
        assert_eq!(binding(s, &e, true, true), "resources");
        e.sizes[1] = s.render;
        e.ambiguous = true;
        assert_eq!(binding(s, &e, true, true), "resources");
    }

    #[test]
    fn a_wider_source_still_lacks_newly_visible_background() {
        // Pinhole camera facing a half-plane at z=2 (opaque for x<=0)
        // in front of a wall at z=10. Trace target pixel centers to
        // the wall, then test the source line of sight to that point.
        // A 2.5 cm step uncovers f * dx * (1/2 - 1/10) = 9.6 pixels.
        let hidden = |dx: f64, padding: f64| {
            (0..1920)
                .filter(|x| {
                    let ray = (*x as f64 + 0.5 - 960.) / 960.;
                    if dx + 2. * ray <= 0. {
                        return false;
                    }
                    let wall_x = dx + 10. * ray;
                    let source_ray = wall_x / 10.;
                    if 2. * source_ray > 0. {
                        return false;
                    }
                    // This miss is strictly inside even the unpadded image.
                    assert!(source_ray.abs() * 960. < 960. + padding);
                    true
                })
                .count()
        };
        assert_eq!(hidden(0., 0.), 0);
        assert_eq!(hidden(0.025, 0.), 10);
        assert_eq!(hidden(0.025, 64.), 10);
    }

    #[test]
    fn rotation_excludes_camera_orbit_roll_and_changed_projection() {
        let v = test_view([0.; 3], 0., 0.);
        let mut n = orbit_view(&v, 0.02, 0.01, 0.);
        let check = |n: &View| {
            let (x, y, t) = observed_camera_delta(&v, n);
            rotation_only(&v, n, [x, y], t)
        };
        assert_eq!(check(&n), "rotation");
        assert_eq!(check(&orbit_view(&v, 0.02, 0.01, 1.)), "translation");
        assert_eq!(check(&orbit_view(&v, 0.04, 0., 0.)), "angle");
        n.to_world[0][1] += 0.01;
        assert_eq!(check(&n), "roll");
        n.to_clip[0][0] *= 0.99;
        assert_eq!(check(&n), "projection");
    }
}
