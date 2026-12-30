//! CPU-side binding evidence for a short native post-processing trace. A
//! declared input need not be sampled. An RTV or UAV need not be written.
//! No pixel copies, descriptor creation, pipeline waits or queue changes.

use super::{HostList, LIST_MOST, ResourceType, Root, State, This, View};
use crate::stages::delivery::links::alias;
use windows::core::Interface;

// Inspect only a previously made host copy. Do not construct placed views
// or report a depth resource as its writable colour twin.
fn texture(resource: usize, uav: bool) -> Option<(u64, u64, u32, u32, i32)> {
    let copy = crate::resource::host_copy_made(resource as This)?;
    if uav && copy.flags() & 2 != 0 {
        return None;
    }
    // SAFETY: the snapshot owns the resource through GetDesc.
    let d = unsafe { copy.texture.GetDesc() };
    Some((
        alias(copy.texture.as_raw() as usize),
        alias(std::sync::Arc::as_ptr(&copy) as usize),
        d.Width as u32,
        d.Height,
        d.Format.0,
    ))
}

impl State {
    #[inline]
    pub(super) fn note_chain(&self, list: &HostList, compute: bool, indirect: bool) {
        if crate::stages::delivery::probing()
            && let Some(size) = crate::framewarp::observer::coverage::trace_size()
        {
            self.note_bindings(list, compute, indirect, size);
        }
    }

    #[cold]
    fn note_bindings(&self, list: &HostList, compute: bool, indirect: bool, size: [u32; 2]) {
        let mut targets = Vec::new();
        if !compute {
            for (i, &t) in self.targets.iter().enumerate() {
                if let Some((id, owner, w, h, format)) = texture(t, false) {
                    targets.push([
                        i as u64,
                        id,
                        owner,
                        u64::from(w),
                        u64::from(h),
                        format as u64,
                    ]);
                }
            }
            if !targets.iter().any(|r| [r[3], r[4]] == size.map(u64::from)) {
                return;
            }
        }
        let Some(p) = crate::pipeline::peek_host_pipeline(self.pipeline as This) else {
            return;
        };
        let mut views = Vec::new();
        let mut unresolved = 0u32;
        let mut full = false;
        let roots = self.roots_ref(compute);
        let mut shaders = Vec::new();
        for (stage, s) in p.stages.iter().enumerate() {
            shaders.push(s.shader.hash.as_str());
            for u in &s.plan.table_used {
                let uav = u.kind == ResourceType::Uav;
                if !uav && u.kind != ResourceType::Srv {
                    continue;
                }
                let resolved = (|| {
                    let &Root::Table(base) = roots.get(usize::from(u.slot))? else {
                        return None;
                    };
                    if base == 0 || u.table_offset_dwords / 8 >= LIST_MOST {
                        return None;
                    }
                    let handle = base.checked_add(u64::from(u.table_offset_dwords) * 4)?;
                    let key = match crate::descriptor::view(handle)? {
                        View::Shader(r, _) if !uav => r,
                        View::Unordered(r, ..) if uav => r,
                        _ => return None,
                    };
                    texture(key, uav)
                })();
                if let Some((id, owner, w, h, format)) = resolved {
                    full |= [w, h] == size;
                    views.push([
                        stage as u64,
                        u64::from(u.slot),
                        u64::from(u.table_offset_dwords),
                        u64::from(uav),
                        id,
                        owner,
                        u64::from(w),
                        u64::from(h),
                        format as u64,
                    ]);
                } else {
                    // Includes buffers, placed, missing and unsupported views.
                    unresolved += 1;
                }
            }
        }
        if compute && !full {
            return;
        }
        let viewport = self
            .viewports
            .first()
            .map_or([0.; 4], |v| [v.TopLeftX, v.TopLeftY, v.Width, v.Height]);
        let scissor = self
            .scissors
            .first()
            .map_or([0; 4], |s| [s.left, s.top, s.right, s.bottom]);
        tracing::info!(
            list = list.id(),
            compute,
            indirect,
            ?shaders,
            ?targets,
            ?views,
            unresolved,
            ?viewport,
            ?scissor,
            "Chaser native bindings"
        );
    }
}
