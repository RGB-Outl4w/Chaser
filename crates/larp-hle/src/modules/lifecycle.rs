//! The title's life cycle. A console title is never told it is closing:
//! quitting it or launching a new game first suspends it (its suspend
//! routines run, and it has a second to save) and then ends the process.
//! Closing the title's window does the same here; a new launch then starts
//! `larp` again, which waits for this process to be gone.
#![allow(non_snake_case)]
#![allow(clippy::not_unsafe_ptr_arg_deref)]
#![allow(clippy::too_many_arguments)]

use std::ffi::c_void;
use std::sync::atomic::{AtomicBool, AtomicUsize, Ordering};
use std::sync::{Mutex, MutexGuard};
use std::time::Duration;

use windows_sys::Win32::Foundation::{HINSTANCE, HWND, LPARAM, LRESULT, RECT, WPARAM};
use windows_sys::Win32::System::Threading::{GetCurrentProcess, TerminateProcess};
use windows_sys::Win32::UI::WindowsAndMessaging::{self as wm, HMENU};
use windows_sys::core::{PCSTR, PCWSTR, w};

use crate::{HleModule, hle_export};

type Routine = extern "system" fn(active: u8, context: *mut c_void);
type Callbacks = Mutex<Vec<(usize, Routine, usize)>>;

/// Registration id, routine and context of each suspend routine.
static ROUTINES: Callbacks = Mutex::new(Vec::new());
static CONSTRAINTS: Callbacks = Mutex::new(Vec::new());

fn routines(list: &Callbacks) -> MutexGuard<'_, Vec<(usize, Routine, usize)>> {
    list.lock().unwrap_or_else(|e| e.into_inner())
}

/// How long the console lets suspend routines run before it ends the title.
const SUSPEND_DEADLINE: Duration = Duration::from_secs(1);

const ERROR_INVALID_PARAMETER: u32 = 87;

fn register(
    list: &Callbacks,
    routine: Option<Routine>,
    context: *mut c_void,
    registration: *mut usize,
) -> u32 {
    let Some(routine) = routine else {
        return ERROR_INVALID_PARAMETER;
    };
    if registration.is_null() {
        return ERROR_INVALID_PARAMETER;
    }
    static NEXT: AtomicUsize = AtomicUsize::new(1);
    let id = NEXT.fetch_add(1, Ordering::Relaxed);
    routines(list).push((id, routine, context as usize));
    // SAFETY: checked non-null; the title passes room for its registration.
    unsafe { registration.write(id) };
    0
}

pub extern "system" fn RegisterAppStateChangeNotification(
    routine: Option<Routine>,
    context: *mut c_void,
    registration: *mut usize,
) -> u32 {
    register(&ROUTINES, routine, context, registration)
}

pub extern "system" fn UnregisterAppStateChangeNotification(registration: usize) {
    routines(&ROUTINES).retain(|&(id, ..)| id != registration);
}

#[cfg(feature = "chaser")]
pub extern "system" fn RegisterAppConstrainedChangeNotification(
    routine: Option<Routine>,
    context: *mut c_void,
    registration: *mut usize,
) -> u32 {
    register(&CONSTRAINTS, routine, context, registration)
}

#[cfg(feature = "chaser")]
pub extern "system" fn UnregisterAppConstrainedChangeNotification(registration: usize) {
    routines(&CONSTRAINTS).retain(|&(id, ..)| id != registration);
}

// A desktop window close does not constrain the title. The suspend routine
// waits for the title thread to acknowledge that earlier transition.
// Snapshot IDs only. A callback can cancel a later one, including during
// the transition from constrained to suspended. Never call under the lock.
fn notify(list: &Callbacks, ids: Vec<usize>, stage: &str) {
    for id in ids {
        let entry = routines(list).iter().find(|r| r.0 == id).copied();
        let Some((_, routine, context)) = entry else { continue };
        let began = std::time::Instant::now();
        tracing::info!(id, "title: {stage} callback started");
        routine(1, context as *mut c_void);
        tracing::info!(
            id,
            elapsed_ms = began.elapsed().as_millis() as u64,
            "title: {stage} callback finished"
        );
    }
}

fn pending(list: &Callbacks) -> Vec<usize> {
    routines(list).iter().map(|r| r.0).collect()
}

fn suspend_title(constrain: Vec<usize>, suspend: Vec<usize>) {
    notify(&CONSTRAINTS, constrain, "constrain");
    notify(&ROUTINES, suspend, "suspend");
}

