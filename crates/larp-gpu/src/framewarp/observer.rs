//! Native FrameCheck only. Score one-step angular predictions against the
//! following upscaler observation. Never publish to the warp or input path.
use super::{ProbeContext, View, observed_camera_delta};
pub(crate) mod coverage;
use std::sync::{
    Mutex,
    atomic::{AtomicU64, Ordering::Relaxed},
};
use std::time::{Duration, Instant};

// An intervening unfocused Present invalidates history even when no camera
// was recorded while unfocused. Odd epochs are focused.
static EPOCH: AtomicU64 = AtomicU64::new(0);

// Capture the host poll and GameInput state read independently. The latter
// may be a historical reading. Neither is a camera application timestamp.
#[derive(Default, Clone, Copy)]
struct Pad {
    last: Option<(Instant, f64, f64)>,
    token: u64,
    change: Option<(Instant, u64)>,
}

impl Pad {
    fn update(&mut self, now: Instant, frame: u64, x: f32, y: f32) {
        if !x.is_finite() || !y.is_finite() {
            *self = Self::default();
            return;
        }
        let (x, y) = super::stick_curve(x, y);
        if let Some((at, u, v)) = self.last {
            if now.saturating_duration_since(at) > Duration::from_millis(75) {
                self.change = None;
            } else if u.hypot(v) >= 0.06 && (x.hypot(y) < 0.01 || u * x + v * y < 0.0) {
                self.change = Some((now, frame));
            } else if x.hypot(y) >= 0.06 && u.hypot(v) < 0.01 {
                self.change = None;
            }
        }
        self.token = frame;
        self.last = Some((now, x, y));
    }

    fn edge(&self, now: Instant, frame: u64) -> Option<(u64, u64)> {
        let (at, id) = self.change?;
        let age = now.checked_duration_since(at)?;
        let lag = frame.checked_sub(id)?;
        (lag <= 1 && age <= Duration::from_millis(65)).then_some((lag, age.as_micros() as u64))
    }
}

#[derive(Default)]
struct Inputs {
    epoch: u64,
    generation: u64,
    pads: [Pad; 2],
    play: Option<(Instant, u64)>,
    context: ProbeContext,
    mouse: Option<(Instant, u64, bool)>,
}

static INPUTS: std::sync::LazyLock<Mutex<Inputs>> = std::sync::LazyLock::new(Mutex::default);

fn capture(record: impl FnOnce(&mut Inputs, Instant, u64)) {
    if !crate::stages::delivery::probing() || super::active() || super::look_locked() {
        return;
    }
    let epoch = EPOCH.load(Relaxed);
    if epoch & 1 == 0 {
        return;
    }
    let generation = super::GENERATION.load(Relaxed);
    let mut inputs = INPUTS.lock().unwrap_or_else(|e| e.into_inner());
    if inputs.epoch != epoch || inputs.generation != generation {
        *inputs = Inputs {
            epoch,
            generation,
            ..Inputs::default()
        };
    }
    record(&mut inputs, Instant::now(), crate::frame::current());
}

pub(super) fn pad(read: bool, x: f32, y: f32) {
    capture(|inputs, now, frame| inputs.pads[usize::from(read)].update(now, frame, x, y));
}

pub(super) fn mouse(moved: Option<bool>) {
    capture(|inputs, now, frame| inputs.mouse = moved.map(|m| (now, frame, m)));
}

pub(super) fn play_state(context: impl FnOnce() -> ProbeContext) {
    if !crate::stages::delivery::probing() || super::active() {
        return;
    }
    let mode = if super::FIRST_PERSON.load(Relaxed) {
        ProbeContext::FirstPerson
    } else {
        context()
    };
    capture(|inputs, now, frame| {
        inputs.play = Some((now, frame));
        if inputs.context != mode {
            inputs.mouse = None;
        }
        inputs.context = mode;
    });
}

fn age_us(now: Instant, frame: u64, at: Instant, token: u64) -> Option<u64> {
    let age = now.checked_duration_since(at)?;
    (frame.checked_sub(token)? <= 1 && age <= Duration::from_millis(65))
        .then_some(age.as_micros() as u64)
}

