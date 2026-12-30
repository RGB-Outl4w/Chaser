//! Native mods: every `.dll` and `.asi` in the `mods` folder beside
//! `vodka.exe` (and in `LARP_MODS_DIR`, when set) is loaded before the title
//! starts. Ported from LarpCity's `apps/larp/src/mods.rs` (the `mods\`
//! loader; its MFG Unlocker, `winmm.dll` and host-name parts are not part of
//! this port). `LARP_NO_MODS=1` turns it off.
//!
//! `LARP_ULTRAWIDE=1` (the launcher's Ultrawide toggle) starts the built-in
//! VI-Ultrawide by outcome (github.com/outcome/VI-Ultrawide, crate
//! `larp-ultrawide`), its options in `ultrawide\uw-options.ini`. A 16:10
//! Resolution (`LARP_RESOLUTION=2560x1600`, ...), which the title's own
//! mode list lacks, starts its resolution, aspect and UI patches alone, at
//! that size.
//!
//! The `.asi` files beside a plugin host ([`ASI_HOSTS`], ViceHook) are left
//! to that host, which loads them itself once it has loaded; if it fails to
//! load, they are loaded here as without it.

use std::collections::HashSet;
use std::path::{Path, PathBuf};

/// Plugin hosts that load the `.asi` files beside them themselves.
const ASI_HOSTS: &[&str] = &["vicehook.dll"];

/// What happened to one mod file in [`load_folders`].
#[derive(Debug, PartialEq, Eq)]
enum ModEvent {
    /// Loaded.
    Loaded(PathBuf),
    /// `LoadLibraryW` failed with this Windows error.
    Failed(PathBuf, u32),
    /// An `.asi` beside a plugin host that loaded: the host loads it. Loaded
    /// here as well, it would run twice, or fail with error 126 when it sorts
    /// before the host DLL it imports.
    LeftToHost { asi: PathBuf, host: PathBuf },
}

#[cfg(windows)]
fn load_library(path: &Path) -> Result<(), u32> {
    use std::os::windows::ffi::OsStrExt;
    #[link(name = "kernel32")]
    unsafe extern "system" {
        fn LoadLibraryW(name: *const u16) -> *mut std::ffi::c_void;
        fn GetLastError() -> u32;
    }
    let wide: Vec<u16> = path.as_os_str().encode_wide().chain(std::iter::once(0)).collect();
    // SAFETY: a NUL-terminated UTF-16 path; the module stays loaded for the process.
    let handle = unsafe { LoadLibraryW(wide.as_ptr()) };
    if handle.is_null() {
        // SAFETY: plain query of this thread's last error.
        Err(unsafe { GetLastError() })
    } else {
        Ok(())
    }
}

#[cfg(not(windows))]
fn load_library(_path: &Path) -> Result<(), u32> {
    Err(0)
}