#[cfg(feature = "chaser")]
#[test]
fn closing_constrains_before_suspending_and_respects_cancellation() {
    static EVENTS: Mutex<Vec<(u8, usize)>> = Mutex::new(Vec::new());
    static CANCEL: AtomicUsize = AtomicUsize::new(0);
    extern "system" fn record(active: u8, context: *mut c_void) {
        EVENTS.lock().unwrap().push((active, context as usize));
        if context as usize == 2 {
            UnregisterAppStateChangeNotification(CANCEL.load(Ordering::Relaxed));
        }
    }
    let (mut first, mut second, mut third, mut fourth) = (0, 0, 0, 0);
    let ctx = |n: usize| n as *mut c_void;
    assert_eq!(RegisterAppConstrainedChangeNotification(None, ctx(0), &mut second), 87);
    assert_eq!(RegisterAppConstrainedChangeNotification(Some(record), ctx(0), std::ptr::null_mut()), 87);
    assert_eq!(RegisterAppStateChangeNotification(Some(record), ctx(1), &mut first), 0);
    assert_eq!(RegisterAppConstrainedChangeNotification(Some(record), ctx(2), &mut second), 0);
    assert_eq!(RegisterAppStateChangeNotification(Some(record), ctx(3), &mut third), 0);
    assert_eq!(RegisterAppConstrainedChangeNotification(Some(record), ctx(4), &mut fourth), 0);
    CANCEL.store(third, Ordering::Relaxed);
    UnregisterAppConstrainedChangeNotification(fourth);
    suspend_title(pending(&CONSTRAINTS), pending(&ROUTINES));
    UnregisterAppConstrainedChangeNotification(second);
    UnregisterAppStateChangeNotification(first);
    assert_eq!(*EVENTS.lock().unwrap(), [(1, 2), (1, 1)]);
}

/// The window procedure a title window had before ours.
const TITLE_PROC: PCWSTR = w!("larp.wndproc");

pub extern "system" fn CreateWindowExW(
    ex_style: u32,
    class: PCWSTR,
    name: PCWSTR,
    style: u32,
    x: i32,
    y: i32,
    width: i32,
    height: i32,
    parent: HWND,
    menu: HMENU,
    instance: HINSTANCE,
    param: *const c_void,
) -> HWND {
    let (x, y, width, height) = fit(parent, x, y, width, height);
    // SAFETY: the title's own arguments, forwarded (the size fitted).
    let hwnd = unsafe {
        wm::CreateWindowExW(
            ex_style, class, name, style, x, y, width, height, parent, menu, instance, param,
        )
    };
    hook(hwnd);
    hwnd
}

/// See [`CreateWindowExW`].
pub extern "system" fn CreateWindowExA(
    ex_style: u32,
    class: PCSTR,
    name: PCSTR,
    style: u32,
    x: i32,
    y: i32,
    width: i32,
    height: i32,
    parent: HWND,
    menu: HMENU,
    instance: HINSTANCE,
    param: *const c_void,
) -> HWND {
    let (x, y, width, height) = fit(parent, x, y, width, height);
    // SAFETY: the title's own arguments, forwarded (the size fitted).
    let hwnd = unsafe {
        wm::CreateWindowExA(
            ex_style, class, name, style, x, y, width, height, parent, menu, instance, param,
        )
    };
    hook(hwnd);
    hwnd
}

/// A console title sizes its window to its render target (
/// the title: 3840x2160 on a Series X), which can exceed the host's screen.
/// A top-level window larger than the work area is shrunk to fit, keeping
/// its proportions, and centred; what it shows is scaled to it (the swap
/// chain stretches).
fn fit(parent: HWND, x: i32, y: i32, width: i32, height: i32) -> (i32, i32, i32, i32) {
    let mut area = RECT::default();
    // SAFETY: `area` receives the primary monitor's work area.
    let known =
        unsafe { wm::SystemParametersInfoW(wm::SPI_GETWORKAREA, 0, (&raw mut area).cast(), 0) };
    let fitted = fit_into(&area, width, height);
    if !parent.is_null() || known == 0 || fitted == (width, height) {
        return (x, y, width, height);
    }
    tracing::debug!(width, height, to = ?fitted, "title window: fitted to the screen");
    let (w, h) = fitted;
    let left = area.left + (area.right - area.left - w) / 2;
    let top = area.top + (area.bottom - area.top - h) / 2;
    (left, top, w, h)
}

