use super::*;
pub(super) mod plan;
pub(in crate::pipeline::make::observer) mod retry;

const FRAME_US: u64 = 33_333;
const WINDOW_US: u64 = 1_000_000;

#[derive(Clone, Copy, Debug)]
pub(super) struct Sample {
    pub key: Key,
    pub gap: u64,
    pub wait: Option<u64>,
    pub cost: Option<u64>,
}

impl Sample {
    pub fn parse(line: &str) -> Option<Self> {
        let mut fields = line.split_whitespace();
        let k = fields.next()?;
        if k.len() != 32 || !k.bytes().all(|b| b.is_ascii_hexdigit()) {
            return None;
        }
        let mut number = || {
            let value = fields.next()?;
            if value == "-1" {
                return Some(None);
            }
            value
                .parse::<u64>()
                .ok()
                .filter(|&n| n <= 86_400_000_000)
                .map(Some)
        };
        let sample = Self {
            key: Key::from_str_radix(k, 16).ok()?,
            gap: number()??,
            wait: number()?,
            cost: number()?,
        };
        fields.next().is_none().then_some(sample)
    }
}

#[derive(Default)]
struct Stats {
    count: u64,
    gap: u64,
    wait: u64,
    cost: u64,
}

impl Stats {
    fn learn(&mut self, s: &Sample) {
        self.count += 1;
        self.gap += s.gap;
        self.wait = self.wait.max(s.wait.unwrap_or(0));
        self.cost = self.cost.max(s.cost.unwrap_or(0));
    }
}

#[derive(Default)]
struct Edge {
    count: u64,
    gap: u64,
}

#[derive(Default)]
struct Model {
    marginal: BTreeMap<Key, Stats>,
    edges: HashMap<(Option<Key>, Key), Edge>,
    ahead: HashMap<(Key, Key), Edge>,
    window: HashMap<(Key, Key), Edge>,
    totals: HashMap<Option<Key>, u64>,
    observations: u64,
    slow: HashMap<String, u64>,
    unused: HashSet<Key>,
}

impl Model {
    fn train(history: &[Vec<Sample>]) -> Self {
        let mut model = Model::default();
        for run in history {
            let mut last = None;
            // Each cursor crosses the sequence once. Do not join across sessions.
            let (mut now, mut future, mut j) = (0, 0, 0);
            for sample in run {
                model.marginal.entry(sample.key).or_default().learn(sample);
                let edge = model.edges.entry((last, sample.key)).or_default();
                edge.count += 1;
                edge.gap += sample.gap;
                now += sample.gap;
                while j < run.len() && future < now + FRAME_US {
                    future += run[j].gap;
                    j += 1;
                }
                if future >= now + FRAME_US {
                    let later = model.ahead.entry((sample.key, run[j - 1].key)).or_default();
                    later.count += 1;
                    later.gap += future - now;
                    // This diagnostic can learn a second choice, but still spends
                    // one slot. Keep it independent of the scheduling score.
                    let mut gap = future - now;
                    for (i, target) in run[j - 1..].iter().take(2).enumerate() {
                        if i != 0 {
                            gap += target.gap;
                        }
                        if gap > WINDOW_US {
                            break;
                        }
                        let option = model.window.entry((sample.key, target.key)).or_default();
                        option.count += 1;
                        option.gap += gap;
                    }
                }
                *model.totals.entry(last).or_default() += 1;
                model.observations += 1;
                last = Some(sample.key);
            }
        }
        model
    }

    fn priorities(&mut self) {
        self.unused = std::env::var("CHASER_OBSERVER_UNUSED")
            .unwrap_or_default()
            .split_ascii_whitespace()
            .take(PICKS)
            .filter(|s| s.len() == 32 && s.bytes().all(|c| c.is_ascii_hexdigit()))
            .filter_map(|s| Key::from_str_radix(s, 16).ok())
            .collect();
        let Some(dir) = blobs::dir() else { return };
        let Ok(file) = fs::File::open(dir.join("chaser-waits.txt")) else {
            return;
        };
        if !file.metadata().is_ok_and(|m| m.len() <= 16_384) {
            return;
        }
        for line in BufReader::new(file)
            .lines()
            .map_while(Result::ok)
            .take(startup::MAX_SLOW)
        {
            if let Some((key, value)) = line.split_once(' ')
                && key.len() == 32
                && let Ok(ms) = value.trim().parse::<u64>()
            {
                self.slow.insert(key.to_owned(), ms.min(60_000) * 1000);
            }
        }
    }

