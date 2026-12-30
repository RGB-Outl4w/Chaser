//! A TLAS name can be freed and reused before its first display callback.
//! Keep identity across in-place builds, but order them by submission, not
//! recording or callback order. A cancelled list never enters this sequence.
use std::sync::atomic::{AtomicU64, Ordering};

pub(super) fn enabled() -> bool {
    static ENABLE: std::sync::OnceLock<bool> = std::sync::OnceLock::new();
    *ENABLE.get_or_init(|| std::env::var("CHASER_RT_LIFETIME").as_deref() == Ok("1"))
}

#[derive(Default, Clone, Copy)]
pub(super) struct Stamp {
    pub life: u64,
    submitted: u64,
}

impl Stamp {
    pub fn record(previous: Option<u64>) -> Self {
        static NEXT: AtomicU64 = AtomicU64::new(1);
        Self {
            life: previous.unwrap_or_else(|| NEXT.fetch_add(1, Ordering::Relaxed)),
            submitted: 0,
        }
    }

    pub fn submit(&mut self) {
        static NEXT: AtomicU64 = AtomicU64::new(1);
        self.submitted = NEXT.fetch_add(1, Ordering::Relaxed);
    }

    pub fn accepts(self, live: Option<u64>, visible: Option<Self>) -> bool {
        self.life != 0
            && self.submitted != 0
            && live == Some(self.life)
            && visible.is_none_or(|v| v.life != self.life || self.submitted > v.submitted)
    }
}

static COUNTS: [AtomicU64; 8] = [const { AtomicU64::new(0) }; 8];

pub fn batch(title: bool, decode_requested: bool, instances: bool, positions: bool) {
    for (n, used) in COUNTS[3..]
        .iter()
        .zip([true, title, decode_requested, instances, positions])
    {
        if used {
            n.fetch_add(1, Ordering::Relaxed);
        }
    }
}

pub fn count(accepted: bool) {
    COUNTS[usize::from(!accepted)].fetch_add(1, Ordering::Relaxed);
}

pub fn copied() {
    COUNTS[2].fetch_add(1, Ordering::Relaxed);
}

pub(crate) fn report() {
    if enabled() {
        let [
            published,
            rejected,
            copied,
            batches,
            title_scratch,
            decode_requested,
            instances,
            positions,
        ] = COUNTS.each_ref().map(|n| n.swap(0, Ordering::Relaxed));
        if published + rejected + copied + batches > 0 {
            tracing::info!(
                published,
                rejected,
                copied,
                batches,
                title_scratch,
                decode_requested,
                instances,
                positions,
                "Chaser RT lifetime"
            );
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    #[ignore = "isolated D3D12 host and CHASER_RT_LIFETIME=1"]
    fn actual_remake_holds_old_reader_and_rejects_reuse() {
        use super::super::{Remake, Shown, Structure, buffer, ended, gone, heap_slots, map, put};
        use std::sync::Arc;
        use windows::Win32::Graphics::Direct3D12::D3D12_RESOURCE_STATE_UNORDERED_ACCESS;

        assert!(enabled());
        let resource = buffer(
            4096,
            D3D12_RESOURCE_STATE_UNORDERED_ACCESS,
            "TLAS owner test",
        )
        .unwrap();
        // SAFETY: a live buffer. No AS data is read or dispatched by this test.
        let dest = unsafe { resource.GetGPUVirtualAddress() };
        let record = || {
            let mut guard = map();
            let m = guard.get_or_insert_with(Default::default);
            let ranges = Arc::new(Vec::new());
            let reader = Arc::downgrade(&ranges);
            put(
                m,
                dest,
                Structure {
                    submitted: None,
                    stamp: Stamp::default(),
                    resource: resource.clone(),
                    gpu: dest,
                    size: 4096,
                    lease: None,
                    span: None,
                    top: true,
                    updatable: false,
                    build_flags: 0,
                    geom_sig: 0,
                    holds: None,
                    range: None,
                    ranges: Some(ranges),
                    compactable: false,
                    compacted: None,
                    updated: None,
                },
            );
            (Shown::snapshot(&m[&dest]), reader)
        };
        let release = || {
            let old = gone(map().as_mut().unwrap(), dest);
            ended(dest, old);
        };
        let complete = |s| {
            drop(Remake {
                dest,
                shown: Some(s),
            })
        };
        let visible = || heap_slots().as_ref().unwrap().built.get(&dest).cloned();
        let (mut a, old) = record();
        a.stamp.submit();
        complete(a);
        let reader = visible().unwrap();
        let (mut b, _) = record();
        b.stamp.submit();
        let (mut c, _) = record();
        c.stamp.submit();
        let latest = c.stamp.submitted;
        complete(c);
        complete(b);
        assert_eq!(visible().unwrap().stamp.submitted, latest);
        assert!(old.upgrade().is_some());
        drop(reader);
        assert!(old.upgrade().is_none());
        let (mut late, _) = record();
        late.stamp.submit();
        release();
        let (mut fresh, _) = record();
        complete(late);
        assert!(visible().is_none());
        fresh.stamp.submit();
        complete(fresh);
        assert!(visible().is_some());
        release();
    }

    #[test]
    fn late_completion_cannot_resurrect_a_released_or_reused_address() {
        let mut a = Stamp::record(None);
        a.submit();
        let mut b = Stamp::record(None);
        b.submit();
        assert!(!a.accepts(None, None));
        assert!(!a.accepts(Some(b.life), None));
        assert!(!a.accepts(Some(b.life), Some(b)));
        assert!(b.accepts(Some(b.life), Some(a)));
    }

    #[test]
    fn submission_order_survives_replay_cancellation_and_late_completion() {
        let mut a = Stamp::record(None);
        let live = Some(a.life);
        let mut b = Stamp::record(live);
        let mut c = Stamp::record(live);
        assert!(!c.accepts(live, None));
        b.submit();
        a.submit();
        assert!(a.accepts(live, Some(b)));
        assert!(!b.accepts(live, Some(a)));
        c.submit();
        assert!(!a.accepts(live, Some(c)));
        b.submit();
        assert!(b.accepts(live, Some(c)));
        assert!(!b.accepts(live, Some(b)));
    }
}
