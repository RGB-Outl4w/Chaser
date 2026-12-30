//! The mouse on the title's menus and map, ported from Darner's
//! `gameinput.rs` (v2026.12.04.01): the system cursor shows and points.
//!
//! On a menu the item under the cursor is selected (`mouselook`'s screen
//! hook), left click is A, right click B, the wheel the d-pad's up and
//! down, the side buttons the shoulders. On the map the cursor is the map's
//! own: dragging with the left (or middle) button pans it 1:1, the wheel
//! zooms about the cursor, a left click (no drag) is A (a waypoint), right
//! click B, a middle click X.
//!
//! The window's thread feeds it (`window_message`), the poll takes the pad
//! it makes (`pad`), the title's map and menu threads take the cursor, drag
//! and zoom (`mouselook`).

use std::sync::atomic::{AtomicBool, AtomicI32, AtomicU32, AtomicU64, Ordering};
use std::sync::{Mutex, MutexGuard};
use std::time::{Duration, Instant};

use windows_sys::Win32::Foundation::RECT;
use windows_sys::Win32::UI::WindowsAndMessaging as wm;

use super::{A, B, DOWN, KeyState, LEFT_SHOULDER, PadState, RIGHT_SHOULDER, UP, X};

/// What the mouse is for now.
#[derive(Clone, Copy, Debug, Default, PartialEq, Eq)]
pub enum UiMode {
    /// The world (or F10, or no hooks): not the menus'.
    #[default]
    None,
    Menu,
    Map,
}

/// Drag past this (squared pixels) before the map pans.
const DRAG_THRESHOLD_SQ: i32 = 16;
/// Client-pixel motion squared required on the open map before mouse takes over the map cursor
/// (ignores stationary/synthetic `WM_MOUSEMOVE` messages when a gamepad user opens the map).
const MAP_CURSOR_ACTIVATE_SQ: i32 = 4;
/// How long a click's button is pressed.
const PULSE: Duration = Duration::from_millis(80);
/// A wheel notch on a menu: pressed this long, then let go this long.
const WHEEL_PULSE: Duration = Duration::from_millis(70);
const WHEEL_GAP: Duration = Duration::from_millis(40);

/// One drag step since the map last took one: where the cursor was and is
/// (normalized to the client area), and by how many pixels it moved.
#[derive(Clone, Copy, Debug, Default, PartialEq)]
pub struct DragStep {
    pub prev_norm: [f32; 2],
    pub cur_norm: [f32; 2],
    pub dx_px: i32,
    pub dy_px: i32,
}

static CURSOR_X: AtomicU32 = AtomicU32::new(0x3f00_0000);
static CURSOR_Y: AtomicU32 = AtomicU32::new(0x3f00_0000);
static HOVER_SEQ: AtomicU64 = AtomicU64::new(0);
static HOVER_TAKEN: AtomicU64 = AtomicU64::new(0);
static MAP_CURSOR_ACTIVE: AtomicBool = AtomicBool::new(false);
static ZOOM_WHEEL: AtomicI32 = AtomicI32::new(0);
static DRAG: Mutex<Option<DragStep>> = Mutex::new(None);

