//! Environment-variable feature flags for GPU CPU-overhead optimizations.
//! Every optimization defaults to ON; set `<FLAG>=0` or `<FLAG>=off` to
//! disable it for A/B testing without rebuilding.

use std::sync::OnceLock;

#[cfg(feature = "chaser")]
pub(crate) fn driver_timing() -> bool {
    static ON: OnceLock<bool> = OnceLock::new();
    *ON.get_or_init(|| std::env::var("CHASER_BIND_TIMING").as_deref() == Ok("1"))
}

#[cfg(all(feature = "chaser", not(feature = "diagnostics")))]
pub(crate) fn heap_index() -> bool {
    static ON: OnceLock<bool> = OnceLock::new();
    *ON.get_or_init(|| std::env::var("CHASER_HEAP_INDEX").as_deref() == Ok("1"))
}

#[inline]
pub(crate) fn env_bool(cell: &OnceLock<bool>, var: &str, label: &str) -> bool {
    *cell.get_or_init(|| {
        let on = flag_on(std::env::var_os(var).as_deref());
        tracing::info!(on, "perf: {label} ({var})");
        on
    })
}

/// Whether a flag's value leaves its optimization on: unset, or anything but
/// `0` / `off`. The value is trimmed first: `set LARP_UPLOAD_ARENA_SHARED=0 ` in a
/// `.cmd` keeps the space, and the switch must still turn the path off.
fn flag_on(value: Option<&std::ffi::OsStr>) -> bool {
    value
        .and_then(|v| v.to_str())
        .map(str::trim)
        .is_none_or(|v| v != "0" && !v.eq_ignore_ascii_case("off"))
}

/// Texture events' upload arenas (`crate::texevents`): one thread makes the
/// next arena while the others wait for it, arenas made and not needed are
/// kept as spares, and the next is made in the background while the current
/// one is in use (`LARP_UPLOAD_ARENA_SHARED`, default on). Off: every
/// thread short of room makes an arena of its own and all but one are let go.
#[inline]
pub(crate) fn upload_arena_shared() -> bool {
    static ON: OnceLock<bool> = OnceLock::new();
    env_bool(&ON, "LARP_UPLOAD_ARENA_SHARED", "shared texture upload arenas")
}

/// Heaps of placed buffers (`crate::heaps`): one thread at a time makes a
/// heap of a kind and the others short of room wait for it; upload heaps are
/// made ahead in the background when their room runs low
/// (`LARP_HEAP_GROW_ONE`, default on).
#[inline]
pub(crate) fn heap_grow_one() -> bool {
    static ON: OnceLock<bool> = OnceLock::new();
    env_bool(
        &ON,
        "LARP_HEAP_GROW_ONE",
        "one heap creation per kind at a time, upload heaps ahead",
    )
}

/// Read-only title textures committed not resident and made resident by the
/// paging queue, the host queues waiting for it (`crate::residency`,
/// `LARP_ASYNC_RESIDENT`, default on).
#[inline]
pub(crate) fn async_resident() -> bool {
    static ON: OnceLock<bool> = OnceLock::new();
    env_bool(&ON, "LARP_ASYNC_RESIDENT", "asynchronous residency of new read-only textures")
}

/// Refill spares in the background once a quarter of the arena is used.
#[inline]
pub(crate) fn upload_arena_ahead() -> bool {
    static ON: OnceLock<bool> = OnceLock::new();
    env_bool(&ON, "LARP_UPLOAD_ARENA_AHEAD", "background texture upload arena refill")
}

/// Retain bounded upload capacity across bursts, subject to memory pressure.
#[inline]
pub(crate) fn upload_heap_retain() -> bool {
    static ON: OnceLock<bool> = OnceLock::new();
    env_bool(&ON, "LARP_UPLOAD_HEAP_RETAIN", "bounded upload heap reserve")
}

#[cfg(test)]
mod tests {
    use super::flag_on;
    use std::ffi::OsStr;

    #[test]
    fn unset_or_other_values_leave_the_optimization_on() {
        assert!(flag_on(None));
        assert!(flag_on(Some(OsStr::new("1"))));
        assert!(flag_on(Some(OsStr::new("on"))));
        assert!(flag_on(Some(OsStr::new(""))));
    }

