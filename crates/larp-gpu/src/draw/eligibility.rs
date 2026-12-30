//! Opt-in Phase 10C.4 probe. Read ordinary post-bind records only. Never
//! stage a descriptor, look up a lazy shadow or touch a title resource pointer.
use super::{DecodedRecord, HostPipeline, Root, State, View, table_record};
use crate::{
    descriptor, heapfeed,
    shader_replace::bindings::{Plan, probe_plans},
};
use std::collections::BTreeMap;
use std::sync::{Mutex, OnceLock};

// Counts are keyed by register and route. Sizes describe the view, never
// the backing allocation. Keep values bounded even with a corrupt descriptor.
#[derive(Clone, Copy, PartialEq, Eq, Ord, PartialOrd)]
struct Detail {
    class: &'static str,
    reg: u32,
    source: &'static str,
    len: u64,
    need: u32,
    alignment: Option<u64>,
}

fn detail(class: &'static str, reg: u32, record: &Option<DecodedRecord>, need: u32) -> Detail {
    let mut d = Detail {
        class,
        reg,
        source: "unresolved",
        len: 0,
        need,
        alignment: None,
    };
    let Some((a, n)) = record.as_ref().and_then(raw_range) else {
        if let Some(DecodedRecord::Staged(r)) = record
            && let Some(View::Shader(_, words)) = descriptor::view_of_record(r)
        {
            d.source = "resource";
            if let Some(n) = words.as_ref().and_then(descriptor::host::probe_srv_len) {
                d.len = n;
                d.source = "resource_srv";
            }
        }
        return d;
    };
    d.len = n;
    if a == 0 || n == 0 || a.checked_add(n).is_none() {
        d.source = "empty";
        return d;
    }
    let size = if need == 0 { n } else { n.min(need.into()) };
    if let Some(s) = heapfeed::copy_holding(a, size) {
        d.alignment = Some(s.gpu(a) % 256);
        d.source = match heapfeed::card_overlap(a, size) {
            Some(false) => "fed",
            Some(true) => "fed_owned",
            None => "fed_unspecified",
        };
        return d;
    }
    let from = a as usize;
    let size = size as usize;
    d.source = if crate::pieces::holds(a, n) {
        "piece"
    } else if crate::regions::touches_taken(from, size) {
        "taken"
    } else if crate::regions::touches_owned(from, size) {
        "gpu_region"
    } else if crate::host::flights_write(from, from + size) {
        "in_flight"
    } else {
        "other"
    };
    d.alignment = crate::shadow::probe_copy(a, size as u64).map(|(gpu, _)| gpu % 256);
    d
}

