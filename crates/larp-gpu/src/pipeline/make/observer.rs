//! Opt-in shadow scheduling for masked graphics pipelines. The rendering threads
//! publish bounded, one-shot events. Replay at shutdown sees only the prefix up
//! to each decision and a frozen model from earlier launches.
use super::*;
use crate::pipeline::blobs;
use std::collections::BTreeMap;
use std::fs;
use std::io::{BufRead, BufReader, Write};
use std::sync::atomic::Ordering::Relaxed;

type Key = u128; // Full base key. Only the exact quad_key is a candidate.
const EVENTS: usize = 32_768;
const KEYS: usize = 2_048;
const RUNS: usize = 4;
const PICKS: usize = 32;
const HISTORY: &str = "chaser-observer-v1.txt";
const SEEN: u64 = 1 << 63;
const HINTED: u64 = 1 << 62;
const TRACK_BASE: u64 = 1 << 61;
const BOUND: u64 = 1 << 60;
const DEMANDED: u64 = 1 << 59;
mod catalog;
pub(super) mod pairs;
use pairs::Edge;

#[derive(Default)]
pub(super) struct Probe(AtomicU64);

impl Probe {
    // Zero disables the probe. Keep the original creation time for later variants.
    #[inline]
    fn first(&self) -> bool {
        self.mark(SEEN)
    }

    #[inline]
    fn mark(&self, flag: u64) -> bool {
        let stamp = self.0.load(Relaxed);
        stamp != 0 && stamp & flag == 0 && self.0.fetch_or(flag, Relaxed) & flag == 0
    }

    fn available(&self) -> u64 {
        self.0.load(Relaxed) & !(SEEN | HINTED | TRACK_BASE | BOUND | DEMANDED)
    }
}

#[derive(Clone, Copy, Debug)]
pub(super) enum Kind {
    Eligible,
    Hint,
    Draw,
    Queue(bool), // true for a foreground request
    Start,
    Release,
    Finish(bool), // retained and usable
    Demand(bool), // usable at first masked draw
    Wait(u64, u64),
}

#[derive(Clone, Copy, PartialEq, Eq, Debug)]
enum Layer {
    Normal,
    Base,
    Mask,
}

struct Event {
    layer: Layer,
    at: u64,
    available: u64,
    key: Key,
    family: Option<(u64, u32)>,
    kind: Kind,
    capacity: Capacity,
    frame: u64,
}

struct Recorder {
    epoch: Instant,
    retry: Option<replay::retry::Trace>,
    events: Box<[OnceLock<Event>]>,
    next: AtomicUsize,
    finished: AtomicBool,
    hook_ns: AtomicU64,
    intervals: HookIntervals,
    bases: AtomicUsize,
    history: Vec<Vec<Sample>>,
    trained: HashSet<Key>,
    plan: Plan,
    targets: HashMap<Key, (bool, bool)>,
}

static RECORDER: OnceLock<Recorder> = OnceLock::new();

#[derive(Default)]
struct HookIntervals {
    intervals: AtomicU64,
    over: AtomicU64,
    peak_ns: AtomicU64,
    peak_frame: AtomicU64,
}

impl HookIntervals {
    // Sample the accumulated hook time once per present. The first reading
    // includes setup before rendering, so only use it as the starting point.
    fn sample(&self, last: &mut Option<u64>, total: u64, frame: u64) -> Option<u64> {
        let ns = total.checked_sub(last.replace(total)?)?;
        self.intervals.fetch_add(1, Relaxed);
        if ns >= 50_000 {
            self.over.fetch_add(1, Relaxed);
        }
        if ns > self.peak_ns.load(Relaxed) {
            self.peak_ns.store(ns, Relaxed);
            self.peak_frame.store(frame, Relaxed);
        }
        Some(ns)
    }
}

pub(crate) fn interval(last: &mut Option<u64>, frame: u64) -> Option<u64> {
    let r = RECORDER.get()?;
    r.intervals.sample(last, r.hook_ns.load(Relaxed), frame)
}

#[inline]
pub(in crate::pipeline) fn enabled() -> bool {
    RECORDER.get().is_some()
}

// A recording can be abandoned, or another mask can replace this one.
// Only the actual masked draw ever advances the demand sequence.
pub(in crate::pipeline) fn mask(base: &Pending, mask: u64) {
    if base.probe.0.load(Relaxed) & HINTED != 0 {
        return;
    }
    if let Some(g) = &base.graphics {
        let (samples, default) = g.mask_settings();
        if crate::draw::State::variant_hint(mask, samples, default)
            && base.probe.mark(HINTED)
            && let Some(r) = RECORDER.get()
        {
            pairs::event(Some(base), Edge::Hint, 0);
            r.record(base, Kind::Hint, Instant::now());
        }
    }
}

