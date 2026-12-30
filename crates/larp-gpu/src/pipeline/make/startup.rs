//! Chaser's bounded, per-profile warm-up before the title's main thread.
use super::*;
use crate::pipeline::{blobs, created};
use std::fs;

const FILE: &str = "chaser-startup.txt";
const MAX_KEYS: usize = 3072;
const MAX_MASKS: usize = 512;
const BUDGET: Duration = Duration::from_secs(5);
const CRITICAL_BUDGET: Duration = Duration::from_secs(10);
pub(in crate::pipeline) const MAX_SLOW: usize = 192;
const MAX_PREDICTED: usize = 8;

static KEYS: OnceLock<Mutex<HashSet<String>>> = OnceLock::new();
static DIRTY: AtomicBool = AtomicBool::new(false);

// Called only on winning the first request for a pipeline. The disk writer
// saves the set off the render thread, and only if a new key was learned.
pub(crate) fn remember(key: &str) {
    if let Some(keys) = KEYS.get() {
        let mut keys = keys.lock().unwrap_or_else(|e| e.into_inner());
        if keys.len() < MAX_KEYS && keys.insert(key.to_owned()) {
            DIRTY.store(true, Ordering::Release);
        }
    }
}

pub(crate) fn dirty() -> bool {
    DIRTY.load(Ordering::Acquire)
}

pub(crate) fn save() {
    let (Some(dir), Some(keys)) = (blobs::dir(), KEYS.get()) else {
        return;
    };
    if !DIRTY.swap(false, Ordering::AcqRel) {
        return;
    }
    let mut keys: Vec<_> = keys
        .lock()
        .unwrap_or_else(|e| e.into_inner())
        .iter()
        .cloned()
        .collect();
    keys.sort_unstable();
    let tmp = dir.join(format!("{FILE}.{}.tmp", std::process::id()));
    if let Err(error) =
        fs::write(&tmp, keys.join("\n") + "\n").and_then(|_| fs::rename(&tmp, dir.join(FILE)))
    {
        DIRTY.store(true, Ordering::Release);
        tracing::warn!(%error, "Chaser could not save startup keys");
    }
}

fn keys(text: &str, limit: usize) -> HashSet<String> {
    text.split_whitespace()
        .filter(|s| s.len() == 32 && s.bytes().all(|b| b.is_ascii_hexdigit()))
        .map(str::to_ascii_lowercase)
        .take(limit)
        .collect()
}

pub(super) const RESERVE: u64 = 4 * COMMIT_LOW_BYTES;

pub(super) fn room(memory: Option<(u64, u64)>) -> bool {
    memory.is_some_and(|(commit, ram)| commit.min(ram) >= RESERVE)
}

// Before the title starts, bound the number of submitted jobs instead of
// changing the worker pool that will later serve actual draws.
fn queue_limit(memory: Option<(u64, u64)>, load: u64) -> usize {
    let Some((commit, ram)) = memory.filter(|_| room(memory)) else {
        return 0;
    };
    if commit.min(ram) < 5 * COMMIT_LOW_BYTES || load >= 90 {
        2
    } else if commit.min(ram) < 6 * COMMIT_LOW_BYTES || load >= 80 {
        4
    } else {
        96
    }
}

#[cfg(windows)]
fn cpu_times() -> Option<(u64, u64)> {
    use windows_sys::Win32::Foundation::FILETIME;
    use windows_sys::Win32::System::Threading::GetSystemTimes;
    let ticks = |f: FILETIME| (u64::from(f.dwHighDateTime) << 32) | u64::from(f.dwLowDateTime);
    let zero = FILETIME {
        dwLowDateTime: 0,
        dwHighDateTime: 0,
    };
    let (mut idle, mut kernel, mut user) = (zero, zero, zero);
    // SAFETY: all three FILETIME outputs are writable for this call.
    let ok = unsafe { GetSystemTimes(&mut idle, &mut kernel, &mut user) };
    (ok != 0).then(|| (ticks(idle), ticks(kernel) + ticks(user)))
}

#[cfg(not(windows))]
fn cpu_times() -> Option<(u64, u64)> {
    None
}

