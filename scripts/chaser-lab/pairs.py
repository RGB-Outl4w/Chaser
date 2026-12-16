"""Phase 12B. Inspect a shutdown-only CHASER_PAIR_TRACE CSV. All times are us."""
import argparse
import bisect
import collections
import csv
import json
from typing import NamedTuple


class Point(NamedTuple):
    seq: int
    us: int
    frame: int
    base: str
    mask: int
    available: int
    edge: str
    arg: int
    waiting: int
    busy: int
    callers: int
    workers: int
    bulk: int

    def idle(self):
        return self.workers > 0 and not (self.bulk or self.waiting or self.busy or self.callers)


def read(stream):
    reader = csv.reader(stream)
    if next(reader, []) != list(Point._fields):
        raise ValueError("unexpected pair trace version")
    events = []
    for row in reader:
        if row[:1] == ["end"]:
            if row != ["end", str(len(events)), "0"] or next(reader, None) is not None:
                raise ValueError("lost or trailing events")
            if not any(e.edge == "Present" for e in events):
                raise ValueError("missing Adaptive samples")
            return sorted(events, key=lambda e: (e.us, e.seq))
        if len(row) != len(Point._fields) or int(row[0]) != len(events):
            raise ValueError("missing or malformed event")
        events.append(Point(*(s if i in (3, 6) else int(s) for i, s in enumerate(row))))
    raise ValueError("missing shutdown footer")


def lifecycle(events):
    # Discard released or skipped attempts. No future attempt may satisfy an
    # earlier use. Wait records from concurrent consumers overlap.
    demand = next((e for e in events if e.edge == "Demand"), None)
    signal = next((e for e in events if e.edge in ("Bind", "Hint")), None)
    attempt = {}
    waits = []
    released = 0
    for e in events:
        if e.edge == "Release":
            if demand and e.us >= demand.us:
                break
            attempt.clear()
            released += 1
        elif e.edge == "Wait":
            waits.append(e)
        elif e.edge in ("Queue", "Start", "Publish") or e.edge.startswith("Claim"):
            attempt.setdefault(e.edge, e.us)
            if e.edge == "Publish":
                attempt["usable"] = bool(e.arg)
            if e.edge == "Queue":
                attempt["requested"] = bool(e.arg)
    start, end = attempt.get("Start"), attempt.get("Publish")
    cost = end - start if start and end and end > start and attempt.get("usable") else None
    lead = demand.us - signal.us if demand and signal else None
    return dict(available=events[0].available, signal=signal.us if signal else None,
                demand=demand.us if demand else None, frame=demand.frame if demand else None,
                ready=bool(demand.arg) if demand else None, released=released,
                longest=max((e.arg for e in waits), default=0), waiters=len(waits),
                lead=lead, cost=cost, slack=lead-cost if lead is not None and cost else None,
                **attempt)


def replay(events):
    """Fixed FIFO, no future costs or demand in decisions. One 600 ms reservation."""
    rows = collections.defaultdict(list)
    presents = []
    pending = {}
    picks = {}
    published = set()
    queued = set()
    used = set()
    clean = 0
    free = 0
    for e in events:
        key = (e.base, e.mask)
        if e.available:
            rows[key].append(e)
        if e.edge == "Present":
            presents.append(e)
            clean = clean + 1 if not e.arg else 0
        elif e.edge in ("Bind", "Hint") and e.available and e.available <= e.us:
            if key not in queued and key not in used and key not in published:
                pending.setdefault(key, e.us)
        elif e.edge in ("Queue", "ClaimHere", "ClaimWorker", "ClaimInline", "Start"):
            queued.add(key)
            pending.pop(key, None)
        elif e.edge == "Demand":
            used.add(key)
            pending.pop(key, None)
        elif e.edge == "Publish":
            if e.arg:
                published.add(key)
            pending.pop(key, None)
        elif e.edge == "Release":
            queued.discard(key)
            published.discard(key)
            pending.pop(key, None)
        # Re-evaluate only on an exact signal, a sampled interval, or an observed
        # idle transition. RAM and card headroom are sampled at presents.
        if (e.edge not in ("Present", "Bind", "Hint", "Drained", "WaitExit")
                or not pending or len(picks) >= 32 or free > e.us or clean < 3
                or not e.idle() or e.us - presents[-1].us > 40_000):
            continue
        for candidate, at in list(pending.items()):
            if e.us - at > 1_000_000:
                del pending[candidate]
            elif candidate[1] and (candidate[0], 0) not in published:
                continue
            else:
                picks[candidate] = e.us
                free = e.us + 600_000
                del pending[candidate]
                break

    results = {key: lifecycle(points) for key, points in rows.items()}
    stamps = [p.us for p in presents]
    for key, pick in picks.items():
        row = results[key]
        row["pick"] = pick
        if not row["demand"]:
            verdict = "unused"
        elif row["ready"]:
            verdict = "redundant"
        elif not row["cost"] or row["cost"] > 600_000 or not row["longest"]:
            verdict = "unknown"
        elif pick + row["cost"] >= row["demand"]:
            verdict = "late"
        else:
            end = pick + row["cost"]
            i = bisect.bisect_right(stamps, pick)
            j = bisect.bisect_left(stamps, end)
            # Guard even a brief foreground queue request between presents.
            conflict = any(pick <= x.us < end and x.edge in ("Queue", "Start", "Wait")
                           for x in events)
            if j == len(stamps) or conflict or any(p.arg for p in presents[i:j+1]):
                verdict = "conflict"
            else:
                verdict = "possible"
        row["verdict"] = verdict
    return results


