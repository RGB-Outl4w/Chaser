//! Reuse an entire indirect work set after a detached submission has landed.
//! No sharing between recordings, and no new fence or resource transitions.
use super::{HostList, ID3D12Resource};
use std::sync::atomic::{AtomicU64, Ordering::Relaxed};
use std::sync::{LazyLock, Mutex, OnceLock};

static ENABLED: LazyLock<bool> =
    LazyLock::new(|| std::env::var("CHASER_INDIRECT_POOL").as_deref() == Ok("1"));
const ARG_BYTES: u64 = 64 << 10;
const LIMIT: usize = 256;

struct Set<T> {
    mapped: (T, usize),
    card: T,
    args: T,
}
static IDLE: Mutex<Vec<Set<ID3D12Resource>>> = Mutex::new(Vec::new());
static HITS: AtomicU64 = AtomicU64::new(0);
static MISSES: AtomicU64 = AtomicU64::new(0);
static FULL: AtomicU64 = AtomicU64::new(0);

// All three objects must be transferable, otherwise leave the list intact.
// In particular, keep the old fallback on a failed allocation and leave
// larger argument buffers on their original lists.
fn detach<T>(
    mapped: &mut OnceLock<Option<(T, usize)>>,
    card: &mut OnceLock<Option<T>>,
    args: &mut Option<(T, u64)>,
) -> Option<Set<T>> {
    if args.as_ref()?.1 != ARG_BYTES {
        return None;
    }
    mapped.get()?.as_ref()?;
    card.get()?.as_ref()?;
    Some(Set {
        mapped: mapped.take().flatten()?,
        card: card.take().flatten()?,
        args: args.take()?.0,
    })
}

impl HostList {
    /// Called only from list::recycle after release() cleared deferred
    /// pointers and the flight completed. Never detach on close or reset.
    pub(crate) fn recycle_indirect(&mut self) {
        if !*ENABLED || self.budget.get().is_none() {
            return;
        }
        let mut idle = IDLE.lock().unwrap_or_else(|e| e.into_inner());
        if idle.len() >= LIMIT {
            FULL.fetch_add(1, Relaxed);
            return;
        }
        let args = self
            .indirect_args
            .get_mut()
            .unwrap_or_else(|e| e.into_inner());
        if let Some(set) = detach(&mut self.budget, &mut self.card_budget, args) {
            idle.push(set);
        }
    }

    /// Only called by the mapped budget initializer. The first clamp
    /// still runs the original CPU accounting, GPU zero and copy back.
    pub(super) fn reuse_indirect(&self) -> Option<(ID3D12Resource, usize)> {
        if !*ENABLED {
            return None;
        }
        let mut args = self.indirect_args.lock().unwrap_or_else(|e| e.into_inner());
        let mapped = restore(&self.card_budget, &mut args, || {
            let set = IDLE.lock().unwrap_or_else(|e| e.into_inner()).pop();
            if set.is_none() {
                MISSES.fetch_add(1, Relaxed);
            }
            set
        })?;
        HITS.fetch_add(1, Relaxed);
        Some(mapped)
    }
}

// Never overwrite a list's own resources or change an established fallback.
// The mapped budget OnceLock serializes callers. The card initializer only
// runs after this returns, and the argument slot is exclusively held.
fn restore<T>(
    card: &OnceLock<Option<T>>,
    args: &mut Option<(T, u64)>,
    take: impl FnOnce() -> Option<Set<T>>,
) -> Option<(T, usize)> {
    if card.get().is_some() || args.is_some() {
        return None;
    }
    let set = take()?;
    card.set(Some(set.card)).ok()?;
    *args = Some((set.args, ARG_BYTES));
    Some(set.mapped)
}

pub(crate) fn sample() {
    if *ENABLED {
        let idle = IDLE.try_lock().ok().map(|sets| sets.len());
        tracing::info!(
            frame = crate::frame::current(),
            idle,
            hits = HITS.load(Relaxed),
            misses = MISSES.load(Relaxed),
            full = FULL.load(Relaxed),
            "Chaser indirect sets"
        );
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn only_a_complete_standard_set_moves_once() {
        let mut mapped = OnceLock::from(Some((1, 123)));
        let mut card = OnceLock::from(Some(2));
        let mut args = Some((3, 2 * ARG_BYTES));
        assert!(detach(&mut mapped, &mut card, &mut args).is_none());
        assert_eq!(args.take().unwrap(), (3, 2 * ARG_BYTES));
        assert!(detach(&mut mapped, &mut card, &mut args).is_none());
        args = Some((3, ARG_BYTES));
        let mut fallback = OnceLock::from(None);
        assert!(detach(&mut mapped, &mut fallback, &mut args).is_none());
        assert_eq!(fallback.get(), Some(&None));
        let set = detach(&mut mapped, &mut card, &mut args).unwrap();
        assert_eq!((set.mapped, set.card, set.args), ((1, 123), 2, 3));
        assert!(mapped.get().is_none() && card.get().is_none() && args.is_none());
        assert!(detach(&mut mapped, &mut card, &mut args).is_none());
        assert_eq!(restore(&card, &mut args, || None), None);
        assert_eq!(restore(&card, &mut args, || Some(set)), Some((1, 123)));
        assert_eq!(card.get(), Some(&Some(2)));
        assert_eq!(args, Some((3, ARG_BYTES)));
        assert!(restore(&card, &mut args, || panic!("already attached")).is_none());
    }

    #[test]
    fn existing_or_fallback_buffers_do_not_consume_a_set() {
        let mut args = Some((1, ARG_BYTES));
        let empty = OnceLock::new();
        assert!(restore(&empty, &mut args, || panic!("existing arguments")).is_none());
        assert_eq!(args.take(), Some((1, ARG_BYTES)));
        let fallback = OnceLock::from(None);
        assert!(restore(&fallback, &mut args, || panic!("mapped fallback")).is_none());
    }
}
