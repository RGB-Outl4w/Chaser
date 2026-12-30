//! Phase 12B. Diagnostic event stream, never used for admission.
//! Only observed counters, stable keys and times leave the process at shutdown.
use super::*;
use std::io::BufWriter;
use std::path::PathBuf;

const LIMIT: usize = 65_536;
static TRACE: OnceLock<Trace> = OnceLock::new();

#[derive(Clone, Copy, Debug)]
pub(in crate::pipeline::make) enum Edge {
    Bind,
    Hint,
    Demand,
    Queue,
    ClaimHere,
    ClaimWorker,
    ClaimInline,
    Start,
    Publish,
    Release,
    Wait,
    Drained,
    WaitExit,
    Shadow,
    Offer,
    Cancel,
    Present,
}

struct Point {
    key: Key,
    at: u64,
    available: u64,
    frame: u64,
    arg: u64,
    waiting: u32,
    busy: u16,
    callers: u16,
    workers: u16,
    bulk: bool,
    mask: bool,
    edge: Edge,
}

struct Trace {
    path: PathBuf,
    epoch: Instant,
    events: Box<[OnceLock<Point>]>,
    next: AtomicUsize,
}

pub(super) fn init(epoch: Instant) {
    if std::env::var("CHASER_ADAPTIVE").as_deref() != Ok("observe") {
        return;
    }
    let Some(path) = std::env::var_os("CHASER_PAIR_TRACE").map(PathBuf::from) else {
        return;
    };
    if !path.is_absolute() || path.exists() {
        tracing::warn!("Chaser pair trace needs a new absolute file path");
        return;
    }
    TRACE.get_or_init(|| Trace {
        path,
        epoch,
        events: (0..LIMIT).map(|_| OnceLock::new()).collect(),
        next: AtomicUsize::new(0),
    });
    tracing::info!(limit = LIMIT, "Chaser pair trace enabled");
}

#[inline]
pub(in crate::pipeline::make) fn enabled() -> bool {
    TRACE.get().is_some()
}

#[inline]
pub(in crate::pipeline::make) fn event(p: Option<&Pending>, edge: Edge, arg: u64) {
    if let Some(trace) = TRACE.get() {
        trace.push(p, edge, arg);
    }
}

impl Trace {
    #[inline(never)]
    fn push(&self, p: Option<&Pending>, edge: Edge, arg: u64) {
        let at = self.epoch.elapsed().as_micros() as u64 + 1;
        let Some(slot) = self.events.get(self.next.fetch_add(1, Relaxed)) else {
            return;
        };
        let base = p.map(|x| x.base.as_deref().unwrap_or(x));
        let key = match base {
            Some(b) => match id(b) {
                Some(key) => key,
                None => return,
            },
            None => 0,
        };
        let _ = slot.set(Point {
            key,
            at,
            arg,
            edge,
            available: base.map_or(0, |b| b.probe.available()),
            frame: crate::frame::current(),
            mask: p.is_some_and(|x| x.base.is_some()) || matches!(edge, Edge::Hint),
            waiting: waiting() as u32,
            busy: making_now() as u16,
            callers: IN_WAIT.load(Relaxed) as u16,
            workers: WORKERS.load(Relaxed) as u16,
            bulk: bulk_building(),
        });
    }

    fn save(&self) -> std::io::Result<(usize, usize)> {
        let mut out = BufWriter::new(fs::File::create_new(&self.path)?);
        let count = self.next.load(Relaxed);
        let mut written = 0;
        writeln!(
            out,
            "seq,us,frame,base,mask,available,edge,arg,waiting,busy,callers,workers,bulk"
        )?;
        for (i, slot) in self.events.iter().take(count).enumerate() {
            let Some(p) = slot.get() else { continue };
            writeln!(
                out,
                "{i},{},{},{:032x},{},{},{:?},{},{},{},{},{},{}",
                p.at,
                p.frame,
                p.key,
                u8::from(p.mask),
                p.available,
                p.edge,
                p.arg,
                p.waiting,
                p.busy,
                p.callers,
                p.workers,
                u8::from(p.bulk)
            )?;
            written += 1;
        }
        writeln!(out, "end,{count},{}", count - written)?;
        out.flush()?;
        Ok((written, count - written))
    }
}

pub(super) fn finish() {
    if let Some(t) = TRACE.get() {
        match t.save() {
            Ok((events, lost)) => {
                tracing::info!(
                    events,
                    lost,
                    bytes = size_of_val(&*t.events),
                    "Chaser pair trace saved"
                );
                if lost == 0 {
                    super::catalog::finish(&t.path);
                }
            }
            Err(error) => tracing::warn!(%error,"Chaser pair trace unavailable"),
        }
    }
}
