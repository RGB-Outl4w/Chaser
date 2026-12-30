//! Adapted from VODKA 3f1f5ef0. A recorded Written::Add borrows a
//! mapped address. HostList::clear discards these steps after landing,
//! before query::reset. Neither close nor submit releases a chunk.
use super::{Chunk, chunk};
use std::sync::{LazyLock, Mutex};
use std::time::Instant;

const MAX_IDLE: usize = 32;
static ENABLED: LazyLock<bool> =
    LazyLock::new(|| std::env::var("CHASER_QUERY_POOL").as_deref() == Ok("1"));
static IDLE: Idle<Chunk> = Idle(Mutex::new(Vec::new()));

struct Idle<T>(Mutex<Vec<T>>);

impl<T> Idle<T> {
    fn take(&self, make: impl FnOnce() -> Option<T>) -> Option<T> {
        let saved = self.0.lock().unwrap_or_else(|e| e.into_inner()).pop();
        saved.or_else(make)
    }

    fn release(&self, chunks: &mut Vec<T>) {
        {
            let mut idle = self.0.lock().unwrap_or_else(|e| e.into_inner());
            let n = chunks.len().min(MAX_IDLE - idle.len());
            idle.extend(chunks.drain(chunks.len() - n..));
        }
        // Never hold the shared lock during driver allocation or destruction.
        chunks.clear();
    }
}

pub(super) fn take(index: usize) -> Option<Chunk> {
    let make = || {
        let start = crate::drivercache::transition_probe().then(Instant::now);
        let created = chunk();
        if let Some(t) = start {
            tracing::info!(
                frame = crate::frame::current(),
                index,
                success = created.is_some(),
                us = t.elapsed().as_micros() as u64,
                "Chaser query allocation"
            );
        }
        created
    };
    if !*ENABLED {
        return make();
    }
    let mut pooled = true;
    let result = IDLE.take(|| {
        pooled = false;
        make()
    });
    if pooled {
        // A prewarmed chunk counts only after a real request took it.
        static FIRST: std::sync::Once = std::sync::Once::new();
        FIRST.call_once(|| tracing::info!("Chaser query pool served a request"));
    }
    result
}

pub(super) fn release(chunks: &mut Vec<Chunk>) {
    if *ENABLED {
        IDLE.release(chunks);
    }
}

pub(crate) fn prime(until: Instant) {
    if !*ENABLED {
        return;
    }
    let start = Instant::now();
    let mut count = 0;
    for _ in 0..8 {
        if Instant::now() >= until {
            break;
        }
        let Some(c) = chunk() else { break };
        let mut idle = IDLE.0.lock().unwrap_or_else(|e| e.into_inner());
        if idle.len() >= 8 {
            break;
        }
        idle.push(c);
        count += 1;
    }
    tracing::info!(
        count,
        us = start.elapsed().as_micros() as u64,
        "Chaser query prewarm"
    );
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::sync::atomic::{AtomicU64, Ordering};
    use windows::Win32::Graphics::Direct3D12::*;
    use windows::core::Interface;

    #[test]
    fn replay_keeps_mapped_words_until_reset() {
        let idle = Idle(Mutex::new(Vec::new()));
        let mut active = vec![
            idle.take(|| {
                assert!(idle.0.try_lock().is_ok());
                Some(Box::new(37u64))
            })
            .unwrap(),
        ];
        let answer = AtomicU64::new(0);
        let step = crate::queue::Written::Add((&*active[0]) as *const u64 as usize);
        for expected in [37, 74] {
            assert!(idle.take(|| None).is_none());
            step.write((&raw const answer).cast_mut().cast(), 8);
            assert_eq!(answer.load(Ordering::Relaxed), expected);
        }
        idle.release(&mut active);
        assert!(active.is_empty());
        assert_eq!(*idle.take(|| panic!("must reuse")).unwrap(), 37);
        idle.release(&mut (0..100u64).map(Box::new).collect());
        assert_eq!(idle.0.lock().unwrap().len(), MAX_IDLE);
    }

    #[test]
    #[ignore = "requires NVIDIA D3D12"]
    fn resolved_counts_survive_real_d3d12_reuse() {
        if !crate::gpu_tests::isolated() {
            return;
        }
        let device = crate::gpu_tests::nvidia_device().unwrap();
        let idle = Idle(Mutex::new(Vec::new()));
        let mut first = None;
        // SAFETY: fresh lists, no reuse until the direct fence has completed
        // and the mapped results have been consumed. No game input.
        unsafe {
            let queue: ID3D12CommandQueue = device
                .CreateCommandQueue(&D3D12_COMMAND_QUEUE_DESC::default())
                .unwrap();
            let fence: ID3D12Fence = device.CreateFence(0, D3D12_FENCE_FLAG_NONE).unwrap();
            for turn in 1..=16 {
                let mut held = vec![idle.take(|| super::super::chunk_on(&device)).unwrap()];
                let c = &held[0];
                assert_eq!(*first.get_or_insert(c.data), c.data);
                let alloc: ID3D12CommandAllocator = device
                    .CreateCommandAllocator(D3D12_COMMAND_LIST_TYPE_DIRECT)
                    .unwrap();
                let list: ID3D12GraphicsCommandList = device
                    .CreateCommandList(0, D3D12_COMMAND_LIST_TYPE_DIRECT, &alloc, None)
                    .unwrap();
                for i in 0..4 {
                    list.BeginQuery(&c.heap, D3D12_QUERY_TYPE_OCCLUSION, i);
                    list.EndQuery(&c.heap, D3D12_QUERY_TYPE_OCCLUSION, i);
                }
                list.ResolveQueryData(&c.heap, D3D12_QUERY_TYPE_OCCLUSION, 0, 4, &c.back, 0);
                list.Close().unwrap();
                queue.ExecuteCommandLists(&[Some(list.cast().unwrap())]);
                queue.Signal(&fence, turn).unwrap();
                let start = Instant::now();
                while fence.GetCompletedValue() < turn {
                    assert!(start.elapsed().as_secs() < 5);
                    std::thread::yield_now();
                }
                assert_eq!(fence.GetCompletedValue(), turn);
                for i in 0..4 {
                    assert_eq!(std::ptr::read_volatile(c.data.add(i)), 0);
                }
                idle.release(&mut held);
            }
        }
    }
}
