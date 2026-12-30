use super::*;

// The proposed keys are selected by an explicit offline scan, before play.
// Nothing in this module can enqueue a pipeline or change worker counts.
const LIMIT: usize = 8;
type Pixel = (u64, u32);
type Family<'a> = (&'a str, &'a str, u32);

#[derive(Default)]
struct Group {
    state: Option<Key>,
    mixed: bool,
    members: Vec<(Key, u64)>,
}

#[derive(Default)]
struct Scan<'a> {
    warmed: HashSet<Key>,
    groups: HashMap<Family<'a>, Group>,
    stalls: HashMap<Pixel, u64>,
    masks: HashMap<(Pixel, Key), Vec<(Key, bool)>>,
}

impl<'a> Scan<'a> {
    fn note_graphics(&mut self, family: Family<'a>, state: Key, key: Key, wait: u64) {
        let group = self.groups.entry(family).or_default();
        if group.mixed {
            return;
        }
        if *group.state.get_or_insert(state) != state || group.members.len() == LIMIT {
            group.mixed = true;
            return;
        }
        group.members.push((key, wait));
    }

    fn note_mask(&mut self, pixel: Pixel, state: Key, key: Key, known: bool, wait: u64) {
        let cost = self.stalls.entry(pixel).or_default();
        *cost = (*cost).max(wait);
        self.masks
            .entry((pixel, state))
            .or_default()
            .push((key, known));
    }

    fn ranked(self) -> Vec<(Layer, Key, u64)> {
        let mut bases = Vec::new();
        for group in self.groups.values().filter(|g| !g.mixed) {
            let hits = group.members.iter().filter(|(_, ms)| *ms >= 50).count();
            if hits == 0 {
                continue;
            }
            let cost = group.members.iter().map(|(_, ms)| *ms).max().unwrap();
            let score = cost * hits as u64 * 1000 / group.members.len() as u64;
            for &(key, ms) in &group.members {
                if ms == 0 && !self.warmed.contains(&key) {
                    bases.push((std::cmp::Reverse(score), key, cost));
                }
            }
        }
        let mut masks = Vec::new();
        for ((pixel, _), siblings) in self.masks {
            let cost = self.stalls[&pixel];
            if cost < 50 || !siblings.iter().any(|(_, known)| *known) {
                continue;
            }
            for (key, known) in siblings {
                if !known {
                    masks.push((std::cmp::Reverse(cost), key, cost));
                }
            }
        }
        let mut result = Vec::new();
        for (layer, mut candidates) in [(Layer::Base, bases), (Layer::Mask, masks)] {
            candidates.sort_unstable();
            candidates.dedup();
            result.extend(
                candidates
                    .into_iter()
                    .take(LIMIT)
                    .map(|(_, k, ms)| (layer, k, ms)),
            );
        }
        result
    }
}

// Match adjacent records by geometry entry, target count and full graphics
// state. Pipeline order is a local observation, never a rendering dependency.
type Shape<'a> = (&'a str, u32, Key);
#[derive(Clone, Copy)]
struct Entry<'a> {
    index: usize,
    key: Key,
    shape: Shape<'a>,
    warm: bool,
    mask: bool,
    wait: u64,
}

