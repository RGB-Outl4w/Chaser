//! Phase 12C. Snapshot immutable registration features, including unused bases.
//! This diagnostic runs only at shutdown. Never write shader or state contents.
use super::*;
use std::io::{self, BufWriter};
use std::path::Path;

const LIMIT: usize = 98_304;
const STRIDE: u32 = 54;

fn stage(s: Option<&Arc<crate::pipeline::Shader>>) -> io::Result<(u64, u16)> {
    let Some(s) = s else { return Ok((0, 0)) };
    let hash = u64::from_str_radix(&s.hash, 16)
        .map_err(|_| io::Error::other("invalid stage fingerprint"))?;
    Ok((
        hash,
        s.container.len().div_ceil(256).min(u16::MAX as usize) as u16,
    ))
}

fn snapshot(path: &Path) -> io::Result<usize> {
    // Drop SHARED before hashing or doing any file I/O. Registration timestamps
    // are stored on the Pending itself and cannot be changed by later draws.
    let items = {
        let shared = SHARED.lock().unwrap_or_else(|e| e.into_inner());
        let Some(map) = shared.as_ref() else {
            return Err(io::Error::other("no shared pipelines"));
        };
        let mut items = Vec::with_capacity(map.len().min(LIMIT));
        for p in map
            .values()
            .filter(|p| p.base.is_none() && p.probe.available() != 0)
        {
            if items.len() == LIMIT {
                return Err(io::Error::other("base catalog full"));
            }
            items.push(Arc::clone(p));
        }
        items
    };
    let mut out = BufWriter::new(fs::File::create_new(path)?);
    out.write_all(b"CHASER12")?;
    out.write_all(&(items.len() as u32).to_le_bytes())?;
    out.write_all(&STRIDE.to_le_bytes())?;
    for p in &items {
        let g = p
            .graphics
            .as_ref()
            .ok_or_else(|| io::Error::other("missing graphics state"))?;
        let key = id(p).ok_or_else(|| io::Error::other("invalid base fingerprint"))?;
        let geometry = p
            .shaders
            .iter()
            .find(|s| matches!(s.stage, "mesh" | "vertex"));
        let (gs, gs_len) = stage(geometry)?;
        let (ps, ps_len) = stage(p.shaders.iter().find(|s| s.stage == "pixel"))?;
        out.write_all(&key.to_be_bytes())?;
        out.write_all(&p.probe.available().to_le_bytes())?;
        out.write_all(&gs.to_le_bytes())?;
        out.write_all(&ps.to_le_bytes())?;
        out.write_all(&blake3::hash(g.describe().as_bytes()).as_bytes()[..8])?;
        out.write_all(&gs_len.to_le_bytes())?;
        out.write_all(&ps_len.to_le_bytes())?;
        out.write_all(&[
            g.targets.NumRenderTargets as u8,
            u8::from(geometry.is_some_and(|s| s.stage == "mesh")),
        ])?;
    }
    out.flush()?;
    Ok(items.len())
}

pub(super) fn finish(trace: &Path) {
    if std::env::var("CHASER_BASE_CATALOG").as_deref() != Ok("1") {
        return;
    }
    let start = Instant::now();
    match snapshot(&trace.with_extension("bases")) {
        Ok(bases) => tracing::info!(
            bases,
            bytes = 16 + bases * STRIDE as usize,
            us = start.elapsed().as_micros() as u64,
            "Chaser base catalog saved"
        ),
        Err(error) => tracing::warn!(%error,"Chaser base catalog unavailable"),
    }
}