    // Back off to the marginal for unseen contexts. Rank by expected avoidable
    // blocking, discounted when the estimated time left is shorter than a compile.
    fn score(&self, last: Option<Key>, elapsed: u64, key: Key, row: &Row) -> f64 {
        let Some(stat) = self.marginal.get(&key) else {
            return row.prior.max(1000) as f64 * 0.01;
        };
        let cost = stat.cost.max(1);
        let blocking = stat.wait.max(row.prior);
        let blocking = if blocking == 0 { cost } else { blocking };
        let value = |count: u64, gap: u64, total: u64| {
            let probability = count as f64 / total.max(1) as f64;
            let lead = (gap / count).saturating_sub(elapsed);
            probability * blocking as f64 * (lead.min(cost) as f64 / cost as f64)
        };
        let next = self.edges.get(&(last, key));
        let later = last.and_then(|k| self.ahead.get(&(k, key)));
        if next.is_none() && later.is_none() {
            return value(stat.count, stat.gap, self.observations);
        }
        // A successor can match both horizons. Never add correlated forecasts.
        let total = self.totals[&last];
        next.into_iter()
            .chain(later)
            .map(|edge| value(edge.count, edge.gap, total))
            .fold(0.0, f64::max)
    }
}

#[derive(Clone, Default)]
struct Row {
    available: u64,
    eligible: Option<u64>,
    hint: Option<u64>,
    hint_spare: bool,
    deferred: bool,
    queued: Option<u64>,
    foreground: bool,
    start: Option<u64>,
    finish: Option<u64>,
    usable: bool,
    demand: Option<u64>,
    ready: bool,
    frame: u64,
    wait: Option<u64>,
    prior: u64,
    picks: [Option<u64>; 2],
}

impl Row {
    fn observe(&mut self, e: &Event) {
        self.available = e.available;
        match e.kind {
            Kind::Eligible | Kind::Draw => {
                self.eligible.get_or_insert(e.at);
            }
            Kind::Hint => {
                self.eligible.get_or_insert(e.at);
                if self.hint.is_none() {
                    self.hint = Some(e.at);
                    self.hint_spare = e.capacity == Capacity::Spare;
                }
            }
            Kind::Queue(foreground) => {
                self.queued.get_or_insert(e.at);
                self.foreground = foreground;
            }
            Kind::Start => {
                self.start.get_or_insert(e.at);
            }
            Kind::Finish(usable) => {
                self.finish.get_or_insert(e.at);
                self.usable = usable;
            }
            Kind::Release => {
                self.queued = None;
                self.start = None;
                self.finish = None;
                self.usable = false;
            }
            Kind::Demand(ready) if self.demand.is_none() => {
                self.demand = Some(e.at);
                self.ready = ready;
                self.frame = e.frame;
            }
            Kind::Wait(_, us) => self.wait = Some(self.wait.unwrap_or(0).max(us)),
            Kind::Demand(_) => {}
        }
    }

    fn eligible(&self) -> bool {
        self.eligible.is_some()
            && self.demand.is_none()
            && self.queued.is_none()
            && self.start.is_none()
            && self.finish.is_none()
    }

    fn duration(&self) -> Option<u64> {
        if !self.usable {
            return None;
        }
        self.finish?.checked_sub(self.start?)
    }

    fn outcome(&self, method: usize) -> Outcome {
        let Some(demand) = self.demand else {
            return Outcome::Unused;
        };
        if self.ready {
            return Outcome::Ready;
        }
        // A worker can finish between the demand probe and ready(). Only a
        // measured, positive wait is evidence of a blocking first use.
        if self.wait.unwrap_or(0) == 0 {
            return Outcome::Unknown;
        }
        let Some(pick) = self.picks[method] else {
            return Outcome::Miss;
        };
        let Some(cost) = self.duration() else {
            return Outcome::Unknown;
        };
        if demand > pick && demand - pick >= cost {
            Outcome::Timely
        } else {
            Outcome::Late
        }
    }
}

#[derive(Debug, PartialEq, Eq)]
enum Outcome {
    Unused,
    Ready,
    Miss,
    Unknown,
    Timely,
    Late,
}

#[derive(Default)]
struct Policy {
    free_at: u64,
    scheduled: usize,
    correct: usize,
}

// Ordering diagnostic only. It also tracks warm keys so we can compare the
// forecasts under real pressure without claiming any extra ready masks.
#[derive(Clone, Copy)]
enum Target {
    Next,
    Ahead,
    Window,
}

const TARGETS: [(Target, &str); 3] = [
    (Target::Next, "next"),
    (Target::Ahead, "ahead"),
    (Target::Window, "window"),
];

#[derive(Default)]
struct Horizon {
    last: Option<u64>,
    guesses: HashMap<Key, u64>,
}

