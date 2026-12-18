"""Offline Phase 12C replay. Freeze an external plan before opening evaluation traces."""
import argparse
import bisect
import collections
import hashlib
import json
import re
import struct
from pathlib import Path
from typing import NamedTuple

import pairs

HEADER = struct.Struct("<8sII")
ROW = struct.Struct("<16sQQQQHHBB")
LIMIT = 64
JOBS = 8
RESERVE_US = 1_500_000
RECOVERY = 3


class Base(NamedTuple):
    at: int
    geom: int
    pixel: int
    state: int
    geom_size: int
    pixel_size: int
    targets: int
    mesh: int

    def features(self):
        # Ordered from exact stage combinations to weak marginal evidence.
        g, p, s = self.geom, self.pixel, self.state
        return ((g, p) if g and p else None, (g, s) if g else None,
                (p, s) if p else None, (g, self.targets) if g else None,
                (p, self.targets) if p else None, s,
                (self.mesh, self.targets, self.geom_size // 8, self.pixel_size // 8))


def catalog(path):
    raw = Path(path).read_bytes()
    if len(raw) < HEADER.size:
        raise ValueError("missing catalog header")
    magic, n, stride = HEADER.unpack_from(raw)
    if (magic != b"CHASER12" or stride != ROW.size or not 0 < n <= 98304
            or len(raw) != HEADER.size + n * stride):
        raise ValueError("invalid or incomplete base catalog")
    result = {}
    for key, *values in ROW.iter_unpack(memoryview(raw)[HEADER.size:]):
        if not values[0] or key.hex() in result:
            raise ValueError("duplicate or unregistered base")
        result[key.hex()] = Base(*values)
    return result


def events(path, bases=None):
    with open(path, encoding="ascii", newline="") as stream:
        points = pairs.read(stream)
    if bases is not None:
        for e in points:
            if e.available and (e.base not in bases or bases[e.base].at != e.available
                                or e.available > e.us):
                raise ValueError("catalog does not match observed registrations")
    return points


def excluded(snapshot):
    startup = snapshot["chaser-startup.txt"]
    slow = snapshot["chaser-waits.txt"]
    if len(startup) > 3072 or len(slow) > 192:
        raise ValueError("unexpected warm list size")
    # Only eight related guesses can be queued. Exclude all 64 and known mask
    # bases too, since earlier entries may already be covered by another list.
    return (set(startup) | {s.split()[0] for s in slow} |
            set(snapshot["chaser-related.txt"][:64]) | set(snapshot["quad-pipelines.txt"]))


def learn(bases, history, omit):
    """Use only the training catalog and past launches. No evaluation outcomes."""
    registered = [collections.Counter() for _ in range(7)]
    seen = collections.Counter()
    longest = collections.Counter()
    before = collections.defaultdict(collections.Counter)
    contexts = collections.defaultdict(collections.Counter)
    for points in history:
        path = collections.deque(maxlen=64)
        recent = collections.deque(maxlen=3)
        for e in points:
            if e.mask or not e.available:
                continue
            if e.edge == "Wait":
                longest[e.base] = max(longest[e.base], e.arg)
            if e.edge == "Demand":
                seen[e.base] += 1
                for source, at in reversed(path):
                    lead = e.us - at
                    if lead > 3_000_000:
                        break
                    if lead >= 100_000:
                        contexts[e.base][source] += 1
                path.append((e.base, e.us))
                for rank, (key, at) in enumerate(reversed(recent), 1):
                    if e.us - at <= 1_000_000:
                        before[e.base][key] += 1 / rank
                recent.append((e.base, e.us))
    for base in bases.values():
        for i, feature in enumerate(base.features()):
            if feature is not None:
                registered[i][feature] += 1
    uses = collections.defaultdict(list)
    for key in sorted(seen.keys() & bases.keys()):
        for i, feature in enumerate(bases[key].features()):
            if feature is not None:
                uses[i, feature].append(key)

    # Keep one plan for genuinely unseen first uses and one for recurring
    # sub-threshold waits. Never credit an exact historical wait as prediction.
    scores = {}
    supports = {}
    for key, b in bases.items():
        if key in seen or key in omit:
            continue
        scores_by_term = []
        for i, feature in enumerate(b.features()):
            related = uses.get((i, feature))
            if not related:
                continue
            n = registered[i][feature]
            # Penalize large families. Do not rank missing stages together.
            strength = (4, 3, 3, 2, 2, 1, 0.5)[i] * len(related) / (n + 4)
            scores_by_term.append((strength, i, feature))
        if not scores_by_term:
            continue
        scores_by_term.sort(reverse=True)
        scores[key] = sum(t[0] for t in scores_by_term[:3])
        supports[key] = scores_by_term[:3]

    # Fixed limit before temporal reranking. Learned adjacent first-use
    # transitions are projected onto siblings; exact unseen edges do not exist.
    ranked = sorted(scores, key=lambda k: (-scores[k], k))
    triggers = {}
    for key in ranked[:LIMIT]:
        weights = collections.Counter()
        for strength, i, feature in supports[key]:
            for sibling in uses[i,feature]:
                for prev, count in before[sibling].items():
                    weights[prev] += count * strength
        triggers[key] = [k for k, _ in weights.most_common(4)]
    recurring = sorted((k for k in seen if k in bases and k not in omit and longest[k]),
                       key=lambda k: (-longest[k], -seen[k], k))
    # Only route-specific precursors. A common opening draw should not
    # consume the budget for a branch that may never be reached.
    def anchors(related):
        weights = collections.Counter()
        for sibling in sorted(related):
            for source, count in contexts[sibling].items():
                if seen[source] * 2 <= len(history):
                    weights[source] += count / seen[source]
        return [k for k, _ in weights.most_common(8)]

    gated = {key: anchors([key]) for key in recurring[:LIMIT]}
    for key in ranked[:LIMIT]:
        gated[key] = anchors({sibling for _, i, term in supports[key] if i <= 2
                              for sibling in uses[i, term]})
    return dict(novel=ranked[:LIMIT], triggers=triggers, recurring=recurring[:LIMIT],
                gated=gated, seen=sorted(seen), eligible=len(scores), history=len(history))

def schedule(points, bases, plan, method):
    """Prefix-only single-worker simulation. Registration metadata is gated by time."""
    choices = plan["recurring" if method in ("recurring", "revisit") else "novel"]
    claimed, picks, prior = set(), {}, {}
    clean = free = 0
    for e in points:
        if e.available and not e.mask:
            if e.edge == "Demand":
                prior[e.base] = e.us
            if e.edge in ("Queue", "Bind", "Start", "Publish", "Demand"):
                claimed.add(e.base)
        if e.edge != "Present":
            continue
        clean = clean + 1 if not e.arg and e.idle() else 0
        if clean < RECOVERY or free > e.us:
            continue
        for key in choices:
            if key in claimed or key not in bases or bases[key].at >= e.us:
                continue
            if method == "cue":
                signal, deadline = plan["cues"][key]
                if signal >= e.us:
                    break  # Sorted by first observable signal, never by outcome.
                if deadline and e.us > deadline:
                    continue
            if method == "transition" and not any(
                    k in prior and 0 < e.us - prior[k] <= 1_000_000 for k in plan["triggers"][key]):
                continue
            if method in ("context", "revisit") and sum(
                    k in prior and 0 < e.us - prior[k] <= 600_000 for k in plan["gated"][key]) < 2:
                continue
            picks[key] = (e.us, e.frame)
            claimed.add(key)
            free = e.us + RESERVE_US
            break
        if len(picks) >= JOBS:
            break
    return picks


def evaluate(points, bases, plan, omit):
    if omit.intersection(plan["novel"] + plan["recurring"]) or set(plan["novel"]) & set(plan["seen"]):
        raise ValueError("warm-list or training leakage")
    rows = {k: v for (k, mask), v in pairs.replay(points).items() if not mask}
    presents = [e for e in points if e.edge == "Present"]
    stamps = [p.us for p in presents]
    def judge(key, at):
        r = rows.get(key, {})
        if not r.get("demand"):
            return "unused"
        if r["ready"]:
            return "redundant"
        if not r["longest"] or not r["cost"] or r["cost"] > RESERVE_US:
            return "unknown"
        end = at + r["cost"]
        if end >= r["demand"]:
            return "late"
        i, j = bisect.bisect_right(stamps, at), bisect.bisect_left(stamps, end)
        if j >= len(stamps):
            return "unknown"
        if any(p.arg or not p.idle() for p in presents[i:j+1]) or any(
                at <= x.us < end and x.edge in ("Queue", "Start", "Wait") for x in points):
            return "conflict"
        return "possible"

    prior = set(plan["seen"])
    misses = {k for k, r in rows.items() if not r["ready"] and r["longest"]}
    result = dict(registered=len(bases), demanded=sum(bool(r["demand"]) for r in rows.values()),
                  blocked=len(misses), new_blocked=len(misses-prior),
                  warm_blocked=len(misses & omit), policies={})
    methods = ["cue"] if "cues" in plan else ["family","transition","recurring"]
    if "gated" in plan:
        methods.extend(["context","revisit"])
    for method in methods:
        picks = schedule(points,bases,plan,method)
        decisions = []
        for key,(at,frame) in picks.items():
            r = rows.get(key,{})
            verdict = judge(key,at)
            decisions.append(dict(key=key, pick_us=at, pick_frame=frame, verdict=verdict,
                                  demand_frame=r.get("frame"), cost_us=r.get("cost"),
                                  wait_us=r.get("longest",0)))
        candidates = set(plan["recurring" if method in ("recurring", "revisit") else "novel"])
        result["policies"][method] = dict(pool=len(candidates), registered=len(candidates & bases.keys()),
            used=sum(bool(rows.get(k,{}).get("demand")) for k in candidates),
            pool_misses=len(candidates & misses), picks=len(picks),
            outcomes=dict(collections.Counter(d["verdict"] for d in decisions)), decisions=decisions)
    # Post-hoc attribution only. These rows never feed the frozen plan or Lab.
    result["first_misses"] = []
    for key in sorted(misses - prior, key=lambda k: (-rows[k]["longest"], k)):
        row = rows[key]
        budget = row["demand"] - row["available"] if row["demand"] and row["available"] else None
        result["first_misses"].append(dict(
            key=key, frame=row["frame"], wait_us=row["longest"], cost_us=row["cost"],
            registration_lead_us=budget, bind_lead_us=row["lead"], excluded=key in omit,
            shortlisted=key in plan["novel"],
            fits_from_registration=(budget > row["cost"] if budget is not None and row["cost"] else None)))
    return result


def publish_report(log, report, points):
    """Only numeric aggregates go to Lab. Require a matching clean shutdown."""
    if not re.fullmatch(r"\d{8}-\d{6}-\d{3}-chaser(?:-portable)?-Play\.log", log.name):
        raise ValueError("expected an isolated Chaser play log")
    metadata = {}
    intervals = {}
    with log.open(encoding="utf-8", errors="replace") as stream:
        for line in stream:
            for marker in ("Chaser pair trace saved", "Chaser base catalog saved",
                           "Chaser observer resources"):
                if marker in line:
                    if marker in metadata:
                        raise ValueError("ambiguous shutdown counters")
                    metadata[marker] = {k: int(v) for k, v in re.findall(
                        r"(\w+)=(\d+)", line.split(marker, 1)[1])}
            match = re.search(r"Chaser present block first=(\d+) intervals_us=(\[[\d, ]+\])", line)
            if match:
                intervals.update(enumerate(json.loads(match[2]), int(match[1])))
    trace = metadata.get("Chaser pair trace saved", {})
    catalog_row = metadata.get("Chaser base catalog saved", {})
    observer = metadata.get("Chaser observer resources", {})
    if (trace.get("events") != len(points) or trace.get("lost") != 0
            or catalog_row.get("bases") != report["registered"]
            or observer.get("bases") != report["registered"] or observer.get("lost") != 0
            or observer.get("intervals") != sum(p.edge == "Present" for p in points)):
        raise ValueError("trace and log disagree")
    summary = dict(events=len(points), bases=report["registered"], blocked=report["blocked"],
                   new_blocked=report["new_blocked"], policies={})
    for name,p in report["policies"].items():
        slow = 0
        for decision in p["decisions"]:
            fr = decision["demand_frame"]
            if fr is not None:
                # A subsequent present can include the submission's wait. This
                # is temporal proximity, not critical-path or savings credit.
                nearby = [intervals.get(f) for f in (fr, fr+1)]
                decision["nearby_us"] = nearby
                slow += int(decision["verdict"]=="possible" and max(x or 0 for x in nearby)>=40_000)
        summary["policies"][name] = dict(picks=p["picks"], pool=p["pool"], used=p["used"],
            pool_misses=p["pool_misses"], near_slow=slow,
            **{k:p["outcomes"].get(k,0) for k in ("unused","redundant","possible","conflict","late","unknown")})
    with log.with_name(log.stem + "-forecast.json").open("x", encoding="ascii") as out:
        json.dump(summary, out)


def freeze(path, training, snapshot):
    bases = catalog(path.with_suffix(".bases"))
    history = [events(p, bases if p == path else None) for p in training]
    plan = learn(bases, history, excluded(snapshot))
    plan["training"] = [hashlib.sha256(p.read_bytes()).hexdigest() for p in training]
    return plan


if __name__ == "__main__":
    cli = argparse.ArgumentParser(description=__doc__)
    cli.add_argument("trace", type=Path)
    cli.add_argument("snapshot", type=Path)
    cli.add_argument("plan", type=Path)
    cli.add_argument("--train", nargs="+", type=Path)
    cli.add_argument("--lab-log", type=Path, help="write a new numeric summary beside this matching log")
    args = cli.parse_args()
    snapshot = json.loads(args.snapshot.read_text(encoding="utf-8-sig"))
    if args.train:
        if args.trace not in args.train:
            cli.error("include the calibration trace in training")
        result = freeze(args.trace, args.train, snapshot)
        with args.plan.open("x", encoding="utf-8") as out:
            json.dump(result, out, sort_keys=True)
        print("Frozen", len(result["novel"]), "novel and", len(result["recurring"]), "recurring candidates")
    else:
        plan = json.loads(args.plan.read_text(encoding="utf-8"))
        if hashlib.sha256(args.trace.read_bytes()).hexdigest() in plan["training"]:
            cli.error("evaluation trace already used for training")
        bases = catalog(args.trace.with_suffix(".bases"))
        points = events(args.trace,bases)
        report = evaluate(points,bases,plan,excluded(snapshot))
        if args.lab_log:
            publish_report(args.lab_log, report, points)
        print(json.dumps(report,indent=2))