fn lock<T>(m: &'static Mutex<T>) -> MutexGuard<'static, T> {
    m.lock().unwrap_or_else(|e| e.into_inner())
}

/// The cursor, normalized to the client area (0..1 each way).
pub fn cursor_norm() -> [f32; 2] {
    [f32::from_bits(CURSOR_X.load(Ordering::Relaxed)), f32::from_bits(CURSOR_Y.load(Ordering::Relaxed))]
}

/// The cursor, if it moved since a menu last took it.
pub fn take_hover_if_moved() -> Option<[f32; 2]> {
    let seq = HOVER_SEQ.load(Ordering::Acquire);
    (HOVER_TAKEN.swap(seq, Ordering::AcqRel) != seq).then(cursor_norm)
}

/// The map's cursor follows the mouse (it moved, clicked or scrolled on the map).
pub fn map_cursor_active() -> bool {
    MAP_CURSOR_ACTIVE.load(Ordering::Relaxed)
}

pub fn set_map_cursor_active(on: bool) {
    MAP_CURSOR_ACTIVE.store(on, Ordering::Relaxed);
}

/// The wheel's delta on the map since it was last taken (positive: in).
pub fn take_zoom_wheel() -> i32 {
    ZOOM_WHEEL.swap(0, Ordering::AcqRel)
}

/// The drag since it was last taken.
pub fn take_drag() -> Option<DragStep> {
    lock(&DRAG).take()
}

fn clear_map_inputs() {
    ZOOM_WHEEL.store(0, Ordering::Relaxed);
    *lock(&DRAG) = None;
}

#[cfg(feature = "chaser")]
pub(super) fn cancel() {
    lock(&UI).sync(UiMode::None);
}

/// A physical hold and its minimum duration are ORed into the same bit,
/// with no second down edge. Only a dedicated menu Enter can request A.
#[cfg(feature = "chaser")]
pub(super) fn navigation(mode: UiMode, button: u32) {
    let mut ui = lock(&UI);
    if mode != UiMode::None && !larp_gpu::pipeline::holding_input() {
        ui.sync(mode);
        if mode == UiMode::Menu && button == A {
            ui.confirm.get_or_insert((Instant::now(), false));
        } else {
            ui.pulse(button);
        }
    }
}

/// Real host gamepad input arrived: yield the map cursor back to the controller
/// immediately so a resting Windows cursor never blocks gamepad map navigation.
pub(crate) fn on_pad_activity() {
    let was_cursor = MAP_CURSOR_ACTIVE.swap(false, Ordering::Relaxed);
    let had_wheel = ZOOM_WHEEL.swap(0, Ordering::Relaxed) != 0;
    if !was_cursor && !had_wheel {
        return;
    }
    let mut ui = lock(&UI);
    let mode = ui.mode;
    *ui = Ui { mode, ..Default::default() };
    *lock(&DRAG) = None;
}

/// A newly pressed key takes navigation back from the mouse. Check the UI
/// only on a keyboard edge, never for a held key or a bound mouse button.
pub(super) fn on_keys(keys: &[KeyState], previous: &[KeyState], mode: impl FnOnce() -> UiMode) {
    let pressed = keys.iter().any(|key| {
        !matches!(key.virtual_key, 1..=6) && !previous.iter().any(|old| old.virtual_key == key.virtual_key)
    });
    if pressed && mode() != UiMode::None {
        on_pad_activity();
    }
}

#[derive(Clone, Copy, Debug, Default)]
struct Held {
    down: bool,
    origin: (i32, i32),
    last: (i32, i32),
    origin_norm: [f32; 2],
    last_norm: [f32; 2],
    dragged: bool,
}

impl Held {
    fn click(&self, at: (i32, i32)) -> bool {
        if !self.down || self.dragged {
            return false;
        }
        if !cfg!(feature = "chaser") {
            return true;
        }
        // A coalesced move may first be visible at button-up.
        let dx = i64::from(at.0) - i64::from(self.origin.0);
        let dy = i64::from(at.1) - i64::from(self.origin.1);
        dx * dx + dy * dy < i64::from(DRAG_THRESHOLD_SQ)
    }

    fn press(&mut self, at: (i32, i32), norm: [f32; 2]) {
        *self = Held { down: true, origin: at, last: at, origin_norm: norm, last_norm: norm, dragged: false };
    }

    /// The pixels moved and the step's start, `None` short of a drag.
    fn moved(&mut self, at: (i32, i32), norm: [f32; 2]) -> Option<((i32, i32), [f32; 2])> {
        if !self.down {
            return None;
        }
        let from = if self.dragged {
            (self.last, self.last_norm)
        } else {
            let (dx, dy) = (at.0 - self.origin.0, at.1 - self.origin.1);
            if dx.saturating_mul(dx).saturating_add(dy.saturating_mul(dy)) < DRAG_THRESHOLD_SQ {
                return None;
            }
            self.dragged = true;
            (self.origin, self.origin_norm)
        };
        self.last = at;
        self.last_norm = norm;
        Some(((at.0 - from.0.0, at.1 - from.0.1), from.1))
    }
}

#[derive(Debug, Default)]
struct Ui {
    mode: UiMode,
    last_xy: Option<(i32, i32)>,
    lmb: Held,
    mmb: Held,
    rmb: bool,
    xb1: bool,
    xb2: bool,
    pulses: Vec<(u32, Instant, Option<Instant>)>,
    #[cfg(feature = "chaser")]
    confirm: Option<(Instant, bool)>,
    // A physical release can precede its queued WM_*BUTTONUP.
    #[cfg(feature = "chaser")]
    released: [Option<(Held, Instant)>; 2],
    wheel_steps: i32,
    wheel_rest: i32,
    /// The wheel's press: up or down, and since when; then a gap until.
    wheel_now: Option<(bool, Instant)>,
    wheel_free_at: Option<Instant>,
}

static UI: Mutex<Ui> = Mutex::new(Ui {
    mode: UiMode::None,
    last_xy: None,
    lmb: Held { down: false, origin: (0, 0), last: (0, 0), origin_norm: [0.5; 2], last_norm: [0.5; 2], dragged: false },
    mmb: Held { down: false, origin: (0, 0), last: (0, 0), origin_norm: [0.5; 2], last_norm: [0.5; 2], dragged: false },
    rmb: false,
    xb1: false,
    xb2: false,
    pulses: Vec::new(),
    #[cfg(feature = "chaser")]
    confirm: None,
    #[cfg(feature = "chaser")]
    released: [None; 2],
    wheel_steps: 0,
    wheel_rest: 0,
    wheel_now: None,
    wheel_free_at: None,
});

impl Ui {
    fn note_move_xy(&mut self, x: i32, y: i32) -> bool {
        match self.last_xy {
            None => {
                self.last_xy = Some((x, y));
                false
            }
            Some((lx, ly)) => {
                let (dx, dy) = (x - lx, y - ly);
                if dx * dx + dy * dy >= MAP_CURSOR_ACTIVATE_SQ {
                    self.last_xy = Some((x, y));
                    true
                } else {
                    false
                }
            }
        }
    }

    fn pulse(&mut self, button: u32) {
        self.pulses.retain(|(b, ..)| *b != button);
        self.pulses.push((button, Instant::now(), None));
    }

    fn pulse_buttons(&mut self, now: Instant) -> u32 {
        #[cfg(feature = "chaser")]
        if let Some((at, sampled)) = self.confirm {
            // A 76 ms press reached the pad but missed player selection.
            // Cover three 30 Hz frames plus one 8 ms poll. Never deliver
            // a new action after a long stall or a UI/focus transition.
            let age = now.saturating_duration_since(at);
            self.confirm = (self.mode == UiMode::Menu && age < Duration::from_millis(112)
                && (sampled || age <= Duration::from_millis(33))).then_some((at, true));
        }
        let map = cfg!(feature = "chaser") && self.mode == UiMode::Map;
        self.pulses.retain_mut(|(button, at, first)| {
            let age = now.saturating_duration_since(*at);
            if map && matches!(*button, A | X) {
                // Preserve an 80 ms tap even after a delayed first read,
                // but never resurrect it after a long stall.
                age < Duration::from_millis(160)
                    && now.saturating_duration_since(*first.get_or_insert(now)) < PULSE
            } else {
                age < PULSE
            }
        });
        let buttons = self.pulses.iter().fold(0, |v, (b, ..)| v | b);
        #[cfg(feature = "chaser")]
        if self.confirm.is_some() {
            return buttons | A;
        }
        buttons
    }

    fn release(&mut self, middle: bool, at: (i32, i32), now: Instant) {
        let was = std::mem::take(if middle { &mut self.mmb } else { &mut self.lmb });
        #[cfg(feature = "chaser")]
        let was = match self.released[usize::from(middle)].take() {
            Some((prior, when)) if !was.down && now.saturating_duration_since(when) < Duration::from_millis(32) => prior,
            _ => was,
        };
        #[cfg(not(feature = "chaser"))]
        let _ = now;
        if self.mode == UiMode::Map && was.click(at) {
            self.pulse(if middle { X } else { A });
        }
    }

    fn reconcile(&mut self, middle: bool, now: Instant) {
        let button = if middle { &mut self.mmb } else { &mut self.lmb };
        #[cfg(feature = "chaser")]
        if self.mode == UiMode::Map && button.down {
            self.released[usize::from(middle)] = Some((*button, now));
        }
        #[cfg(not(feature = "chaser"))]
        let _ = now;
        *button = Held::default();
    }

    /// Follows the mode: a new mode starts clean (a button held across
    /// the change is never a click in it).
    fn sync(&mut self, mode: UiMode) {
        if self.mode != mode {
            *self = Ui { mode, ..Default::default() };
            clear_map_inputs();
            if mode != UiMode::Map {
                set_map_cursor_active(false);
            }
        }
    }
}

fn client(hwnd: *mut std::ffi::c_void) -> Option<(i32, i32)> {
    let mut rect = RECT { left: 0, top: 0, right: 0, bottom: 0 };
    // SAFETY: a plain query on a window of this process.
    (unsafe { wm::GetClientRect(hwnd, &mut rect) } != 0 && rect.right > 0 && rect.bottom > 0)
        .then_some((rect.right, rect.bottom))
}

fn norm_at(x: i32, y: i32, size: (i32, i32)) -> [f32; 2] {
    [(x as f32 / size.0 as f32).clamp(0.0, 1.0), (y as f32 / size.1 as f32).clamp(0.0, 1.0)]
}

/// The messages the menus do not take while the title is held for its
/// pipelines (`larp_gpu::pipeline::holding_input`): a press or a wheel turn
/// then would queue a pulse, or leave a button held, that presses the title's
/// buttons once the hold ends. A button pressed then is not held after it;
/// its release is still taken.
fn ignored_while_held(message: u32) -> bool {
    matches!(
        message,
        wm::WM_LBUTTONDOWN | wm::WM_RBUTTONDOWN | wm::WM_MBUTTONDOWN | wm::WM_XBUTTONDOWN | wm::WM_MOUSEWHEEL
    )
}

/// A window message while the mouse is the menus' (`mode` not `None`):
/// the cursor's position, clicks, drags and the wheel. Returns whether it
/// was taken (the bindings do not see it).
pub(super) fn window_message(mode: UiMode, hwnd: *mut std::ffi::c_void, message: u32, wparam: usize, lparam: isize) -> bool {
    let mut ui = lock(&UI);
    ui.sync(mode);
    if mode == UiMode::None {
        return false;
    }
    if larp_gpu::pipeline::holding_input() && ignored_while_held(message) {
        return true;
    }
    let at = ((lparam & 0xffff) as u16 as i16 as i32, ((lparam >> 16) & 0xffff) as u16 as i16 as i32);
    let size = client(hwnd);
    let norm = size.map_or_else(cursor_norm, |s| norm_at(at.0, at.1, s));
    let place = |norm: [f32; 2]| {
        let moved = cursor_norm() != norm;
        CURSOR_X.store(norm[0].to_bits(), Ordering::Relaxed);
        CURSOR_Y.store(norm[1].to_bits(), Ordering::Relaxed);
        if moved {
            HOVER_SEQ.fetch_add(1, Ordering::AcqRel);
        }
    };
    let map = mode == UiMode::Map;
    match message {
        wm::WM_MOUSEMOVE => {
            if map {
                let already_active = map_cursor_active();
                let moved_enough = ui.note_move_xy(at.0, at.1);
                if !already_active && !moved_enough && !ui.lmb.down && !ui.mmb.down {
                    return false;
                }
                if size.is_some() {
                    place(norm);
                }
                set_map_cursor_active(true);
                let step = ui.lmb.moved(at, norm).or_else(|| ui.mmb.moved(at, norm));
                if let Some(((dx, dy), prev)) = step {
                    let mut drag = lock(&DRAG);
                    match drag.as_mut() {
                        Some(s) => {
                            s.cur_norm = norm;
                            s.dx_px = s.dx_px.saturating_add(dx);
                            s.dy_px = s.dy_px.saturating_add(dy);
                        }
                        None => *drag = Some(DragStep { prev_norm: prev, cur_norm: norm, dx_px: dx, dy_px: dy }),
                    }
                }
            } else if size.is_some() {
                place(norm);
            }
        }
        wm::WM_LBUTTONDOWN => {
            place(norm);
            ui.lmb.press(at, norm);
            if map {
                ui.last_xy = Some(at);
                set_map_cursor_active(true);
            } else {
                ui.pulse(A);
            }
        }
        wm::WM_LBUTTONUP => ui.release(false, at, Instant::now()),
        wm::WM_MBUTTONDOWN if map => {
            place(norm);
            ui.last_xy = Some(at);
            set_map_cursor_active(true);
            ui.mmb.press(at, norm);
        }
        wm::WM_MBUTTONUP if map => ui.release(true, at, Instant::now()),
        wm::WM_MBUTTONDOWN | wm::WM_MBUTTONUP => {}
        wm::WM_RBUTTONDOWN => {
            if map {
                set_map_cursor_active(true);
            }
            ui.rmb = true;
            ui.pulse(B);
        }
        wm::WM_RBUTTONUP => ui.rmb = false,
        wm::WM_XBUTTONDOWN | wm::WM_XBUTTONUP => {
            let down = message == wm::WM_XBUTTONDOWN;
            let (held, button) =
                if (wparam >> 16) & 0xffff == 2 { (&mut ui.xb2, RIGHT_SHOULDER) } else { (&mut ui.xb1, LEFT_SHOULDER) };
            *held = down;
            if down {
                ui.pulse(button);
            }
        }
        wm::WM_MOUSEWHEEL => {
            let delta = i32::from((wparam >> 16) as u16 as i16);
            if map && crate::mouselook::map_zoom_hooked() {
                set_map_cursor_active(true);
                ZOOM_WHEEL.fetch_add(delta, Ordering::Relaxed);
            } else {
                ui.wheel_rest += delta;
                let notches = ui.wheel_rest / 120;
                ui.wheel_rest %= 120;
                ui.wheel_steps = (ui.wheel_steps + notches).clamp(-16, 16);
            }
        }
        _ => return false,
    }
    true
}

/// The pad the mouse makes on the menus now; `buttons` the mouse buttons
/// held now (bits by virtual key, as `GetAsyncKeyState` has them), so a
/// release the window missed lets go.
pub(super) fn pad(mode: UiMode, buttons_held: u32) -> PadState {
    let mut ui = lock(&UI);
    ui.sync(mode);
    if mode == UiMode::None {
        return PadState::default();
    }
    let held = |vk: u32| buttons_held & (1 << vk) != 0;
    let now = Instant::now();
    if !held(1) {
        ui.reconcile(false, now);
    }
    if !held(2) {
        ui.rmb = false;
    }
    if !held(4) {
        ui.reconcile(true, now);
    }
    if !held(5) {
        ui.xb1 = false;
    }
    if !held(6) {
        ui.xb2 = false;
    }
    let mut buttons = ui.pulse_buttons(now);
    if mode == UiMode::Menu && ui.lmb.down {
        buttons |= A;
    }
    if ui.rmb {
        buttons |= B;
    }
    if ui.xb1 {
        buttons |= LEFT_SHOULDER;
    }
    if ui.xb2 {
        buttons |= RIGHT_SHOULDER;
    }
    // The wheel: one press per notch, a gap between.
    if let Some((_, since)) = ui.wheel_now
        && now.duration_since(since) >= WHEEL_PULSE
    {
        ui.wheel_now = None;
        ui.wheel_free_at = Some(now + WHEEL_GAP);
    }
    if ui.wheel_now.is_none() && ui.wheel_steps != 0 && ui.wheel_free_at.is_none_or(|t| now >= t) {
        let up = ui.wheel_steps > 0;
        ui.wheel_steps -= if up { 1 } else { -1 };
        ui.wheel_now = Some((up, now));
    }
    let mut pad = PadState { buttons, ..Default::default() };
    if let Some((up, _)) = ui.wheel_now {
        match mode {
            UiMode::Menu => pad.buttons |= if up { UP } else { DOWN },
            // The map without the zoom hook: the triggers zoom.
            _ => {
                if up {
                    pad.right_trigger = 1.0;
                } else {
                    pad.left_trigger = 1.0;
                }
            }
        }
    }
    pad
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    #[cfg(feature = "chaser")]
    fn dedicated_confirm_is_one_bounded_press_and_never_replayed() {
        let mut ui = Ui { mode: UiMode::Menu, ..Ui::default() };
        let at = Instant::now();
        let time = |ms| at + Duration::from_millis(ms);
        ui.confirm = Some((at, false));
        for ms in [8, 41, 74, 107, 111] {
            assert_eq!(ui.pulse_buttons(time(ms)), A);
        }
        assert_eq!(ui.pulse_buttons(time(112)), 0);
        ui.confirm = Some((at, false));
        assert_eq!(ui.pulse_buttons(time(34)), 0);
        ui.confirm = Some((at, false));
        ui.sync(UiMode::None);
        ui.sync(UiMode::Menu);
        assert_eq!(ui.pulse_buttons(time(8)), 0);
        ui.pulse(A);
        let click = ui.pulses[0].1;
        assert_eq!(ui.pulse_buttons(click + Duration::from_millis(81)), 0);
    }

    #[test]
    #[cfg(feature = "chaser")]
    fn navigation_survives_between_polls_without_sticking_or_repeating() {
        let mut ui = Ui { mode: UiMode::Menu, ..Ui::default() };
        ui.pulse(DOWN);
        let start = ui.pulses[0].1;
        assert_eq!(ui.pulse_buttons(start + Duration::from_millis(8)), DOWN);
        assert_eq!(ui.pulse_buttons(start + Duration::from_millis(45)), DOWN);
        assert_eq!(ui.pulse_buttons(start + Duration::from_millis(81)), 0);
    }

    #[test]
    #[cfg(feature = "chaser")]
    fn map_tap_survives_a_poll_before_up_and_a_short_hitch() {
        for middle in [false, true] {
            let mut ui = Ui { mode: UiMode::Map, ..Ui::default() };
            let button = if middle { &mut ui.mmb } else { &mut ui.lmb };
            button.press((1, 2), [0.5; 2]);
            let now = Instant::now();
            ui.reconcile(middle, now);
            ui.release(middle, (1, 3), now + Duration::from_millis(9));
            let at = ui.pulses[0].1;
            let expected = if middle { X } else { A };
            assert_eq!(ui.pulse_buttons(at + Duration::from_millis(90)), expected);
            assert_eq!(ui.pulse_buttons(at + Duration::from_millis(125)), expected);
            assert_eq!(ui.pulse_buttons(at + Duration::from_millis(160)), 0);
        }
    }

    #[test]
    #[cfg(feature = "chaser")]
    fn drags_late_releases_and_expired_clicks_do_not_place_waypoints() {
        let mut ui = Ui { mode: UiMode::Map, ..Ui::default() };
        let now = Instant::now();
        ui.lmb.press((0, 0), [0.; 2]);
        ui.lmb.moved((8, 0), [0.; 2]);
        ui.release(false, (0, 0), now);
        ui.lmb.press((0, 0), [0.; 2]);
        ui.release(false, (9, 0), now);
        ui.lmb.press((0, 0), [0.; 2]);
        ui.reconcile(false, now);
        ui.release(false, (0, 0), now + Duration::from_secs(1));
        assert!(ui.pulses.is_empty());
        ui.pulse(A);
        assert_eq!(ui.pulse_buttons(Instant::now() + Duration::from_millis(161)), 0);
    }

    #[test]
    fn presses_and_the_wheel_wait_out_the_pipeline_hold_but_releases_do_not() {
        for down in [wm::WM_LBUTTONDOWN, wm::WM_RBUTTONDOWN, wm::WM_MBUTTONDOWN, wm::WM_XBUTTONDOWN, wm::WM_MOUSEWHEEL] {
            assert!(ignored_while_held(down));
        }
        for other in [wm::WM_LBUTTONUP, wm::WM_RBUTTONUP, wm::WM_MBUTTONUP, wm::WM_XBUTTONUP, wm::WM_MOUSEMOVE] {
            assert!(!ignored_while_held(other));
        }
    }

    // These tests exercise the shared window and poll state.
    static CURSOR_TEST: Mutex<()> = Mutex::new(());

    #[test]
    fn keyboard_recovers_map_cursor_only_on_a_new_press() {
        let _guard = lock(&CURSOR_TEST);
        let key = |virtual_key| KeyState { virtual_key, ..Default::default() };
        let move_mouse = || {
            for x in [100, 110] {
                window_message(UiMode::Map, std::ptr::null_mut(), wm::WM_MOUSEMOVE, 0, x);
            }
            assert!(map_cursor_active());
        };
        move_mouse();
        ZOOM_WHEEL.store(120, Ordering::Relaxed);
        let down = key(0x28);
        on_keys(&[down], &[], || UiMode::Map);
        assert!(!map_cursor_active());
        assert_eq!(take_zoom_wheel(), 0);

        move_mouse();
        on_keys(&[down], &[down], || UiMode::Map);
        assert!(map_cursor_active());
        on_keys(&[down, key(b'W')], &[down], || UiMode::Map);
        assert!(!map_cursor_active());
        cancel();
    }

    #[test]
    fn mouse_buttons_and_f10_navigation_leave_map_input_alone() {
        let _guard = lock(&CURSOR_TEST);
        let key = |virtual_key| KeyState { virtual_key, ..Default::default() };
        set_map_cursor_active(true);
        on_keys(&[1, 2, 4, 5, 6].map(key), &[], || UiMode::Map);
        assert!(map_cursor_active());
        // The world and the F10 overlay both report UiMode::None.
        on_keys(&[key(0x28)], &[], || UiMode::None);
        assert!(map_cursor_active());
        on_keys(&[key(1), key(0x28)], &[], || UiMode::Menu);
        assert!(!map_cursor_active());
    }

    #[test]
    fn stationary_mouse_does_not_steal_map_cursor_and_pad_yields_it_back() {
        let _guard = lock(&CURSOR_TEST);
        let mut ui = Ui::default();
        assert!(!ui.note_move_xy(500, 300));
        assert!(!ui.note_move_xy(500, 300));
        assert!(!ui.note_move_xy(501, 300));
        assert!(ui.note_move_xy(503, 300));

        set_map_cursor_active(true);
        ZOOM_WHEEL.store(120, Ordering::Relaxed);
        on_pad_activity();
        assert!(!map_cursor_active());
        assert_eq!(ZOOM_WHEEL.load(Ordering::Relaxed), 0);
    }
}