impl Horizon {
    fn predict(
        &mut self,
        model: &Model,
        rows: &BTreeMap<Key, Row>,
        key: Key,
        at: u64,
        target: Target,
    ) {
        if self.guesses.len() == PICKS || self.last.is_some_and(|t| at.saturating_sub(t) < FRAME_US)
        {
            return;
        }
        let guess = model
            .marginal
            .iter()
            .filter_map(|(&k, stat)| {
                let edge = match target {
                    Target::Next => model.edges.get(&(Some(key), k)),
                    Target::Ahead => model.ahead.get(&(key, k)),
                    Target::Window => model.window.get(&(key, k)),
                }?;
                let row = rows.get(&k)?;
                if row.eligible.is_none() || row.demand.is_some() || self.guesses.contains_key(&k) {
                    return None;
                }
                let delay = if matches!(target, Target::Window) {
                    edge.gap
                } else {
                    0
                };
                Some((edge.count, stat.count, std::cmp::Reverse(delay), k))
            })
            .max();
        if let Some((_, _, _, k)) = guess {
            self.guesses.insert(k, at);
            self.last = Some(at);
        }
    }

    fn counts(&self, rows: &BTreeMap<Key, Row>) -> (usize, usize) {
        let mut near = 0;
        let mut fits = 0;
        for (&key, at) in &self.guesses {
            let row = &rows[&key];
            if let Some(lead) = row.demand.and_then(|t| t.checked_sub(*at))
                && lead <= WINDOW_US
            {
                near += 1;
                fits += usize::from(row.duration().is_some_and(|cost| cost <= lead));
            }
        }
        (near, fits)
    }
}

#[derive(Default)]
pub(super) struct Replay {
    model: Model,
    rows: BTreeMap<Key, Row>,
    families: HashSet<(u64, u32)>,
    order: Vec<Key>,
    waits: BTreeMap<u64, Vec<Key>>,
    policies: [Policy; 2],
    horizons: [Horizon; TARGETS.len()],
    opportunities: usize,
    busy: usize,
    memory: usize,
    card: usize,
    pub lost: usize,
}

impl Replay {
    pub fn new(history: &[Vec<Sample>]) -> Self {
        let mut model = Model::train(history);
        model.priorities();
        Self {
            model,
            ..Default::default()
        }
    }

    pub fn accept(&mut self, e: &Event) {
        let key = e.key;
        if let Kind::Wait(frame, us) = e.kind
            && us != 0
        {
            self.waits.entry(frame).or_default().push(key);
        }
        // A new base is a candidate only after its own draw with the same pixel
        // program and target count as a mask already demanded in this prefix.
        let related = e.family.is_some_and(|f| self.families.contains(&f));
        let draw = matches!(e.kind, Kind::Draw);
        let demand = matches!(e.kind, Kind::Demand(_));
        if !draw || related || self.model.marginal.contains_key(&key) {
            if self.rows.len() == KEYS && !self.rows.contains_key(&key) {
                self.lost += 1;
                return;
            }
            if demand {
                if self.rows.get(&key).is_some_and(|r| r.demand.is_some()) {
                    return;
                }
                self.forecast(key);
                self.order.push(key);
                if let Some(f) = e.family {
                    self.families.insert(f);
                }
            }
            let row = self.rows.entry(key).or_insert_with(|| Row {
                prior: self
                    .model
                    .slow
                    .get(&quad_key(&format!("{key:032x}")))
                    .copied()
                    .unwrap_or(0),
                ..Default::default()
            });
            row.observe(e);
        }
        if draw || demand || matches!(e.kind, Kind::Hint) {
            self.opportunities += 1;
            match e.capacity {
                Capacity::Busy => self.busy += 1,
                Capacity::Ram => self.memory += 1,
                Capacity::Card => self.card += 1,
                Capacity::Spare => {
                    if demand {
                        for (horizon, (target, _)) in self.horizons.iter_mut().zip(TARGETS) {
                            horizon.predict(&self.model, &self.rows, key, e.at, target);
                        }
                    }
                    self.schedule(e.at);
                }
            }
        }
    }

    // This diagnostic measures next-key ordering only, including warm keys.
    // It never contributes to the scheduling hit count.
    fn forecast(&mut self, actual: Key) {
        let last = self.order.last().copied();
        let mut best = [(0, 0, None); 2];
        for (&key, stat) in &self.model.marginal {
            if self.rows.get(&key).is_some_and(|r| r.demand.is_some()) {
                continue;
            }
            let count = self.model.edges.get(&(last, key)).map_or(0, |s| s.count);
            best[0] = best[0].max((count, stat.count, Some(key)));
            best[1] = best[1].max((0, stat.count, Some(key)));
        }
        for (policy, (_, _, guess)) in self.policies.iter_mut().zip(best) {
            policy.correct += usize::from(guess == Some(actual));
        }
    }