struct Probe {
    plans: [(&'static str, Plan); 4],
    totals: Mutex<[Counts; 4]>,
}

fn probe() -> Option<&'static Probe> {
    static PROBE: OnceLock<Option<Probe>> = OnceLock::new();
    PROBE
        .get_or_init(|| {
            if std::env::var("CHASER_BIND_PROBE").as_deref() != Ok("1") {
                return None;
            }
            match probe_plans() {
                Ok(plans) => {
                    tracing::info!("Chaser binding probe enabled, ordinary pipelines");
                    Some(Probe {
                        plans,
                        totals: Mutex::new(Default::default()),
                    })
                }
                Err(error) => {
                    tracing::warn!(%error,"Chaser binding probe disabled");
                    None
                }
            }
        })
        .as_ref()
}

#[derive(Default)]
struct Counts {
    details: BTreeMap<Detail, u64>,
    omitted: u64,
    calls: u64,
    indirect: u64,
    replaced: u64,
    clean: u64,
    cb_ok: u64,
    raw_ok: u64,
    views_ok: u64,
    cb_fed: u64,
    cb_owned: u64,
    cb_unaligned: u64,
    cb_short: u64,
    cb_unknown: u64,
    cb_bad: u64,
    raw_fed: u64,
    raw_shift: u64,
    raw_short: u64,
    raw_invalid: u64,
    raw_unknown: u64,
    missing: u64,
    shape: u64,
    changed: u64,
    layout: u64,
    cb_mask: u32,
    srv_mask: u32,
    table_mask: u32,
    uav_mask: u32,
}

#[derive(Clone, Copy, Default)]
struct Table {
    base: u64,
    len: u32,
}

impl Table {
    fn get(state: &State, slot: usize) -> Self {
        if let Some(&Root::Table(base)) = state.compute.get(slot)
            && base != 0
            && let Some(heap) = state.heap_of(base)
        {
            return Self {
                base,
                len: ((heap.end().saturating_sub(base)) / 32).min(u64::from(u32::MAX)) as u32,
            };
        }
        Self::default()
    }
    fn words(self, k: u32) -> [u64; 4] {
        table_record(self.base, self.len, k)
    }
}

fn cbv_ok(gpu: u64, size: u64, room: u64) -> (bool, bool) {
    (
        gpu != 0 && gpu.is_multiple_of(256),
        size != 0
            && size
                .checked_next_multiple_of(256)
                .is_some_and(|n| room >= n),
    )
}

pub(super) fn view_shape(v: &View, uav: bool, shape: u32) -> bool {
    let words: &[u32] = match v {
        View::Shader(r, Some(w)) if !uav && *r != 0 => w,
        View::Unordered(r, _, Some(w)) if uav && *r != 0 => w,
        View::Placed(write, _, w) if *write == uav => w,
        _ => return false,
    };
    match shape {
        2 => words[1] == 4,               // TEXTURE2D
        10 | 11 => words[1] == 1 && !uav, // both typed and raw projections use buffer sources
        _ => false,
    }
}

fn raw_range(r: &DecodedRecord) -> Option<(u64, u64)> {
    match r {
        DecodedRecord::Constant(a, n) => Some((*a, u64::from(*n))),
        DecodedRecord::Staged(r) => {
            if let Some((a, n)) = descriptor::stage::carried_bytes(r) {
                return Some((a, n.into()));
            }
            match descriptor::view_of_record(r)? {
                View::Constant(a, n) => Some((a, n.into())),
                v @ View::Placed(false, ..) => descriptor::host::buffer_range(&v),
                _ => None,
            }
        }
    }
}

impl Counts {
    fn note(&mut self, d: Detail, n: u64) {
        if self.details.len() >= 96 && !self.details.contains_key(&d) {
            self.omitted += n;
        } else {
            *self.details.entry(d).or_default() += n;
        }
    }
    fn merge(&mut self, other: Self) {
        macro_rules! sum { ($($f:ident),*) => { $(self.$f+=other.$f;)* }; }
        sum!(
            calls,
            indirect,
            replaced,
            clean,
            cb_ok,
            raw_ok,
            views_ok,
            cb_fed,
            cb_owned,
            cb_unaligned,
            cb_short,
            cb_unknown,
            cb_bad,
            raw_fed,
            raw_shift,
            raw_short,
            raw_invalid,
            raw_unknown,
            missing,
            shape,
            changed,
            layout,
            omitted
        );
        self.cb_mask |= other.cb_mask;
        self.srv_mask |= other.srv_mask;
        self.table_mask |= other.table_mask;
        self.uav_mask |= other.uav_mask;
        for (d, n) in other.details {
            self.note(d, n);
        }
    }
    fn cbv(&mut self, record: Option<DecodedRecord>) -> bool {
        let span = match record {
            Some(DecodedRecord::Constant(a, n)) => Some((a, n)),
            Some(DecodedRecord::Staged(r)) => match descriptor::view_of_record(&r) {
                Some(View::Constant(a, n)) => Some((a, n)),
                _ => None,
            },
            _ => None,
        };
        let Some((a, n)) = span.filter(|&(a, n)| a != 0 && (1..=65536).contains(&n)) else {
            self.cb_bad += 1;
            return false;
        };
        let size = u64::from(n);
        let Some(copy) = heapfeed::copy_holding(a, size) else {
            self.cb_unknown += 1;
            return false;
        };
        self.cb_fed += 1;
        let owned = heapfeed::card_overlap(a, size);
        self.cb_owned += u64::from(owned == Some(true));
        self.cb_unknown += u64::from(owned.is_none());
        let (aligned, room) = cbv_ok(copy.gpu(a), size, copy.room(a));
        self.cb_unaligned += u64::from(!aligned);
        self.cb_short += u64::from(!room);
        aligned && room && owned.is_some()
    }

