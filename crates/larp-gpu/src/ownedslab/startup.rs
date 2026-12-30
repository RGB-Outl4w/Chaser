//! Fresh placements for the first large buffer descriptor pass. No title
//! addresses, data, descriptors or resources are looked up on this worker.
//! The normal lookup chooses the placement class and publishes the shadow.
use super::{ALIGN, HEAP, Placed};
use std::sync::Mutex;
use std::sync::atomic::{AtomicBool, Ordering};
use std::time::Instant;
use windows::Win32::Graphics::Direct3D12::ID3D12Resource;

type Fresh = (ID3D12Resource, Placed);

struct Stock<T> {
    active: AtomicBool,
    free: Mutex<Vec<T>>,
}

impl<T> Stock<T> {
    const fn new() -> Self {
        Self {
            active: AtomicBool::new(false),
            free: Mutex::new(Vec::new()),
        }
    }

    fn fill(&self, fresh: Vec<T>) {
        if fresh.is_empty() {
            return;
        }
        *self.free.lock().unwrap_or_else(|e| e.into_inner()) = fresh;
        self.active.store(true, Ordering::Release);
    }

    fn take(&self, size: u64) -> Option<T> {
        if size != ALIGN || !self.active.load(Ordering::Acquire) {
            return None;
        }
        let mut free = self.free.lock().unwrap_or_else(|e| e.into_inner());
        let next = free.pop();
        if free.is_empty() {
            self.active.store(false, Ordering::Release);
        }
        next
    }
}

static OWNED: Stock<Fresh> = Stock::new();
static UPLOADED: Stock<Fresh> = Stock::new();

pub(super) fn take_uploaded(size: u64) -> Option<Fresh> {
    UPLOADED.take(size)
}

pub(crate) fn take_owned(size: u64) -> Option<Fresh> {
    OWNED.take(size)
}

pub(crate) fn place_owned(size: u64) -> Option<Fresh> {
    let (heap, offset, placed) = super::place(size)?;
    let buffer = crate::host::host()?.owned_title_buffer(size, Some((&heap, offset)))?;
    crate::poolheap::hold(&buffer, &heap).then_some((buffer, placed))
}

// Stay below both 64 KiB demand counts seen on the first world frame.
// Each class has its own creation API and initial resource state.
const PER_KIND: usize = 2048;
const BYTES: u64 = 2 * PER_KIND as u64 * ALIGN;

pub(crate) fn prime(until: Instant) {
    if !crate::cardmem::figures().is_some_and(|f| {
        f.target().saturating_sub(f.used) >= f.reserve() + BYTES + HEAP + (512 << 20)
    }) {
        return;
    }
    let start = Instant::now();
    let fill = |make: fn(u64) -> Option<Fresh>| {
        let mut fresh = Vec::new();
        for _ in 0..PER_KIND {
            if Instant::now() >= until {
                break;
            }
            let Some(buffer) = make(ALIGN) else { break };
            fresh.push(buffer);
        }
        fresh
    };
    let owned = fill(place_owned);
    let uploaded = if crate::bufobj::direct_wanted() {
        Vec::new()
    } else {
        fill(|size| super::shadow_buffer(size, false))
    };
    tracing::info!(
        owned = owned.len(),
        uploaded = uploaded.len(),
        us = start.elapsed().as_micros() as u64,
        "Chaser startup buffers"
    );
    OWNED.fill(owned);
    UPLOADED.fill(uploaded);
}

// Abandon unused stock gradually if the title stays in menus or changes
// renderer. Dropping thousands of D3D objects in one present causes a hitch.
pub(crate) fn retire() {
    for stock in [&OWNED, &UPLOADED] {
        for _ in 0..16 {
            if stock.take(ALIGN).is_none() {
                break;
            }
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn exact_size_and_single_use() {
        let stock = Stock::new();
        stock.fill(vec![1, 2]);
        assert_eq!(stock.take(2 * ALIGN), None);
        assert_eq!(stock.take(0), None);
        assert_eq!(stock.take(ALIGN), Some(2));
        assert_eq!(stock.take(ALIGN), Some(1));
        assert_eq!(stock.take(ALIGN), None);
        assert!(!stock.active.load(Ordering::Relaxed));
        assert!(BYTES <= 256 << 20);
    }
}
