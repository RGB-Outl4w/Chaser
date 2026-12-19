//! Frame pacing: the title sets a frame interval and waits for each frame
//! to begin. Ours is a clock started by the first interval set, ticking
//! once per interval; the token is the frame number. Each event kind
//! (origin, vblank, flip) happens once per tick, so two waits for the same
//! kind never end on the same tick: the title polls the origin
//! with "token on time-out" (starting its next frame at once) and is paced
//! by a blocking wait for the flip before each present.
//!
//! shortcut: event offsets are ignored (every event is at the tick); tie
//! the clock to presentation if a title paces by them.
#![allow(clippy::not_unsafe_ptr_arg_deref)]

use std::sync::Mutex;
use std::sync::atomic::{AtomicU64, Ordering};
use std::time::{Duration, Instant};

use crate::object::{HRESULT, S_FALSE, S_OK, This};

/// What a wait returns when its time is up first.
const TIMEOUT: HRESULT = S_FALSE;
/// The frame-origin event: the one that starts frames and makes tokens.
const ORIGIN: u32 = 0;
/// Make the frame's token even if the wait times out (the title starts the
/// frame early).
const TOKEN_ON_TIMEOUT: u32 = 2;
const SIXTIETH: Duration = Duration::from_micros(16_667);
/// Final spin-wait margin before a frame-wait deadline (`1.5 ms`), absorbing
/// Windows `sleep()` timer overshoot (~0.5–1.5 ms) for smooth 30/40/60 FPS cap
/// frame pacing.
const SPIN_MARGIN: Duration = Duration::from_micros(1500);

/// Splits a wait duration into `(coarse_sleep, spin_tail)`: sleeps up to
/// [`SPIN_MARGIN`] before the deadline and spins the remaining tail.
fn sleep_spin_split(wait: Duration) -> (Duration, Duration) {
    if wait.is_zero() {
        return (Duration::ZERO, Duration::ZERO);
    }
    if wait > SPIN_MARGIN {
        (wait - SPIN_MARGIN, SPIN_MARGIN)
    } else {
        (Duration::ZERO, wait)
    }
}

/// Measure actual blocking against the original target, including coarse overshoot.
fn wait_until(deadline: Instant, mut now: impl FnMut() -> Instant, sleep: impl FnOnce(Duration)) -> (Duration, Duration) {
    let began = now();
    let (coarse, _) = sleep_spin_split(deadline.saturating_duration_since(began));
    if !coarse.is_zero() {
        sleep(coarse);
    }
    let mut end = began;
    if end < deadline {
        end = now();
        while end < deadline {
            std::hint::spin_loop();
            end = now();
        }
    }
    (end.saturating_duration_since(began), end.saturating_duration_since(deadline))
}

struct Clock {
    start: Instant,
    interval: Duration,
    /// The tick number at `start` (ticks go on across interval changes).
    first: u64,
}

static CLOCK: Mutex<Option<Clock>> = Mutex::new(None);
static FRAME: AtomicU64 = AtomicU64::new(0);
/// Live `frame_rate` override from F10 (`larp_hle::settings::asking`, issue #219):
/// `(interval_us, until_frame)`. When the title commits a live `frame_rate` change,
/// its `frame_settings_apply_display_q` reads the previous value and calls
/// `SetFrameIntervalX` with the stale interval right before committing the new
/// block. Applying the new interval immediately and correcting any stale
/// `SetFrameIntervalX` during that commit window eliminates the 1-change lag.
static LIVE_OVERRIDE_US: AtomicU64 = AtomicU64::new(0);
static LIVE_OVERRIDE_UNTIL: AtomicU64 = AtomicU64::new(0);

/// Applies a live `frame_rate` cap from the layer's F10 settings menu immediately
/// and shields the clock against the title's stale `SetFrameIntervalX` calls
/// emitted during the same settings commit (#219).
pub fn apply_live_fps(fps: Option<u32>) {
    let Some(fps) = fps.filter(|&f| f > 0) else {
        LIVE_OVERRIDE_US.store(0, Ordering::Relaxed);
        LIVE_OVERRIDE_UNTIL.store(0, Ordering::Relaxed);
        return;
    };
    let us = (1_000_000u64 + u64::from(fps) / 2) / u64::from(fps);
    let until = FRAME.load(Ordering::Relaxed).saturating_add(4);
    LIVE_OVERRIDE_US.store(us, Ordering::Relaxed);
    LIVE_OVERRIDE_UNTIL.store(until, Ordering::Release);
    let interval = Duration::from_micros(us);
    tracing::info!(fps, ?interval, "frame interval: applied live frame_rate setting");
    set_clock_interval(interval);
}

