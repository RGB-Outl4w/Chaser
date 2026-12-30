//! Single-shader trial. Reuse an ordinary bind's live slots, refreshes and
//! producer ordering. Reject the entire alternative before touching D3D state.
use super::{DecodedRecord, HostList, Root, State, View};
use crate::{
    descriptor::{self, stage},
    heapfeed,
    shader_replace::bindings::Companion,
};
use std::sync::{Mutex, OnceLock};
use windows::Win32::Graphics::Direct3D12::*;

pub(super) fn enabled() -> bool {
    static ON: OnceLock<bool> = OnceLock::new();
    *ON.get_or_init(|| {
        matches!(
            std::env::var("CHASER_TEMPORAL_GI").as_deref(),
            Ok("probe" | "on")
        )
    })
}

pub(super) struct Words([[u32; 124]; 2]);
impl Default for Words {
    fn default() -> Self {
        Self([[u32::MAX; 124]; 2])
    }
}
impl Words {
    pub(super) fn put(&mut self, slot: u8, source: &[u32]) {
        if let Some(row) = self.0.get_mut(slot as usize) {
            let n = source.len().min(row.len());
            row[..n].copy_from_slice(&source[..n]);
        }
    }
    fn get(&self, slot: u32, k: u32) -> Option<u32> {
        self.0
            .get(slot as usize)?
            .get(k as usize)
            .copied()
            .filter(|&v| v != u32::MAX)
    }
}
struct Constant {
    list: u64,
    heap: usize,
    index: u32,
    address: u64,
    size: u32,
    gpu: u64,
}

#[derive(Default)]
pub(super) struct Slots {
    pub(super) capture: bool,
    pub(super) words: Words,
    constants: Vec<Constant>,
}
fn aligned(base: u64, offset: u64, width: u64, size: u32) -> Option<u64> {
    let gpu = base.checked_add(offset)?;
    let end = offset.checked_add(u64::from(size).next_multiple_of(256))?;
    (base != 0 && size != 0 && gpu.is_multiple_of(256) && end <= width).then_some(gpu)
}
impl Slots {
    pub(super) fn begin(&mut self) {
        self.capture = true;
        self.words = Words::default();
    }
    // Called at the exact raw_at that created the ordinary table word.
    // The slot and the buffer belong to the list. Never carry the address
    // across tables_done, reset, a list cut or reuse of the descriptor.
    pub(super) fn remember(
        &mut self,
        list: &HostList,
        heap: usize,
        index: u32,
        address: u64,
        size: u32,
        buffer: &ID3D12Resource,
        offset: u64,
    ) {
        if self.constants.len() >= 256 {
            return;
        }
        // SAFETY: the live buffer was just bound as a raw view by table_constants.
        let (base, width) = unsafe { (buffer.GetGPUVirtualAddress(), buffer.GetDesc().Width) };
        if let Some(gpu) = aligned(base, offset, width, size) {
            self.constants.push(Constant {
                list: list.id(),
                heap,
                index,
                address,
                size,
                gpu,
            });
        }
    }
}

