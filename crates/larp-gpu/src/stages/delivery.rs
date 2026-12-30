//! FrameCheck only. Attribute Streamline's existing state query to the
//! preceding Present. Querying the SDK again would consume its counters.
pub(crate) mod links;

use std::cell::Cell;
use std::sync::{LazyLock, Mutex};
use std::time::{Duration, Instant};
use windows::Win32::Foundation::HWND;
use windows::Win32::Graphics::Dxgi::{DXGI_FRAME_STATISTICS, IDXGISwapChain3};
use windows::Win32::UI::WindowsAndMessaging::GetForegroundWindow;

static ENABLED: LazyLock<bool> =
    LazyLock::new(|| std::env::var("CHASER_FRAME_CHECK").as_deref() == Ok("1"));
pub(crate) fn probing() -> bool {
    static PROBE: LazyLock<bool> =
        LazyLock::new(|| *ENABLED && std::env::var("CHASER_FRAME_PROBE").as_deref() == Ok("1"));
    *PROBE
}
const RING: usize = 32;
static TICKS: Mutex<[Option<(u64, Instant)>; RING]> = Mutex::new([None; RING]);

pub(crate) fn tick(id: u64) {
    if *ENABLED {
        TICKS.lock().unwrap_or_else(|e| e.into_inner())[id as usize % RING] =
            Some((id, Instant::now()));
    }
}

#[derive(Clone, Copy, Default)]
struct Tag {
    id: u64,
    outputs: Option<u32>,
    hudless: bool,
    reset: bool,
}
thread_local! { static TAG: Cell<Option<Tag>> = const { Cell::new(None) }; }

pub(crate) fn tagged(id: u64, state: Option<(u32, u32, u32)>, hudless: bool, reset: bool) {
    if *ENABLED {
        let outputs = state.and_then(|(status, n, _)| (status == 0).then_some(n));
        TAG.set(Some(Tag {
            id,
            outputs,
            hudless,
            reset,
        }));
    }
}

#[derive(Clone, Copy, Default)]
struct Sample {
    frame: u64,
    id: u64,
    tag: Option<Tag>,
    focused: bool,
    ok: bool,
    stats: Option<(u32, u32)>,
    tick_us: Option<u64>,
    fg_us: u64,
    present_us: u64,
}

#[derive(Default)]
struct Block {
    first: u64,
    count: u64,
    focused: u64,
    ok: u64,
    ids: u64,
    ticks: u64,
    tick_us: u64,
    peak_tick_us: u64,
    fg_us: u64,
    present_us: u64,
    covered: u64,
    outputs: u64,
    singles: u64,
    doubles: u64,
    hudless: u64,
    resets: u64,
    dxgi: u64,
    presents: u64,
    refreshes: u64,
}

impl Block {
    fn push(&mut self, current: Sample, next: Sample) -> bool {
        if current.frame % 60 == 1 {
            *self = Self {
                first: current.frame,
                ..Self::default()
            };
        }
        if self.first == 0
            || current.frame != self.first + self.count
            || next.frame != current.frame + 1
        {
            *self = Self::default();
            return false;
        }
        self.count += 1;
        self.focused += u64::from(current.focused);
        self.ok += u64::from(current.ok);
        // Loading frames can take their own Reflex number while a tick
        // is still in flight. A rising number alone can skip that tick.
        let consecutive = current.id != 0 && current.id.checked_add(1) == Some(next.id);
        self.ids += u64::from(consecutive);
        self.fg_us += current.fg_us;
        self.present_us += current.present_us;
        if let Some(us) = current.tick_us {
            self.ticks += 1;
            self.tick_us += us;
            self.peak_tick_us = self.peak_tick_us.max(us);
        }
        if let Some(tag) = current.tag {
            self.hudless += u64::from(tag.hudless);
            self.resets += u64::from(tag.reset);
            if consecutive && current.focused && next.focused && current.ok && next.ok
                && !tag.reset && tag.outputs.is_some()
                && let Some(n) = next.tag.filter(|t| !t.reset).and_then(|t| t.outputs)
            {
                self.covered += 1;
                self.outputs += u64::from(n);
                self.singles += u64::from(n == 1);
                self.doubles += u64::from(n == 2);
            }
        }
        // Counter deltas can include queued frames. Reject disjoint samples
        // and counter resets. A static zero reading gives no display evidence.
        if let (Some((a, r)), Some((b, s))) = (current.stats, next.stats)
            && b >= a
            && s >= r
        {
            self.dxgi += 1;
            self.presents += u64::from(b - a);
            self.refreshes += u64::from(s - r);
        }
        self.count == 60
    }