fn set_clock_interval(interval: Duration) {
    // A new interval starts from now, after the last tick handed out.
    let first = LAST
        .iter()
        .map(|t| t.load(Ordering::Relaxed))
        .max()
        .unwrap_or(0);
    *clock() = Some(Clock {
        start: Instant::now(),
        interval,
        first,
    });
}

fn effective_interval_us(asked_us: u32) -> Duration {
    let override_us = LIVE_OVERRIDE_US.load(Ordering::Relaxed);
    if override_us != 0 && FRAME.load(Ordering::Relaxed) <= LIVE_OVERRIDE_UNTIL.load(Ordering::Acquire) {
        return Duration::from_micros(override_us);
    }
    if override_us != 0 {
        LIVE_OVERRIDE_US.store(0, Ordering::Relaxed);
    }
    match asked_us {
        0 => SIXTIETH,
        us => Duration::from_micros(u64::from(us)),
    }
}

fn clock() -> std::sync::MutexGuard<'static, Option<Clock>> {
    CLOCK.lock().unwrap_or_else(|e| e.into_inner())
}

/// Device method: a frame every `length` microseconds. The period is how
/// many intervals a frame may take to reach the display (pipeline depth),
/// not part of the rate.
pub(crate) extern "system" fn set_interval(
    _: This,
    _output: This,
    length: u32,
    _period: u32,
    _flags: u32,
) -> HRESULT {
    let interval = effective_interval_us(length);
    tracing::info!(?interval, asked_us = length, "frame interval: asked by the title");
    set_clock_interval(interval);
    S_OK
}

/// Device method: events are scheduled at every tick.
pub(crate) extern "system" fn schedule(
    _: This,
    _kind: u32,
    _offset: u32,
    _list: *const u8,
    _flags: u32,
) -> HRESULT {
    S_OK
}

/// Frames begun so far (frame waits that ended).
pub fn current() -> u64 {
    FRAME.load(Ordering::Relaxed)
}

/// Per event kind (origin, vblank, flip and later kinds): the last tick a
/// wait for it ended on.
static LAST: [AtomicU64; 3] = [const { AtomicU64::new(0) }; 3];

#[cfg(feature = "chaser")]
static WAIT_COUNTS: [AtomicU64; 6] = [const { AtomicU64::new(0) }; 6];

#[cfg(feature = "chaser")]
pub(crate) fn take_wait_counts() -> [u64; 6] {
    std::array::from_fn(|i| WAIT_COUNTS[i].swap(0, Ordering::Relaxed))
}

fn last(kind: u32) -> &'static AtomicU64 {
    &LAST[(kind as usize).min(LAST.len() - 1)]
}

#[derive(Debug)]
struct Plan {
    tick: u64,
    poll: bool,
    hr: HRESULT,
    target: Duration,
    planned: Duration,
}

fn parse_catch_up(value: Option<&str>) -> bool {
    value.is_some_and(|v| v.trim() == "1")
}

fn catch_up() -> bool {
    static ENABLED: std::sync::OnceLock<bool> = std::sync::OnceLock::new();
    *ENABLED.get_or_init(|| {
        let enabled = parse_catch_up(std::env::var("LARP_FRAME_CATCH_UP").ok().as_deref());
        if enabled {
            tracing::info!("frame pacing: LARP_FRAME_CATCH_UP=1, short waits can take the latest missed tick");
        }
        enabled
    })
}

fn plan(elapsed: Duration, interval: Duration, first: u64, last: u64, limit: Duration, catch_up: bool) -> Option<Plan> {
    let period = interval.as_nanos().max(1);
    let poll = limit < interval;
    let after = last.checked_add(1)?;
    let next = first.checked_add(u64::try_from(elapsed.as_nanos() / period).ok()?)?.checked_add(1)?.max(after);
    let at = u128::from(next - first).checked_mul(period)?;
    let remaining = at.saturating_sub(elapsed.as_nanos());
    let (tick, hr, planned) = if next > after && (catch_up || limit.as_nanos() >= remaining) {
        (next - 1, S_OK, Duration::ZERO)
    } else if remaining > limit.as_nanos() {
        (next, TIMEOUT, limit)
    } else {
        (next, S_OK, Duration::from_nanos(u64::try_from(remaining).ok()?))
    };
    Some(Plan { tick, poll, hr, target: elapsed.checked_add(planned)?, planned })
}

fn issues_token(kind: u32, hr: HRESULT, flags: u32) -> bool {
    kind == ORIGIN && (hr == S_OK || flags & TOKEN_ON_TIMEOUT != 0)
}