pub(in crate::pipeline) fn init() {
    if std::env::var("CHASER_OBSERVER").as_deref() != Ok("1") || !quad_variant_waits() {
        return;
    }
    RECORDER.get_or_init(|| {
        let history = load_history();
        let plan = Plan::parse(&std::env::var("CHASER_OBSERVER_PLAN").unwrap_or_default());
        let mut targets = HashMap::new();
        for (key, layer) in plan.targets() {
            let pair = targets.entry(key).or_insert((false, false));
            if layer == Layer::Base {
                pair.0 = true;
            } else {
                pair.1 = true;
            }
        }
        let trained = history.iter().flatten().map(|sample| sample.key).collect();
        let events = (0..EVENTS).map(|_| OnceLock::new()).collect();
        tracing::info!(
            runs = history.len(),
            "Chaser Adaptive Observer shadow enabled"
        );
        let epoch = Instant::now();
        pairs::init(epoch);
        Recorder {
            epoch,
            retry: (std::env::var("CHASER_ADAPTIVE").as_deref() == Ok("observe"))
                .then(replay::retry::Trace::new),
            events,
            next: AtomicUsize::new(0),
            finished: AtomicBool::new(false),
            hook_ns: AtomicU64::new(0),
            intervals: HookIntervals::default(),
            bases: AtomicUsize::new(0),
            history,
            trained,
            plan,
            targets,
        }
    });
}

#[derive(Clone, Copy, PartialEq, Eq, Debug)]
enum Capacity {
    Spare,
    Busy,
    Ram,
    Card,
}

fn capacity(memory: Option<(u64, u64)>, pressure: u32, foreground: bool, slots: u64) -> Capacity {
    if slots == 0 || foreground {
        Capacity::Busy
    } else if pressure != 0 {
        Capacity::Card
    } else if !startup::room(memory) {
        Capacity::Ram
    } else {
        Capacity::Spare
    }
}

fn spare(kind: Kind) -> Capacity {
    if !matches!(kind, Kind::Draw | Kind::Demand(true) | Kind::Hint)
        || startup_active()
        || waiting() != 0
        || IN_WAIT.load(Relaxed) != 0
    {
        return Capacity::Busy;
    }
    let slots = WORKERS.load(Relaxed).min(in_world_worker_cap() as u64);
    capacity(
        avail_memory_headroom(),
        crate::cardmem::pressure_level(),
        making_now() != 0,
        slots,
    )
}

fn id(base: &Pending) -> Option<Key> {
    Key::from_str_radix(base.key(), 16).ok()
}

impl Recorder {
    fn record(&self, base: &Pending, kind: Kind, now: Instant) {
        self.record_layer(base, kind, now, Layer::Normal);
    }

    fn record_layer(&self, base: &Pending, kind: Kind, now: Instant, layer: Layer) {
        let Some(slot) = self.events.get(self.next.fetch_add(1, Relaxed)) else {
            return;
        };
        let Some(key) = id(base) else { return };
        let decision = matches!(kind, Kind::Draw | Kind::Demand(_) | Kind::Hint);
        let family = if decision {
            base.shaders
                .iter()
                .find(|s| s.stage == "pixel")
                .and_then(|s| {
                    Some((
                        u64::from_str_radix(&s.hash, 16).ok()?,
                        base.graphics.as_ref()?.targets.NumRenderTargets,
                    ))
                })
        } else {
            None
        };
        let _ = slot.set(Event {
            layer,
            at: now.duration_since(self.epoch).as_micros() as u64 + 1,
            available: base.probe.available(),
            key,
            family,
            kind,
            frame: crate::frame::current(),
            capacity: spare(kind),
        });
        // register() can emit more than one eligibility marker at the same
        // instant. Its normal path already accounts for all of that work.
        if layer == Layer::Normal || !matches!(kind, Kind::Eligible) {
            self.hook_ns
                .fetch_add(now.elapsed().as_nanos() as u64, Relaxed);
        }
    }
}

