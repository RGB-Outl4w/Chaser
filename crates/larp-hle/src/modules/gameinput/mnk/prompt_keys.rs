//! Resolve Chaser's keyboard artwork against the same pad mapper used during play.
use super::*;
use larp_game::prompts::context::{self, Keys, Mode};

/// Ignore auto-repeat, releases, Windows keys and Chaser's own shortcuts.
pub(super) fn fresh_press(vk: usize, flags: isize) -> bool {
    flags & (3 << 30) == 0
        && matches!(vk, 8..=254)
        && !matches!(vk, 0x5b | 0x5c | 0x74..=0x79 | 0x7b)
}

// F10 is a host action. Keep its between-poll edge away from the guest
// keyboard and the A-button path. A normal physical press wins if both
// paths see it. Ignore a late window message after the poll saw a release.
static PANEL_EDGE: AtomicU64 = AtomicU64::new(0);
static PANEL_SEEN: AtomicU64 = AtomicU64::new(0);
static CONFIRM_SEEN: AtomicU64 = AtomicU64::new(0);
// The message pump can take one complete native frame. The opening
// menu trace measured 31 ms from a foreground key to dispatch.
const FRESH_MS: u32 = 33;

fn tick() -> u64 {
    // SAFETY: monotonic Windows uptime, no pointers.
    unsafe { windows_sys::Win32::System::SystemInformation::GetTickCount64() }
}

pub(super) fn cancel_panel() {
    PANEL_EDGE.store(0, Release);
}

pub(super) fn panel_down(repeat_or_alt: bool, modified: bool, age: u32) -> bool {
    !repeat_or_alt && !modified && age <= FRESH_MS
}

pub(super) fn request_panel() {
    PANEL_EDGE.store(tick(), Release);
}

pub(super) fn note_confirm(down: bool) -> bool {
    static HELD: AtomicBool = AtomicBool::new(false);
    if down {
        CONFIRM_SEEN.store(tick(), Release);
        !HELD.swap(true, Relaxed)
    } else {
        HELD.store(false, Relaxed);
        false
    }
}

pub(super) fn confirm_polled() -> bool {
    let seen = CONFIRM_SEEN.load(Acquire);
    seen != 0 && tick().saturating_sub(seen) <= u64::from(FRESH_MS)
}

fn missed(edge: u64, seen: u64, now: u64) -> bool {
    edge != 0 && now.saturating_sub(edge) <= 32 && (seen == 0 || edge.saturating_sub(seen) > u64::from(FRESH_MS))
}

pub(in super::super) fn panel_tap(physical: bool) -> bool {
    if !physical && PANEL_EDGE.load(Acquire) == 0 {
        return false;
    }
    let now = tick();
    let edge = PANEL_EDGE.swap(0, Acquire);
    if physical {
        PANEL_SEEN.store(now, Release);
        return false;
    }
    missed(edge, PANEL_SEEN.load(Acquire), now)
        && !REBIND_CAPTURING.load(Acquire)
        && !larp_gpu::pipeline::holding_input()
}

/// Only unambiguous navigation binds may extend a menu tap. In particular
/// never replay confirm, back, pause, stick movement or gameplay actions.
pub(super) fn navigation(b: &Bindings, vk: u8) -> Option<u32> {
    let mut matched = b.buttons.iter().filter(|&&(key, _)| key == vk);
    let &(_, bit) = matched.next()?;
    if matched.next().is_some() || b.axes.iter().any(|axis| axis.contains(&vk)) {
        return None;
    }
    matches!(
        bit,
        UP | DOWN | LEFT | RIGHT | LEFT_SHOULDER | RIGHT_SHOULDER
    )
    .then_some(bit)
}