/// Device method: blocks until the next tick (or the time-out); an origin
/// wait then hands out the new frame's token. Other events keep the token
/// the title passes. Ticks are absolute (start plus whole intervals), so
/// lateness never accumulates.
pub(crate) extern "system" fn wait(
    _: This,
    kind: u32,
    timeout_ms: u32,
    _list: *const u8,
    flags: u32,
    token: *mut u64,
) -> HRESULT {
    larp_tracy::title_thread_name("title: waits for frame events");
    let _zones = crate::submitzones::enter(crate::submitzones::Place::FrameWait);
    let (start, elapsed, interval, first, previous) = {
        let mut clock = clock();
        let now = Instant::now();
        let c = clock.get_or_insert(Clock { start: now, interval: SIXTIETH, first: 0 });
        (c.start, now.saturating_duration_since(c.start), c.interval, c.first, last(kind).load(Ordering::Relaxed))
    };
    let limit = Duration::from_millis(u64::from(timeout_ms));
    let Plan { tick, poll, mut hr, target, planned } = plan(elapsed, interval, first, previous, limit, catch_up())
        .unwrap_or(Plan { tick: previous, poll: limit < interval, hr: TIMEOUT, target: elapsed, planned: Duration::ZERO });
    let _timed = crate::framewaits::call(if poll {
        crate::framewaits::Call::EventPoll
    } else {
        crate::framewaits::Call::EventWait
    });
    #[cfg(feature = "chaser")]
    if hr == S_OK && planned.is_zero() {
        crate::stages::transition::Work::CatchUp.add(1);
    }
    let (blocked, _late) = if planned.is_zero() {
        (Duration::ZERO, Duration::ZERO)
    } else if let Some(deadline) = start.checked_add(target) {
        wait_until(deadline, Instant::now, std::thread::sleep)
    } else {
        hr = TIMEOUT;
        (Duration::ZERO, Duration::ZERO)
    };
    if hr == S_OK {
        last(kind).fetch_max(tick, Ordering::Relaxed);
    }
    let wait_us = blocked.as_micros() as u64;
    crate::framewaits::slept(wait_us);
    crate::host::note_hitch_us(crate::host::HITCH_FRAME_WAIT, wait_us);
    #[cfg(feature = "chaser")]
    if crate::stages::now() != 0 {
        crate::stages::transition::Work::Pacing.add(wait_us);
        crate::stages::transition::Work::Oversleep.add(_late.as_micros() as u64);
    }
    #[cfg(feature = "diagnostics")]
    {
        use crate::copystat::{C, add};
        add(C::PaceWaits, 1);
        add(C::PaceUs, wait_us);
    }
    // A frame begun on a time-out takes no tick: its flip still does.
    #[cfg(feature = "chaser")]
    if crate::stages::delivery::probing() {
        let index = 2 * (kind as usize).min(2) + usize::from(hr == TIMEOUT);
        WAIT_COUNTS[index].fetch_add(1, Ordering::Relaxed);
    }
    if issues_token(kind, hr, flags) {
        // Tokens count frames (consecutive), not ticks.
        let frame = FRAME.fetch_add(1, Ordering::Relaxed) + 1;
        #[cfg(feature = "chaser")]
        if crate::stages::delivery::probing() {
            crate::framewarp::observer::coverage::begin(frame);
        }
        // The title's frame as it begins one: the origin event's new token.
        larp_tracy::frame_mark_named!("title frame (origin event)");
        crate::host::tick();
        crate::cardmem::pressure_tick(frame);
        crate::stall::start();
        crate::reflex::submit_begin();
        if !token.is_null() {
            // SAFETY: checked non-null; the title passes its token.
            unsafe { token.write(frame) };
        }
    }
    #[cfg(feature = "diagnostics")]
    tracing::trace!(
        kind,
        timeout_ms,
        flags,
        hr,
        tick,
        wait_us,
        planned_us = planned.as_micros() as u64,
        late_us = _late.as_micros() as u64,
        frame = current(),
        "frame wait: returned"
    );
    hr
}

