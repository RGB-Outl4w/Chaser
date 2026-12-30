//! An opt-in lab schedule for a single already enabled experiment.
//! A is ordinary behavior. B permits the candidate's normal admission checks.
//! Ignore the first 60 presents of each block in analysis for in-flight work.
//! This is an observation boundary, never a new GPU signal or a reuse fence.

use std::sync::LazyLock;
use std::sync::atomic::{AtomicU64, Ordering::Relaxed};

const ORDER: &[u8; 8] = b"ABBABAAB";
const BLOCK: u64 = 360;
static HITS: [AtomicU64; 8] = [const { AtomicU64::new(0) }; 8];

#[derive(Debug, PartialEq, Clone, Copy)]
enum Mode {
    Unscheduled,
    Invalid,
    Windows { first: u64, reverse: bool },
}

static MODE: LazyLock<Mode> = LazyLock::new(|| {
    let Some(value) = std::env::var_os("CHASER_TRIAL_WINDOWS") else {
        return Mode::Unscheduled;
    };
    let flight = std::env::var("CHASER_FLIGHT_PREFIX").as_deref() == Ok("1");
    let temporal = std::env::var("CHASER_TEMPORAL_GI").as_deref() == Ok("on");
    Mode::parse(&value.to_string_lossy(), flight, temporal)
});

impl Mode {
    fn parse(value: &str, flight: bool, temporal: bool) -> Self {
        if flight != temporal
            && let Some((order @ ("abba" | "baab"), start)) = value.split_once('@')
            && start.bytes().all(|c| c.is_ascii_digit())
            && let Ok(first) = start.parse::<u64>()
            && first % 60 == 1
            && first.checked_add(ORDER.len() as u64 * BLOCK).is_some()
        {
            return Self::Windows {
                first,
                reverse: order == "baab",
            };
        }
        Self::Invalid
    }

    fn at(self, frame: u64) -> Option<Candidate> {
        match self {
            Self::Unscheduled => Some(Candidate(None)),
            Self::Invalid => None,
            Self::Windows { first, reverse } => {
                let i = usize::try_from(frame.checked_sub(first)? / BLOCK).ok()?;
                let candidate = *ORDER.get(i)? == b'B';
                (candidate != reverse).then_some(Candidate(Some(i)))
            }
        }
    }
}

#[must_use]
pub(crate) struct Candidate(Option<usize>);

impl Candidate {
    /// Count only work that actually changed after all ordinary vetoes.
    pub(crate) fn applied(self) {
        if let Some(i) = self.0 {
            HITS[i].fetch_add(1, Relaxed);
        }
    }
}

pub(crate) fn candidate() -> Option<Candidate> {
    match *MODE {
        Mode::Unscheduled => Some(Candidate(None)),
        mode => mode.at(crate::queue::presented().saturating_add(1)),
    }
}

pub(crate) fn report() {
    if let Mode::Windows { first, reverse } = *MODE {
        let counts = HITS.each_ref().map(|n| n.load(Relaxed));
        tracing::info!(first, reverse, ?counts, "Chaser trial windows");
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn schedule_never_enables_a_second_candidate_or_runs_past_its_bounds() {
        for bad in [
            "",
            "0",
            "on",
            "abba",
            "abba@0",
            "abba@+1",
            "abba@2",
            "ab@1",
            "abba@18446744073709551601",
            "abba@18446744073709551617",
        ] {
            assert_eq!(Mode::parse(bad, true, false), Mode::Invalid);
        }
        assert_eq!(Mode::parse("abba@1", true, true), Mode::Invalid);
        assert_eq!(Mode::parse("abba@1", false, false), Mode::Invalid);
        assert!(Mode::Invalid.at(1).is_none());
        assert!(Mode::Unscheduled.at(1).unwrap().0.is_none());
        for (order, reverse) in [("abba", false), ("baab", true)] {
            let first = 301;
            let mode = Mode::parse(&format!("{order}@301"), reverse, !reverse);
            assert_eq!(mode, Mode::Windows { first, reverse });
            assert!(mode.at(first - 1).is_none());
            assert!(mode.at(first + 8 * 360).is_none());
            let mut active = Vec::new();
            for i in 0..8 {
                let start = first + i * 360;
                let slot = |f| mode.at(f).and_then(|c| c.0);
                assert_eq!(slot(start), slot(start + 359));
                if let Some(which) = slot(start) {
                    active.push(which);
                }
            }
            assert_eq!(active, if reverse { [0, 3, 5, 6] } else { [1, 2, 4, 7] });
        }
    }
}