/// An explicit launcher selection with the other generators off. Keep the
/// general mod loader disabled. No DLL search in the game or its parent.
#[cfg(feature = "chaser-portable")]
pub fn start_optiscaler() -> anyhow::Result<Option<Vec<std::fs::File>>> {
    use anyhow::ensure;
    use std::env::{current_exe, var};

    if var("CHASER_OPTISCALER").as_deref() != Ok("1") {
        return Ok(None);
    }
    let enabled = |key: &str, value: &str| var(key).as_deref() == Ok(value);
    ensure!(
        enabled("CHASER_PORTABLE", "1")
            && enabled("LARP_NO_MODS", "1")
            && enabled("LARP_FRAME_GENERATION", "0")
            && enabled("LARP_XESS_FG", "0")
            && enabled("LARP_FRAME_WARP", "off")
            && enabled("LARP_UPSCALER", "dlss"),
        "OptiScaler: conflicting presentation settings"
    );
    let exe = current_exe()?;
    let root = exe.parent().and_then(Path::parent).ok_or_else(|| anyhow::anyhow!("no portable root"))?;
    let user = root.join("User");
    let directory = user.join("OptiScaler");
    let fsr = user.join("FSR");
    let dll = directory.join("OptiScaler.dll");
    // Match the exact v0.9.5 binary and our restricted settings, including
    // when the host is invoked outside the launcher.
    let config = include_str!("../../../chaser-launcher/OptiScaler.ini").replace("\r\n", "\n");
    // Upstream also tries to save XeFG flags while using FSR. Keep our
    // launcher-managed configuration read-only for this run, not on disk.
    let mut options = std::fs::OpenOptions::new();
    #[cfg(windows)]
    {
        use std::os::windows::fs::OpenOptionsExt;
        options.share_mode(1); // FILE_SHARE_READ
    }
    let file = options.read(true).open(directory.join("OptiScaler.ini"))?;
    let mut bytes = Vec::new();
    use std::io::Read;
    (&file).take(config.len() as u64 + 1).read_to_end(&mut bytes)?;
    ensure!(bytes == config.as_bytes(), "OptiScaler: unverified configuration");
    // The plugin searches both directories for optional providers. Recheck
    // pins in the child and keep read handles through presentation, even for
    // providers loaded lazily. Stream reads to avoid a second DLL-sized copy.
    ensure!(
        std::fs::read_dir(&directory)?.count() == 2 && std::fs::read_dir(&fsr)?.count() == 3,
        "OptiScaler: unexpected files"
    );
    let mut files = vec![file];
    for (path, pin) in [
        (dll.clone(), "c5e2bc3467a7f4bf7ca17a5b974c39852503d5bb9c9cd75b57beb451e128a36e"),
        (
            fsr.join("amd_fidelityfx_loader_dx12.dll"),
            "caad22187ba608284ec912135202ae15506be944ad2e3c1689ad944631c417c7",
        ),
        (
            fsr.join("amd_fidelityfx_upscaler_dx12.dll"),
            "e4e6c7b867b8f8767ebf710fd97187d21432542458ca55e816b7b2803fe97834",
        ),
        (
            fsr.join("amd_fidelityfx_framegeneration_dx12.dll"),
            "b396b2a6655e810516ba9bb2f18ede931cbcd1271b789e92d9887cfe759c4ae9",
        ),
    ] {
        let handle = options.open(path)?;
        let mut hash = blake3::Hasher::new();
        hash.update_reader(&handle)?;
        ensure!(hash.finalize().to_hex().as_str() == pin, "OptiScaler: unverified runtime");
        files.push(handle);
    }
    load_library(&dll).map_err(|code| anyhow::anyhow!("OptiScaler: load failed ({code})"))?;
    tracing::info!("Chaser OptiScaler 0.9.5 loaded");
    Ok(Some(files))
}

fn has_ext(path: &Path, ext: &str) -> bool {
    path.extension().is_some_and(|e| e.eq_ignore_ascii_case(ext))
}

fn file_stem(path: &Path) -> String {
    path.file_stem().map(|n| n.to_string_lossy().into_owned()).unwrap_or_default()
}

/// Loads the mods of `folders` (each one's `.dll` and `.asi` files, the
/// folders in search order) with `load`, by file name within a folder, a file
/// name already seen in an earlier folder skipped, and tells `event` what
/// happened to each. In a folder with a plugin host, the `.asi` files wait
/// for the host's result: left to the host once it has loaded, else loaded
/// after it, as without a host.
fn load_folders(folders: Vec<Vec<PathBuf>>, mut load: impl FnMut(&Path) -> Result<(), u32>, mut event: impl FnMut(ModEvent)) {
    let lower = |p: &Path| p.file_name().map(|n| n.to_string_lossy().to_ascii_lowercase());
    let mut seen: HashSet<String> = HashSet::new();
    let mut load_one = |path: PathBuf, event: &mut dyn FnMut(ModEvent)| -> bool {
        match load(&path) {
            Ok(()) => {
                event(ModEvent::Loaded(path));
                true
            }
            Err(code) => {
                event(ModEvent::Failed(path, code));
                false
            }
        }
    };
    for mut files in folders {
        files.sort();
        let host = files
            .iter()
            .find(|p| lower(p).is_some_and(|n| ASI_HOSTS.contains(&n.as_str()) && !seen.contains(&n)))
            .cloned();
        let mut waiting: Vec<PathBuf> = Vec::new();
        let mut host_loaded = false;
        for path in files {
            let Some(name) = lower(&path) else { continue };
            if !seen.insert(name) {
                continue;
            }
            if host.is_some() && has_ext(&path, "asi") {
                waiting.push(path);
            } else if host.as_ref() == Some(&path) {
                host_loaded = load_one(path, &mut event);
            } else {
                load_one(path, &mut event);
            }
        }
        for asi in waiting {
            match &host {
                Some(host) if host_loaded => event(ModEvent::LeftToHost { asi, host: host.clone() }),
                _ => {
                    load_one(asi, &mut event);
                }
            }
        }
    }
}