    fn schedule(&mut self, at: u64) {
        let last = self.order.last().copied();
        let elapsed = at.saturating_sub(last.and_then(|k| self.rows[&k].demand).unwrap_or(0));
        for (i, policy) in self.policies.iter_mut().enumerate() {
            if policy.free_at > at || policy.scheduled >= PICKS {
                continue;
            }
            let best = self
                .rows
                .iter_mut()
                .filter(|(_, row)| row.eligible() && row.picks[i].is_none())
                .filter_map(|(&key, row)| {
                    // Weak family guesses expire after repeated non-use. Exact
                    // evidence, including a new recording hint, always wins.
                    if i == 0
                        && row.hint.is_none()
                        && row.prior == 0
                        && self.model.unused.contains(&key)
                        && !self.model.marginal.contains_key(&key)
                    {
                        row.deferred = true;
                        return None;
                    }
                    let score = if i == 0 {
                        self.model.score(last, elapsed, key, row)
                    } else {
                        self.model.marginal.get(&key).map_or(0, |s| s.count) as f64
                    };
                    let urgent = i == 0 && row.hint.is_some();
                    if i == 0 && !urgent && score == 0.0 {
                        return None;
                    }
                    Some((key, urgent, score))
                })
                .max_by(|a, b| a.1.cmp(&b.1).then(a.2.total_cmp(&b.2)));
            if let Some((key, _, _)) = best {
                let row = self.rows.get_mut(&key).unwrap();
                row.picks[i] = Some(at);
                let cost = self.model.marginal.get(&key).map_or(0, |s| s.cost);
                policy.free_at = at.saturating_add(cost.max(row.prior).max(FRAME_US));
                policy.scheduled += 1;
            }
        }
    }

    // One submission can wait on several workers. A timely estimate for one
    // of their masks cannot account for another mask still blocking that frame.
    fn covered_frames(&self, method: usize) -> usize {
        self.waits
            .values()
            .filter(|keys| {
                keys.iter().all(|key| {
                    self.rows
                        .get(key)
                        .is_some_and(|r| r.outcome(method) == Outcome::Timely)
                })
            })
            .count()
    }

    fn samples(&self) -> Vec<Sample> {
        let mut last = 0;
        self.order
            .iter()
            .map(|&key| {
                let r = &self.rows[&key];
                let demand = r.demand.unwrap();
                let gap = demand.saturating_sub(last);
                last = demand;
                Sample {
                    key,
                    gap,
                    wait: r.wait,
                    cost: r.duration(),
                }
            })
            .collect()
    }

