"""Phase 12E. Offline, prefix-only scene cues using the Phase 12C worker budget."""
import argparse
import hashlib
import json
from pathlib import Path

import forecast as fc


def cues(points, bases, previous, seen, omit):
    # A new pipeline registered after the initial catalog burst is an exact
    # candidate. Never look at a future bind, make duration or draw to rank it.
    skip = seen | omit
    late = {k: (b.at, 0) for k, b in bases.items() if b.at > 30_000_000 and k not in skip}
    # An unseen draw can flag a family. Only use the PREVIOUS catalog for
    # neighborhood and shader identity. Registration still gates admission.
    order = sorted(previous, key=lambda k: (previous[k].at, k))
    rank = {key: i for i, key in enumerate(order)}
    siblings = {}
    for p in points:
        if p.mask or p.edge != "Demand" or p.base in seen or p.base not in rank:
            continue
        i = rank[p.base]
        a = previous[p.base]
        for key in order[max(0, i - 4):i + 5]:
            if key == p.base or key in skip:
                continue
            b = previous[key]
            if (a.geom and a.geom == b.geom) or (a.pixel and a.pixel == b.pixel):
                siblings.setdefault(key, (p.us, p.us + 5_000_000))
    combined = late.copy()
    for key, event in siblings.items():
        if key not in late:
            combined[key] = event
    return {"late": late, "neighbor": siblings, "combined": combined}


def replay(points, bases, previous, seen, omit, lab_log=None):
    results = {}
    for name, signals in cues(points, bases, previous, seen, omit).items():
        plan = dict(novel=sorted(signals, key=lambda k: (signals[k][0], k)),
                    recurring=[], seen=seen, cues=signals)
        report = fc.evaluate(points, bases, plan, omit)
        result = report["policies"]["cue"]
        for decision in result["decisions"]:
            decision["signal_us"] = signals[decision["key"]][0]
        results[name] = result
    if lab_log:
        # All three rules share the same held-out demands and warm lists.
        report["policies"] = results
        fc.publish_report(lab_log, report, points)
    return results


def analyze(trace, snapshot, training, lab_log=None):
    digest = hashlib.sha256(trace.read_bytes()).digest()
    seen = set()
    previous = fc.catalog(training[-1].with_suffix(".bases"))
    for path in training:
        if hashlib.sha256(path.read_bytes()).digest() == digest:
            raise ValueError("evaluation trace already used for training")
        for p in fc.events(path, previous if path == training[-1] else None):
            if p.available and not p.mask and p.edge == "Demand":
                seen.add(p.base)
    bases = fc.catalog(trace.with_suffix(".bases"))
    return replay(fc.events(trace, bases), bases, previous, seen,
                  fc.excluded(json.loads(snapshot.read_text(encoding="utf-8-sig"))), lab_log)


if __name__ == "__main__":
    cli = argparse.ArgumentParser(description=__doc__)
    cli.add_argument("trace", type=Path)
    cli.add_argument("snapshot", type=Path)
    cli.add_argument("training", type=Path, nargs="+", help="last trace supplies prior catalog")
    cli.add_argument("--lab-log", type=Path, help="write a numeric summary beside the matching Play log")
    args = cli.parse_args()
    print(json.dumps(analyze(args.trace, args.snapshot, args.training, args.lab_log), indent=2))