// Called once when a distinct Pending enters SHARED, before it can be queued.
pub(super) fn register(p: &Pending) {
    let Some(r) = RECORDER.get() else { return };
    if let Some(base) = &p.base {
        p.probe.0.store(base.probe.available(), Relaxed);
        variant(p, Kind::Eligible);
        return;
    }
    if p.graphics.is_none()
        || p.shaders.is_empty()
        || super::super::skipped_shader(&p.shaders).is_some()
    {
        return;
    }
    let now = Instant::now();
    p.probe
        .0
        .store(now.duration_since(r.epoch).as_micros() as u64 + 1, Relaxed);
    r.bases.fetch_add(1, Relaxed);
    let key = if r.targets.is_empty() && r.trained.is_empty() {
        None
    } else {
        id(p)
    };
    if !r.targets.is_empty()
        && let Some(&(base, mask)) = key.and_then(|k| r.targets.get(&k))
    {
        if base {
            p.probe.0.fetch_or(TRACK_BASE, Relaxed);
            r.record_layer(p, Kind::Eligible, now, Layer::Base);
        }
        if mask {
            r.record_layer(p, Kind::Eligible, now, Layer::Mask);
        }
    }
    if key.is_some_and(|k| r.trained.contains(&k)) {
        r.record(p, Kind::Eligible, now);
    } else {
        r.hook_ns
            .fetch_add(now.elapsed().as_nanos() as u64, Relaxed);
    }
}

#[inline]
pub(in crate::pipeline) fn draw(p: &Pending) {
    if p.probe.first() {
        first_draw(p);
    }
}

#[cold]
fn first_draw(p: &Pending) {
    if let Some(r) = RECORDER.get() {
        let now = Instant::now();
        match &p.base {
            Some(base) => r.record(
                base,
                Kind::Demand(p.made.get().is_some_and(Option::is_some)),
                now,
            ),
            None => r.record(p, Kind::Draw, now),
        }
    }
}

#[inline]
pub(super) fn bind(p: &Pending) {
    if pairs::enabled() && p.probe.mark(BOUND) {
        pairs::event(Some(p), Edge::Bind, 0);
    }
}

// A recording request can set asked long before ready() sees real demand.
#[inline]
pub(super) fn demand(p: &Pending) {
    if (pairs::enabled() || p.probe.0.load(Relaxed) & TRACK_BASE != 0)
        && p.probe.mark(DEMANDED)
    {
        let ready = p.made.get().is_some_and(Option::is_some);
        pairs::event(Some(p), Edge::Demand, u64::from(ready));
        if p.base.is_none() && p.probe.0.load(Relaxed) & TRACK_BASE != 0 {
            variant(p, Kind::Demand(ready));
        }
    }
}

pub(super) fn variant(p: &Pending, kind: Kind) {
    if pairs::enabled() {
        let event = match kind {
            Kind::Queue(fg) => Some((Edge::Queue, u64::from(fg))),
            Kind::Start => Some((Edge::Start, 0)),
            Kind::Release => Some((Edge::Release, 0)),
            Kind::Finish(ok) => Some((Edge::Publish, u64::from(ok))),
            Kind::Wait(_, us) => Some((Edge::Wait, us)),
            _ => None,
        };
        if let Some((edge, arg)) = event {
            pairs::event(Some(p), edge, arg);
        }
    }
    if let Some(base) = &p.base
        && base.probe.available() != 0
        && let Some(r) = RECORDER.get()
    {
        r.record(base, kind, Instant::now());
    } else if p.probe.0.load(Relaxed) & TRACK_BASE != 0
        && let Some(r) = RECORDER.get()
    {
        r.record_layer(p, kind, Instant::now(), Layer::Base);
    }
}

pub(super) fn retry_sample(flags: u16, previous: &mut u64) -> bool {
    if let Some(r) = RECORDER.get()
        && let Some(trace) = &r.retry
    {
        let cap = crate::host::retirement::capacity_veto(previous);
        pairs::event(None, Edge::Present, u64::from(flags) | (u64::from(cap) << 16));
        trace.record(r.epoch.elapsed().as_micros() as u64 + 1, flags, cap);
        return flags == 0 && !cap;
    }
    false
}

mod replay;
use replay::plan::Plan;
pub use replay::plan::observer_plan;
use replay::{Replay, Sample};