    fn log(&self) {
        tracing::info!(
            first = self.first,
            focused = self.focused,
            ok = self.ok,
            ids = self.ids,
            ticks = self.ticks,
            tick_us = self.tick_us,
            peak_tick_us = self.peak_tick_us,
            fg_us = self.fg_us,
            present_us = self.present_us,
            covered = self.covered,
            outputs = self.outputs,
            singles = self.singles,
            doubles = self.doubles,
            hudless = self.hudless,
            resets = self.resets,
            dxgi = self.dxgi,
            presents = self.presents,
            refreshes = self.refreshes,
            "Chaser delivery"
        );
    }
}

#[derive(Default)]
pub(crate) struct Probe {
    last: Option<Sample>,
    block: Block,
}

impl Probe {
    pub(crate) fn frame(&self) -> Option<u64> {
        self.last.map(|s| s.frame)
    }

    pub(crate) fn present(
        &mut self,
        frame: u64,
        hwnd: HWND,
        chain: &IDXGISwapChain3,
        ok: bool,
        fg_us: u64,
        present_us: u64,
        stamps: (i64, i64),
    ) {
        if !*ENABLED {
            return;
        }
        let now = Instant::now();
        let id = crate::reflex::presenting_frame();
        let tick_us = TICKS.lock().unwrap_or_else(|e| e.into_inner())[id as usize % RING]
            .filter(|(token, _)| *token == id && id != 0)
            .map(|(_, start)| now.duration_since(start).as_micros() as u64);
        // SAFETY: GetForegroundWindow has no preconditions. Null counts as unconfirmed.
        let focused = unsafe { GetForegroundWindow() == hwnd };
        let stats = stats(chain);
        if frame == 1501 && std::env::var("CHASER_DISPLAY_TIMINGS").as_deref() == Ok("1") {
            if let Err(error) = std::thread::Builder::new()
                .name("Chaser DXGI".into())
                .spawn(sample_display)
            {
                tracing::warn!(%error, "Chaser could not start display timing");
            }
        }
        let current = Sample {
            frame,
            id,
            tag: TAG.take().filter(|t| t.id == id && id != 0),
            focused,
            ok,
            stats,
            tick_us,
            fg_us,
            present_us,
        };
        links::present(current, chain, stamps.0, stamps.1);
        if probing() {
            crate::framewarp::observer::focus(focused && ok);
            if frame % 60 == 0 {
                let [origin, origin_timeout, blank, blank_timeout, flip, flip_timeout] = crate::frame::take_wait_counts();
                tracing::info!(frame, origin, origin_timeout, blank, blank_timeout, flip, flip_timeout,
                    "Chaser frame events");
            }
            if current.tag.is_some_and(|tag| tag.reset) {
                tracing::info!(frame, id, "Chaser FG reset");
            }
        }
        if let Some(last) = self.last.replace(current)
            && self.block.push(last, current)
        {
            self.block.log();
        }
    }
}

pub(crate) fn stats(chain: &IDXGISwapChain3) -> Option<(u32, u32)> {
    let mut stats = DXGI_FRAME_STATISTICS::default();
    // SAFETY: both callers hold the presenter lock for the entire query.
    unsafe { chain.GetFrameStatistics(&mut stats) }.ok()?;
    Some((stats.PresentCount, stats.PresentRefreshCount))
}

#[derive(Default)]
struct Cadence {
    last: Option<(u32, u32)>,
    histogram: [u32; 18],
    missed: u64,
    disjoint: u32,
    longest: u32,
}

impl Cadence {
    fn record(&mut self, current: Option<(u32, u32)>) {
        let previous = std::mem::replace(&mut self.last, current);
        let Some((count, refresh)) = current else {
            self.disjoint += 1;
            return;
        };
        let Some((n, r)) = previous else { return };
        if count < n || refresh < r {
            self.disjoint += 1;
        } else if count - n == 1 {
            let gap = refresh - r;
            self.histogram[gap.min(17) as usize] += 1;
            self.longest = self.longest.max(gap);
        } else if count > n {
            // The individual refresh timestamps are unknown. Never distribute them evenly.
            self.missed += u64::from(count - n);
        }
    }
}