impl Inputs {
    fn control(&self, now: Instant, frame: u64) -> (u8, Option<u64>) {
        let latch = self
            .mouse
            .and_then(|(at, token, moved)| Some((age_us(now, frame, at, token)?, moved)));
        let active = |p: &Pad| {
            p.last.is_some_and(|(at, x, y)| {
                age_us(now, frame, at, p.token).is_some() && x.hypot(y) >= 0.06
            })
        };
        // A historical GameInput read alone cannot establish player intent.
        let aligned = matches!((self.pads[0].last, self.pads[1].last),
            (Some((_, x, y)), Some((_, u, v))) if x * u + y * v > 0.0);
        let source = u8::from(aligned && self.pads.iter().all(active))
            | (u8::from(matches!(latch, Some((_, true)))) << 1);
        (source, latch.map(|(age, _)| age))
    }
}

#[derive(Default, Debug, PartialEq, Clone, Copy)]
struct Signals {
    context: ProbeContext,
    generation: u64,
    source: u8,
    latch: Option<u64>,
    mask: u8,
    ages: [u64; 2],
    read: Option<(u64, f64)>,
}

impl Signals {
    fn eligible(self, prior: Option<Self>) -> bool {
        matches!(self.context, ProbeContext::OnFoot | ProbeContext::Vehicle)
            && matches!(self.source, 1 | 2)
            && self.mask & 5 == 0
            && prior.is_some_and(|p| {
                p.context == self.context
                    && p.source == self.source
                    && p.generation == self.generation
            })
    }

    // At most damp an observed rotation. A fresh reversal or release has
    // no trustworthy direction. Never synthesize a turn from the pad alone.
    fn gain(self, previous: Option<Self>) -> f64 {
        if self.mask & 4 != 0 {
            return 0.0;
        }
        if let (Some((a, old)), Some((b, new))) = (previous.and_then(|s| s.read), self.read)
            && a == b
            && old >= 0.06
            && new < old * 0.7
        {
            return new / old;
        }
        1.0
    }
}

// Bits 0/1 = host edge on this token/one earlier. Bits 2/3 = title read.
// Score this mask only on the next observation. No future samples.
fn edges(now: Instant, frame: u64, epoch: u64) -> Signals {
    let mut signals = Signals::default();
    let inputs = INPUTS.lock().unwrap_or_else(|e| e.into_inner());
    if inputs.epoch == epoch
        && inputs.generation == super::GENERATION.load(Relaxed)
        && !super::look_locked()
    {
        signals.generation = inputs.generation;
        signals.context = if super::FIRST_PERSON.load(Relaxed) {
            ProbeContext::FirstPerson
        } else if inputs
            .play
            .is_some_and(|(at, token)| age_us(now, frame, at, token).is_some())
        {
            inputs.context
        } else {
            ProbeContext::Unknown
        };
        (signals.source, signals.latch) = inputs.control(now, frame);
        for (i, pad) in inputs.pads.iter().enumerate() {
            if let Some((lag, age)) = pad.edge(now, frame) {
                signals.mask |= 1 << (i * 2 + lag as usize);
                signals.ages[i] = age;
            }
        }
        if let Some((at, x, y)) = inputs.pads[1].last
            && now
                .checked_duration_since(at)
                .is_some_and(|age| age <= Duration::from_millis(65))
        {
            signals.read = Some((inputs.generation, x.hypot(y)));
        }
    }
    signals
}

pub(crate) fn focus(ok: bool) {
    if EPOCH.load(Relaxed) & 1 != u64::from(ok) {
        EPOCH.fetch_add(1, Relaxed);
    }
}

#[derive(Default)]
struct History {
    last: Option<(Instant, u64, u64, View)>,
    prediction: Option<Forecast>,
}

struct Forecast {
    eligible: bool,
    timed: [f64; 2],
    step: [f64; 2],
    edges: Signals,
    gain: f64,
}

#[derive(Debug, PartialEq)]
struct Score {
    eligible: bool,
    dt_us: u64,
    hold: f64,
    predicted: f64,
    step: f64,
    edges: Signals,
    gain: f64,
    adjusted: f64,
}

