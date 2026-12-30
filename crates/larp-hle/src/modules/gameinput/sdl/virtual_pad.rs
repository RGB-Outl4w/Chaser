//! Isolated SDL3 integration check. Route only the in-process virtual ID
//! through the real snapshot, GameInput reading and vibration paths. Never
//! enumerate an unrelated device into Thread's slots or read real keys.
use super::super::{Hub, KeyState, LastInput, PAD, Rumbler, gamepad_state, last_input, set_rumble};
use super::*;
use std::sync::atomic::{AtomicU8, AtomicU32, Ordering::Relaxed};

// SDL3 SDL_VirtualJoystickDesc v3.4 for Windows x64. No touchpads or sensors.
// All unused data pointers and callback slots must remain null.
#[repr(C)]
struct Virtual {
    size: u32,
    kind: u16,
    padding: u16,
    vendor: u16,
    product: u16,
    axes: u16,
    buttons: u16,
    counts_and_padding: [u16; 6],
    button_mask: u32,
    axis_mask: u32,
    name: *const c_char,
    unused: [usize; 5],
    rumble: extern "C" fn(*mut c_void, u16, u16) -> bool,
    remaining: [usize; 5],
}

static MOTORS: AtomicU32 = AtomicU32::new(0);
extern "C" fn motors(_: *mut c_void, low: u16, high: u16) -> bool {
    MOTORS.store(u32::from(low) << 16 | u32::from(high), Relaxed);
    true
}

struct Controls(Sdl, Arc<AtomicU8>);
impl Source for Controls {
    fn pad(&mut self, slot: usize) -> Option<PadState> {
        self.0.pad(slot)
    }
    fn pad_is_playstation(&self, slot: usize) -> bool {
        self.0.pad_is_playstation(slot)
    }
    fn keys(&mut self) -> Vec<KeyState> {
        let k = self.1.load(Relaxed);
        if k == 0 {
            vec![]
        } else {
            vec![KeyState {
                virtual_key: k,
                ..Default::default()
            }]
        }
    }
    fn rumbler(&self) -> Rumbler {
        self.0.rumbler()
    }
}