fn sample_display() {
    let Some(host) = crate::host::host() else {
        return;
    };
    let mut cadence = Cadence::default();
    let start = Instant::now();
    let mut last = 0;
    let (mut busy, mut polls, mut unavailable) = (0u64, 0u64, 0u64);
    let mut media = Cadence::default();
    let mut previous = None;
    let mut media_valid = 0u64;
    while start.elapsed() < Duration::from_secs(190) {
        if let Some((frame, stats, output)) = host.delivery_stats() {
            if !(1501..=6000).contains(&frame) {
                break;
            }
            last = frame;
            polls += 1;
            unavailable += u64::from(stats.is_none());
            cadence.record(stats);
            if links::enabled() {
                let key = output.map(|m| (m.count, m.refresh));
                media.record(key);
                media_valid += u64::from(key.is_some());
                if (stats, key) != previous.unwrap_or_default() {
                    let at = links::stamp();
                    let (dx, refresh) = stats.unwrap_or_default();
                    let (count, screen) = key.unwrap_or_default();
                    tracing::info!(
                        frame, at, valid = stats.is_some(), dx, refresh, media = key.is_some(),
                        count, screen, sync = output.map_or(0, |m| m.sync_refresh),
                        reference = output.map_or(0, |m| m.sync_qpc),
                        mode = output.map_or(-1, |m| m.composition), "Chaser output link"
                    );
                }
                previous = Some((stats, key));
            }
        } else {
            busy += 1;
        }
        std::thread::sleep(Duration::from_millis(if probing() { 1 } else { 2 }));
    }
    if links::enabled() {
        tracing::info!(media_valid, polls, missed = media.missed, disjoint = media.disjoint,
            longest = media.longest, refresh_intervals = ?media.histogram, "Chaser media cadence");
    }
    tracing::info!(
        last, missed = cadence.missed, disjoint = cadence.disjoint, longest = cadence.longest, polls, busy, unavailable,
        refresh_intervals = ?cadence.histogram, "Chaser DXGI cadence"
    );
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn cadence_only_counts_consecutive_display_updates() {
        let mut c = Cadence::default();
        for reading in [
            Some((1, 10)),
            Some((1, 10)),
            Some((2, 14)),
            Some((4, 22)),
            None,
            Some((5, 26)),
            Some((1, 2)),
            Some((2, 22)),
        ] {
            c.record(reading);
        }
        assert_eq!((c.missed, c.disjoint, c.longest), (2, 2, 20));
        assert_eq!(
            (
                c.histogram[4],
                c.histogram[17],
                c.histogram.iter().sum::<u32>()
            ),
            (1, 1, 2)
        );
    }
    fn sample(frame: u64, outputs: Option<u32>) -> Sample {
        Sample {
            frame,
            id: frame,
            tag: Some(Tag {
                id: frame,
                outputs,
                hudless: true,
                reset: frame == 1,
            }),
            focused: true,
            ok: true,
            ..Sample::default()
        }
    }

    #[test]
    fn output_is_from_next_query_and_partial_blocks_are_discarded() {
        let mut b = Block::default();
        for f in 1..=60 {
            assert_eq!(b.push(sample(f, Some(1)), sample(f + 1, Some(2))), f == 60);
        }
        assert_eq!(
            (b.outputs, b.doubles, b.hudless, b.resets),
            (118, 59, 60, 1)
        );
        assert!(!b.push(sample(61, Some(2)), sample(63, Some(2))));
        assert!(!b.push(sample(63, Some(2)), sample(64, Some(2))));
        assert_eq!(b.count, 0);
    }

    #[test]
    fn no_generated_output_credit_across_a_loading_flip_or_focus_boundary() {
        let mut b = Block::default();
        let mut first = sample(1, Some(2));
        first.tag.as_mut().unwrap().reset = false;
        let mut skipped = sample(2, Some(2));
        skipped.id = 3;
        b.push(first, skipped);
        let mut earlier = sample(3, Some(2));
        earlier.id = 2;
        b.push(skipped, earlier);
        b.push(earlier, sample(4, Some(2)));
        assert_eq!((b.ids, b.covered, b.outputs), (0, 0, 0));
        b.push(sample(4, Some(2)), Sample { focused: false, ..sample(5, Some(2)) });
        assert_eq!((b.ids, b.covered), (1, 0));
    }

    #[test]
    fn missing_state_focus_and_disjoint_statistics_are_never_inferred() {
        let mut b = Block::default();
        let a = Sample {
            stats: Some((4, 20)),
            focused: false,
            ..sample(1, None)
        };
        let c = Sample {
            stats: Some((2, 24)),
            ..sample(2, Some(4))
        };
        b.push(a, c);
        assert_eq!((b.focused, b.covered, b.dxgi, b.outputs), (0, 0, 0, 0));
        b.push(
            c,
            Sample {
                stats: Some((4, 32)),
                tag: None,
                id: 2,
                ..sample(3, None)
            },
        );
        assert_eq!((b.ids, b.covered, b.presents, b.refreshes), (1, 0, 2, 8));
    }
}