/// The folders mods are read from, in order: `LARP_MODS_DIR` when set, then
/// `mods` beside the executable.
fn mod_dirs() -> Vec<PathBuf> {
    let mut dirs = Vec::new();
    if let Some(dir) = std::env::var_os("LARP_MODS_DIR").filter(|v| !v.is_empty()) {
        dirs.push(PathBuf::from(dir));
    }
    if let Some(dir) = std::env::current_exe().ok().and_then(|exe| exe.parent().map(|d| d.join("mods"))) {
        if !dirs.contains(&dir) {
            dirs.push(dir);
        }
    }
    dirs
}

/// Starts the built-in VI-Ultrawide ([`larp_ultrawide`]) when
/// `LARP_ULTRAWIDE=1`, its options in `ultrawide\uw-options.ini` beside the
/// executable; or, for a Resolution the title does not list
/// ([`unlisted_resolution`], 16:10), only its resolution, aspect and UI
/// patches at that size, whatever the toggle says: the ini is not used
/// then, and the back-buffer block, heaps and page pool stay this layer's
/// (`hooks` capacities and `backbuffer_budget`, sized from that output).
/// `game_dir` is the title's folder (its version check).
pub fn start_ultrawide(game_dir: Option<&Path>) {
    let toggled = std::env::var("LARP_ULTRAWIDE").is_ok_and(|v| v.trim() == "1");
    let custom = unlisted_resolution();
    if !toggled && custom.is_none() {
        return;
    }
    let Some(dir) = std::env::current_exe().ok().and_then(|exe| exe.parent().map(|d| d.join("ultrawide"))) else {
        return;
    };
    let started = larp_ultrawide::start_at(dir, game_dir.map(Path::to_path_buf), custom);
    if started.patching && started.res.is_some() {
        // Asked at the title's first settings apply: whether the patches went
        // in, which the output size and the back-buffer budget follow.
        larp_hle::settings::any_size_patches(larp_ultrawide::settle);
    }
    let res = started.res.map_or("the title's own".to_string(), |(w, h)| format!("{w}x{h}"));
    tracing::info!(res = %res, patching = started.patching, toggled, hosted = custom.is_some(), "ultrawide on");
    match custom {
        Some(_) if toggled => eprintln!(
            "Resolution {res} is not one the title lists: its any-resolution patches (VI-Ultrawide by outcome) are on at that size; uw-options.ini is not used with a 16:10 Resolution."
        ),
        Some(_) => eprintln!(
            "Resolution {res} is not one the title lists: its any-resolution patches (VI-Ultrawide by outcome) are on at that size."
        ),
        None => eprintln!(
            "Ultrawide on (VI-Ultrawide by outcome): {res} resolution; options in {}.",
            started.ini.display()
        ),
    }
}

/// The Resolution option's size (`LARP_RESOLUTION`) when the title's own
/// mode list does not have it (the 16:10 sizes): those need
/// [`larp_ultrawide`]'s any-resolution patches, which this then starts
/// with that size whatever the Ultrawide toggle says.
fn unlisted_resolution() -> Option<(u32, u32)> {
    let text = std::env::var("LARP_RESOLUTION").ok()?;
    let (w, h) = larp_game::settings::output_choice(&text)?;
    (!larp_game::settings::title_lists(w, h)).then_some((w, h))
}

