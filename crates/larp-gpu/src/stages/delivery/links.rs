//! Opt-in per-frame timeline. One clock for recording, submission, SDK state
//! and presentation. No GPU waits, image access, new SDK calls or COM holds.
use std::hash::{BuildHasher, RandomState};
use std::sync::LazyLock;
use windows::Win32::Graphics::Dxgi::{
    DXGI_FRAME_STATISTICS_MEDIA, IDXGISwapChain3, IDXGISwapChainMedia,
};
use windows::core::Interface;
use windows_sys::Win32::System::Performance::{QueryPerformanceCounter, QueryPerformanceFrequency};

pub(crate) fn enabled() -> bool {
    static ON: LazyLock<bool> = LazyLock::new(|| {
        *super::ENABLED && std::env::var("CHASER_FRAME_LINKS").as_deref() == Ok("1")
    });
    *ON
}

/// A per-process alias, never a serializable pointer or a lifetime guarantee.
pub(crate) fn alias(value: usize) -> u64 {
    static KEY: LazyLock<RandomState> = LazyLock::new(RandomState::new);
    if value == 0 { 0 } else { KEY.hash_one(value) }
}

pub(crate) fn stamp() -> i64 {
    if !enabled() {
        return 0;
    }
    let mut counter = 0;
    // SAFETY: valid output storage. QPC is shared across threads.
    unsafe { QueryPerformanceCounter(&mut counter) };
    counter
}

#[derive(Clone, Copy, Default)]
pub(crate) struct Source {
    pub list: u64,
    pub recorded: i64,
    pub submitted: i64,
    pub planes: [u64; 3],
    pub motion: u64,
}

impl Source {
    pub(crate) fn new(list: u64, planes: Option<[usize; 3]>, motion: usize) -> Self {
        if !enabled() {
            return Self::default();
        }
        Self {
            list,
            recorded: stamp(),
            submitted: 0,
            planes: planes.unwrap_or_default().map(alias),
            motion: alias(motion),
        }
    }
}

pub(super) fn present(sample: super::Sample, chain: &IDXGISwapChain3, begin: i64, end: i64) {
    if !enabled() {
        return;
    }
    static FREQ: LazyLock<i64> = LazyLock::new(|| {
        let mut f = 0;
        // SAFETY: valid output storage.
        unsafe { QueryPerformanceFrequency(&mut f) };
        f
    });
    // SAFETY: synchronous queries under the presenter lock, no retained references.
    let last = unsafe { chain.GetLastPresentCount() }.ok();
    let (count, refresh) = sample.stats.unwrap_or_default();
    let tag = sample.tag;
    let observed = stamp();
    tracing::info!(
        frame = sample.frame,
        id = sample.id,
        begin,
        end,
        observed,
        hz = *FREQ,
        focused = sample.focused,
        ok = sample.ok,
        tagged = tag.is_some(),
        reset = tag.is_some_and(|t| t.reset),
        hudless = tag.is_some_and(|t| t.hudless),
        // Since the preceding successful SDK query. This is not a prediction.
        previous_outputs = tag.and_then(|t| t.outputs).map_or(-1, i64::from),
        valid = sample.stats.is_some(),
        count,
        refresh,
        last = last.map_or(-1, i64::from),
        tick_us = sample.tick_us.unwrap_or(0),
        "Chaser frame link"
    );
}

#[derive(Clone, Copy, Eq, PartialEq)]
pub(crate) struct Media {
    pub count: u32,
    pub refresh: u32,
    pub sync_refresh: u32,
    pub sync_qpc: i64,
    pub composition: i32,
}

/// A counter observation, never evidence of a distinct pose. SyncQPCTime
/// belongs to SyncRefreshCount, not necessarily PresentRefreshCount.
pub(crate) fn media(chain: &IDXGISwapChain3) -> Option<Media> {
    if !enabled() {
        return None;
    }
    let media = chain.cast::<IDXGISwapChainMedia>().ok()?;
    let mut stats = DXGI_FRAME_STATISTICS_MEDIA::default();
    // SAFETY: the caller holds the presenter lock for the entire query.
    unsafe { media.GetFrameStatisticsMedia(&mut stats) }.ok()?;
    Some(Media {
        count: stats.PresentCount,
        refresh: stats.PresentRefreshCount,
        sync_refresh: stats.SyncRefreshCount,
        sync_qpc: stats.SyncQPCTime,
        composition: stats.CompositionMode.0,
    })
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn aliases_are_local_and_preserve_missing_values() {
        assert_eq!(alias(0), 0);
        assert_eq!(alias(1234), alias(1234));
        assert_ne!(alias(1234), alias(5678));
    }
}