/// `width` x `height` scaled down to fit `area`, or unchanged if it fits
/// (or is `CW_USEDEFAULT`).
fn fit_into(area: &RECT, width: i32, height: i32) -> (i32, i32) {
    let (aw, ah) = (area.right - area.left, area.bottom - area.top);
    if width <= 0 || height <= 0 || aw <= 0 || ah <= 0 || (width <= aw && height <= ah) {
        return (width, height);
    }
    let scale = f64::min(
        f64::from(aw) / f64::from(width),
        f64::from(ah) / f64::from(height),
    );
    (
        (f64::from(width) * scale) as i32,
        (f64::from(height) * scale) as i32,
    )
}

/// Puts our procedure in front of the title's.
fn hook(hwnd: HWND) {
    if hwnd.is_null() {
        return;
    }
    // SAFETY: a window this thread just created. The title's procedure is
    // stored before ours can run.
    unsafe {
        let title = wm::GetWindowLongPtrW(hwnd, wm::GWLP_WNDPROC);
        wm::SetPropW(hwnd, TITLE_PROC, title as *mut c_void);
        wm::SetWindowLongPtrW(hwnd, wm::GWLP_WNDPROC, window_proc as *const () as isize);
    }
}

extern "system" fn window_proc(
    hwnd: HWND,
    message: u32,
    wparam: WPARAM,
    lparam: LPARAM,
) -> LRESULT {
    // CloseMainWindow sends WM_CLOSE directly, bypassing SC_CLOSE. Handle
    // that only on the presentation window. Leave auxiliary windows alone.
    if (message == wm::WM_SYSCOMMAND && wparam & 0xFFF0 == wm::SC_CLOSE as usize)
        || larp_gpu::direct_title_close(hwnd, message)
    {
        end_title("window closed", Box::new(|| {}));
        return 0;
    }
    // Alt or F10 puts a window into menu mode: the system runs a modal menu
    // loop on the thread that owns the window, which is the title's. The
    // title then stops (no frames, no input) until a key ends the loop, and
    // nothing shows it, since the window has no menu bar;
    // the title aborts itself about half a minute later. A console has no window
    // menu. The mouse still opens it from the title bar.
    if message == wm::WM_SYSCOMMAND && wparam & 0xFFF0 == wm::SC_KEYMENU as usize {
        return 0;
    }
    // Alt+Enter is the layer's (a console title has no such key): the
    // window the picture is shown in becomes a borderless one over its
    // monitor, or goes back.
    if larp_gpu::alt_enter(hwnd, message, wparam, lparam) {
        return 0;
    }
    // Mouse and keyboard (`gameinput::mnk`): buttons, the wheel, the cursor.
    if let Some(handled) = larp_gpu::window_input(hwnd, message, wparam, lparam) {
        return handled;
    }
    // SAFETY: the procedure `hook` stored, called the way the system would.
    unsafe {
        let title = wm::GetPropW(hwnd, TITLE_PROC);
        if message == wm::WM_NCDESTROY {
            wm::RemovePropW(hwnd, TITLE_PROC);
        }
        let title = std::mem::transmute::<*mut c_void, wm::WNDPROC>(title);
        wm::CallWindowProcW(title, hwnd, message, wparam, lparam)
    }
}

/// Suspends the title as the console does when it ends it, runs `then`
/// (once), then ends the process. Returns at once; later calls do nothing.
pub(crate) fn end_title(why: &'static str, then: Box<dyn FnOnce() + Send>) {
    static ENDING: AtomicBool = AtomicBool::new(false);
    if ENDING.swap(true, Ordering::SeqCst) {
        return;
    }
    let constrain = pending(&CONSTRAINTS);
    let suspend = pending(&ROUTINES);
    #[cfg(feature = "chaser")]
    super::dsp::conv::report();
    let trace = cfg!(feature = "chaser")
        && why == "window closed"
        && std::env::var("CHASER_TRACE_SUSPEND").as_deref() == Ok("1");
    let deadline = if trace { Duration::from_secs(12) } else { SUSPEND_DEADLINE };
    let start = std::time::Instant::now();
    tracing::info!(
        routines = suspend.len(),
        constraints = constrain.len(),
        limit_ms = deadline.as_millis() as u64,
        "title: suspending ({why})"
    );
    // Whoever comes first (the routines or the deadline) runs `then`; the
    // other waits for it, so the process never ends halfway through.
    let then = std::sync::Arc::new(Mutex::new(Some(then)));
    let finish = move |how: &str| {
        let mut then = then.lock().unwrap_or_else(|e| e.into_inner());
        if let Some(then) = then.take() {
            tracing::info!(elapsed_ms = start.elapsed().as_millis() as u64, "title: ending ({how})");
            then();
        }
        end();
    };
    let late = finish.clone();
    // Not on the calling thread: titles hand the suspend to their window
    // thread and wait for it inside the routine.
    std::thread::spawn(move || {
        larp_tracy::thread_name("larp: title suspend routines");
        super::placement::title_thread();
        suspend_title(constrain, suspend);
        finish("suspended");
    });
    std::thread::spawn(move || {
        std::thread::sleep(deadline.saturating_sub(start.elapsed()));
        late("did not finish suspending in time");
    });
}