#[test]
#[ignore = "isolated process, pinned SDL3 via LARP_SDL_PATH, LARP_MNK=0, LARP_DUALSENSE=0, CHASER_PAD_RUMBLE=50"]
fn virtual_controller_gameinput_handoff_and_motors() {
    for (name, expected) in [
        ("LARP_MNK", "0"),
        ("LARP_DUALSENSE", "0"),
        ("CHASER_PAD_RUMBLE", "50"),
    ] {
        assert_eq!(std::env::var(name).as_deref(), Ok(expected));
    }
    // SDL_joystick.h SDL_VirtualJoystickDesc_SIZE on x64.
    assert_eq!(std::mem::size_of::<Virtual>(), 136);
    let (api, _) = sdl().unwrap();
    // SAFETY: resolve only functions in the already-loaded SDL module. The
    // test accesses this extension on the same thread that owns the gamepad.
    let module = unsafe {
        windows_sys::Win32::System::LibraryLoader::GetModuleHandleA(c"SDL3.dll".as_ptr().cast())
    };
    assert!(!module.is_null());
    macro_rules! function {
        ($name:literal,$ty:ty) => {{
            // SAFETY: signatures below match the SDL 3.4 joystick interface.
            unsafe {
                std::mem::transmute::<Export, $ty>(
                    GetProcAddress(module, $name.as_ptr().cast()).unwrap(),
                )
            }
        }};
    }
    let attach = function!(
        c"SDL_AttachVirtualJoystick",
        unsafe extern "C" fn(*const Virtual) -> u32
    );
    let detach = function!(
        c"SDL_DetachVirtualJoystick",
        unsafe extern "C" fn(u32) -> bool
    );
    let joystick = function!(
        c"SDL_GetGamepadJoystick",
        unsafe extern "C" fn(Gamepad) -> *mut c_void
    );
    let axis = function!(
        c"SDL_SetJoystickVirtualAxis",
        unsafe extern "C" fn(*mut c_void, c_int, i16) -> bool
    );
    let desc = Virtual {
        size: std::mem::size_of::<Virtual>() as u32,
        kind: 1,
        axes: 6,
        buttons: 15,
        name: c"Chaser virtual test pad".as_ptr(),
        rumble: motors,
        button_mask: 0x7fff,
        axis_mask: 63,
        padding: 0,
        vendor: 0,
        product: 0,
        counts_and_padding: [0; 6],
        unused: [0; 5],
        remaining: [0; 5],
    };
    let shared = Arc::new(Shared {
        pads: Mutex::new([None; PADS]),
        rumble: Mutex::new([None; PADS]),
    });
    let mut worker = Thread {
        api,
        shared: &shared,
        pads: [const { None }; PADS],
        changes: [0; PADS],
        refused: Vec::new(),
        rumble_refused: false,
    };
    let keys = Arc::new(AtomicU8::new(0));
    let source = Sdl {
        shared: shared.clone(),
        packets: Packets::default(),
    };
    let hub = Hub::new(Box::new(Controls(source, keys.clone())));
    let sample = |worker: &mut Thread<'_>| {
        // SAFETY: the initialized SDL thread.
        unsafe { (worker.api.update_gamepads)() };
        worker.read();
        hub.poll();
        let state = hub.state();
        let latest = state.slots[PAD].history.back().unwrap();
        let mut result = PadState::default();
        assert!(gamepad_state(latest.0.as_ptr(), &mut result));
        result
    };
    for _ in 0..5 {
        // SAFETY: initialized descriptor and a static callback with no userdata.
        let id = unsafe { attach(&desc) };
        assert_ne!(id, 0, "{}", worker.api.error());
        assert!(worker.api.gamepads().unwrap().contains(&id));
        worker.reconcile(vec![id]);
        let pad = worker.pads[0].as_ref().unwrap();
        assert_eq!(pad.id, id);
        // SAFETY: this test opened the virtual gamepad and owns its SDL thread.
        let joy = unsafe { joystick(pad.gamepad) };
        assert!(!joy.is_null());
        let set = |a, level| {
            // SAFETY: a live virtual joystick and valid axis indices.
            assert!(unsafe { axis(joy, a, level) });
        };
        set(4, i16::MAX);
        set(5, 16384);
        let both = sample(&mut worker);
        assert!(both.left_trigger > 0.99 && (0.74..0.76).contains(&both.right_trigger));
        assert_eq!(last_input(), Some(LastInput::Pad));
        set(4, i16::MIN);
        set(5, i16::MIN);
        keys.store(0x28, Relaxed);
        let rest = sample(&mut worker);
        assert_eq!((rest.left_trigger, rest.right_trigger), (0.0, 0.0));
        assert_eq!(last_input(), Some(LastInput::KeyboardMouse));
        keys.store(0, Relaxed);
        set(5, i16::MAX);
        assert!(sample(&mut worker).right_trigger > 0.99);
        assert_eq!(last_input(), Some(LastInput::Pad));
        set_rumble(&hub.devices[PAD], &[1.0, 0.5, 0.0, 0.0]);
        hub.rumble();
        worker.rumble();
        assert!(!worker.rumble_refused);
        assert_eq!(MOTORS.load(Relaxed), 0x7fff_3fff);
        set_rumble(&hub.devices[PAD], std::ptr::null());
        hub.rumble();
        worker.rumble();
        assert_eq!(MOTORS.load(Relaxed), 0);
        // SAFETY: close through the regular unplug path, then detach only our ID.
        worker.reconcile(vec![]);
        assert!(lock(&shared.pads).iter().all(Option::is_none));
        assert!(unsafe { detach(id) });
        assert_eq!(sample(&mut worker).right_trigger, 0.0);
    }
    worker.stop();
}