fn cpu_load(previous: Option<(u64, u64)>, now: Option<(u64, u64)>) -> Option<u64> {
    let ((idle, total), (next_idle, next_total)) = previous.zip(now)?;
    let elapsed = next_total.checked_sub(total)?;
    let busy = elapsed.checked_sub(next_idle.checked_sub(idle)?)?;
    busy.saturating_mul(100).checked_div(elapsed)
}

fn deadline(done: usize, critical: usize, prime: bool) -> Duration {
    if done < critical {
        CRITICAL_BUDGET
    } else if prime {
        // A full warm list binds in ~120 ms on the 5060. Leave headroom
        // for the driver even when normal compilation runs out of time.
        BUDGET.saturating_sub(Duration::from_millis(250))
    } else {
        BUDGET
    }
}

fn ranked_keys(text: &str, limit: usize) -> HashMap<String, usize> {
    let mut ranked = HashMap::new();
    for key in text.split_whitespace().take(limit) {
        if key.len() == 32 && key.bytes().all(|c| c.is_ascii_hexdigit()) {
            let rank = ranked.len();
            ranked.entry(key.to_ascii_lowercase()).or_insert(rank);
        }
    }
    ranked
}

fn progress(stage: &str, done: usize, total: usize) {
    tracing::info!(stage, done, total, "Chaser startup");
}

/// Run before spawn_main, after settings, shader replacements and device
/// options are installed. Use the same host, shared pipelines and cache as play.
pub fn warm_start() {
    if std::env::var("CHASER_STARTUP").as_deref() != Ok("1") {
        return;
    }
    let began = Instant::now();
    if let Some(dir) = blobs::dir()
        && lazy_pipelines()
        && wait_all_graphics()
        && HEARTBEAT.load(Ordering::Relaxed) != 0
    {
        let hot = previous_keys(dir);
        let _ = KEYS.set(Mutex::new(hot.clone()));
        if room(avail_memory_headroom()) {
            warm(hot, began);
        } else {
            tracing::warn!("Chaser skipped startup warm-up for low memory");
        }
    }
    tracing::info!(
        ms = began.elapsed().as_millis() as u64,
        "Chaser startup finished"
    );
}

// A key count only bounds work after parsing. Also bound the bytes read
// from a damaged cache, including a file growing while we read it.
pub(super) fn read_list(input: impl std::io::Read, limit: u64) -> std::io::Result<String> {
    use std::io::{Error, ErrorKind, Read};
    let mut text = String::new();
    input.take(limit + 1).read_to_string(&mut text)?;
    if text.len() as u64 > limit {
        return Err(Error::new(ErrorKind::InvalidData, "oversized pipeline list"));
    }
    Ok(text)
}

pub(super) fn previous_keys(dir: &std::path::Path) -> HashSet<String> {
    let text = fs::File::open(dir.join(FILE)).and_then(|f| read_list(f, 128 * 1024));
    keys(&text.unwrap_or_default(), MAX_KEYS)
}

// The mask list stores base keys. Stalls are recorded under the derived
// variant key. Resolve that distinction before applying the mask cap.
fn ranked_masks(
    bases: HashSet<String>,
    slow: &HashMap<String, usize>,
) -> HashMap<String, Option<usize>> {
    let mut ranked: Vec<_> = bases
        .into_iter()
        .map(|base| {
            let rank = slow.get(&quad_key(&base)).copied();
            (base, rank)
        })
        .collect();
    if ranked.len() > MAX_MASKS {
        ranked.sort_unstable_by_key(|(_, rank)| rank.unwrap_or(usize::MAX));
    }
    ranked.into_iter().take(MAX_MASKS).collect()
}

fn bind_budget(elapsed: Duration, memory: Option<(u64, u64)>) -> Duration {
    if !memory.is_some_and(|(commit, ram)| commit.min(ram) >= 5 * COMMIT_LOW_BYTES) {
        return Duration::ZERO;
    }
    BUDGET
        .saturating_sub(elapsed)
        .min(Duration::from_millis(750))
}

