//! Chaser experiment based on VODKA #678. Keep the existing relay and
//! completion rules. Only change how the ready prefix is taken under LINE.
use super::{Late, Line};

impl Line {
    pub(super) fn take_ready(
        &mut self,
        completed: [u64; 2],
        items: &mut Vec<Late>,
    ) -> Result<(), (usize, u64)> {
        debug_assert!(!self.line.is_empty() && items.is_empty() && self.in_hand.is_empty());
        // Writes and signals follow their flight. Even a completed flight on
        // the other queue must stay behind the first outstanding fence.
        let blocked = self
            .line
            .iter()
            .enumerate()
            .find_map(|(i, item)| match item {
                Late::Run(f) if f.fence > completed[f.queue] => Some((i, f.queue, f.fence)),
                _ => None,
            });
        match blocked {
            Some((0, queue, fence)) => return Err((queue, fence)),
            Some((n, ..)) => items.extend(self.line.drain(..n)),
            None => std::mem::swap(items, &mut self.line),
        }
        self.settling = true;
        self.in_hand
            .extend(items.iter().filter_map(|item| match item {
                Late::Write(at, what, bytes, _) => Some((*at, *what, *bytes)),
                _ => None,
            }));
        Ok(())
    }
}

/// Time both implementations from the first nonempty scan through unlock.
/// Exclude lock acquisition, idle waits, GPU fence waits and landing work.
#[derive(Default)]
pub(super) struct Timing {
    scans: u32,
    blocked: u32,
    taken: usize,
    elapsed: std::time::Duration,
}

impl Timing {
    pub(super) fn record(&mut self, elapsed: std::time::Duration, taken: usize) {
        self.scans += 1;
        self.blocked += u32::from(taken == 0);
        self.taken += taken;
        self.elapsed += elapsed;
        if self.scans == 4096 {
            tracing::info!(
                scans = self.scans,
                blocked = self.blocked,
                taken = self.taken,
                total_ns = self.elapsed.as_nanos() as u64,
                "Chaser relay scans"
            );
            *self = Self::default();
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::queue::Written;

    fn flight(queue: usize, fence: u64) -> Late {
        Late::Run(super::super::Flight {
            number: fence,
            queue,
            fence,
            lists: vec![],
            order: vec![],
            card: None,
            back: vec![],
            closed: vec![],
            backs: vec![],
            touch: None,
            layers: vec![],
            sent_at: Default::default(),
        })
    }

    #[test]
    fn blocked_front_partial_and_full_retirement_keep_writes_and_signals_ordered() {
        let mut line = Line {
            line: vec![
                flight(0, 4),
                Late::Write(11, Written::Value(22), 8, 4),
                Late::Signal(1, 2),
                flight(1, 3),
                flight(0, 5),
                Late::Write(33, Written::Value(44), 4, 5),
            ],
            written: vec![],
            by_copy: vec![],
            lists: 3,
            settling: false,
            poke: false,
            landed: vec![],
            in_hand: vec![],
        };
        let mut items = Vec::with_capacity(8);
        let spare = items.as_ptr();
        assert_eq!(line.take_ready([3, 2], &mut items), Err((0, 4)));
        assert!(!line.settling && line.in_hand.is_empty() && items.is_empty());
        line.take_ready([5, 2], &mut items).unwrap();
        assert!(line.settling);
        assert_eq!(items.as_ptr(), spare);
        assert!(matches!(
            items[..],
            [Late::Run(_), Late::Write(11, _, 8, 4), Late::Signal(1, 2)]
        ));
        assert!(matches!(line.in_hand[..], [(11, Written::Value(22), 8)]));
        assert_eq!(line.lists, 3); // Recount only after landing.
        items.clear();
        line.in_hand.clear();
        line.settling = false;
        assert_eq!(line.take_ready([5, 2], &mut items), Err((1, 3)));
        let original = line.line.as_ptr();
        line.take_ready([5, 3], &mut items).unwrap();
        assert_eq!(items.as_ptr(), original);
        assert_eq!(line.line.as_ptr(), spare);
        assert!(line.line.is_empty());
        assert!(
            matches!(&items[..], [Late::Run(a), Late::Run(b), Late::Write(33, _, 4, 5)]
            if (a.queue, b.queue) == (1, 0))
        );
        assert!(matches!(line.in_hand[..], [(33, Written::Value(44), 4)]));
    }
}
