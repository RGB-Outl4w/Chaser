"""Chronological, offline comparison of *additional* graphics pipeline jobs.

Replay uses first demand edges, not every draw. Existing preparation is
unchanged. No observed cost or wait is consulted by the admission loop.
Times are microseconds. A reservation is a budget, not measured CPU time.
"""
import collections
import statistics

import forecast
import pairs
import scene

JOBS = forecast.JOBS
RESERVE = forecast.RESERVE_US
BYTES = 8 * 1024 * 1024  # rounded input bytes, not driver memory
CONTEXTS = 4096
WIDTH = 8
AGE = 1_000_000


def union(intervals):
    total = end = 0
    for start, stop in sorted(intervals):
        total += max(0, stop - max(start, end))
        end = max(end, stop)
    return total


def rank(values):
    return sorted(values, key=lambda k: (-values[k], k))


def train(history, catalog):
    """Freeze first and second order transitions before opening any holdout."""
    freq, cost = collections.Counter(), collections.defaultdict(list)
    terms = collections.defaultdict(list)
    transitions = collections.defaultdict(collections.Counter)
    for events in history:
        path = collections.deque(maxlen=2)
        attempts = collections.defaultdict(list)
        for e in events:
            if not e.available or e.mask:
                continue
            attempts[e.base].append(e)
            if e.edge != "Demand":
                continue
            freq[e.base] += 1
            if path and e.us - path[-1][1] > AGE:
                path.clear()
            for order in range(1, len(path) + 1):
                prefix = tuple(v for v, _ in list(path)[-order:])
                transitions[prefix][e.base] += 1
            path.append((e.base, e.us))
        for key, group in attempts.items():
            r = pairs.lifecycle(group)
            if r["demand"] and r["cost"]:
                cost[key].append(r["cost"])
                if key in catalog:
                    terms[catalog[key].features()[-1]].append(r["cost"])
    selected = rank({k: sum(v.values()) for k, v in transitions.items()})[:CONTEXTS]
    # The table is bounded independently of the size of the catalog.
    table = {k: rank(transitions[k])[:WIDTH] for k in selected}
    base = forecast.learn(catalog, history, set())
    candidates = set(freq) | set(base["novel"])
    weighted = {}
    for key in candidates:
        samples = cost.get(key)
        if not samples and key in catalog:
            samples = terms.get(catalog[key].features()[-1])
        if samples:
            weighted[key] = max(1, freq[key]) * min(RESERVE, statistics.median(samples))
    return dict(freq=rank(freq), cost=rank(weighted), markov=table,
                seen=set(freq), family=base["novel"])


def proposals(method, model, snapshot, previous, bases, events):
    # The first eight related choices might already be scheduled. All Queue
    # edges also suppress rediscovery, including after a release.
    forecast.excluded(snapshot)  # validate list sizes
    related = snapshot["chaser-related.txt"][:64]
    omit = (set(snapshot["chaser-startup.txt"]) |
            {k.split()[0] for k in snapshot["chaser-waits.txt"]} |
            set(snapshot["quad-pipelines.txt"]) | set(related[:8]))
    fixed = related[8:] if method == "warm" else model.get(method, ())
    signals = {}
    if method == "scene":
        signals = scene.cues(events, bases, previous, model["seen"], omit)["combined"]
        fixed = sorted(signals, key=lambda k: (signals[k][0], k))
    if method != "markov":
        fixed = [k for k in fixed if k not in omit][:forecast.LIMIT]
    path = collections.deque(maxlen=2)
    claimed, picks = set(), {}
    free = clean = size = 0
    for e in events:
        if e.available and not e.mask:
            if e.edge in ("Queue", "Bind", "Start", "Publish", "Demand"):
                claimed.add(e.base)
            if e.edge == "Demand":
                if path and e.us - path[-1][1] > AGE:
                    path.clear()
                path.append((e.base, e.us))
        if e.edge != "Present":
            continue
        clean = clean + 1 if not e.arg and e.idle() else 0
        if clean < forecast.RECOVERY or e.us < free:
            continue
        options = fixed
        if method == "markov":
            if not path or e.us - path[-1][1] > AGE:
                continue
            context = tuple(key for key, _ in path)
            options = model["markov"].get(context, model["markov"].get(context[-1:], ()))
        for key in options:
            if key in claimed or key in omit:
                continue
            if signals:
                start, deadline = signals[key]
                if start >= e.us:
                    break
                if deadline and deadline < e.us:
                    continue
            b = bases.get(key)
            if not b or b.at >= e.us or not b.geom or not b.geom_size:
                continue
            amount = 256 * (b.geom_size + b.pixel_size)
            if size + amount > BYTES:
                continue
            size += amount
            picks[key] = (e.us, e.frame, amount)
            claimed.add(key)
            free = e.us + RESERVE
            break
        if len(picks) >= JOBS:
            break
    return picks