    fn raw(&mut self, record: Option<DecodedRecord>, need: u32) -> Option<u32> {
        let Some((a, n)) = record.as_ref().and_then(raw_range) else {
            self.raw_unknown += 1;
            return None;
        };
        if a == 0 || !a.is_multiple_of(4) || !n.is_multiple_of(4) {
            self.raw_invalid += 1;
            return None;
        }
        let need = if need == 0 { n } else { u64::from(need) };
        if n < need || need == 0 {
            self.raw_short += 1;
            return None;
        }
        let Some(copy) = heapfeed::copy_holding(a, need) else {
            self.raw_unknown += 1;
            return None;
        };
        let gpu = copy.gpu(a);
        let bias = (gpu & 15) as u32;
        if gpu == 0
            || !bias.is_multiple_of(4)
            || copy.offset(a) < u64::from(bias)
            || copy.left(a) < need
        {
            self.raw_invalid += 1;
            return None;
        }
        self.raw_fed += 1;
        self.raw_shift += u64::from(bias != 0);
        Some(bias)
    }
}

#[inline]
pub(super) fn observe(state: &State, p: &HostPipeline, indirect: bool) {
    let Some(probe) = probe() else { return };
    inspect(probe, state, p, indirect);
}

#[inline(never)]
fn inspect(probe: &Probe, state: &State, p: &HostPipeline, indirect: bool) {
    let [stage] = p.stages.as_slice() else { return };
    let Some(i) = probe
        .plans
        .iter()
        .position(|(hash, _)| *hash == stage.shader.hash)
    else {
        return;
    };
    let plan = &probe.plans[i].1;
    let tables = [Table::get(state, 0), Table::get(state, 1)];
    let mut snapshot = [(0u32, 0u32, [0u64; 4]); 64];
    let mut used = 0;
    let mut read = |slot: u32, entry: u32| {
        let words = tables[slot as usize].words(entry);
        snapshot[used] = (slot, entry, words);
        used += 1;
        descriptor::record_from_words(words)
    };
    let mut c = Counts::default();
    c.calls += 1;
    c.indirect += u64::from(indirect);
    let replaced = stage.translated().replaced;
    c.replaced += u64::from(replaced);
    let layout = matches!(stage.user_data, Some((_, 8)));
    c.layout += u64::from(!layout);
    let mut cb_ok = true;
    for &[r, s, k] in &plan.cbvs {
        let record = read(s, k);
        c.note(detail("cbv", r, &record, 0), 1);
        if !c.cbv(record) {
            cb_ok = false;
            c.cb_mask |= 1 << (r - 128);
        }
    }
    let mut shifts = [None; 16];
    for &[r, s, k, n] in &plan.srvs {
        let record = read(s, k);
        c.note(detail("srv", r, &record, n), 1);
        let bias = c.raw(record, n);
        if bias.is_none() {
            c.srv_mask |= 1 << (r - 128);
        }
        shifts[(r - 128) as usize] = Some((s, k, bias));
    }
    let mut views_ok = true;
    for (write, rows) in [(false, &plan.tables), (true, &plan.uavs)] {
        for &[r, s, k, shape] in rows {
            let record = read(s, k);
            let view = match &record {
                Some(DecodedRecord::Staged(r)) => descriptor::view_of_record(r),
                _ => None,
            };
            let mut ok = view.as_ref().is_some_and(|v| view_shape(v, write, shape));
            if view.is_none() {
                c.missing += 1;
            } else if !ok {
                c.shape += 1;
            }
            if shape == 11 {
                c.note(detail("table", r, &record, 0), 1);
                let bias = c.raw(record, 0);
                shifts[(15 - r) as usize] = Some((s, k, bias));
                ok &= bias.is_some();
            }
            if !ok {
                views_ok = false;
                let bit = 1u32.checked_shl(r).unwrap_or(0);
                if write {
                    c.uav_mask |= bit;
                } else {
                    c.table_mask |= bit;
                }
            }
        }
    }
    let raw_ok = plan
        .pack_shifts(&mut [0; 8], |s, k| {
            shifts
                .iter()
                .flatten()
                .find(|&&(slot, entry, _)| (s, k) == (slot, entry))?
                .2
        })
        .is_some();
    let changed = snapshot[..used]
        .iter()
        .any(|&(s, k, w)| tables[s as usize].words(k) != w);
    c.changed += u64::from(changed);
    c.cb_ok += u64::from(cb_ok);
    c.raw_ok += u64::from(raw_ok);
    c.views_ok += u64::from(views_ok);
    c.clean += u64::from(replaced && layout && cb_ok && raw_ok && views_ok && !changed);
    probe.totals.lock().unwrap_or_else(|e| e.into_inner())[i].merge(c);
}

pub(crate) fn report() {
    let Some(probe) = probe() else { return };
    let counts = std::mem::take(&mut *probe.totals.lock().unwrap_or_else(|e| e.into_inner()));
    for ((hash, _), c) in probe.plans.iter().zip(counts) {
        if c.calls == 0 {
            continue;
        }
        for (d, count) in c.details {
            tracing::info!(hash=*hash,kind=d.class,reg=d.reg,source=d.source,bytes=d.len,need=d.need,
               gpu_mod256=?d.alignment,count,"Chaser binding range");
        }
        tracing::info!(
            hash = *hash,
            omitted = c.omitted,
            calls = c.calls,
            indirect = c.indirect,
            replaced = c.replaced,
            clean = c.clean,
            layout = c.layout,
            cb_ok = c.cb_ok,
            raw_ok = c.raw_ok,
            views_ok = c.views_ok,
            changed = c.changed,
            cb_fed = c.cb_fed,
            cb_owned = c.cb_owned,
            cb_unaligned = c.cb_unaligned,
            cb_short = c.cb_short,
            cb_unknown = c.cb_unknown,
            cb_bad = c.cb_bad,
            raw_fed = c.raw_fed,
            raw_shift = c.raw_shift,
            raw_short = c.raw_short,
            raw_invalid = c.raw_invalid,
            raw_unknown = c.raw_unknown,
            missing = c.missing,
            shape = c.shape,
            cb_mask = c.cb_mask,
            srv_mask = c.srv_mask,
            table_mask = c.table_mask,
            uav_mask = c.uav_mask,
            "Chaser binding eligibility"
        );
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn raw_extent_uses_descriptor_count_without_reading_resource() {
        let mut words = [0; 10];
        words[1] = 1;
        words[6] = 37;
        words[7] = 16;
        assert_eq!(descriptor::host::probe_srv_len(&words), Some(592));
        words[1] = 4;
        assert_eq!(descriptor::host::probe_srv_len(&words), None);
    }

    #[test]
    fn aggregation_is_bounded_and_preserves_known_registers() {
        let mut a = Counts::default();
        let d = Detail {
            class: "srv",
            reg: 129,
            source: "other",
            len: 0,
            need: 2048,
            alignment: None,
        };
        for len in 0..97 {
            a.note(Detail { len, ..d }, 1);
        }
        let mut b = Counts {
            calls: 1,
            srv_mask: 2,
            ..Default::default()
        };
        b.note(d, 2);
        a.merge(b);
        assert_eq!(
            (
                a.details.len(),
                a.omitted,
                a.details[&d],
                a.calls,
                a.srv_mask
            ),
            (96, 1, 3, 1, 2)
        );
    }
    #[test]
    fn cbv_needs_aligned_gpu_address_and_rounded_room() {
        assert_eq!(cbv_ok(0x1000, 257, 512), (true, true));
        assert_eq!(cbv_ok(0x1010, 257, 511), (false, false));
        assert_eq!(cbv_ok(0, 0, 512), (false, false));
    }
    #[test]
    fn table_shape_distinguishes_dimension_and_access() {
        let mut words = [0; 10];
        words[1] = 4;
        let v = View::Shader(1, Some(words));
        let uav = View::Unordered(1, 0, Some(words));
        assert!(!descriptor::host::is_texture_view(&uav));
        assert!(view_shape(&uav, true, 2));
        assert!(!view_shape(&uav, false, 2));
        assert!(view_shape(&v, false, 2));
        assert!(!view_shape(&v, true, 2));
        assert!(!view_shape(&v, false, 11));
        assert!(!view_shape(&View::Shader(0, Some(words)), false, 2));
    }
}