fn paired(rows: &[Entry<'_>]) -> Vec<(Layer, Key, u64)> {
    let adjacent = || {
        rows.windows(2).filter_map(|pair| {
            let (a, b) = (pair[0], pair[1]);
            (a.index + 1 == b.index && a.shape.1 == b.shape.1 && a.shape != b.shape)
                .then_some((a, b))
        })
    };
    // Limit learning to shapes with an actual expensive anchor. If any earlier
    // use of the same pair lacked the mask, the rule must abstain.
    let mut families = HashMap::new();
    for (a, b) in adjacent() {
        if a.mask && b.warm && b.wait >= 500 {
            families.insert((a.shape, b.shape), (0u64, 0usize, true));
        }
    }
    for (a, b) in adjacent() {
        if b.warm
            && let Some((cost, count, consistent)) = families.get_mut(&(a.shape, b.shape))
        {
            *cost = (*cost).max(b.wait);
            *count += 1;
            *consistent &= a.mask;
        }
    }
    let mut bases = BTreeMap::new();
    let mut masks = BTreeMap::new();
    for (a, b) in adjacent() {
        let Some(&(cost, count, true)) = families.get(&(a.shape, b.shape)) else {
            continue;
        };
        if count < 2 || b.warm {
            continue;
        }
        for e in [a, b] {
            if !e.warm && !e.mask && e.wait == 0 {
                let prior = bases.entry(e.key).or_insert(0u64);
                *prior = (*prior).max(cost);
            }
        }
        if !a.mask {
            let prior = masks.entry(a.key).or_insert(0u64);
            *prior = (*prior).max(cost);
        }
    }
    let mut result = Vec::new();
    for (layer, keys) in [(Layer::Base, bases), (Layer::Mask, masks)] {
        let mut order: Vec<_> = keys.into_iter().collect();
        order.sort_by_key(|(_, ms)| std::cmp::Reverse(*ms));
        result.extend(
            order
                .into_iter()
                .take(LIMIT)
                .map(|(key, ms)| (layer, key, ms)),
        );
    }
    result
}

// Use the existing local shader index. This offline scan owns its process and
// never creates a host pipeline or reads a title image.
pub fn observer_plan(dir: std::path::PathBuf, pairs: bool) -> std::io::Result<Vec<String>> {
    use crate::pipeline::created;
    let waits = startup::read_list(fs::File::open(dir.join("chaser-waits.txt"))?, 16_384)?;
    let waits: HashMap<_, _> = waits
        .lines()
        .take(startup::MAX_SLOW)
        .filter_map(|line| {
            let (key, ms) = line.split_once(' ')?;
            let ms = ms.parse::<u64>().ok()?.min(60_000);
            (ms >= 50).then_some((key, ms))
        })
        .collect();
    let warmed = startup::previous_keys(&dir)
        .iter()
        .filter_map(|s| Key::from_str_radix(s, 16).ok())
        .collect();
    blobs::use_pipeline_cache(dir);
    let known = created::quads();
    let shaders = created::containers();
    let names: HashMap<_, _> = shaders
        .iter()
        .filter_map(|(id, saved)| Some((id.as_str(), entry_name(saved.bytes())?)))
        .collect();
    let mut scan = Scan {
        warmed,
        ..Default::default()
    };
    let mut entries = Vec::new();
    for (index, p) in created::list().into_iter().enumerate() {
        let Some((_, pixel)) = p.shaders.iter().find(|(s, _)| *s == "pixel") else {
            continue;
        };
        let Ok(hash) = u64::from_str_radix(pixel, 16) else {
            continue;
        };
        let Some(g) = p.graphics() else { continue };
        let base = key_of(p.shaders.iter().map(|(s, h)| (*s, h.as_str())), Some(&g));
        let Ok(key) = Key::from_str_radix(&base, 16) else {
            continue;
        };
        let state = Key::from_str_radix(&key_of(std::iter::empty(), Some(&g)), 16).unwrap();
        let wait = waits.get(base.as_str()).copied().unwrap_or(0);
        let rt = g.targets.NumRenderTargets;
        if !pairs {
            scan.note_mask((hash, rt), state, key, known.contains(&base), wait);
        }
        if let Some((_, geometry)) = p
            .shaders
            .iter()
            .find(|(s, _)| *s == "mesh" || *s == "vertex")
            && let (Some(&ps), Some(&gs)) =
                (names.get(pixel.as_str()), names.get(geometry.as_str()))
        {
            if pairs {
                entries.push(Entry {
                    index,
                    key,
                    shape: (gs, rt, state),
                    warm: scan.warmed.contains(&key),
                    mask: known.contains(&base),
                    wait,
                });
            } else {
                scan.note_graphics((ps, gs, rt), state, key, wait);
            }
        }
    }
    let ranked = if pairs {
        paired(&entries)
    } else {
        scan.ranked()
    };
    Ok(ranked
        .into_iter()
        .map(|(layer, key, ms)| {
            let kind = if layer == Layer::Mask { 'q' } else { 'g' };
            format!("{kind}:{key:032x}:{ms}")
        })
        .collect())
}

#[derive(Clone, Default)]
pub(in super::super) struct Plan {
    items: Vec<Item>,
    free: u64,
}

#[derive(Clone)]
struct Item {
    layer: Layer,
    key: Key,
    cost: u64,
    row: Row,
}

impl Plan {
    pub(in super::super) fn parse(text: &str) -> Self {
        let mut items: Vec<Item> = Vec::new();
        for token in text.split_ascii_whitespace().take(2 * LIMIT) {
            let Some((kind, rest)) = token.split_once(':') else {
                continue;
            };
            let layer = match kind {
                "g" => Layer::Base,
                "q" => Layer::Mask,
                _ => continue,
            };
            let Some((raw, ms)) = rest.split_once(':') else {
                continue;
            };
            let (Ok(key), Ok(cost)) = (Key::from_str_radix(raw, 16), ms.parse::<u64>()) else {
                continue;
            };
            if raw.len() != 32
                || !raw.bytes().all(|c| c.is_ascii_hexdigit())
                || !(50..=60_000).contains(&cost)
                || items.iter().filter(|i| i.layer == layer).count() >= LIMIT
                || items.iter().any(|i| i.layer == layer && i.key == key)
            {
                continue;
            }
            items.push(Item {
                layer,
                key,
                cost: cost * 1000,
                row: Row::default(),
            });
        }
        Self { items, free: 0 }
    }

    pub(in super::super) fn targets(&self) -> impl Iterator<Item = (Key, Layer)> + '_ {
        self.items.iter().map(|i| (i.key, i.layer))
    }

    pub(in super::super) fn accept(&mut self, e: &Event) {
        if self.items.is_empty() {
            return;
        }
        for item in &mut self.items {
            if item.key == e.key
                && (item.layer == e.layer
                    || (item.layer == Layer::Mask
                        && e.layer == Layer::Normal
                        && !matches!(e.kind, Kind::Draw)))
            {
                item.row.observe(e);
            }
        }
        if e.layer != Layer::Normal
            || e.capacity != Capacity::Spare
            || self.free > e.at
            || !matches!(e.kind, Kind::Draw | Kind::Hint | Kind::Demand(_))
        {
            return;
        }
        if let Some(item) = self
            .items
            .iter_mut()
            .filter(|i| i.row.eligible() && i.row.picks[0].is_none())
            .max_by_key(|i| i.cost)
        {
            item.row.picks[0] = Some(e.at);
            self.free = e.at.saturating_add(item.cost);
        }
    }

    pub(in super::super) fn report(&self) {
        if self.items.is_empty() {
            return;
        }
        for (layer, kind) in [(Layer::Base, "graphics"), (Layer::Mask, "mask")] {
            let rows: Vec<_> = self
                .items
                .iter()
                .filter(|i| i.layer == layer)
                .map(|i| &i.row)
                .collect();
            let count = |outcome| rows.iter().filter(|r| r.outcome(0) == outcome).count();
            let proposed = rows.iter().filter(|r| r.picks[0].is_some()).count();
            for row in rows.iter().filter(|r| r.demand.is_some()) {
                let us = |t: Option<u64>| t.map_or(-1, |v| v as i64);
                tracing::info!(
                    kind,
                    frame = row.frame,
                    candidate = us(row.eligible),
                    forecast = us(row.picks[0]),
                    queue = us(row.queued),
                    start = us(row.start),
                    finish = us(row.finish),
                    demand = us(row.demand),
                    wait = us(row.wait),
                    ready = row.ready,
                    "Chaser observer planned use"
                );
            }
            let unused = rows
                .iter()
                .filter(|r| r.picks[0].is_some() && r.demand.is_none())
                .count();
            tracing::info!(
                kind,
                candidates = rows.len(),
                proposed,
                unused,
                ready = count(Outcome::Ready),
                timely_est = count(Outcome::Timely),
                late = count(Outcome::Late),
                miss = count(Outcome::Miss),
                unknown = count(Outcome::Unknown),
                "Chaser observer plan"
            );
        }
    }
}