    pub fn report(&self, runs: usize) -> Vec<Sample> {
        let ready = self.rows.values().filter(|r| r.ready).count();
        let queued = self.rows.values().filter(|r| r.queued.is_some()).count();
        let preloaded = self
            .rows
            .values()
            .filter(|r| r.queued.is_some() && !r.foreground)
            .count();
        tracing::info!(
            runs,
            demanded = self.order.len(),
            ready,
            queued,
            preloaded,
            wait_frames = self.waits.len(),
            decisions = self.opportunities,
            blocked = self.busy + self.memory + self.card,
            busy = self.busy,
            memory = self.memory,
            card = self.card,
            "Chaser observer warmup"
        );
        let mut leads = Vec::new();
        let mut fits = 0;
        let mut spare_fits = 0;
        let mut unused = 0;
        let mut deferred = 0;
        let mut later_used = 0;
        let mut unseen = 0;
        let mut unseen_hints = 0;
        for (key, r) in &self.rows {
            let novel = r.demand.is_some() && !self.model.marginal.contains_key(key);
            unseen += usize::from(novel);
            deferred += usize::from(r.deferred);
            later_used += usize::from(r.deferred && r.demand.is_some());
            if let Some(hint) = r.hint {
                unused += usize::from(r.demand.is_none());
                if let Some(lead) = r.demand.and_then(|t| t.checked_sub(hint)) {
                    leads.push(lead);
                    unseen_hints += usize::from(novel);
                    if r.duration().is_some_and(|cost| cost <= lead) {
                        fits += 1;
                        spare_fits += usize::from(r.hint_spare);
                    }
                }
            }
        }
        leads.sort_unstable();
        let median_us = match leads.len() {
            0 => -1,
            n => ((leads[(n - 1) / 2] + leads[n / 2]) / 2) as i64,
        };
        tracing::info!(
            matched = leads.len(),
            median_us,
            fits,
            spare_fits,
            unused,
            unseen,
            unseen_hints,
            negatives = self.model.unused.len(),
            deferred,
            later_used,
            "Chaser observer hints"
        );
        for (horizon, (_, method)) in self.horizons.iter().zip(TARGETS) {
            let (near, fits) = horizon.counts(&self.rows);
            tracing::info!(
                method,
                proposed = horizon.guesses.len(),
                near,
                fits,
                "Chaser observer horizon"
            );
        }
        for (i, policy) in self.policies.iter().enumerate() {
            let mut timely = 0;
            let mut late = 0;
            let mut miss = 0;
            let mut unused = 0;
            let mut redundant = 0;
            let mut unknown = 0;
            for row in self.rows.values() {
                let picked = row.picks[i].is_some();
                match row.outcome(i) {
                    Outcome::Timely => timely += 1,
                    Outcome::Late => late += 1,
                    Outcome::Miss => miss += 1,
                    Outcome::Unused => unused += usize::from(picked),
                    Outcome::Ready => redundant += usize::from(picked),
                    Outcome::Unknown => unknown += 1,
                }
            }
            tracing::info!(
                method = ["markov", "frequency"][i],
                next_correct = policy.correct,
                proposed = policy.scheduled,
                timely_est = timely,
                frames_est = self.covered_frames(i),
                late,
                miss,
                unused,
                redundant,
                unknown,
                "Chaser observer shadow"
            );
        }
        let mut details: Vec<_> = self
            .rows
            .iter()
            .filter(|(_, r)| {
                r.prior > 0
                    || r.wait.is_some()
                    || r.deferred
                    || r.picks.iter().any(Option::is_some)
                    || (r.demand.is_some() && !r.ready)
            })
            .collect();
        details.sort_by_key(|(_, r)| std::cmp::Reverse((r.wait, r.picks, r.prior)));
        for (&key, r) in details.into_iter().take(96) {
            let us = |t: Option<u64>| t.map_or(-1, |n| n as i64);
            tracing::info!(
                base = %format_args!("{key:032x}"), key = %quad_key(&format!("{key:032x}")),
                available = r.available, candidate = us(r.eligible), queue = us(r.queued),
                start = us(r.start), finish = us(r.finish), demand = us(r.demand),
                ready = r.ready, wait = us(r.wait), frame = r.frame,
                markov = us(r.picks[0]), frequency = us(r.picks[1]),
                hint = us(r.hint), deferred = r.deferred, hint_spare = r.hint_spare,
                "Chaser observer timeline us"
            );
        }
        self.samples()
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    pub(super) fn event(key: Key, at: u64, kind: Kind) -> Event {
        Event {
            layer: Layer::Normal,
            key,
            at,
            kind,
            family: None,
            available: 1,
            frame: 9,
            capacity: if matches!(kind, Kind::Demand(false)) {
                Capacity::Busy
            } else {
                Capacity::Spare
            },
        }
    }

    fn sample(key: Key) -> Sample {
        Sample {
            key,
            gap: 100,
            wait: Some(20),
            cost: Some(10),
        }
    }

    #[test]
    fn disabled_and_duplicate_probes_do_nothing() {
        let p = Probe::default();
        assert!(!p.first());
        p.0.store(8, Relaxed);
        assert!(p.first());
        assert!(!p.first());
        assert_eq!(p.available(), 8);
    }

    #[test]
    fn recording_and_use_are_independent_one_shot_events() {
        let p = Probe::default();
        p.0.store(123 | TRACK_BASE, Relaxed);
        for bit in [BOUND, HINTED, DEMANDED, SEEN] {
            assert!(p.mark(bit));
            assert!(!p.mark(bit));
            assert_eq!(p.available(), 123);
        }
        let mask = Probe::default();
        mask.0.store(p.available(), Relaxed);
        assert!(mask.mark(DEMANDED));
        assert_eq!(mask.available(), 123);
    }

    #[test]
    fn pressure_unknown_memory_and_foreground_block_shadow_work() {
        let room = Some((10 << 30, 10 << 30));
        assert_eq!(capacity(room, 0, false, 1), Capacity::Spare);
        assert_eq!(capacity(room, 0, false, 0), Capacity::Busy);
        assert_eq!(capacity(room, 1, false, 1), Capacity::Card);
        assert_eq!(capacity(room, 0, true, 1), Capacity::Busy);
        assert_eq!(capacity(None, 0, false, 1), Capacity::Ram);
        assert_eq!(capacity(Some((1, 10 << 30)), 0, false, 1), Capacity::Ram);
        assert_eq!(capacity(Some((10 << 30, 1)), 0, false, 1), Capacity::Ram);
    }

    #[test]
    fn a_queued_or_released_preload_is_not_ready() {
        let mut r = Replay::default();
        for (t, kind) in [
            (1, Kind::Eligible),
            (2, Kind::Queue(false)),
            (3, Kind::Start),
        ] {
            r.accept(&event(1, t, kind));
        }
        r.accept(&event(2, 4, Kind::Draw));
        assert_eq!(r.policies[0].scheduled, 0);
        r.accept(&event(1, 5, Kind::Release));
        r.accept(&event(2, 6, Kind::Draw));
        r.accept(&event(1, 20, Kind::Demand(false)));
        r.accept(&event(1, 21, Kind::Demand(true)));
        assert_eq!(r.rows[&1].outcome(0), Outcome::Unknown);
        r.accept(&event(1, 21, Kind::Start));
        r.accept(&event(1, 31, Kind::Finish(true)));
        r.accept(&event(1, 32, Kind::Wait(9, 11)));
        r.accept(&event(1, 33, Kind::Wait(9, 7)));
        assert_eq!(r.rows[&1].outcome(0), Outcome::Timely);
        assert_eq!(r.samples().len(), 1);
        assert_eq!(r.samples()[0].wait, Some(11));
        assert_eq!(r.waits.len(), 1);
    }

    #[test]
    fn a_ready_race_without_a_blocking_wait_cannot_save_a_frame() {
        let mut r = Replay::default();
        r.accept(&event(1, 1, Kind::Hint));
        r.accept(&event(1, 40_000, Kind::Demand(false)));
        r.accept(&event(1, 40_001, Kind::Start));
        r.accept(&event(1, 40_010, Kind::Finish(true)));
        assert_eq!(r.rows[&1].outcome(0), Outcome::Unknown);
        r.accept(&event(1, 40_011, Kind::Wait(10, 0)));
        assert_eq!(r.rows[&1].outcome(0), Outcome::Unknown);
    }

    #[test]
    fn credit_only_real_frames_with_all_blocking_masks_covered() {
        let mut r = Replay::default();
        for key in [1, 2] {
            r.accept(&event(key, key as u64, Kind::Hint));
        }
        for (t, kind) in [
            (1_000, Kind::Demand(false)),
            (1_001, Kind::Start),
            (1_101, Kind::Finish(true)),
        ] {
            for key in [1, 2] {
                r.accept(&event(key, t, kind));
            }
        }
        // The worker attributed the wait to frame 10, not the demand token (9).
        r.accept(&event(1, 1_102, Kind::Wait(10, 102)));
        r.accept(&event(1, 1_103, Kind::Wait(10, 100)));
        assert_eq!(r.covered_frames(0), 1);
        r.accept(&event(2, 1_104, Kind::Wait(10, 95)));
        assert_eq!(r.covered_frames(0), 0);
        r.accept(&event(1, 1_105, Kind::Wait(11, 90)));
        assert_eq!(r.covered_frames(0), 1);
    }

    #[test]
    fn warm_redundant_late_missed_and_unused_stay_separate() {
        for (demand, ready, outcome) in [
            (Some(7), true, Outcome::Ready),
            (Some(6), false, Outcome::Late),
            (None, false, Outcome::Unused),
        ] {
            let r = Row {
                demand,
                ready,
                wait: Some(4),
                usable: true,
                picks: [Some(5), None],
                start: Some(6),
                finish: Some(10),
                ..Default::default()
            };
            assert_eq!(r.outcome(0), outcome);
            if outcome == Outcome::Late {
                assert_eq!(r.outcome(1), Outcome::Miss);
            }
        }
    }

    #[test]
    fn held_out_forecast_uses_only_previous_runs_and_prefix() {
        let history = [
            vec![sample(1), sample(2), sample(9)],
            vec![sample(9), sample(1), sample(2)],
        ];
        let mut r = Replay {
            model: Model::train(&history),
            ..Default::default()
        };
        for key in [2, 9] {
            r.accept(&event(key, 1, Kind::Eligible));
        }
        r.accept(&event(1, 2, Kind::Demand(true)));
        assert_eq!(r.rows[&2].picks, [Some(2), None]);
        assert_eq!(r.rows[&9].picks, [None, Some(2)]);
        r.accept(&event(2, 10, Kind::Demand(true)));
        assert_eq!(r.policies[0].correct, 1);
        assert_eq!(r.policies[1].correct, 0);
        assert_eq!(r.rows[&2].outcome(0), Outcome::Ready);
        r.accept(&event(4, 12, Kind::Demand(false)));
        r.accept(&event(4, 16, Kind::Wait(9, 4)));
        assert_eq!(r.rows[&4].outcome(0), Outcome::Miss);
        assert!(!r.model.marginal.contains_key(&4));
    }

    #[test]
    fn recorded_mask_is_a_hint_and_does_not_consume_first_use() {
        let probe = Probe(AtomicU64::new(22));
        assert!(probe.mark(HINTED));
        assert!(!probe.mark(HINTED));
        assert!(probe.first());
        assert_eq!(probe.available(), 22);
        assert!(!crate::draw::State::variant_hint(u64::MAX, 1, u32::MAX));
        assert!(!crate::draw::State::variant_hint(0, 1, 1));
        assert!(!crate::draw::State::variant_hint(
            0x0001_0001_0001_0001,
            2,
            1
        ));
        assert!(crate::draw::State::variant_hint(
            0x0001_0001_0001_0001,
            2,
            3
        ));
        assert!(crate::draw::State::variant_hint(1, 16, 0xffff));
        let mut r = Replay::default();
        r.accept(&event(1, 2, Kind::Hint));
        r.accept(&event(1, 3, Kind::Hint));
        assert!(r.samples().is_empty());
        assert_eq!(r.policies[0].scheduled, 1);
        assert_eq!(r.rows[&1].outcome(0), Outcome::Unused);
        r.accept(&event(1, 20, Kind::Demand(false)));
        assert_eq!(r.rows[&1].hint, Some(2));
        assert_eq!(r.samples()[0].gap, 20);
        assert_eq!(r.busy, 1);
    }

    #[test]
    fn repeated_unused_siblings_yield_to_direct_evidence() {
        let mut r = Replay::default();
        r.model.unused.extend([1, 2, 3]);
        r.model.marginal.insert(
            3,
            Stats {
                count: 1,
                gap: 80,
                ..Default::default()
            },
        );
        r.model.observations = 1;
        r.accept(&event(1, 1, Kind::Eligible));
        r.accept(&event(9, 2, Kind::Draw));
        assert_eq!(r.rows[&1].picks, [None, Some(2)]);
        assert!(r.rows[&1].deferred);
        r.accept(&event(1, 3, Kind::Hint));
        assert_eq!(r.rows[&1].picks[0], Some(3));
        r.accept(&event(2, 4, Kind::Eligible));
        r.rows.get_mut(&2).unwrap().prior = 500;
        r.accept(&event(9, 40_000, Kind::Draw));
        assert_eq!(r.rows[&2].picks[0], Some(40_000));
        r.accept(&event(3, 80_000, Kind::Eligible));
        r.accept(&event(8, 80_001, Kind::Demand(true)));
        assert_eq!(r.rows[&3].picks[0], Some(80_001));
    }

    #[test]
    fn one_frame_lookahead_skips_a_burst_and_honors_the_boundary() {
        let train = vec![
            sample(1),
            sample(2),
            Sample {
                gap: FRAME_US - 100,
                ..sample(3)
            },
            sample(4),
        ];
        let model = Model::train(&[train, vec![sample(5)]]);
        assert_eq!(model.ahead[&(1, 3)].gap, FRAME_US);
        assert_eq!(model.ahead[&(2, 4)].gap, FRAME_US);
        assert!(!model.ahead.contains_key(&(4, 5)));
        let mut r = Replay {
            model,
            ..Default::default()
        };
        for key in [2, 3] {
            r.accept(&event(key, 1, Kind::Eligible));
            r.accept(&event(key, 2, Kind::Start));
            r.accept(&event(key, 32, Kind::Finish(true)));
        }
        r.accept(&event(1, 100, Kind::Demand(true)));
        assert_eq!(r.horizons[0].guesses[&2], 100);
        assert_eq!(r.horizons[1].guesses[&3], 100);
        r.accept(&event(2, 101, Kind::Demand(true)));
        r.accept(&event(3, 40_000, Kind::Demand(true)));
        assert_eq!(r.horizons[0].counts(&r.rows), (1, 0));
        assert_eq!(r.horizons[1].counts(&r.rows), (1, 1));
        assert_eq!(r.policies[0].scheduled, 0);
    }

    #[test]
    fn window_learns_two_alternatives_but_spends_only_one_slot() {
        let run = |first| {
            vec![
                sample(1),
                Sample {
                    gap: FRAME_US,
                    ..sample(first)
                },
                sample(2),
                sample(9),
            ]
        };
        let model = Model::train(&[run(3), run(4)]);
        let mut r = Replay {
            model,
            ..Default::default()
        };
        for key in [2, 3, 4, 9] {
            r.accept(&event(key, 1, Kind::Eligible));
        }
        r.accept(&event(1, 100, Kind::Demand(true)));
        // The second alternative occurs twice. The third is outside the budget.
        let window = &r.horizons[2];
        assert_eq!(window.guesses, HashMap::from([(2, 100)]));
        assert_ne!(window.guesses, r.horizons[1].guesses);
    }

    #[test]
    fn window_respects_availability_pressure_and_both_time_limits() {
        let run = vec![
            sample(1),
            Sample {
                gap: FRAME_US,
                ..sample(2)
            },
            Sample {
                gap: 1_000_000 - FRAME_US,
                ..sample(3)
            },
            Sample {
                gap: 1_000_001,
                ..sample(4)
            },
        ];
        let mut r = Replay {
            model: Model::train(&[run]),
            ..Default::default()
        };
        for key in [3, 4] {
            r.accept(&event(key, 1, Kind::Eligible));
        }
        // 2 is unavailable. 3 is just in range. 4 must never be picked.
        r.accept(&event(1, 100, Kind::Demand(true)));
        r.accept(&event(3, 1_000_100, Kind::Demand(true)));
        let window = &r.horizons[2];
        assert_eq!(window.guesses, HashMap::from([(3, 100)]));
        let mut blocked = Replay {
            model: r.model,
            ..Default::default()
        };
        blocked.accept(&event(2, 1, Kind::Eligible));
        blocked.accept(&Event {
            capacity: Capacity::Ram,
            ..event(1, 100, Kind::Demand(true))
        });
        assert!(blocked.horizons.iter().all(|h| h.guesses.is_empty()));
    }

    #[test]
    fn exhausted_lead_and_pressure_never_authorize_a_proposal() {
        let mut r = Replay {
            model: Model::train(&[vec![sample(1), sample(2)]]),
            ..Default::default()
        };
        r.accept(&event(2, 1, Kind::Eligible));
        r.accept(&Event {
            capacity: Capacity::Ram,
            ..event(1, 2, Kind::Demand(true))
        });
        r.accept(&Event {
            capacity: Capacity::Card,
            ..event(2, 3, Kind::Draw)
        });
        assert!(r.horizons.iter().all(|h| h.guesses.is_empty()));
        assert!(r.policies.iter().all(|p| p.scheduled == 0));
        assert_eq!((r.memory, r.card), (1, 1));
        r.accept(&event(2, 102, Kind::Draw));
        assert_eq!(r.rows[&2].picks, [None, Some(102)]);
    }

    #[test]
    fn prediction_discounts_insufficient_lead_and_rewards_prior_stalls() {
        let model = Model::train(&[vec![sample(1), sample(2)]]);
        let mut row = Row::default();
        let score = model.score(Some(1), 0, 2, &row);
        assert!(model.score(Some(1), 99, 2, &row) < score);
        row.prior = 5000;
        assert!(model.score(Some(1), 0, 2, &row) > score);
    }

    #[test]
    fn unseen_sibling_needs_matching_targets_and_a_prior_mask() {
        let mut r = Replay::default();
        for (k, t, rt, kind) in [
            (1, 10, 1, Kind::Draw),
            (2, 20, 1, Kind::Demand(true)),
            (3, 30, 2, Kind::Draw),
            (4, 40, 1, Kind::Draw),
        ] {
            r.accept(&Event {
                family: Some((7, rt)),
                ..event(k, t, kind)
            });
        }
        assert!(!r.rows.contains_key(&1));
        assert!(!r.rows.contains_key(&3));
        assert_eq!(r.rows[&4].picks[0], Some(40));
    }

    #[test]
    fn history_and_candidates_are_bounded_and_unknown_is_not_zero() {
        let raw = format!(
            "run\nbad\n{}",
            "00000000000000000000000000000001 7 -1 0\n".repeat(KEYS + 1)
        );
        let history = parse_history(raw.repeat(RUNS + 1).as_bytes());
        assert_eq!(history.len(), RUNS);
        assert_eq!(history[0].len(), KEYS);
        assert_eq!(history[0][0].wait, None);
        assert_eq!(history[0][0].cost, Some(0));
        let mut r = Replay::default();
        for key in 0..=KEYS {
            r.accept(&event(key as Key, 1, Kind::Eligible));
        }
        assert_eq!(r.rows.len(), KEYS);
        assert_eq!(r.lost, 1);
        assert!(size_of::<OnceLock<Event>>() * EVENTS <= 4 << 20);
    }
}