def evaluate(events, picks, seen):
    """Wait union remaining after a simulated timely make. No FPS inference."""
    groups = collections.defaultdict(list)
    busy, waits = [], []
    for e in events:
        if e.edge == "Present" and (e.arg or not e.idle()):
            busy.append(e.us)
        if e.available and not e.mask:
            groups[e.base].append(e)
        if e.edge == "Wait" and e.arg:
            waits.append((e.base if e.available and not e.mask else None, e.us-e.arg, e.us))
    rows = {k: pairs.lifecycle(v) for k, v in groups.items()}
    scope = [(a, b) for _, a, b in waits]
    hits, decisions = set(), []
    for k, (t, frame, size) in picks.items():
        r = rows.get(k, {})
        due, cost = r.get("demand"), r.get("cost")
        if not due:
            outcome = "unused"
        elif not cost or r["released"]:
            outcome = "unknown"
        elif t + cost > due or cost > RESERVE:
            outcome = "late"
        elif not r["longest"]:
            outcome = "already_clear"
        else:
            outcome = "timely"
            hits.add(k)
        decisions.append(dict(key=k, at=t, frame=frame, source_bytes=size, outcome=outcome,
                              first=k not in seen, cost=cost, demand=due,
                              veto_during_reservation=any(t < at < t+RESERVE for at in busy)))
    # Credit at most the initial successful lifetime. Intersect with the
    # measured wait ending at publication, allowing the recorded wake delay.
    def retained(key, start, stop):
        if key not in hits:
            return True
        r = rows[key]
        return not (r["demand"] <= stop and start < r["Publish"])
    remaining = [(a, b) for k, a, b in waits if retained(k, a, b)]
    baseline = union(scope)
    return dict(jobs=len(picks), reserved_us=len(picks)*RESERVE,
                input_bytes=sum(x["source_bytes"] for x in decisions),
                observed_make_us=sum(x["cost"] or 0 for x in decisions),
                unknown_cost=sum(not x["cost"] for x in decisions),
                exposed=sum(x["veto_during_reservation"] for x in decisions),
                outcomes=dict(collections.Counter(x["outcome"] for x in decisions)),
                wait_union_us=baseline, potential_us=baseline-union(remaining),
                missed_blocking_bases=sum(bool(r["longest"]) and k not in hits for k, r in rows.items()),
                choices=decisions)


def recurring(history):
    """One-job shortlist. Require a real stall in each of the last two sessions."""
    samples = collections.defaultdict(list)
    recent = collections.deque(maxlen=2)
    for events in history:
        by_key = collections.defaultdict(list)
        for e in events:
            if e.available and not e.mask:
                by_key[e.base].append(e)
        recent.append(set())
        for key, group in by_key.items():
            r = pairs.lifecycle(group)
            if r["longest"] and r["demand"] and r.get("Publish") and not r["released"]:
                recent[-1].add(key)
                samples[key].append(union((e.us-e.arg, e.us) for e in group if e.edge == "Wait" and e.arg))
    if len(recent) < 2:
        return []
    return rank({key: len(samples[key])*statistics.median(samples[key]) for key in set.intersection(*recent)})


def compare(events, bases, snapshot, previous, model):
    return {method: evaluate(events, proposals(method, model, snapshot, previous, bases, events),
                             model["seen"])
            for method in ("warm", "freq", "markov", "scene", "family", "cost")}


def distinct_runs(training, evaluation=None):
    """Treat copied traces as the same run. Order is the caller's chronology."""
    import hashlib
    paths = [*training, *([evaluation] if evaluation else [])]
    stamps = [hashlib.sha256(p.read_bytes()).hexdigest() for p in paths]
    if len(set(stamps)) != len(stamps):
        raise ValueError("training and evaluation runs must be distinct")
    return stamps


if __name__ == "__main__":
    import argparse
    import json
    from pathlib import Path

    cli = argparse.ArgumentParser(description=__doc__)
    cli.add_argument("training", nargs="+", type=Path, help="complete pair traces, oldest to newest")
    cli.add_argument("--evaluate", type=Path, help="later trace with a matching .bases file")
    cli.add_argument("--snapshot", type=Path, help="pre-run warm lists JSON")
    args = cli.parse_args()
    if args.evaluate and not args.snapshot:
        cli.error("--evaluate needs an independent pre-run --snapshot")
    stamps = distinct_runs(args.training, args.evaluate)
    history = [forecast.events(p) for p in args.training]
    shortlist = recurring(history)
    if args.snapshot:
        snapshot = json.loads(args.snapshot.read_text(encoding="utf-8-sig"))
        omit = forecast.excluded(snapshot)
        shortlist = [k for k in shortlist if k not in omit]
    result = dict(training=stamps[:len(history)], candidate=next(iter(shortlist), None))
    if args.evaluate:
        previous = forecast.catalog(args.training[-1].with_suffix(".bases"))
        forecast.events(args.training[-1], previous)
        model = train(history, previous)
        catalog = forecast.catalog(args.evaluate.with_suffix(".bases"))
        events = forecast.events(args.evaluate, catalog)
        result.update(evaluation=stamps[-1], results=compare(events, catalog, snapshot, previous, model))
    print(json.dumps(result, sort_keys=True))