#[derive(Default)]
struct Packet {
    cb: [u64; 4],
    raw: [u64; 3],
    handles: [D3D12_GPU_DESCRIPTOR_HANDLE; 31],
    user: [u32; 8],
}
type Failure = (&'static str, u32);
fn resolve(state: &State, list: &HostList, c: &Companion) -> Result<Packet, Failure> {
    let slots = state.temporal.as_ref().ok_or(("no_lists", 0))?;
    let mut out = Packet::default();
    let heap_key = state.heaps[0];
    if heap_key == 0 {
        return Err(("heap", 0));
    }
    let heap = descriptor::heap(heap_key as crate::object::This);
    let host = heap.host().ok_or(("heap", 0))?;
    if stage::region_in(&host.heap).is_none() {
        return Err(("region", 0));
    }
    let read = |s: u32, k: u32| {
        let &Root::Table(base) = state.compute.get(s as usize)? else {
            return None;
        };
        let at = base.checked_add(u64::from(k) * 32)?;
        heap.index(base)?;
        heap.index(at)?;
        if at.checked_add(32)? > heap.end() {
            return None;
        }
        let record = descriptor::record_words(at);
        Some((
            at,
            record,
            slots.words.get(s, k)?,
            descriptor::record_from_words(record)?,
        ))
    };
    let mut observed = [(0u64, [0u64; 4]); 38];
    let mut used = 0;
    let mut entry = |s, k| {
        let (a, w, i, r) = read(s, k)?;
        *observed.get_mut(used)? = (a, w);
        used += 1;
        Some((i, r, w))
    };
    let moved = stage::moved();
    for (j, &[reg, s, k]) in c.plan.cbvs.iter().enumerate() {
        let (index, record, _) = entry(s, k).ok_or(("cb_slot", reg))?;
        let (a, n) = match record {
            DecodedRecord::Constant(a, n) => (a, n),
            DecodedRecord::Staged(r) => match descriptor::view_of_record(&r) {
                Some(View::Constant(a, n)) => (a, n),
                _ => return Err(("cb_type", reg)),
            },
        };
        if n != [544, 3424, 480, 832][j] {
            return Err(("cb_extent", reg));
        }
        out.cb[j] = if reg == 130 {
            let copy = heapfeed::copy_holding(a, n.into()).ok_or(("cb_fed", reg))?;
            let units = host.heap_view(a, n).ok_or(("cb_units", reg))?;
            if index != (larp_shader::emit::CONSTANTS_IN_HEAP | units) {
                return Err(("cb_word", reg));
            }
            aligned(copy.gpu(a), 0, copy.room(a), n).ok_or(("cb_room", reg))?
        } else {
            slots
                .constants
                .iter()
                .rev()
                .find(|x| {
                    x.list == list.id()
                        && x.heap == heap_key
                        && x.index == index
                        && x.address == a
                        && x.size == n
                })
                .ok_or(("cb_place", reg))?
                .gpu
        };
    }
    let mut bias = [0; 3];
    for (j, &[reg, s, k, need]) in c.plan.srvs.iter().enumerate() {
        let (index, DecodedRecord::Staged(r), words) = entry(s, k).ok_or(("raw_slot", reg))? else {
            return Err(("raw_type", reg));
        };
        let (gpu, len, room) = if j == 0 {
            let carried = stage::carried_bytes(&r);
            let (a, n) = carried
                .or_else(|| {
                    let v = descriptor::view_of_record(&r)?;
                    if !matches!(v, View::Placed(false, ..)) {
                        return None;
                    }
                    let (a, n) = descriptor::host::buffer_range(&v)?;
                    Some((a, u32::try_from(n).ok()?))
                })
                .ok_or(("camera_source", reg))?;
            let copy = heapfeed::copy_holding(a, n.into()).ok_or(("camera_heap", reg))?;
            if index == host.title_null() {
                return Err(("camera_null", reg));
            }
            // A valid fed address alone doesn't prove the ordinary bind read
            // this record. Match bytes_word_from_record, its SRV override
            // (view_entry), or the staged view's retained buffer.
            let encoded = carried.is_some()
                && host
                    .heap_view(a, n)
                    .is_some_and(|units| index == (larp_shader::emit::BYTES_IN_HEAP | units));
            if !encoded && state.byte_views.get(&(heap_key, words, 0)) != Some(&index) {
                let t = stage::find(&r, &state.live).ok_or(("camera_slot", reg))?;
                let ((held, start, len), _, _) = t.answer().ok_or(("camera_answer", reg))?;
                if t.index() != index
                    || !std::sync::Arc::ptr_eq(held, copy)
                    || (start, len) != (a, u64::from(n))
                {
                    return Err(("camera_changed", reg));
                }
            }
            (copy.gpu(a), n.into(), copy.left(a))
        } else {
            // The very slot the ordinary path took. The staged answer is
            // make_resolved's retained buffer_copy_by result, including the
            // whole-resource selection. Do not stage a missing view.
            let t = stage::find(&r, &state.live).ok_or(("raw_staged", reg))?;
            if t.index() != index || t.is_texture() {
                return Err(("raw_generation", reg));
            }
            let ((shadow, a, n), stamp, range) = t.answer().ok_or(("raw_answer", reg))?;
            if shadow.offset_in(a).is_none() || n != 16 {
                return Err(("raw_changed", reg));
            }
            // met_since also returns true when its bounded history expires.
            // Compare the entire resource selection, never substitute a new
            // allocation for the copy already made readable by this list.
            if stage::met_since(stamp, range) {
                let (fresh, start, len) =
                    descriptor::host::try_buffer_copy(t.view()).ok().flatten().ok_or(("raw_lookup", reg))?;
                if !std::sync::Arc::ptr_eq(shadow, &fresh)
                    || (start, len) != (a, n)
                    || stage::find(&r, &state.live).is_none_or(|again| again.index() != index)
                {
                    return Err(("raw_changed", reg));
                }
            }
            (shadow.gpu(a), n, shadow.left(a))
        };
        if gpu < 16 || !gpu.is_multiple_of(4) || len < u64::from(need) || room < u64::from(need) {
            return Err(("raw_extent", reg));
        }
        bias[j] = (gpu & 15) as u32;
        out.raw[j] = gpu & !15;
    }
    c.plan
        .pack_shifts(&mut out.user, |s, k| {
            c.plan
                .srvs
                .iter()
                .position(|v| v[1] == s && v[2] == k)
                .map(|j| bias[j])
        })
        .ok_or(("bias", 0))?;
    for (j, &[reg, s, k, _]) in c.plan.tables.iter().chain(&c.plan.uavs).enumerate() {
        let (index, DecodedRecord::Staged(r), _) = entry(s, k).ok_or(("view_slot", j as u32))?
        else {
            return Err(("view_type", j as u32));
        };
        let write = j >= 20;
        let err = (if write { "uav" } else { "srv" }, reg);
        let t = stage::find(&r, &state.live).ok_or(err)?;
        // is_texture() denotes a texture the title can fill, excluding UAVs.
        // Check the actual staged descriptor's access and dimension for both.
        if t.index() != index || stage::numbered(index).is_none() {
            return Err(err);
        }
        if !super::eligibility::view_shape(t.view(), write, 2) {
            return Err(err);
        }
        out.handles[j] = host.gpu_handle(index);
    }
    if used != observed.len() {
        return Err(("record_count", used as u32));
    }
    if let Some(i) = observed
        .iter()
        .position(|&(a, w)| descriptor::record_words(a) != w)
    {
        return Err(("mutated", i as u32));
    }
    if stage::moved() != moved {
        return Err(("stage_moved", 0));
    }
    Ok(out)
}

#[derive(Default)]
struct Stats {
    ready: u64,
    applied: u64,
    miss: std::collections::BTreeMap<Failure, u64>,
}
static STATS: Mutex<Stats> = Mutex::new(Stats {
    ready: 0,
    applied: 0,
    miss: std::collections::BTreeMap::new(),
});

pub(super) fn finish(state: &mut State, list: &HostList, c: &Companion) {
    if let Some(t) = state.temporal.as_mut() {
        t.capture = false;
    }
    let packet = resolve(state, list, c);
    let mut stats = STATS.lock().unwrap_or_else(|e| e.into_inner());
    let p = match packet {
        Ok(p) => p,
        Err(reason) => {
            *stats.miss.entry(reason).or_default() += 1;
            return;
        }
    };
    stats.ready += 1;
    if !c.apply {
        return;
    }
    let Some(trial) = crate::crossover::candidate() else { return };
    trial.applied();
    stats.applied += 1;
    drop(stats);
    list.keep(&c.root);
    list.keep(&c.pso);
    // SAFETY: all data is checked before the first state change. The PSO
    // and root are list-held, the 31 table slots have the ordinary list's
    // lifetime, and the 7 addresses are recomputed for every dispatch.
    unsafe {
        let l = &list.list;
        l.SetComputeRootSignature(&c.root);
        l.SetPipelineState(&c.pso);
        l.SetComputeRoot32BitConstants(0, 8, p.user.as_ptr().cast(), 0);
        for (i, a) in p.cb.into_iter().enumerate() {
            l.SetComputeRootConstantBufferView(1 + i as u32, a);
        }
        for (i, a) in p.raw.into_iter().enumerate() {
            l.SetComputeRootShaderResourceView(5 + i as u32, a);
        }
        for (i, h) in p.handles.into_iter().enumerate() {
            l.SetComputeRootDescriptorTable(8 + i as u32, h);
        }
    }
    state.host_compute_lost();
}

pub(crate) fn report() {
    if !enabled() {
        return;
    }
    let s = std::mem::take(&mut *STATS.lock().unwrap_or_else(|e| e.into_inner()));
    if s.ready > 0 || !s.miss.is_empty() {
        tracing::info!(ready=s.ready,applied=s.applied,fallback=s.miss.values().sum::<u64>(),reasons=?s.miss,"Chaser temporal GI binds");
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn rounded_buffer_and_alignment() {
        assert_eq!(aligned(256, 256, 1024, 544), Some(512));
        assert_eq!(aligned(256, 256, 1023, 544), None);
        assert_eq!(aligned(256, 16, 1024, 544), None);
        assert_eq!(aligned(u64::MAX, 1, 1024, 1), None);
    }
    #[test]
    fn truncated_table_never_reuses_previous_slot() {
        let mut t = Slots::default();
        t.begin();
        t.words.put(0, &[41; 125]);
        assert_eq!(t.words.get(0, 123), Some(41));
        t.begin();
        t.words.put(0, &[7]);
        assert_eq!(t.words.get(0, 123), None);
        assert_eq!(t.words.get(1, 0), None);
    }
}
