//! Offline replay only. Never consult a future demand or compile cost to admit work.
use super::*;

const RESERVATION: u64 = 600_000;
const LIMIT: usize = 32_768;

#[derive(Clone, Copy)]
struct Point {
    at: u64,
    flags: u16,
    cap: bool,
}

pub struct Trace {
    slots: Box<[OnceLock<Point>]>,
    next: AtomicUsize,
}

impl Trace {
    pub fn new() -> Self {
        crate::host::retirement::watch_capacity();
        Self {
            slots: (0..LIMIT).map(|_| OnceLock::new()).collect(),
            next: AtomicUsize::new(0),
        }
    }

    pub fn record(&self, at: u64, flags: u16, cap: bool) {
        if let Some(slot) = self.slots.get(self.next.fetch_add(1, Relaxed)) {
            let _ = slot.set(Point { at, flags, cap });
        }
    }
}

#[derive(Default)]
struct Worker {
    recovery: usize,
    clean: usize,
    free: u64,
    pending: Vec<Key>,
    picks: BTreeMap<Key, u64>,
}

impl Worker {
    fn present(&mut self, p: Point, replay: &Replay) {
        if p.flags != 0 || p.cap {
            self.clean = 0;
            return;
        }
        self.clean += 1;
        if self.clean < self.recovery || p.at < self.free || self.picks.len() >= PICKS {
            return;
        }
        // FIFO exact hints, never a speculative family or an already queued job.
        self.pending.retain(|key| {
            replay.rows.get(key).is_some_and(|r| {
                r.eligible()
                    && !r.hint_spare
                    && r.available > 0
                    && r.available <= p.at
                    && r.hint.is_some_and(|h| h <= p.at && p.at - h <= WINDOW_US)
            })
        });
        if !self.pending.is_empty() {
            let key = self.pending.remove(0);
            self.picks.insert(key, p.at);
            self.free = p.at.saturating_add(RESERVATION);
        }
    }
}

#[derive(Default, Debug)]
struct Score {
    unused: usize,
    ready: usize,
    unknown: usize,
    late: usize,
    conflict: usize,
    timely: usize,
    unique: usize,
    wait_us: u64,
}

impl Worker {
    fn score(&self, replay: &Replay, points: &[Point]) -> Score {
        let mut s = Score::default();
        for (key, &pick) in &self.picks {
            let r = &replay.rows[key];
            let Some(demand) = r.demand else {
                s.unused += 1;
                continue;
            };
            if r.ready {
                s.ready += 1;
                continue;
            }
            let Some(cost) = r.duration().filter(|&us| us > 0 && us <= RESERVATION) else {
                s.unknown += 1;
                continue;
            };
            let wait = r.wait.unwrap_or(0);
            let end = pick.saturating_add(cost);
            if wait == 0 {
                s.unknown += 1;
            } else if end >= demand {
                s.late += 1;
            } else if !points.iter().any(|p| p.at >= end) {
                s.unknown += 1;
            } else if points
                .iter()
                .filter(|p| p.at > pick)
                .take_while(|p| p.at < end)
                .chain(points.iter().find(|p| p.at >= end))
                .any(|p| p.flags != 0 || p.cap)
                || r.queued.is_some_and(|q| q > pick && q < end)
            {
                s.conflict += 1;
            } else {
                s.timely += 1;
                s.wait_us += wait;
                s.unique += usize::from((0..2).all(|m| r.outcome(m) != Outcome::Timely));
            }
        }
        s
    }
}

pub struct Trial {
    points: Vec<Point>,
    lost: usize,
    next: usize,
    workers: [Worker; 2],
}

impl Trial {
    pub fn new(trace: &Trace) -> Self {
        let n = trace.next.load(Relaxed);
        let points: Vec<_> = trace
            .slots
            .iter()
            .take(n)
            .filter_map(OnceLock::get)
            .copied()
            .collect();
        let invalid = points
            .windows(2)
            .filter(|pair| pair[0].at >= pair[1].at)
            .count();
        Self {
            lost: n - points.len() + invalid,
            points,
            next: 0,
            workers: [3, 15].map(|recovery| Worker {
                recovery,
                ..Default::default()
            }),
        }
    }

    fn advance(&mut self, at: u64, replay: &Replay) {
        while let Some(&p) = self.points.get(self.next) {
            // Equal-clock queue and demand events take precedence over a retry.
            if p.at >= at {
                break;
            }
            for w in &mut self.workers {
                w.present(p, replay);
            }
            self.next += 1;
        }
    }

    pub fn before(&mut self, e: &Event, replay: &Replay) {
        self.advance(e.at, replay);
        if matches!(e.kind, Kind::Hint)
            && e.capacity != Capacity::Spare
            && replay.rows.get(&e.key).is_none_or(|r| r.hint.is_none())
        {
            for w in &mut self.workers {
                w.pending.push(e.key);
            }
        }
    }