// Chaser passes the exact names confirmed in the launcher. Never merge this
// list with folders beside the executable, even when a selection is invalid.
fn selected(dir: &Path, names: &str) -> Option<Vec<PathBuf>> {
    if !dir.is_absolute() || names.is_empty() {
        return None;
    }
    let id = |s: &str| s.len() == 32 && s.bytes().all(|c| c.is_ascii_hexdigit());
    names.split('|').map(|name| {
        // Only accept the launcher's exact revision layout or a loose basename.
        // Never allow an arbitrary relative path (including parent components).
        let parts: Vec<_> = name.split('\\').collect();
        let file = match parts.as_slice() {
            [leaf] => *leaf,
            ["Packages", package, revision, leaf] if id(package) && id(revision) => *leaf,
            _ => return None,
        };
        let path = Path::new(file);
        if file.contains(['/', ':']) || !(has_ext(path, "dll") || has_ext(path, "asi")) {
            return None;
        }
        Some(dir.join(name))
    }).collect()
}

fn folders() -> Vec<Vec<PathBuf>> {
    if let Some(selection) = std::env::var_os("CHASER_MOD_FILES") {
        return std::env::var_os("LARP_MODS_DIR")
            .and_then(|dir| selected(Path::new(&dir), selection.to_str()?))
            .map(|files| {
                // A plugin host only owns ASIs beside it, never another package's.
                let mut groups: Vec<Vec<PathBuf>> = Vec::new();
                for file in files {
                    if let Some(group) = groups.iter_mut().find(|g| g[0].parent() == file.parent()) {
                        group.push(file);
                    } else {
                        groups.push(vec![file]);
                    }
                }
                groups
            })
            .unwrap_or_default();
    }
    mod_dirs()
        .iter()
        .filter_map(|dir| std::fs::read_dir(dir).ok())
        .map(|entries| {
            entries
                .flatten()
                .map(|e| e.path())
                .filter(|p| p.is_file() && (has_ext(p, "dll") || has_ext(p, "asi")))
                .collect()
        })
        .collect()
}

/// Loads the `.dll` and `.asi` mods ([`mod_dirs`], [`load_folders`]), unless
/// `LARP_NO_MODS=1`.
pub fn load_mods() {
    if std::env::var("LARP_NO_MODS").is_ok_and(|v| v.trim() == "1") {
        tracing::info!("mods: off (LARP_NO_MODS=1)");
        return;
    }
    let folders = folders();
    load_folders(folders, load_library, |event| match event {
        ModEvent::Loaded(dll) => {
            let name = file_stem(&dll);
            tracing::info!(mod_name = %name, path = %dll.display(), "mod loaded");
            eprintln!("Mod {name} loaded ({}).", dll.display());
        }
        ModEvent::Failed(dll, code) => {
            let name = file_stem(&dll);
            tracing::warn!(mod_name = %name, path = %dll.display(), error = code, "mod failed to load");
            eprintln!("Mod {name} did not load (Windows error {code}): running without it.");
        }
        ModEvent::LeftToHost { asi, host } => {
            let name = file_stem(&asi);
            let host_file = host.file_name().unwrap_or_default().to_string_lossy();
            tracing::info!(mod_name = %name, path = %asi.display(), host = %host.display(), "mod left to its plugin host");
            eprintln!("Mod {name}: left to {host_file}, which loads the .asi files beside it.");
        }
    });
}

#[cfg(test)]
mod tests {
    use super::{ModEvent, load_folders};
    use std::path::PathBuf;

    fn run(folders: Vec<Vec<&str>>, fail: &[&str]) -> Vec<ModEvent> {
        let folders = folders.into_iter().map(|f| f.into_iter().map(PathBuf::from).collect()).collect();
        let mut events = Vec::new();
        load_folders(
            folders,
            |p| if fail.iter().any(|f| p.ends_with(f)) { Err(126) } else { Ok(()) },
            |e| events.push(e),
        );
        events
    }