#[cfg(test)]
mod tests {
    use super::super::tests::event;
    use super::*;

    #[test]
    fn pairs_need_consistent_mask_use_and_a_real_slow_anchor() {
        let data = |i, key, warm, mask, wait| Entry {
            index: i,
            key,
            shape: ("mesh", 6, key % 2),
            warm,
            mask,
            wait,
        };
        let mut rows = vec![
            data(0, 10, true, true, 0),
            data(1, 11, true, false, 700),
            data(2, 12, true, true, 0),
            data(3, 13, true, false, 0),
            data(4, 14, false, false, 0),
            data(5, 15, false, false, 0),
        ];
        let result = paired(&rows);
        assert!(result.contains(&(Layer::Base, 14, 700)));
        assert!(result.contains(&(Layer::Base, 15, 700)));
        assert!(result.contains(&(Layer::Mask, 14, 700)));
        assert_eq!(result.len(), 3);
        rows[1].wait = 499;
        assert!(paired(&rows).is_empty());
        rows[1].wait = 700;
        rows[2].mask = false;
        assert!(paired(&rows).is_empty());
        rows[2].mask = true;
        rows[5].index = 6;
        assert!(paired(&rows).is_empty());
        rows[5].index = 5;
        rows[5].shape.1 = 1;
        assert!(paired(&rows).is_empty());
    }