impl History {
    fn sample(
        &mut self,
        now: Instant,
        frame: u64,
        epoch: u64,
        view: Option<View>,
        reset: bool,
        signals: Signals,
    ) -> Result<Score, &'static str> {
        let prediction = self.prediction.take();
        let last = self.last.take();
        if epoch & 1 == 0 {
            return Err("focus");
        }
        if reset {
            return Err("reset");
        }
        let v = view.ok_or("invalid")?;
        if v.to_world[2][2].abs() > 0.99 {
            return Err("vertical");
        }
        self.last = Some((now, frame, epoch, v));
        let (at, prior, old_epoch, before) = last.ok_or("seed")?;
        let dt_us = now.saturating_duration_since(at).as_micros() as u64;
        if old_epoch != epoch
            || frame.checked_sub(prior) != Some(1)
            || !(16000..=55000).contains(&dt_us)
        {
            return Err("gap");
        }
        let (yaw, pitch, travel) = observed_camera_delta(&before, &v);
        let angle = yaw.hypot(pitch);
        if travel > 5.0
            || angle > 0.2
            || (before.fov - v.fov).abs() > 0.02
            || (before.aspect - v.aspect).abs() > 0.001
        {
            return Err("cut");
        }
        // Fixed 30 Hz forecast made before seeing the next interval. Limit
        // the vector as a whole to two degrees, including diagonal motion.
        let scale = (1e6 / (30.0 * dt_us as f64)).min(2f64.to_radians() / angle.max(1e-12));
        let step = (2f64.to_radians() / angle.max(1e-12)).min(1.0);
        self.prediction = Some(Forecast {
            eligible: signals.eligible(prediction.as_ref().map(|p| p.edges)),
            timed: [yaw * scale, pitch * scale],
            step: [yaw * step, pitch * step],
            edges: signals,
            gain: signals.gain(prediction.as_ref().map(|p| p.edges)),
        });
        let Forecast {
            eligible,
            timed: [y, p],
            step: [sy, sp],
            edges,
            gain,
        } = prediction.ok_or("learn")?;
        Ok(Score {
            eligible,
            dt_us,
            hold: angle,
            predicted: (yaw - y).hypot(pitch - p),
            step: (yaw - sy).hypot(pitch - sp),
            edges,
            gain,
            adjusted: (yaw - sy * gain).hypot(pitch - sp * gain),
        })
    }
}

pub(crate) fn observe(now: Instant, frame: u64, view: Option<View>, list: &crate::host::HostList, d: &crate::dlssfg::Dispatched) {
    static HISTORY: Mutex<History> = Mutex::new(History {
        last: None,
        prediction: None,
    });
    let epoch = EPOCH.load(Relaxed);
    let signals = edges(now, frame, epoch);
    let mut history = HISTORY.lock().unwrap_or_else(|e| e.into_inner());
    let result = history.sample(now, frame, epoch, view, d.reset, signals);
    if coverage::enabled() {
        coverage::record(list, d, now, frame, epoch, view, history.prediction.as_ref());
    }
    drop(history);
    let cpu_ns = now.elapsed().as_nanos() as u64;
    let microdeg = |rad: f64| (rad.to_degrees() * 1e6).round() as u64;
    match result {
        Ok(s) => tracing::info!(
            frame,
            cpu_ns,
            dt_us = s.dt_us,
            hold_udeg = microdeg(s.hold),
            error_udeg = microdeg(s.predicted),
            step_udeg = microdeg(s.step),
            edges = s.edges.mask,
            poll_us = s.edges.ages[0],
            read_us = s.edges.ages[1],
            gain_ppm = (s.gain * 1e6).round() as u64,
            adjusted_udeg = microdeg(s.adjusted),
            control = s.edges.source,
            context = ?s.edges.context,
            latch_us = s.edges.latch.unwrap_or(0),
            latched = u8::from(s.edges.latch.is_some()),
            eligible = u8::from(s.eligible),
            guarded_udeg = microdeg(if s.eligible { s.adjusted } else { s.hold }),
            "Chaser pose score"
        ),
        Err(reason) => tracing::info!(frame, cpu_ns, reason, "Chaser pose skip"),
    }
}