    #[test]
    fn zero_or_off_turn_it_off_even_with_spaces() {
        for v in ["0", "off", "OFF", "Off", "0 ", " 0", "off ", "\t0\r\n"] {
            assert!(!flag_on(Some(OsStr::new(v))), "{v:?} should turn the flag off");
        }
    }
}

pub(crate) fn default_on_flag(asked: Option<&str>) -> bool {
    !asked.map(str::trim).is_some_and(|v| {
        v == "0"
            || v.eq_ignore_ascii_case("off")
            || v.eq_ignore_ascii_case("false")
            || v.eq_ignore_ascii_case("no")
    })
}

pub(crate) fn env_default_on(var: &str, label: &str) -> bool {
    let on = default_on_flag(std::env::var(var).ok().as_deref());
    tracing::info!(on, "perf: {label} ({var})");
    on
}

#[cfg(test)]
pub(crate) fn check_default_on<const N: usize>(test: &str, names: [&str; N], read: impl FnOnce() -> [bool; N]) {
    for name in names {
        for value in [None, Some("0"), Some("off"), Some("false"), Some("no"), Some(" OFF ")] {
            if !run_isolated_with(test, |cmd| {
                for key in names {
                    cmd.env_remove(key);
                }
                if let Some(value) = value {
                    cmd.env(name, value);
                }
            }) {
                // In the child every switch is either unset or explicitly off.
                assert_eq!(read(), names.map(|key| std::env::var_os(key).is_none()), "{names:?}");
                return;
            }
        }
    }
}

#[cfg(test)]
pub(crate) fn run_isolated_with(test: &str, configure: impl FnOnce(&mut std::process::Command)) -> bool {
    const CHILD: &str = "TEST_LARP_STAGE_ISOLATED";
    if std::env::var_os(CHILD).is_none() {
        use std::io::Read;
        use std::process::{Command, Stdio};
        use std::time::{Duration, Instant};

        fn drain_pipe<R: Read + Send + 'static>(mut pipe: R) -> std::thread::JoinHandle<Vec<u8>> {
            std::thread::spawn(move || {
                let mut out = Vec::new();
                let _ = pipe.read_to_end(&mut out);
                out
            })
        }

        let mut cmd = Command::new(std::env::current_exe().unwrap());
        configure(&mut cmd);
        let mut child = cmd
            .args(["--exact", test])
            .env(CHILD, "1")
            .env("LARP_ENTRY_BUSY_DIRECT", "1")
            .stdout(Stdio::piped())
            .stderr(Stdio::piped())
            .spawn()
            .expect("isolated GPU test subprocess started");
        let read_stdout = drain_pipe(child.stdout.take().expect("piped child stdout"));
        let read_stderr = drain_pipe(child.stderr.take().expect("piped child stderr"));
        let timeout = Duration::from_secs(20);
        let deadline = Instant::now() + timeout;
        let status = loop {
            match child.try_wait() {
                Ok(Some(status)) => break Ok(Some(status)),
                Ok(None) if Instant::now() >= deadline => {
                    let _ = child.kill();
                    let _ = child.wait();
                    break Ok(None);
                }
                Ok(None) => std::thread::sleep(Duration::from_millis(25)),
                Err(err) => {
                    let _ = child.kill();
                    let _ = child.wait();
                    break Err(err);
                }
            }
        };
        let stdout_bytes = read_stdout.join().unwrap_or_default();
        let stderr_bytes = read_stderr.join().unwrap_or_default();
        let stdout = String::from_utf8_lossy(&stdout_bytes);
        let stderr = String::from_utf8_lossy(&stderr_bytes);
        match status {
            Ok(Some(status)) => assert!(
                status.success() && (stdout.contains("1 passed;") || stderr.contains("1 passed;")),
                "isolated GPU test subprocess failed ({status})\nstdout:\n{stdout}\nstderr:\n{stderr}"
            ),
            Ok(None) => panic!(
                "isolated GPU test subprocess timed out after {}s\nstdout:\n{stdout}\nstderr:\n{stderr}",
                timeout.as_secs()
            ),
            Err(err) => panic!(
                "waiting on isolated GPU test subprocess failed: {err}\nstdout:\n{stdout}\nstderr:\n{stderr}"
            ),
        }
        return true;
    }
    false
}