def overlap(rows):
    # Observed CPU make spans, including translation and driver waits. Do
    # not infer parallel GPU execution or driver throughput from intersections.
    both = [(b, rows[k, 1]) for (k, m), b in rows.items() if not m and (k, 1) in rows
            and b["cost"] and rows[k, 1]["cost"]]
    concurrent = [(b, q) for b, q in both
                  if max(b["Start"], q["Start"]) < min(b["Publish"], q["Publish"])]
    # Relax the base-publication rule only as an optimistic timing bound.
    # No worker or pressure check here. Even this bound needs lead before demand.
    hints = [(b, q) for b, q in both if q["signal"] and q["demand"]
             and b["Start"] <= q["signal"] < b["Publish"]
             and q["signal"] < q.get("Queue", q["demand"])]
    return dict(built=len(both), concurrent=len(concurrent),
                mask_first=sum(q["Publish"] < b["Publish"] for b, q in both),
                demanded_both=sum(bool(b["demand"] and q["demand"]) for b, q in both),
                hint_during_base=len(hints),
                could_fit=sum(bool(q["longest"] and q["slack"] > 0) for b, q in hints))


def summarize(rows, targets=()):
    totals = {}
    for mask, label in enumerate(("base", "mask")):
        group = [r for (k, m), r in rows.items() if m == mask]
        demands = [r for r in group if r["demand"]]
        misses = [r for r in demands if not r["ready"] and r["longest"]]
        signaled = [r for r in demands if r["signal"] is not None]
        early = [r for r in signaled if r.get("usable") and r["Publish"] < r["signal"]]
        # An upper bound only. A base request is normally made by prefetch
        # immediately after the recording signal used for this replay.
        advances = [r["Queue"] - r["signal"] for r in signaled
                    if r.get("Queue", 0) > r["signal"] and r["signal"] < r["demand"]]
        totals[label] = dict(demanded=len(demands), ready=sum(r["ready"] for r in demands),
                             signals=len(signaled), published_before_signal=len(early),
                             earlier_than_queue=len(advances), max_advance_us=max(advances, default=None),
                             blocked=len(misses), positive_slack=sum((r["slack"] or 0) > 0 for r in misses),
                             picks=dict(collections.Counter(r["verdict"] for r in group if "pick" in r)))
    keys = set(targets)
    keys.update(k for (k, _), r in rows.items() if r["longest"] >= 1000 or r.get("verdict") == "possible")
    return dict(totals=totals, overlap=overlap(rows),
                pairs={k: dict(base=rows.get((k, 0)), mask=rows.get((k, 1)))
                                       for k in sorted(keys)})


if __name__ == "__main__":
    cli = argparse.ArgumentParser(description=__doc__)
    cli.add_argument("trace")
    cli.add_argument("base", nargs="*")
    args = cli.parse_args()
    with open(args.trace, encoding="ascii", newline="") as stream:
        print(json.dumps(summarize(replay(read(stream)), args.base), indent=2))