#[cfg(test)]
mod tests {
    use super::super::tests::test_view;
    use super::*;
    use std::time::Duration;

    fn view(yaw: f64) -> Option<View> {
        Some(test_view([0.0; 3], yaw, 0.0))
    }

    #[test]
    fn stick_release_and_reversal_expire_and_ignore_noise() {
        let mut pad = Pad::default();
        let t = Instant::now();
        let at = |ms| t + Duration::from_millis(ms);
        pad.update(t, 1, 0.08, 0.);
        pad.update(at(1), 1, 0., 0.);
        assert_eq!(pad.edge(at(2), 1), None);
        pad.update(at(3), 1, 0.6, 0.);
        pad.update(at(6), 2, 0., 0.);
        assert_eq!(pad.edge(at(5), 2), None);
        assert_eq!(pad.edge(at(8), 2), Some((0, 2000)));
        assert_eq!(pad.edge(at(43), 3), Some((1, 37000)));
        assert_eq!(pad.edge(at(72), 3), None);
        assert_eq!(pad.edge(at(46), 4), None);
        pad.update(at(47), 4, -0.5, 0.3);
        pad.update(at(49), 4, 0.5, -0.3);
        assert_eq!(pad.edge(at(50), 4), Some((0, 1000)));
        pad.update(at(51), 4, f32::NAN, 0.);
        assert_eq!(pad.edge(at(52), 4), None);
        pad.update(at(53), 4, 0.8, 0.);
        pad.update(at(155), 5, 0., 0.);
        assert_eq!(pad.edge(at(156), 5), None);
    }

    #[test]
    fn score_uses_prior_input_and_keeps_fixed_step_separate_from_elapsed_time() {
        let mut h = History::default();
        let t = Instant::now();
        let mut turn = |n, yaw, mask| {
            h.sample(
                t + Duration::from_millis(n * 25),
                n,
                1,
                view(yaw),
                false,
                Signals {
                    mask,
                    ..Signals::default()
                },
            )
        };
        assert_eq!(turn(1, 0., 0), Err("seed"));
        assert_eq!(turn(2, 0.01, 2), Err("learn"));
        let score = turn(3, 0.02, 4).unwrap();
        assert_eq!(score.edges.mask, 2);
        assert_eq!(score.gain, 1.0);
        assert!(score.step < 1e-8 && score.predicted > 0.003);
        let stopped = turn(4, 0.02, 0).unwrap();
        assert_eq!(stopped.edges.mask, 4);
        assert_eq!(stopped.adjusted, 0.);
    }

    #[test]
    fn control_needs_recent_gameplay_and_unambiguous_input() {
        let t = Instant::now();
        let mut i = Inputs::default();
        i.pads[1].update(t, 7, 0.9, 0.);
        i.play = Some((t, 7));
        assert_eq!(i.control(t, 7).0, 0);
        i.pads[0].update(t, 7, -0.9, 0.);
        assert_eq!(i.control(t, 7).0, 0);
        i.pads[0].update(t, 7, 0.9, 0.);
        assert_eq!(i.control(t, 7).0, 1);
        i.mouse = Some((t, 7, true));
        assert_eq!(i.control(t, 7).0, 3);
        i.pads = [Pad::default(); 2];
        assert_eq!(
            i.control(t + Duration::from_millis(65), 8),
            (2, Some(65000))
        );
        assert_eq!(i.control(t + Duration::from_millis(66), 8), (0, None));
        assert_eq!(i.control(t, 9), (0, None));
        assert_eq!(i.control(t, 6), (0, None));
        i.play = None;
        assert_eq!(i.control(t, 7), (2, Some(0)));
        i.play = Some((t, 7));
        i.mouse = Some((t, 7, false));
        assert_eq!(i.control(t, 7), (0, Some(0)));
    }

    #[test]
    fn control_does_not_override_context_or_bridge_a_seat_change() {
        use ProbeContext::*;
        let input = |context| Signals {
            source: 1,
            context,
            ..Signals::default()
        };
        for mode in [Unknown, Inactive, Cinematic, FirstPerson, OnFoot, Vehicle] {
            assert_eq!(
                input(mode).eligible(Some(input(mode))),
                matches!(mode, OnFoot | Vehicle)
            );
            assert!(!input(mode).eligible(Some(input(if mode == OnFoot {
                Vehicle
            } else {
                OnFoot
            }))));
        }
    }