/// First-run menus can miss a physical Enter tap between two 8 ms polls.
/// Only accept a fresh, plain Enter assigned solely to confirm. Never queue
/// text, map actions, modifiers, back/pause, or an old message after a stall.
pub(super) fn menu_enter(b: &Bindings, ui: UiMode, vk: u8, modified: bool, age_ms: u32) -> Option<u32> {
    if ui != UiMode::Menu || vk != 13 || modified || age_ms > FRESH_MS {
        return None;
    }
    let mut keys = b.buttons.iter().filter(|&&(key, _)| key == vk);
    let &(_, bit) = keys.next()?;
    (bit == A && keys.next().is_none() && !b.axes.iter().any(|axis| axis.contains(&vk))).then_some(A)
}

pub fn install_prompt_keys() {
    if let Some(b) = load_bindings() {
        let base = bound_keys_of(&b);
        let keys = Keys::new(|mode, control| {
            let normal = base.iter().find(|(c, _)| *c == control)?.1.as_slice();
            prompt_label(&b, mode, control, normal)
        });
        context::install(keys);
        context::select(Mode::Menu);
    }
}

fn prompt_label(
    b: &Bindings,
    mode: Mode,
    control: larp_core::pad::PadControl,
    normal: &[u8],
) -> Option<&'static str> {
    use larp_core::pad::PadControl as C;
    match prompt_key(b, mode, control, normal) {
        Some(key) => context::label(key),
        // The controller diagram also uses the Menu movie. Keep the pad
        // trigger names when the menu owns the mouse and has no direct key.
        None => Some(match (mode, control) {
            (Mode::Menu, C::LeftTrigger) => "LT",
            (Mode::Menu, C::RightTrigger) => "RT",
            _ => "-",
        }),
    }
}

// The film is built once. Exercise the real stand-in pad at load time so a
// secondary key replaces a primary key stolen by another action in this seat.
fn prompt_key(
    b: &Bindings,
    mode: Mode,
    control: larp_core::pad::PadControl,
    normal: &[u8],
) -> Option<u8> {
    use larp_core::pad::PadControl as C;
    use larp_game::prompts::context::{Mode::*, label};
    let (seat, ui) = match mode {
        Menu => (Seat::None, UiMode::Menu),
        Map => (Seat::None, UiMode::Map),
        Drive => (Seat::BoatDriver, UiMode::None),
        Handbrake | Cinematic => (Seat::Driver, UiMode::None),
        Aircraft => (Seat::AircraftPilot, UiMode::None),
        Foot | Aiming | Idle => (Seat::None, UiMode::None),
    };
    let driving = matches!(mode, Drive | Handbrake | Cinematic);
    let preferred = match control {
        C::LeftTrigger if driving => &b.axes[4][..],
        C::RightTrigger if driving => &b.axes[5][..],
        // Lean reads the physical key list. GameInput reports modifier sides,
        // and key_held folds those sides back into Shift and Ctrl.
        C::LeftStickUp if driving && mode != Cinematic => &[0xA0, 0xA1][..],
        C::LeftStickDown if driving && mode != Cinematic => &[0xA2, 0xA3][..],
        C::A if mode == Handbrake => std::slice::from_ref(&b.handbrake),
        C::LeftStick
            if mode == Foot && matches!(b.sprint_mode, SprintMode::HoldLs | SprintMode::Click) =>
        {
            &b.sprint
        }
        C::A if mode != Foot => &[13][..],
        C::B if ui != UiMode::None => &[8][..],
        C::Right if ui != UiMode::None => &[39][..],
        C::Down if ui != UiMode::None => &[40][..],
        C::X if mode == Aircraft => std::slice::from_ref(&b.aircraft_yaw_left),
        C::B if mode == Aircraft => std::slice::from_ref(&b.aircraft_yaw_right),
        C::RightShoulder if mode == Aircraft => &[0x20][..],
        _ => &[],
    };
    let reaches = |vk: u8| {
        if label(vk).is_none() || (ui != UiMode::None && is_mouse_button(vk)) {
            return false;
        }
        // Only the candidate may supply a button. Simulate aiming for shoulder suppression
        // without letting an already-held aim key satisfy an unrelated action.
        if mode == Aiming
            && b.native_actions.enabled
            && vk == b.native_actions.switch_shoulder
            && !matches!(
                control,
                C::LeftTrigger
                    | C::RightTrigger
                    | C::LeftStickLeft
                    | C::LeftStickRight
                    | C::LeftStickUp
                    | C::LeftStickDown
            )
        {
            return false;
        }
        let held = |key| key == vk;
        let sprint = if mode == Foot && b.sprint.contains(&vk) {
            match b.sprint_mode {
                SprintMode::TapA | SprintMode::HoldA => A,
                SprintMode::Click | SprintMode::HoldLs => LEFT_STICK,
            }
        } else {
            0
        };
        let key = KeyState {
            virtual_key: vk,
            ..Default::default()
        };
        let pad = eval_pad(
            b,
            held,
            &[key],
            seat,
            mode == Cinematic,
            false,
            ui,
            PadState::default(),
            sprint,
            [0.; 2],
        );
        match control {
            C::LeftTrigger => pad.left_trigger > 0.,
            C::RightTrigger => pad.right_trigger > 0.,
            C::LeftStickLeft => pad.left_x < 0.,
            C::LeftStickRight => pad.left_x > 0.,
            C::LeftStickDown => pad.left_y < 0.,
            C::LeftStickUp => pad.left_y > 0.,
            _ => {
                let mask = match control {
                    C::A => A,
                    C::B => B,
                    C::X => X,
                    C::Y => Y,
                    C::LeftShoulder => LEFT_SHOULDER,
                    C::RightShoulder => RIGHT_SHOULDER,
                    C::LeftStick => LEFT_STICK,
                    C::RightStick => RIGHT_STICK,
                    C::Menu => MENU,
                    C::View => VIEW,
                    C::Up => UP,
                    C::Down => DOWN,
                    C::Left => LEFT,
                    C::Right => RIGHT,
                    _ => return false,
                };
                pad.buttons & mask != 0
            }
        }
    };
    preferred
        .iter()
        .chain(normal)
        .copied()
        .find(|&vk| reaches(vk))
        .or(match (mode, control) {
            (Map, C::RightTrigger) => Some(WHEEL_UP),
            (Map, C::LeftTrigger) => Some(WHEEL_DOWN),
            _ => None,
        })
}