// Some drivers defer work until the first bind. Record once on a private
// direct list. Never execute it or change the title's state or fences.
fn prime_binds(batch: &[Arc<Pending>], began: Instant) -> windows::core::Result<()> {
    use windows::Win32::Graphics::Direct3D12::{
        D3D12_COMMAND_LIST_TYPE_DIRECT, ID3D12CommandAllocator, ID3D12GraphicsCommandList,
    };
    let budget = bind_budget(began.elapsed(), avail_memory_headroom());
    if budget.is_zero() || batch.is_empty() {
        return Ok(());
    }
    let Some(host) = crate::host::host() else {
        return Ok(());
    };
    let start = Instant::now();
    let mut bound = 0usize;
    let mut longest_us = 0u64;
    // SAFETY: private allocator and open list from the same device as the
    // retained PSOs. All objects stay alive until the list is closed and dropped.
    unsafe {
        let kind = D3D12_COMMAND_LIST_TYPE_DIRECT;
        let allocator: ID3D12CommandAllocator = host.device.CreateCommandAllocator(kind)?;
        let list: ID3D12GraphicsCommandList =
            host.device.CreateCommandList(0, kind, &allocator, None)?;
        for p in batch {
            let Some(Some(made)) = p.made.get() else {
                continue;
            };
            if start.elapsed() >= budget || (bound % 64 == 0 && !room(avail_memory_headroom())) {
                break;
            }
            let before = Instant::now();
            list.SetPipelineState(&made.pso);
            longest_us = longest_us.max(before.elapsed().as_micros() as u64);
            bound += 1;
        }
        list.Close()?;
    }
    tracing::info!(
        bound,
        longest_us,
        elapsed_us = start.elapsed().as_micros() as u64,
        "Chaser startup binds"
    );
    Ok(())
}

fn prepare_renderer(began: Instant) -> Option<std::thread::JoinHandle<()>> {
    let on = |key| std::env::var(key).as_deref() == Ok("1");
    let scratch = on("CHASER_PRIME_SCRATCH");
    let buffers = on("CHASER_PRIME_BUFFERS");
    let allocators = on("CHASER_PRIME_ALLOCATORS");
    if !(scratch || buffers || allocators) || bind_budget(began.elapsed(), avail_memory_headroom()).is_zero() {
        return None;
    }
    let until = (began + BUDGET).min(Instant::now() + Duration::from_millis(450));
    std::thread::Builder::new().name("chaser-renderer-prep".into()).spawn(move || {
        if scratch {
            crate::host::prime_scratch(until);
        }
        if allocators && Instant::now() < until && room(avail_memory_headroom()) {
            crate::allocators::prime(until);
        }
        if Instant::now() < until && room(avail_memory_headroom()) {
            crate::query::prime(until);
        }
        if buffers && Instant::now() < until && room(avail_memory_headroom()) {
            crate::ownedslab::startup::prime(until);
        }
    }).ok()
}

// A trial never displaces a measured wait or one of the ordinary predictions.
// The index supplies the complete record, not the trace or the environment.
fn optional_records<T>(mut guesses: Vec<(Option<usize>, Option<usize>, T)>) -> impl Iterator<Item = T> {
    guesses.sort_by_key(|(usual, trial, _)| (usual.unwrap_or(usize::MAX), *trial));
    guesses
        .into_iter()
        .enumerate()
        .filter_map(|(i, (usual, trial, p))| {
            ((usual.is_some() && i < MAX_PREDICTED) || trial.is_some()).then_some(p)
        })
}

