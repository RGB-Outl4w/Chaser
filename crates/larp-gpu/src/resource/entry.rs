//! The first world list can introduce hundreds of private textures in a
//! single barrier. Prepare their driver resources on two helpers and the
//! caller. The ordinary barrier traversal still consumes every record.
use super::{Backing, Held, host_waits, prepare, resource};
use std::sync::OnceLock;
use std::sync::atomic::{AtomicUsize, Ordering};

const MIN: usize = 32;
const MAX: usize = 512;
static REMAINING: AtomicUsize = AtomicUsize::new(MAX);

fn claim(remaining: &AtomicUsize, candidates: usize) -> usize {
    remaining
        .fetch_update(Ordering::AcqRel, Ordering::Acquire, |left| {
            let n = left.min(candidates);
            (n >= MIN).then_some(left - n)
        })
        .map_or(0, |left| left.min(candidates))
}

fn independent(r: &super::Resource) -> bool {
    if r.host.placed.load(Ordering::Relaxed) {
        return false;
    }
    match r.backing {
        // As in prepare(), only Address objects can enter the alias pool.
        // A placed object still gets its own private host texture.
        Backing::Committed(_) | Backing::Placed { .. } => true,
        Backing::Address(at) => crate::regions::pool_range_of(at as usize).is_none(),
        _ => false,
    }
}

fn one(held: Held) -> bool {
    let r = resource(held.get());
    // Never block a helper on a resource already being made by a list worker.
    let Ok(mut slot) = r.host.make_lock.try_lock() else {
        return false;
    };
    if slot.pending.is_some() || !host_waits(held.get()) || !independent(r) {
        return false;
    }
    slot.pending = prepare(r).map(Box::new);
    slot.pending.is_some()
}

fn run<T: Send>(items: Vec<T>, work: impl Fn(T) -> bool + Sync) -> usize {
    let mut parts: [Vec<T>; 3] = Default::default();
    for (i, item) in items.into_iter().enumerate() {
        parts[i % 3].push(item);
    }
    let [a, b, local] = parts;
    let process = |items: Vec<T>| items.into_iter().map(&work).filter(|done| *done).count();
    std::thread::scope(|scope| {
        // If a helper cannot start, hosted() will allocate its share normally.
        let left = std::thread::Builder::new().spawn_scoped(scope, || process(a));
        let right = std::thread::Builder::new().spawn_scoped(scope, || process(b));
        let count = process(local);
        count
            + [left, right]
                .into_iter()
                .flatten()
                .map(|t| t.join().unwrap())
                .sum::<usize>()
    })
}

// Barriers may repeat an object for many subresources. Preserve first-use
// order and charge the worker budget at most once per object in this group.
fn distinct(addresses: impl Iterator<Item = usize>) -> impl Iterator<Item = usize> {
    let mut seen = std::collections::HashSet::with_capacity(MAX);
    addresses.filter(move |address| seen.insert(*address))
}

pub(crate) fn group(addresses: impl ExactSizeIterator<Item = usize>) {
    static ENABLED: OnceLock<bool> = OnceLock::new();
    if addresses.len() < MIN
        || REMAINING.load(Ordering::Relaxed) < MIN
        || crate::dlss::evaluated_count() != 1
        || !*ENABLED.get_or_init(|| std::env::var("CHASER_PARALLEL_TEXTURES").as_deref() == Ok("1"))
    {
        return;
    }
    let start = std::time::Instant::now();
    let records = addresses.len();
    let mut items = distinct(addresses)
        .filter_map(super::held_texture)
        .filter(|t| host_waits(t.get()) && independent(resource(t.get())))
        .take(MAX)
        .collect::<Vec<_>>();
    let candidates = items.len();
    let n = claim(&REMAINING, candidates);
    if n == 0 {
        if crate::perf_flags::driver_timing() {
            tracing::info!(records, candidates, "Chaser entry texture batch skipped");
        }
        return;
    }
    items.truncate(n);
    let prepared = run(items, one);
    tracing::info!(
        records,
        candidates,
        prepared,
        us = start.elapsed().as_micros() as u64,
        "Chaser entry texture batch"
    );
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn repeated_subresources_do_not_use_the_budget() {
        let records = (1..=305).flat_map(|address| [address; 4]);
        let unique: Vec<_> = distinct(records).take(MAX).collect();
        assert_eq!(unique, (1..=305).collect::<Vec<_>>());
    }

    #[test]
    fn preparation_is_bounded_across_groups_and_skips_small_sets() {
        let left = AtomicUsize::new(MAX);
        assert_eq!(claim(&left, 12), 0);
        assert_eq!(claim(&left, 305), 305);
        assert_eq!(claim(&left, 900), MAX - 305);
        assert_eq!(claim(&left, MAX), 0);
    }

    #[test]
    fn helpers_finish_before_publication_and_skip_failures() {
        use std::sync::atomic::AtomicUsize;
        let calls = [const { AtomicUsize::new(0) }; 305];
        let count = run((0..calls.len()).collect(), |i| {
            calls[i].fetch_add(1, Ordering::Relaxed);
            i % 2 == 0
        });
        assert_eq!(count, 153);
        assert!(calls.iter().all(|n| n.load(Ordering::Relaxed) == 1));
    }
}