    pub fn report(mut self, replay: &Replay, lost: usize) {
        self.advance(u64::MAX, replay);
        let lost = lost + self.lost + usize::from(self.points.is_empty());
        let cap = self.points.iter().filter(|p| p.cap).count();
        let extra = self.points.iter().filter(|p| p.cap && p.flags == 0).count();
        let blocked = replay
            .rows
            .values()
            .filter(|r| r.hint.is_some() && !r.hint_spare)
            .count();
        for w in self.workers {
            let s = if lost == 0 {
                w.score(replay, &self.points)
            } else {
                Score::default()
            };
            for (&key, &pick) in &w.picks {
                let r = &replay.rows[&key];
                tracing::info!(recovery=w.recovery, key=%format_args!("{key:032x}"),
                    hint=r.hint.unwrap_or(0), pick, demand=r.demand.unwrap_or(0),
                    cost=r.duration().unwrap_or(0), wait=r.wait.unwrap_or(0),
                    "Chaser observer retry-pick");
            }
            tracing::info!(
                recovery = w.recovery,
                samples = self.points.len(),
                lost,
                cap,
                extra,
                blocked,
                picks = w.picks.len(),
                unused = s.unused,
                ready = s.ready,
                unknown = s.unknown,
                late = s.late,
                conflict = s.conflict,
                timely = s.timely,
                unique = s.unique,
                wait_us = s.wait_us,
                "Chaser observer retry"
            );
        }
    }
}

#[cfg(test)]
mod tests {
    use super::super::tests::event;
    use super::*;

    fn point(at: u64) -> Point {
        Point {
            at,
            cap: false,
            flags: 0,
        }
    }

    fn hint(replay: &mut Replay, trial: &mut Trial, key: Key, at: u64) {
        let mut h = event(key, at, Kind::Hint);
        h.capacity = Capacity::Busy;
        trial.before(&h, replay);
        replay.accept(&h);
    }

    fn trial(points: Vec<Point>) -> Trial {
        Trial {
            points,
            lost: 0,
            next: 0,
            workers: [3, 15].map(|recovery| Worker {
                recovery,
                ..Default::default()
            }),
        }
    }

    #[test]
    fn exact_hint_capacity_and_unknown_reset_clean_recovery() {
        let mut r = Replay::new(&[]);
        let mut t = trial((1..=12).map(point).collect());
        t.points[2].cap = true;
        t.points[5].flags = 128;
        hint(&mut r, &mut t, 1, 1);
        hint(&mut r, &mut t, 2, 1);
        t.advance(13, &r);
        assert_eq!(t.workers[0].picks, BTreeMap::from([(1, 9)]));
        assert!(t.workers[1].picks.is_empty());
    }

    #[test]
    fn same_tick_demand_and_expired_hint_are_ineligible() {
        let mut r = Replay::new(&[]);
        // The second hint arrives at 4, so it expires strictly after WINDOW_US + 4.
        let mut t = trial(vec![point(1), point(2), point(3), point(WINDOW_US + 5)]);
        hint(&mut r, &mut t, 1, 1);
        let d = event(1, 3, Kind::Demand(false));
        t.before(&d, &r);
        r.accept(&d);
        hint(&mut r, &mut t, 2, 4);
        t.advance(u64::MAX, &r);
        assert!(t.workers[0].picks.is_empty());
    }

    #[test]
    fn missing_samples_and_nonmonotonic_clocks_invalidate_the_run() {
        let t = Trace {
            slots: (0..2).map(|_| OnceLock::new()).collect(),
            next: AtomicUsize::new(0),
        };
        t.record(42, 0, false);
        t.record(41, 0, false);
        t.record(44, 0, false);
        assert_eq!(Trial::new(&t).lost, 2);
    }

    #[test]
    fn future_pressure_can_reject_credit_but_cannot_change_pick() {
        let mut r = Replay::new(&[]);
        let mut t = trial((1..=12).map(point).collect());
        hint(&mut r, &mut t, 1, 1);
        t.advance(10, &r);
        for (at, kind) in [
            (10, Kind::Demand(false)),
            (10, Kind::Start),
            (13, Kind::Finish(true)),
            (14, Kind::Wait(9, 4)),
        ] {
            r.accept(&event(1, at, kind));
        }
        let w = &t.workers[0];
        assert_eq!(w.score(&r, &t.points).wait_us, 4);
        t.points[3].cap = true;
        let s = w.score(&r, &t.points);
        assert_eq!((s.conflict, s.wait_us), (1, 0));
        assert_eq!(w.picks[&1], 3);
    }
}