#[test]
fn interval_cost_excludes_startup_and_keeps_sub_microsecond_samples() {
    let costs = HookIntervals::default();
    let mut last = None;
    assert_eq!(costs.sample(&mut last, 700_000, 1), None);
    assert_eq!(costs.sample(&mut last, 700_501, 2), Some(501));
    assert_eq!(costs.sample(&mut last, 750_501, 3), Some(50_000));
    assert_eq!(costs.sample(&mut last, 750_501, 4), Some(0));
    assert_eq!(costs.intervals.load(Relaxed), 3);
    assert_eq!(costs.over.load(Relaxed), 1);
    assert_eq!(costs.peak_ns.load(Relaxed), 50_000);
    assert_eq!(costs.peak_frame.load(Relaxed), 3);
}

fn load_history() -> Vec<Vec<Sample>> {
    let Some(dir) = blobs::dir() else {
        return Vec::new();
    };
    let Ok(file) = fs::File::open(dir.join(HISTORY)) else {
        return Vec::new();
    };
    if !file.metadata().is_ok_and(|m| m.len() <= 1024 * 1024) {
        return Vec::new();
    }
    parse_history(BufReader::new(file))
}

fn parse_history(input: impl BufRead) -> Vec<Vec<Sample>> {
    let mut runs = Vec::new();
    for line in input.lines().map_while(Result::ok) {
        if line == "run" {
            if runs.len() >= RUNS {
                break;
            }
            runs.push(Vec::new());
        } else if let Some(run) = runs.last_mut()
            && run.len() < KEYS
            && let Some(sample) = Sample::parse(&line)
        {
            run.push(sample);
        }
    }
    runs
}

fn save_history(history: &[Vec<Sample>], latest: &[Sample]) -> std::io::Result<u64> {
    let Some(dir) = blobs::dir() else {
        return Ok(0);
    };
    let tmp = dir.join(format!("{HISTORY}.{}.tmp", std::process::id()));
    let file = fs::File::create(&tmp)?;
    let mut out = std::io::BufWriter::new(file);
    for run in history
        .iter()
        .skip(history.len().saturating_sub(RUNS - 1))
        .map(Vec::as_slice)
        .chain([latest])
    {
        writeln!(out, "run")?;
        for s in run {
            let us = |t: Option<u64>| t.map_or(-1, |n| n as i64);
            writeln!(
                out,
                "{:032x} {} {} {}",
                s.key,
                s.gap,
                us(s.wait),
                us(s.cost)
            )?;
        }
    }
    out.flush()?;
    let bytes = out.get_ref().metadata()?.len();
    drop(out);
    fs::rename(tmp, dir.join(HISTORY))?;
    Ok(bytes)
}

pub(in crate::pipeline) fn finish() {
    let Some(r) = RECORDER.get() else { return };
    if r.finished.swap(true, Relaxed) {
        return;
    }
    let began = Instant::now();
    pairs::finish();
    let count = r.next.load(Relaxed);
    let mut events: Vec<_> = r
        .events
        .iter()
        .take(count)
        .filter_map(OnceLock::get)
        .collect();
    // Preserve publication order for equal (microsecond) timestamps.
    events.sort_by_key(|e| e.at);
    let mut replay = Replay::new(&r.history);
    let mut plan = r.plan.clone();
    let mut retry = r.retry.as_ref().map(replay::retry::Trial::new);
    for event in &events {
        plan.accept(event);
        if event.layer == Layer::Normal {
            if let Some(trial) = &mut retry {
                trial.before(event, &replay);
            }
            replay.accept(event);
        }
    }
    plan.report();
    let lost = count.saturating_sub(events.len()) + replay.lost;
    let latest = replay.report(r.history.len());
    if let Some(trial) = retry {
        trial.report(&replay, lost);
    }
    let saved = if r.retry.is_none() && lost == 0 && !latest.is_empty() {
        save_history(&r.history, &latest).unwrap_or_else(|error| {
            tracing::warn!(%error, "Chaser could not save observer history");
            0
        })
    } else {
        0
    };
    tracing::info!(
        frames = crate::frame::current(),
        bases = r.bases.load(Relaxed),
        events = events.len(),
        lost,
        hook_us = r.hook_ns.load(Relaxed) / 1000,
        intervals = r.intervals.intervals.load(Relaxed),
        over_50us = r.intervals.over.load(Relaxed),
        peak_ns = r.intervals.peak_ns.load(Relaxed),
        peak_frame = r.intervals.peak_frame.load(Relaxed),
        buffer_bytes = size_of_val(&*r.events),
        probe_bytes = r.bases.load(Relaxed) * size_of::<Probe>(),
        history_bytes = saved,
        replay_us = began.elapsed().as_micros() as u64,
        "Chaser observer resources"
    );
}