// The effective seat already includes UI, F5, keyboard-driving and minigame
// overrides. Evaluate only the remaining overrides used by eval_pad.
pub(super) fn mode(
    b: &Bindings,
    ui: UiMode,
    seat: Seat,
    cinematic: bool,
    moving: bool,
    radial_wheel: bool,
    held: impl Fn(u8) -> bool,
) -> Mode {
    if ui == UiMode::Menu {
        return Mode::Menu;
    }
    if ui == UiMode::Map {
        return Mode::Map;
    }
    let quick = || {
        b.buttons
            .iter()
            .any(|&(vk, bit)| bit == DOWN && vk != 0 && held(vk))
    };
    match seat {
        Seat::Driver | Seat::BoatDriver if cinematic => Mode::Cinematic,
        Seat::Driver if b.handbrake != 0 && !quick() => Mode::Handbrake,
        Seat::Driver | Seat::BoatDriver => Mode::Drive,
        Seat::AircraftPilot if !quick() => Mode::Aircraft,
        Seat::None if !radial_wheel && b.axes[0].iter().copied().any(&held) => Mode::Aiming,
        _ if !moving || cinematic || seat == Seat::AircraftPilot => Mode::Idle,
        _ => Mode::Foot,
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    fn ks(vk: u8) -> KeyState {
        KeyState {
            virtual_key: vk,
            ..Default::default()
        }
    }
    #[test]
    fn panel_edge_only_fills_a_recent_missed_poll() {
        assert!(panel_down(false, false, 31));
        assert!(!panel_down(false, false, 34));
        assert!(!panel_down(true, false, 0));
        assert!(!panel_down(false, true, 0));
        assert!(missed(200, 0, 208));
        assert!(missed(200, 100, 232));
        assert!(!missed(200, 0, 233));
        assert!(!missed(200, 192, 208));
        assert!(!missed(200, 208, 216));
        assert!(!missed(0, 0, 8));
    }
    #[test]
    fn menu_navigation_respects_bindings_and_skips_shared_keys() {
        let b = parse(DEFAULT_BINDINGS_INI).unwrap();
        assert_eq!(navigation(&b, 40), Some(DOWN));
        assert_eq!(navigation(&b, b'Q'), Some(RIGHT_SHOULDER));
        for vk in [13, 27, 8, 32, b'W', b'R'] {
            assert_eq!(navigation(&b, vk), None);
        }
        let custom = parse("DpadDown = P, F, W\nY = F\nMoveUp = W").unwrap();
        assert_eq!(navigation(&custom, b'P'), Some(DOWN));
        for vk in [40, b'F', b'W'] {
            assert_eq!(navigation(&custom, vk), None);
        }
    }

    #[test]
    fn portable_enter_is_a_fresh_unmodified_menu_confirm_only() {
        let b = parse("A = Enter").unwrap();
        assert_eq!(menu_enter(&b, UiMode::Menu, 13, false, 16), Some(A));
        assert_eq!(menu_enter(&b, UiMode::Menu, 13, false, 31), Some(A));
        assert_eq!(menu_enter(&b, UiMode::Menu, 13, false, 33), Some(A));
        for mode in [UiMode::None, UiMode::Map] {
            assert_eq!(menu_enter(&b, mode, 13, false, 0), None);
        }
        for (vk, modified, age) in [(13, true, 0), (13, false, 34), (8, false, 0), (27, false, 0)] {
            assert_eq!(menu_enter(&b, UiMode::Menu, vk, modified, age), None);
        }
        for keymap in ["A = P", "B = Enter", "A = Enter\nY = Enter", "A = Enter\nMoveUp = Enter"] {
            assert_eq!(menu_enter(&parse(keymap).unwrap(), UiMode::Menu, 13, false, 0), None);
        }
    }
    #[test]
    fn device_handoff_uses_the_initial_keydown_only() {
        for vk in [13, 27, 40, 87] {
            assert!(fresh_press(vk, 1));
            assert!(!fresh_press(vk, (1 << 30) | 2));
            assert!(!fresh_press(vk, (3 << 30) | 1));
        }
        for vk in [0, 1, 0x5b, 0x78, 0x79, 0x7b, 255] {
            assert!(!fresh_press(vk, 1));
        }
    }

    #[test]
    fn prompt_matrix() {
        use Mode::*;
        use larp_core::pad::PadControl;
        let common = include_str!("../../../../../../scripts/chaser-pc.ini");
        let hybrid = include_str!("../../../../../../scripts/chaser-Hybrid.ini");
        let frontier = include_str!("../../../../../../scripts/chaser-Frontier.ini");
        let mut presets = vec![
            ("Hybrid", format!("{common}\n{hybrid}")),
            ("Frontier", format!("{common}\n{frontier}")),
            (
                "Standard",
                include_str!("../../../../../../scripts/chaser-Standard.ini").to_owned(),
            ),
            ("Stock", DEFAULT_BINDINGS_INI.to_owned()),
        ];
        if let Some(path) = std::env::var_os("CHASER_TEST_PROMPT_BINDINGS") {
            presets.push(("Local", std::fs::read_to_string(path).unwrap()));
        }
        for (name, text) in presets {
            let b = parse(&text).unwrap();
            for (control, normal) in bound_keys_of(&b) {
                let old = normal
                    .iter()
                    .copied()
                    .find_map(context::label)
                    .unwrap_or("-");
                let modes = [
                    Menu, Map, Idle, Foot, Aiming, Drive, Handbrake, Cinematic, Aircraft,
                ];
                let row = modes.map(|m| prompt_label(&b, m, control, &normal).unwrap_or("-"));
                if name == "Hybrid" && control == PadControl::A {
                    assert_eq!(
                        row,
                        [
                            "Enter", "Enter", "Enter", "Shift", "Enter", "Enter", "Space", "Enter",
                            "Enter"
                        ]
                    );
                }
                if row.iter().any(|label| *label != old) {
                    println!("matrix {name} {control:?} {old} {}", row.join(" "));
                }
            }
        }
    }

    #[test]
    fn menu_trigger_legend_respects_keyboard_alternatives() {
        use larp_core::pad::PadControl as C;
        let b = parse("RT = Mouse1, P\nLT = Mouse2\nMoveDown = S").unwrap();
        assert_eq!(
            prompt_label(&b, Mode::Menu, C::RightTrigger, &[1, b'P']),
            Some("P")
        );
        assert_eq!(
            prompt_label(&b, Mode::Menu, C::LeftTrigger, &[2]),
            Some("LT")
        );
        assert_eq!(
            prompt_label(&b, Mode::Drive, C::LeftTrigger, &[2]),
            Some("S")
        );
    }

    #[test]
    fn hybrid_transitions_follow_the_effective_seat_and_overrides() {
        let b = parse(concat!(
            include_str!("../../../../../../scripts/chaser-pc.ini"),
            "\n",
            include_str!("../../../../../../scripts/chaser-Hybrid.ini")
        ))
        .unwrap();
        let select = |ui, seat, cinema, moving, radial, keys: &[u8]| {
            mode(&b, ui, seat, cinema, moving, radial, |vk| {
                keys.contains(&vk)
            })
        };
        use Seat::*;
        let world = UiMode::None;
        assert_eq!(
            select(UiMode::Menu, Driver, true, true, false, &[2]),
            Mode::Menu
        );
        assert_eq!(
            select(UiMode::Map, BoatDriver, false, true, false, &[2]),
            Mode::Map
        );
        assert_eq!(
            select(world, Driver, false, true, false, &[]),
            Mode::Handbrake
        );
        assert_eq!(
            select(world, Driver, false, true, false, &[b'M']),
            Mode::Drive
        );
        assert_eq!(
            select(world, BoatDriver, false, false, false, &[]),
            Mode::Drive
        );
        assert_eq!(
            select(world, Driver, true, true, false, &[]),
            Mode::Cinematic
        );
        assert_eq!(
            select(world, AircraftPilot, false, true, false, &[]),
            Mode::Aircraft
        );
        assert_eq!(
            select(world, AircraftPilot, false, true, false, &[40]),
            Mode::Idle
        );
        assert_eq!(
            select(world, Passenger, false, false, false, &[2]),
            Mode::Idle
        );
        assert_eq!(select(world, None, false, false, false, &[2]), Mode::Aiming);
        assert_eq!(select(world, None, false, false, true, &[2]), Mode::Idle);
        assert_eq!(select(world, None, false, true, false, &[]), Mode::Foot);
        assert_eq!(select(world, None, true, true, false, &[]), Mode::Idle);
    }

    #[test]
    fn chaser_context_prefers_actions_and_respects_rebinding() {
        use larp_core::pad::PadControl as C;
        let common = include_str!("../../../../../../scripts/chaser-pc.ini");
        let hybrid = include_str!("../../../../../../scripts/chaser-Hybrid.ini");
        let frontier = include_str!("../../../../../../scripts/chaser-Frontier.ini");
        let resolve = |text: &str, expected: &[(Mode, C, Option<u8>)]| {
            let b = parse(text).unwrap();
            let base = bound_keys_of(&b);
            for &(mode, button, key) in expected {
                let normal = &base
                    .iter()
                    .find(|(control, _)| *control == button)
                    .unwrap()
                    .1;
                assert_eq!(
                    prompt_key(&b, mode, button, normal),
                    key,
                    "{mode:?} {button:?}"
                );
            }
        };
        let layout = format!("{common}\n{hybrid}");
        resolve(
            include_str!("../../../../../../scripts/chaser-Standard.ini"),
            &[
                (Mode::Menu, C::A, Some(13)),
                (Mode::Menu, C::B, Some(8)),
                (Mode::Foot, C::A, Some(32)),
                (Mode::Foot, C::LeftStick, Some(16)),
                (Mode::Drive, C::LeftStick, Some(b'Z')),
                (Mode::Aircraft, C::LeftStick, Some(b'Z')),
                (Mode::Foot, C::X, Some(b'R')),
                (Mode::Foot, C::B, Some(17)),
                (Mode::Foot, C::Y, Some(b'F')),
                (Mode::Aircraft, C::RightShoulder, Some(6)),
                (Mode::Aircraft, C::B, Some(b'E')),
                (Mode::Aircraft, C::X, Some(b'Q')),
                (Mode::Aircraft, C::Right, Some(5)),
                (Mode::Drive, C::RightTrigger, Some(b'W')),
                (Mode::Drive, C::LeftTrigger, Some(b'S')),
            ],
        );
        resolve(
            &layout,
            &[
                (Mode::Menu, C::A, Some(13)),
                (Mode::Idle, C::A, Some(13)),
                (Mode::Aiming, C::A, Some(13)),
                (Mode::Aiming, C::X, Some(32)),
                (Mode::Menu, C::B, Some(8)),
                (Mode::Menu, C::Menu, Some(27)),
                (Mode::Foot, C::A, Some(16)),
                (Mode::Foot, C::RightTrigger, Some(1)),
                (Mode::Foot, C::LeftTrigger, Some(2)),
                (Mode::Drive, C::X, Some(32)),
                (Mode::Handbrake, C::A, Some(32)),
                (Mode::Handbrake, C::X, None),
                (Mode::Drive, C::RightTrigger, Some(b'W')),
                (Mode::Drive, C::LeftTrigger, Some(b'S')),
                (Mode::Drive, C::LeftStickUp, Some(0xA0)),
                (Mode::Handbrake, C::LeftStickDown, Some(0xA2)),
                (Mode::Cinematic, C::LeftStickUp, Some(b'W')),
                (Mode::Cinematic, C::A, Some(13)),
                (Mode::Aircraft, C::RightShoulder, Some(32)),
                (Mode::Aircraft, C::Right, Some(5)),
                (Mode::Aircraft, C::B, Some(b'E')),
                (Mode::Aircraft, C::X, Some(b'Q')),
                (Mode::Map, C::LeftTrigger, Some(WHEEL_DOWN)),
            ],
        );
        resolve(
            &layout.replace("X = Space", "X = X, Space"),
            &[
                (Mode::Foot, C::X, Some(b'X')),
                (Mode::Aiming, C::X, Some(32)),
            ],
        );
        resolve(
            &format!("{common}\n{frontier}"),
            &[
                (Mode::Aircraft, C::Y, Some(b'Z')),
                (Mode::Foot, C::Y, Some(b'E')),
                (Mode::Handbrake, C::X, Some(b'F')),
            ],
        );
        resolve(
            &layout
                .replace("MoveUp = W", "MoveUp = U")
                .replace("MoveDown = S", "MoveDown = J")
                .replace("A = Enter", "A = P")
                .replace("Handbrake = Space", "Handbrake = N"),
            &[
                (Mode::Menu, C::A, Some(b'P')),
                (Mode::Drive, C::RightTrigger, Some(b'U')),
                (Mode::Drive, C::LeftTrigger, Some(b'J')),
                (Mode::Handbrake, C::A, Some(b'N')),
            ],
        );
    }

    #[test]
    fn standard_keeps_default_actions_separate() {
        let b = parse(include_str!(
            "../../../../../../scripts/chaser-Standard.ini"
        ))
        .unwrap();
        assert_eq!(b.sprint, [16]);
        let mut sprint = Sprint::default();
        let mut moving = |seat| {
            sprint.step(
                sprint_allowed(UiMode::None, seat, true),
                Instant::now(),
                b.sprint_mode,
            )
        };
        assert_eq!(moving(Seat::None), LEFT_STICK);
        assert_eq!(moving(Seat::Driver), 0);
        assert_eq!(moving(Seat::BoatDriver), 0);
        assert_eq!(moving(Seat::AircraftPilot), 0);
        assert!(!sprint_allowed(UiMode::None, Seat::None, false));
        assert!(!sprint_allowed(UiMode::Menu, Seat::None, true));
        let press = |seat, vk| {
            let keys = [KeyState {
                virtual_key: vk,
                ..Default::default()
            }];
            eval_pad(
                &b,
                |v| key_held(&keys, v),
                &keys,
                seat,
                false,
                false,
                UiMode::None,
                PadState::default(),
                0,
                [0.; 2],
            )
        };
        for (vk, button) in [(b'Z', LEFT_STICK), (0xa2, B), (32, A), (b'R', X), (b'F', Y)] {
            assert_eq!(press(Seat::None, vk).buttons, button);
        }
        assert_eq!(press(Seat::BoatDriver, 32).buttons, A);
        assert_eq!(press(Seat::Driver, 32).buttons, A);
        assert_eq!(press(Seat::Driver, 0xa2).buttons, 0);
        assert_eq!(press(Seat::Driver, 0xa0).buttons, 0);
        assert_eq!(press(Seat::Driver, 0xa0).left_y, 1.);
        assert_eq!(press(Seat::Driver, b'Z').buttons, LEFT_STICK);
        assert_eq!(press(Seat::AircraftPilot, b'Z').buttons, LEFT_STICK);
        assert_eq!(press(Seat::AircraftPilot, b'Q').buttons, X);
        assert_eq!(press(Seat::AircraftPilot, b'E').buttons, B);
        assert_eq!(press(Seat::AircraftPilot, 32).buttons, A);
        assert_eq!(press(Seat::AircraftPilot, 6).buttons, RIGHT_SHOULDER);
    }

    #[test]
    fn hybrid_remaps_survive_reload_and_follow_seat_changes() {
        use larp_core::pad::PadControl as C;
        let mut file = format!(
            "{}\n{}",
            include_str!("../../../../../../scripts/chaser-pc.ini"),
            include_str!("../../../../../../scripts/chaser-Hybrid.ini")
        );
        for (name, value) in [("A", "P"), ("MoveUp", "U"), ("MoveDown", "N")] {
            file = upsert_ini_key(&file, name, &[], value);
        }
        for _ in 0..5 {
            let b = parse(&file).unwrap();
            let keys = bound_keys_of(&b);
            let icon = |mode, control| {
                let alternatives = keys.iter().find(|(k, _)| *k == control).unwrap();
                prompt_key(&b, mode, control, &alternatives.1)
            };
            assert_eq!(icon(Mode::Menu, C::A), Some(b'P'));
            for mode in [Mode::Handbrake, Mode::Drive, Mode::Cinematic] {
                assert_eq!(icon(mode, C::RightTrigger), Some(b'U'));
                assert_eq!(icon(mode, C::LeftTrigger), Some(b'N'));
            }
            assert_eq!(icon(Mode::Foot, C::LeftStickUp), Some(b'U'));
            assert_eq!(icon(Mode::Foot, C::LeftStickDown), Some(b'N'));
            for (vk, gas, brake) in [(b'U', 1., 0.), (b'N', 0., 1.), (b'W', 0., 0.), (b'S', 0., 0.)] {
                let key = KeyState { virtual_key: vk, ..Default::default() };
                let pedals = eval_pad(
                    &b, |v| v == vk, &[key], Seat::Driver, false, false, UiMode::None,
                    PadState::default(), 0, [0.; 2],
                );
                assert_eq!((pedals.right_trigger, pedals.left_trigger), (gas, brake));
            }
            file = upsert_ini_key(&file, "A", &[], "P");
        }
    }

    #[test]
    fn chaser_prompt_keys_reach_the_named_pad_input() {
        use larp_core::pad::PadControl as C;
        let common = include_str!("../../../../../../scripts/chaser-pc.ini");
        let presets = [
            (
                "Hybrid",
                format!(
                    "{common}\n{}",
                    include_str!("../../../../../../scripts/chaser-Hybrid.ini")
                ),
            ),
            (
                "Frontier",
                format!(
                    "{common}\n{}",
                    include_str!("../../../../../../scripts/chaser-Frontier.ini")
                ),
            ),
            (
                "Standard",
                include_str!("../../../../../../scripts/chaser-Standard.ini").to_owned(),
            ),
            ("Stock", DEFAULT_BINDINGS_INI.to_owned()),
            (
                "Custom",
                DEFAULT_BINDINGS_INI
                    .replace("MoveUp = W", "MoveUp = U")
                    .replace("MoveDown = S", "MoveDown = J")
                    .replace("A = Shift, Enter", "A = P")
                    .replace("Handbrake = Space", "Handbrake = N"),
            ),
        ];
        for (name, text) in presets {
            let b = parse(&text).unwrap();
            let base = bound_keys_of(&b);
            for (seat, ui, cinematic, mode) in [
                (Seat::None, UiMode::Menu, false, Mode::Menu),
                (Seat::None, UiMode::Map, false, Mode::Map),
                (Seat::None, UiMode::None, false, Mode::Foot),
                (Seat::Passenger, UiMode::None, false, Mode::Foot),
                (Seat::BoatDriver, UiMode::None, false, Mode::Drive),
                (Seat::Driver, UiMode::None, false, Mode::Handbrake),
                (Seat::Driver, UiMode::None, true, Mode::Cinematic),
                (Seat::AircraftPilot, UiMode::None, false, Mode::Aircraft),
            ] {
                for &(control, ref normal) in &base {
                    let Some(vk) = prompt_key(&b, mode, control, normal) else {
                        continue;
                    };
                    if ui == UiMode::Map && matches!(vk, WHEEL_UP | WHEEL_DOWN) {
                        assert!(matches!(
                            (control, vk),
                            (C::LeftTrigger, WHEEL_DOWN) | (C::RightTrigger, WHEEL_UP)
                        ));
                        continue;
                    }
                    let held = |key| (ui == UiMode::None || !is_mouse_button(key)) && key == vk;
                    let sprint = Sprint::default().step(
                        sprint_allowed(ui, seat, mode == Mode::Foot) && b.sprint.contains(&vk),
                        Instant::now(),
                        b.sprint_mode,
                    );
                    let pad = eval_pad(
                        &b,
                        held,
                        &[ks(vk)],
                        seat,
                        cinematic,
                        false,
                        ui,
                        PadState::default(),
                        sprint,
                        [0.; 2],
                    );
                    let reaches = match control {
                        C::LeftTrigger => pad.left_trigger > 0.,
                        C::RightTrigger => pad.right_trigger > 0.,
                        C::LeftStickLeft => pad.left_x < 0.,
                        C::LeftStickRight => pad.left_x > 0.,
                        C::LeftStickDown => pad.left_y < 0.,
                        C::LeftStickUp => pad.left_y > 0.,
                        _ => {
                            let mask = match control {
                                C::A => A,
                                C::B => B,
                                C::X => X,
                                C::Y => Y,
                                C::LeftShoulder => LEFT_SHOULDER,
                                C::RightShoulder => RIGHT_SHOULDER,
                                C::LeftStick => LEFT_STICK,
                                C::RightStick => RIGHT_STICK,
                                C::Menu => MENU,
                                C::View => VIEW,
                                C::Up => UP,
                                C::Down => DOWN,
                                C::Left => LEFT,
                                C::Right => RIGHT,
                                _ => unreachable!(),
                            };
                            pad.buttons & mask != 0
                        }
                    };
                    assert!(
                        reaches,
                        "{name} {mode:?} {control:?} key={vk} seat={seat:?}"
                    );
                }
            }
        }
    }
}