    // A separate test process owns its environment and loaded modules.
    #[cfg(windows)]
    #[test]
    fn managed_native_smoke() {
        use std::process::Command;
        if std::env::var_os("CHASER_TEST_MOD_CHILD").is_some() {
            #[link(name = "kernel32")]
            unsafe extern "system" {
                fn GetModuleHandleW(name: *const u16) -> *mut std::ffi::c_void;
            }
            let loaded = |name: &str| {
                let wide: Vec<_> = name.encode_utf16().chain(std::iter::once(0)).collect();
                // SAFETY: wide is NUL terminated and alive for this call.
                !unsafe { GetModuleHandleW(wide.as_ptr()) }.is_null()
            };
            super::load_mods();
            let enabled = std::env::var("LARP_NO_MODS").unwrap() == "0";
            assert_eq!(loaded("ChaserTestOne.dll"), enabled);
            assert_eq!(loaded("ChaserTestTwo.asi"), enabled);
            assert!(!loaded("ChaserTestOther.dll"));
            return;
        }
        let root = std::env::temp_dir().join(format!("chaser-test-plugins-{}", std::process::id()));
        std::fs::create_dir(&root).unwrap();
        let source = root.join("fixture.rs");
        std::fs::write(&source, "#[no_mangle] pub extern \"C\" fn fixture() {}").unwrap();
        let dll = root.join("ChaserTestOne.dll");
        assert!(Command::new("rustc").current_dir(&root).args(["--crate-type=cdylib", "fixture.rs", "-o"])
            .arg(&dll).status().unwrap().success());
        let package = r"Packages\0123456789abcdef0123456789abcdef\0123456789abcdef0123456789abcdef";
        std::fs::create_dir_all(root.join(package)).unwrap();
        std::fs::copy(&dll, root.join(package).join("ChaserTestTwo.asi")).unwrap();
        std::fs::copy(&dll, root.join(package).join("ChaserTestOther.dll")).unwrap();
        for off in ["1", "0"] {
            assert!(Command::new(std::env::current_exe().unwrap())
                .args(["--exact", "mods::tests::managed_native_smoke", "--nocapture"])
                .env("CHASER_TEST_MOD_CHILD", "1")
                .env("LARP_NO_MODS", off)
                .env("LARP_MODS_DIR", &root)
                .env("CHASER_MOD_FILES", format!(r"ChaserTestOne.dll|{package}\ChaserTestTwo.asi"))
                .status().unwrap().success());
        }
        std::fs::remove_dir_all(&root).unwrap();
    }

    #[test]
    fn managed_selection_is_exclusive_and_rejects_paths() {
        let dir = std::env::temp_dir();
        assert_eq!(super::selected(&dir, "A.DLL|B.asi").unwrap(), [dir.join("A.DLL"), dir.join("B.asi")]);
        let id = "a".repeat(32);
        let prefix = format!(r"Packages\{id}\{id}");
        let ok = format!(r"{prefix}\Menu.asi");
        assert_eq!(super::selected(&dir, &ok).unwrap(), [dir.join(&ok)]);
        for bad in [format!(r"Packages\..\{id}\a.dll"), format!(r"{prefix}\..\a.dll"),
                    format!(r"{prefix}\C:a.dll"), format!(r"{prefix}\../outside.dll")] {
            assert!(super::selected(&dir, &bad).is_none());
        }
        for bad in ["", "../a.dll", r"..\a.dll", "C:a.dll", "a.dll|", "a.txt", "a.dll:stream.dll"] {
            assert!(super::selected(&dir, bad).is_none());
        }
    }

    #[test]
    fn loads_dlls_and_asis_and_skips_duplicate_names() {
        let events = run(vec![vec!["a/menu.dll", "a/trainer.asi"], vec!["b/MENU.dll", "b/other.dll"]], &[]);
        assert_eq!(
            events,
            vec![
                ModEvent::Loaded("a/menu.dll".into()),
                ModEvent::Loaded("a/trainer.asi".into()),
                ModEvent::Loaded("b/other.dll".into()),
            ]
        );
    }

    #[test]
    fn asis_beside_vicehook_are_left_to_it_unless_it_fails() {
        let events = run(vec![vec!["m/x.asi", "m/ViceHook.dll"]], &[]);
        assert_eq!(
            events,
            vec![
                ModEvent::Loaded("m/ViceHook.dll".into()),
                ModEvent::LeftToHost { asi: "m/x.asi".into(), host: "m/ViceHook.dll".into() },
            ]
        );
        let events = run(vec![vec!["m/x.asi", "m/ViceHook.dll"]], &["ViceHook.dll"]);
        assert_eq!(
            events,
            vec![ModEvent::Failed("m/ViceHook.dll".into(), 126), ModEvent::Loaded("m/x.asi".into())]
        );
    }
}