/// Device method: no statistics are kept, so none are returned.
pub(crate) extern "system" fn statistics(
    _: This,
    _token: u64,
    _kinds: u32,
    count: *mut u32,
    _out: *mut u8,
) -> HRESULT {
    if !count.is_null() {
        // SAFETY: checked non-null.
        unsafe { count.write(0) };
    }
    S_OK
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn short_wait_only_catches_a_missed_tick_once_when_enabled() {
        let ms = Duration::from_millis;
        let poll = |last, enabled| plan(ms(37), ms(10), 0, last, ms(1), enabled).unwrap();
        assert_eq!(poll(1, false).hr, TIMEOUT);
        let caught = poll(1, true);
        assert_eq!((caught.hr, caught.tick, caught.planned), (S_OK, 3, Duration::ZERO));
        assert_eq!(poll(caught.tick, true).hr, TIMEOUT);
        assert!(parse_catch_up(Some("1")));
        assert!(!parse_catch_up(None) && !parse_catch_up(Some("0")));
    }

    #[test]
    fn deadlines_survive_preemption_and_coarse_overshoot() {
        let epoch = Instant::now();
        let us = Duration::from_micros;
        for (limit, delay, blocked, hr) in [
            (16000, 0, 8000, S_OK), (16000, 2000, 6000, S_OK), (16000, 6900, 1100, S_OK),
            (16000, 10000, 0, S_OK), (3000, 1000, 2000, TIMEOUT), (3000, 9000, 0, TIMEOUT),
            (8000, 0, 8000, S_OK),
        ] {
            let p = plan(us(8000), us(16000), 0, 0, us(limit), false).unwrap();
            assert_eq!(p.hr, hr);
            let now = std::cell::Cell::new(epoch + us(8000 + delay));
            let (actual, late) = wait_until(epoch + p.target, || {
                let t = now.get();
                now.set(t + us(1));
                t
            }, |d| now.set(now.get() + d));
            assert_eq!(actual, us(blocked));
            assert_eq!(late, us(delay).saturating_sub(p.planned));
        }
        let time = std::cell::Cell::new(epoch);
        assert_eq!(wait_until(epoch + us(8000), || time.get(), |d| time.set(epoch + d + us(2000))),
            (us(8500), us(500)));
    }

    #[test]
    fn polls_catch_up_and_tokens() {
        let ms = Duration::from_millis;
        let check = |t, last, limit| {
            let p = plan(ms(t), ms(10), 0, last, ms(limit), false).unwrap();
            (p.tick, p.hr, p.poll, p.planned)
        };
        assert_eq!(check(19, 0, 0), (2, TIMEOUT, true, ms(0)));
        assert_eq!(check(19, 0, 1), (1, S_OK, true, ms(0)));
        assert_eq!(check(97, 0, 10), (9, S_OK, false, ms(0)));
        assert_eq!(check(1, 2, 10), (3, TIMEOUT, false, ms(10)));
        assert_eq!(check(1, 2, 29), (3, S_OK, false, ms(29)));
        assert!(issues_token(ORIGIN, S_OK, 0));
        assert!(!issues_token(ORIGIN, TIMEOUT, 0));
        assert!(issues_token(ORIGIN, TIMEOUT, TOKEN_ON_TIMEOUT));
        assert!(!issues_token(1, S_OK, TOKEN_ON_TIMEOUT));
        assert!(plan(ms(1), ms(1), u64::MAX, 0, ms(1), false).is_none());
        assert!(plan(ms(1), ms(1), 0, u64::MAX, ms(1), false).is_none());
    }

    #[test]
    fn caps_stay_on_the_original_phase() {
        for hz in [30, 40, 60, 120, 240] {
            let interval = Duration::from_micros((1_000_000 + hz / 2) / hz);
            for i in 0..500 {
                let p = plan(interval * i + Duration::from_micros(300), interval, 12, 12 + u64::from(i), interval, false).unwrap();
                assert_eq!((p.hr, p.target, p.tick), (S_OK, interval * (i + 1), 13 + u64::from(i)));
            }
        }
    }

    #[test]
    fn sleep_spin_split_keeps_zero_overhead_and_caps_spin_tail_at_1500us() {
        assert_eq!(sleep_spin_split(Duration::ZERO), (Duration::ZERO, Duration::ZERO));
        assert_eq!(
            sleep_spin_split(Duration::from_micros(500)),
            (Duration::ZERO, Duration::from_micros(500))
        );
        assert_eq!(
            sleep_spin_split(Duration::from_micros(1500)),
            (Duration::ZERO, Duration::from_micros(1500))
        );
        assert_eq!(
            sleep_spin_split(Duration::from_micros(1501)),
            (Duration::from_micros(1), Duration::from_micros(1500))
        );
        assert_eq!(
            sleep_spin_split(SIXTIETH),
            (Duration::from_micros(16_667 - 1500), Duration::from_micros(1500))
        );
    }

    #[test]
    fn live_fps_override_absorbs_stale_title_set_interval_during_commit() {
        let saved_frame = FRAME.load(Ordering::Relaxed);
        FRAME.store(100, Ordering::Relaxed);

        // Live 30 -> 60 change: stale 33.333ms from the title during commit is overridden to 16.667ms.
        apply_live_fps(Some(60));
        assert_eq!(effective_interval_us(33_333), Duration::from_micros(16_667));
        // Live 60 -> 30 change: stale 16.667ms is overridden to 33.333ms.
        apply_live_fps(Some(30));
        assert_eq!(effective_interval_us(16_667), Duration::from_micros(33_333));
        // Once the commit window passes, the title's own SetFrameIntervalX takes effect normally.
        FRAME.store(105, Ordering::Relaxed);
        assert_eq!(effective_interval_us(25_000), Duration::from_micros(25_000));

        apply_live_fps(None);
        FRAME.store(saved_frame, Ordering::Relaxed);
    }
}