    #[test]
    fn paired_families_require_two_observations_and_respect_the_cap() {
        let mut rows = Vec::new();
        for index in 0..50usize {
            let previous = index % 2 == 0;
            rows.push(Entry {
                index,
                key: index as Key,
                shape: ("mesh", 6, (index % 2) as Key),
                warm: index < 4,
                mask: index < 4 && previous,
                wait: if index == 1 { 600 } else { 0 },
            });
        }
        let result = paired(&rows);
        for layer in [Layer::Base, Layer::Mask] {
            let unique: HashSet<_> = result
                .iter()
                .filter(|e| e.0 == layer)
                .map(|e| e.1)
                .collect();
            assert_eq!(unique.len(), LIMIT);
            assert!(unique.iter().all(|&key| key >= 4));
        }
        rows[3].warm = false;
        assert!(paired(&rows).is_empty());
    }

    #[test]
    fn ranked_candidates_skip_warmed_bases_before_the_cap() {
        let mut scan = Scan::default();
        for i in 0..10u32 {
            let family = ("pixel", "mesh", i);
            scan.note_graphics(family, 3, 100 + i as u128, 300 - i as u64);
            scan.note_graphics(family, 3, i as u128, 0);
        }
        scan.warmed.insert(0);
        let ranked = scan.ranked();
        assert_eq!(ranked.len(), LIMIT);
        assert_eq!(ranked[0], (Layer::Base, 1, 299));
        assert_eq!(ranked.last().unwrap().1, 8);
    }

    #[test]
    fn small_families_require_identical_state_and_prior_waits() {
        let mut scan = Scan::default();
        for (key, state) in [(1, 4), (2, 4), (3, 5)] {
            scan.note_graphics(
                ("pixel", "mesh", 6),
                state,
                key,
                if key == 1 { 92 } else { 0 },
            );
        }
        assert!(scan.ranked().is_empty());
        let mut scan = Scan::default();
        scan.note_graphics(("pixel", "mesh", 6), 4, 1, 92);
        scan.note_graphics(("pixel", "mesh", 6), 4, 2, 0);
        scan.note_graphics(("pixel", "mesh", 5), 4, 3, 0);
        assert_eq!(scan.ranked(), [(Layer::Base, 2, 92)]);
    }

    #[test]
    fn masks_need_a_real_sibling_and_matching_pixel_state() {
        let mut scan = Scan::default();
        scan.note_mask((1, 6), 10, 1, true, 0);
        scan.note_mask((1, 6), 10, 2, false, 0);
        scan.note_mask((1, 6), 11, 3, false, 314);
        scan.note_mask((1, 5), 10, 4, false, 314);
        scan.note_mask((9, 6), 10, 5, false, 314);
        assert_eq!(scan.ranked(), [(Layer::Mask, 2, 314)]);
    }

    #[test]
    fn shortlist_is_bounded_and_never_uses_a_future_registration() {
        let text = (1..=99)
            .map(|k| format!("g:{k:032x}:50 "))
            .collect::<String>();
        let mut plan = Plan::parse(&text);
        assert_eq!(plan.items.len(), LIMIT);
        plan.accept(&event(99, 1, Kind::Draw));
        assert_eq!(plan.items[0].row.picks[0], None);
        plan.accept(&Event {
            layer: Layer::Base,
            ..event(1, 2, Kind::Eligible)
        });
        plan.accept(&Event {
            capacity: Capacity::Ram,
            ..event(99, 3, Kind::Draw)
        });
        assert_eq!(plan.items[0].row.picks[0], None);
        plan.accept(&event(99, 4, Kind::Draw));
        assert_eq!(plan.items[0].row.picks[0], Some(4));
        plan.accept(&event(1, 6, Kind::Demand(true)));
        assert_eq!(plan.items[0].row.demand, None);
        for (t, kind) in [
            (100, Kind::Demand(false)),
            (101, Kind::Start),
            (105, Kind::Finish(true)),
            (106, Kind::Wait(7, 5)),
        ] {
            plan.accept(&Event {
                layer: Layer::Base,
                ..event(1, t, kind)
            });
        }
        assert_eq!(plan.items[0].row.outcome(0), Outcome::Timely);
        assert!(Plan::parse("g:xyz:2 m:123:4").items.is_empty());
    }
}