/// Set in the environment of a relaunched `larp`: an inherited handle
/// of the process it replaces.
const RELAUNCHED_FROM: &str = "LARP_RELAUNCHED_FROM";

/// Starts `larp` again with `args` (after the title has suspended); the
/// new process waits until this one has ended.
pub(crate) fn relaunch(args: Vec<std::ffi::OsString>) {
    use windows_sys::Win32::Foundation::{DUPLICATE_SAME_ACCESS, DuplicateHandle, HANDLE};
    let mut me: HANDLE = std::ptr::null_mut();
    // SAFETY: an inheritable duplicate of our own process handle.
    let duplicated = unsafe {
        DuplicateHandle(
            GetCurrentProcess(),
            GetCurrentProcess(),
            GetCurrentProcess(),
            &mut me,
            0,
            1,
            DUPLICATE_SAME_ACCESS,
        )
    } != 0;
    let spawned = std::env::current_exe().and_then(|exe| {
        let mut command = std::process::Command::new(exe);
        command.args(&args);
        if duplicated {
            command.env(RELAUNCHED_FROM, (me as usize).to_string());
        }
        command.spawn()
    });
    match spawned {
        Ok(child) => tracing::info!(pid = child.id(), ?args, "relaunch: started"),
        Err(e) => tracing::warn!(%e, "relaunch: failed, the title just ends"),
    }
}

/// In a relaunched `larp`: waits (30 s at most) for the process it
/// replaces to be gone, so the two never share the title's files.
pub fn wait_for_previous() {
    use windows_sys::Win32::Foundation::{CloseHandle, HANDLE};
    use windows_sys::Win32::System::Threading::WaitForSingleObject;
    let Some(handle) = std::env::var(RELAUNCHED_FROM)
        .ok()
        .and_then(|h| h.parse::<usize>().ok())
    else {
        return;
    };
    // SAFETY: removing our own variable before any other thread reads it.
    unsafe { std::env::remove_var(RELAUNCHED_FROM) };
    let handle = handle as HANDLE;
    // SAFETY: the inherited process handle the previous process gave us.
    unsafe {
        WaitForSingleObject(handle, 30_000);
        CloseHandle(handle);
    }
}

fn end() {
    // Release stiff DualSense triggers and stop pad rumble before ending.
    super::gameinput::shutdown();
    // Compiled host pipelines kept for the next run.
    larp_gpu::pipeline::save_pipeline_cache();
    // Take this last. Hold the save gate until process exit so a writer
    // cannot start between checking for an idle store and termination.
    #[cfg(feature = "chaser")]
    let _saves = super::xgamesave::finish_saves();
    // SAFETY: ends this process, as the console ends a suspended title.
    unsafe { TerminateProcess(GetCurrentProcess(), 0) };
}

pub(crate) fn module() -> HleModule {
    HleModule {
        name: "lifecycle",
        dlls: &[
            "api-ms-win-core-psm-appnotify-*",
            "ext-ms-win-rtcore-ntuser-window-*",
        ],
        exports: vec![
            hle_export!(RegisterAppStateChangeNotification),
            hle_export!(UnregisterAppStateChangeNotification),
            #[cfg(feature = "chaser")]
            hle_export!(RegisterAppConstrainedChangeNotification),
            #[cfg(feature = "chaser")]
            hle_export!(UnregisterAppConstrainedChangeNotification),
            hle_export!(CreateWindowExW),
            hle_export!(CreateWindowExA),
        ],
    }
}