    #[test]
    fn gate_is_decided_before_scoring_and_rearms_after_mode_changes() {
        let t = Instant::now();
        let mut h = History::default();
        let mut sample = |n, source, generation, mask| {
            h.sample(
                t + Duration::from_millis(n * 33),
                n,
                1,
                view(n as f64 * 0.01),
                false,
                Signals {
                    context: ProbeContext::OnFoot,
                    source,
                    generation,
                    mask,
                    ..Signals::default()
                },
            )
        };
        assert!(sample(1, 0, 1, 0).is_err());
        assert!(sample(2, 1, 1, 0).is_err());
        assert!(!sample(3, 1, 1, 0).unwrap().eligible);
        assert!(sample(4, 1, 2, 0).unwrap().eligible);
        assert!(!sample(5, 2, 2, 0).unwrap().eligible);
        assert!(!sample(6, 2, 2, 0).unwrap().eligible);
        assert!(sample(7, 3, 2, 0).unwrap().eligible);
        assert!(!sample(8, 3, 2, 0).unwrap().eligible);
        assert!(!sample(9, 1, 2, 0).unwrap().eligible);
        assert!(!sample(10, 1, 2, 4).unwrap().eligible);
        assert!(!sample(11, 0, 2, 0).unwrap().eligible);
    }

    #[test]
    fn partial_release_only_dampens_a_fresh_same_generation_turn() {
        let read = |generation, mag| Signals {
            read: Some((generation, mag)),
            ..Signals::default()
        };
        let prior = Some(read(4, 0.5));
        assert_eq!(read(4, 0.2).gain(prior), 0.4);
        assert_eq!(read(4, 0.4).gain(prior), 1.0);
        assert_eq!(read(4, 0.8).gain(prior), 1.0);
        assert_eq!(read(5, 0.2).gain(prior), 1.0);
        assert_eq!(Signals::default().gain(prior), 1.0);
        assert_eq!(read(4, 0.2).gain(None), 1.0);
    }

    #[test]
    fn predicts_only_from_past_samples_including_wrap() {
        let mut h = History::default();
        let t = Instant::now();
        let mut turn = |n, yaw| {
            h.sample(
                t + Duration::from_micros(n * 33333),
                n,
                1,
                view(yaw),
                false,
                Default::default(),
            )
        };
        assert_eq!(turn(1, 3.13), Err("seed"));
        assert_eq!(turn(2, 3.14), Err("learn"));
        let score = turn(3, 3.15).unwrap();
        assert!(score.predicted < 1e-6 && score.hold > 0.009);
        let reverse = turn(4, 3.14).unwrap();
        assert!(reverse.predicted > reverse.hold);
        assert_eq!(turn(5, 1.0), Err("cut"));
        assert_eq!(turn(6, 1.0), Err("learn"));
    }

    #[test]
    fn reset_missing_focus_and_stale_samples_break_history() {
        let mut h = History::default();
        let t = Instant::now();
        let mut step = |n, e, v, reset| {
            h.sample(
                t + Duration::from_millis(n * 33),
                n,
                e,
                v,
                reset,
                Default::default(),
            )
        };
        assert_eq!(step(1, 1, view(0.), false), Err("seed"));
        assert_eq!(step(2, 1, view(0.), false), Err("learn"));
        assert_eq!(step(3, 1, view(0.), true), Err("reset"));
        assert_eq!(step(4, 1, view(0.), false), Err("seed"));
        assert_eq!(step(5, 1, None, false), Err("invalid"));
        assert_eq!(step(6, 2, view(0.), false), Err("focus"));
        assert_eq!(step(7, 3, view(0.), false), Err("seed"));
        assert_eq!(step(8, 5, view(0.), false), Err("gap"));
        assert_eq!(step(11, 5, view(0.), false), Err("gap"));
        assert_eq!(step(12, 5, view(0.), false), Err("learn"));
    }
}