fn warm(mut hot: HashSet<String>, began: Instant) {
    let predictive = crate::enabled_by_default("CHASER_PREDICTIVE");
    let prime = std::env::var("CHASER_PRIME_BINDS").as_deref() == Ok("1");
    let mut slow = ranked_keys(
        &std::env::var("CHASER_SLOW_KEYS").unwrap_or_default(),
        MAX_SLOW,
    );
    hot.extend(slow.keys().cloned());
    if !predictive {
        slow.clear();
    }
    let predicted = if predictive {
        let text = blobs::dir().and_then(|d| {
            let file = fs::File::open(d.join("chaser-related.txt")).ok()?;
            read_list(file, 4096).ok()
        });
        ranked_keys(text.as_deref().unwrap_or_default(), 64)
    } else {
        HashMap::new()
    };
    let mut masks = if quad_variant_waits() {
        ranked_masks(created::quads(), &slow)
    } else {
        HashMap::new()
    };
    let mut trial = if predictive
        && observer::pairs::enabled()
        && std::env::var_os("CHASER_TRIAL_MODE").is_none()
    {
        ranked_keys(&std::env::var("CHASER_TRIAL_WARM").unwrap_or_default(), 2)
    } else {
        HashMap::new()
    };
    if hot.is_empty() && masks.is_empty() && predicted.is_empty() && trial.is_empty() {
        return;
    }
    progress("index", 0, 0);
    let list = created::list();
    if list.is_empty() {
        return;
    }
    let mut selected = Vec::new();
    let mut guesses = Vec::new();
    for p in list {
        let key = p.key();
        let base = hot.remove(&key);
        let mask = masks.remove(&key);
        let extra = trial.remove(&key);
        if base || mask.is_some() {
            selected.push((p, base, mask, false));
        } else {
            let usual = predicted.get(&key).copied();
            if usual.is_some() || extra.is_some() {
                guesses.push((usual, extra, p));
            }
        }
    }
    selected.extend(optional_records(guesses).map(|p| (p, true, None, true)));
    if selected.is_empty()
        || began.elapsed() >= deadline(0, slow.len(), prime)
        || !room(avail_memory_headroom())
    {
        return;
    }
    progress("device", 0, 0);
    crate::shader_cache::prepare_host_for_cache();
    if crate::host::host().is_none() {
        return;
    }
    let mut containers = created::containers();
    let mut batch = Vec::new();
    let mut critical = Vec::new();
    let mut compute = Vec::new();
    let mut optional = Vec::new();
    for (record, base, mask, guess) in selected {
        let shaders: Option<Vec<_>> = record
            .shaders
            .iter()
            .map(|(stage, hash)| containers.get_mut(hash).map(|saved| saved.resolve(stage)))
            .collect();
        let Some(shaders) = shaders else { continue };
        let p = shared(Pending::new(shaders, record.graphics()));
        if base {
            if guess {
                optional.push(p.clone());
            } else if let Some(&rank) = slow.get(p.key()) {
                critical.push((rank, p.clone()));
            } else if predictive && p.computes() {
                // The title already queues compute at creation and waits at
                // the render phase. Graphics would otherwise wait at first use.
                compute.push(p.clone());
            } else {
                batch.push(p.clone());
            }
        }
        if let Some(rank) = mask
            && p.graphics.is_some()
        {
            let variant = shared(Pending::quad_of(&p));
            if let Some(rank) = rank {
                critical.push((rank, variant));
            } else {
                batch.push(variant);
            }
        }
    }
    drop(containers);
    critical.sort_by_key(|(rank, _)| *rank);
    let important = critical.len();
    let mut batch: Vec<_> = critical
        .into_iter()
        .map(|(_, p)| p)
        .chain(batch)
        .chain(compute)
        .collect();
    let required = batch.len();
    batch.extend(optional);
    if batch.is_empty()
        || began.elapsed() >= deadline(0, important, prime)
        || !room(avail_memory_headroom())
    {
        return;
    }
    HOLD.store(true, Ordering::Relaxed);
    let total = batch.len();
    let mut done = 0;
    let mut queued = 0usize;
    let mut last = Instant::now();
    let mut cpu = cpu_times();
    let mut sample = Instant::now();
    let mut load = 0;
    let mut limited = false;
    let mut priority_ms = None;
    let stage = |done| if done < important { "priority" } else { "warm" };
    progress(stage(0), 0, total);
    let renderer = prepare_renderer(began);
    // Limit outstanding work so a cold driver or memory pressure can't
    // leave thousands of speculative jobs ahead of the first frame.
    while done < total && began.elapsed() < deadline(done, important, prime) {
        if sample.elapsed() >= Duration::from_millis(250) {
            let now = cpu_times();
            load = cpu_load(cpu, now).unwrap_or(load);
            cpu = now;
            sample = Instant::now();
        }
        let memory = avail_memory_headroom();
        let limit = if predictive {
            queue_limit(memory, load)
        } else if room(memory) {
            96
        } else {
            0
        };
        if limit == 0 || !workers() {
            break;
        }
        limited |= limit < 96;
        // Never let speculative work overtake measured waits or extend
        // the five-second budget. Queue small batches under pressure.
        let end = if done < important {
            important
        } else if done < required {
            required
        } else if limit == 96 {
            total
        } else {
            break;
        };
        while queued < end && queued.saturating_sub(done) < limit {
            let p = &batch[queued];
            if request_on_bind(p, 0) {
                start(p, QUEUED);
            }
            queued += 1;
        }
        done = queued.saturating_sub(WAITING.load(Ordering::Relaxed) as usize);
        if important != 0 && done >= important && priority_ms.is_none() {
            priority_ms = Some(began.elapsed().as_millis() as u64);
        }
        if last.elapsed() >= Duration::from_millis(65) || done == total {
            progress(stage(done), done, total);
            last = Instant::now();
        }
        if done < total {
            std::thread::sleep(Duration::from_millis(5));
        }
    }
    HOLD.store(false, Ordering::Relaxed);
    AVAILABLE.notify_all();
    if let Some(worker) = renderer && worker.join().is_err() {
        tracing::warn!("Chaser renderer preparation stopped early");
    }
    if prime && let Err(error) = prime_binds(&batch[..queued], began) {
        tracing::warn!(%error, "Chaser skipped startup binds");
    }
    let (hits, translated) = crate::shader_cache::stats();
    let ready = |p: &&Arc<Pending>| p.made.get().is_some_and(Option::is_some);
    tracing::info!(
        predictive,
        tracked = slow.len(),
        important,
        ready = batch[..important].iter().filter(ready).count(),
        priority_ms = priority_ms.unwrap_or_default(),
        predicted = queued.saturating_sub(required),
        predicted_ready = batch[required..].iter().filter(ready).count(),
        limited,
        "Chaser startup priorities"
    );
    tracing::info!(
        done,
        queued,
        total,
        hits,
        translated,
        "Chaser startup batch"
    );
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn binds_use_only_spare_time_and_memory() {
        let m = 5 * COMMIT_LOW_BYTES;
        assert_eq!(bind_budget(Duration::ZERO, None), Duration::ZERO);
        assert_eq!(
            bind_budget(Duration::ZERO, Some((m, m - 1))),
            Duration::ZERO
        );
        assert_eq!(
            bind_budget(Duration::ZERO, Some((m - 1, m))),
            Duration::ZERO
        );
        assert_eq!(
            bind_budget(Duration::ZERO, Some((m, m))),
            Duration::from_millis(750)
        );
        let spare = Duration::from_millis(50);
        assert_eq!(bind_budget(BUDGET - spare, Some((m, m))), spare);
        assert_eq!(bind_budget(CRITICAL_BUDGET, Some((m, m))), Duration::ZERO);
    }

    #[test]
    fn damaged_lists_never_supply_even_a_valid_prefix() {
        let row = format!("{}\r\n", "a".repeat(32));
        assert_eq!(read_list(row.as_bytes(), 34).unwrap(), row);
        assert!(read_list(row.as_bytes(), 33).is_err());
        assert!(read_list(&[0xff][..], 4096).is_err());
        let mut large = &[b'a'; 8192][..];
        assert!(read_list(&mut large, 4096).is_err());
        assert_eq!(large.len(), 8192 - 4097);
    }

    #[test]
    fn startup_list_is_bounded_and_ignores_invalid_keys() {
        let a = "a".repeat(32);
        let b = "b".repeat(32);
        let input = format!(
            "invalid {} {} {b} {}",
            a.to_uppercase(),
            "x".repeat(32),
            "c".repeat(32)
        );
        assert_eq!(keys(&input, 2), HashSet::from([a, b]));
        assert!(keys("", MAX_KEYS).is_empty());
    }

    #[test]
    fn trial_only_extends_the_tail_and_respects_existing_ranks() {
        let mut guesses: Vec<_> = (0..12).rev().map(|i| (Some(i), None, i)).collect();
        assert_eq!(optional_records(guesses.clone()).collect::<Vec<_>>(), (0..8).collect::<Vec<_>>());
        guesses[2].1 = Some(0); // rank nine, outside the ordinary eight
        guesses.push((None, Some(1), 22));
        assert_eq!(optional_records(guesses.clone()).collect::<Vec<_>>(), [0, 1, 2, 3, 4, 5, 6, 7, 9, 22]);
        guesses[2].1 = None;
        guesses[10].1 = Some(0); // already covered, never take rank eight instead
        assert_eq!(optional_records(guesses).collect::<Vec<_>>(), [0, 1, 2, 3, 4, 5, 6, 7, 22]);
    }

    #[test]
    fn priority_preserves_first_rank_and_caps_input() {
        let a = "a".repeat(32);
        let b = "b".repeat(32);
        let text = format!("{b} invalid {a} {} {}", b.to_uppercase(), "c".repeat(32));
        assert_eq!(ranked_keys(&text, 4), HashMap::from([(b, 0), (a, 1)]));
        assert_eq!(deadline(0, 1, false), CRITICAL_BUDGET);
        assert_eq!(deadline(1, 1, false), BUDGET);
        assert_eq!(deadline(0, 0, false), BUDGET);
    }

    #[test]
    fn bind_reserve_only_shortens_ordinary_work() {
        assert_eq!(deadline(0, 1, true), CRITICAL_BUDGET);
        let spare = Duration::from_millis(250);
        let stop = deadline(1, 1, true);
        assert_eq!(stop + spare, BUDGET);
        let room = 6 * COMMIT_LOW_BYTES;
        assert_eq!(bind_budget(stop, Some((room, room))), spare);
        assert_eq!(bind_budget(stop, None), Duration::ZERO);
    }

    #[test]
    fn masks_keep_their_own_stall_rank_across_the_cap() {
        let bases: HashSet<_> = (0..=MAX_MASKS).map(|i| format!("{i:032x}")).collect();
        let base = bases.iter().last().unwrap().clone();
        let slow = HashMap::from([(base.clone(), 1), (quad_key(&base), 23)]);
        let masks = ranked_masks(bases, &slow);
        assert_eq!(masks.len(), MAX_MASKS);
        assert_eq!(masks[&base], Some(23));
        assert_eq!(masks.values().flatten().count(), 1);
    }

    #[test]
    fn throttle_tracks_the_tighter_memory_or_cpu_limit() {
        let unit = COMMIT_LOW_BYTES;
        let plenty = Some((6 * unit, 6 * unit));
        assert_eq!(queue_limit(None, 0), 0);
        assert_eq!(queue_limit(Some((4 * unit - 1, 6 * unit)), 0), 0);
        assert_eq!(queue_limit(Some((6 * unit, 4 * unit)), 0), 2);
        assert_eq!(queue_limit(Some((5 * unit, 6 * unit)), 0), 4);
        assert_eq!(queue_limit(plenty, 79), 96);
        assert_eq!(queue_limit(plenty, 80), 4);
        assert_eq!(queue_limit(plenty, 90), 2);
    }

    #[test]
    fn system_load_rejects_missing_or_inconsistent_samples() {
        let start = Some((100, 200));
        assert_eq!(cpu_load(start, Some((110, 250))), Some(80));
        assert_eq!(cpu_load(start, None), None);
        assert_eq!(cpu_load(start, start), None);
        assert_eq!(cpu_load(start, Some((90, 300))), None);
        assert_eq!(cpu_load(start, Some((160, 250))), None);
    }

    #[test]
    fn startup_requires_both_ram_and_commit() {
        let minimum = 4 * COMMIT_LOW_BYTES;
        assert!(!room(None));
        assert!(!room(Some((minimum, minimum - 1))));
        assert!(!room(Some((minimum - 1, minimum))));
        assert!(room(Some((minimum, minimum))));
    }
}
