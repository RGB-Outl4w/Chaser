"""Audit FrameLinks. Preserve counter jumps, resets and observation gaps.

Only the SDK query on the *next* present describes the previous interval.
The swap-chain counters and display clock form a separate timeline. Never
spread a batched update or assign an output image to an application token.
"""
import argparse
import collections
import itertools
import json
import math
from pathlib import Path
import re

FIELD = re.compile(r"(\w+)=(-?\d+|true|false)(?=\s|$)")
LOSS = re.compile(r"dropped [1-9]\d* (?:log |trace )?(?:events?|lines?|messages?)|"
                  r"(?:lost|dropped)_(?:events|lines)=[1-9]|[1-9]\d* events dropped", re.I)


def fields(line):
    return {k: (v == "true" if v in ("true", "false") else int(v))
            for k, v in FIELD.findall(line)}


def counts(rows, present, refresh, valid):
    """Report contiguous intervals only. Counter regressions start new epochs."""
    last = None
    gaps = []
    skipped = disjoint = absent = same = 0
    for row in rows:
        if not row[valid]:
            absent += 1
            last = None
            continue
        p, r = row[present], row[refresh]
        if last is not None:
            n, d = p - last[0], r - last[1]
            if n < 0 or d < 0:
                disjoint += 1
            elif n == 1:
                gaps.append(d)
            elif n > 1:
                skipped += n
            else:
                same += 1
        last = p, r
    total = len(gaps) + skipped
    return dict(observed=len(gaps), skipped=skipped, invalid=absent, disjoint=disjoint,
                unchanged=same, coverage=len(gaps) / total if total else None,
                refresh_gaps=dict(sorted(collections.Counter(gaps).items())))


def snapshots(frames, output, end):
    """Union two readers of GetFrameStatistics by observation QPC.

    The timestamps bound counter *observations*, never pixel delivery.
    A tied timestamp with divergent samples breaks the chain.
    """
    samples = [(f["observed"], f["count"], f["refresh"], f["valid"], f["frame"])
               for f in frames if f["frame"] < end and "observed" in f]
    samples.extend((o["at"], o["dx"], o["refresh"], o["valid"], o["frame"])
                   for o in output if "at" in o and o["frame"] < end)
    rates = {f["hz"] for f in frames if f["frame"] < end and f["hz"] > 0}
    hz = rates.pop() if len(rates) == 1 else None
    joined, prev = [], None
    pairs = short = 0
    for at, items in itertools.groupby(sorted(samples), key=lambda x: x[0]):
        values = set(items)
        if len(values) != 1 or at <= 0:
            joined.append({"valid": False})
            prev = None
            continue
        row = values.pop()
        _, dx, refresh, valid, frame = row
        joined.append(dict(valid=valid, dx=dx, refresh=refresh))
        if (valid and prev and prev[4] == frame and dx - prev[1] == 2
                and refresh >= prev[2]):
            pairs += 1
            if hz and (at - prev[0]) * 1000 <= 8 * hz:
                short += 1
        prev = row if valid else None
    return dict(counts(joined, "dx", "refresh", "valid"),
                same_frame_pair_jumps=pairs, within_8ms=short if hz else None)


def timing(ms):
    if not ms:
        return None
    a = sorted(ms)
    tail = a[-math.ceil(len(a) * .01):]
    return dict(n=len(a), rate=1000 * len(a) / sum(a), low1=1000 * len(tail) / sum(tail),
                p95=a[math.ceil(.95 * len(a)) - 1], p99=a[math.ceil(.99 * len(a)) - 1],
                worst=a[-1], events={k: sum(x >= k for x in a) for k in (50, 100, 250)},
                streak40=max((len(list(v)) for k, v in itertools.groupby(ms, lambda x: x >= 40)
                              if k), default=0))


def audit(lines, first=1501, end=6001):
    if first < 1 or end <= first:
        raise ValueError("use a non-empty half-open range")
    frames, output = [], []
    inputs = collections.defaultdict(list)
    loss = failed = False
    for line in lines:
        if "Chaser frame link " in line:
            f = fields(line)
            if first <= f["frame"] <= end:
                frames.append(f)
        elif "Chaser input link " in line:
            f = fields(line)
            inputs[f["id"]].append(f)
        elif "Chaser output link " in line:
            f = fields(line)
            if first <= f["frame"] < end:
                output.append(f)
        else:
            loss |= bool(LOSS.search(line))
            failed |= ("host GPU device removed" in line or "panicked at" in line or
                       "larp: unhandled exception" in line)

    by_frame = collections.Counter(x["frame"] for x in frames)
    by_id = collections.Counter(x["id"] for x in frames)
    buckets = collections.Counter()
    sdk, submitted = collections.Counter(), collections.Counter()
    clocks, intervals, seen = [], [], set()
    for a, b in zip(frames, frames[1:]):
        n = a["frame"]
        if n >= end or n in seen:
            continue
        seen.add(n)
        if b["frame"] != n + 1 or by_frame[n] != 1 or by_frame[n + 1] != 1:
            buckets["sequence"] += 1
            continue
        if not a["id"] or b["id"] != a["id"] + 1 or by_id[a["id"]] != 1 or by_id[b["id"]] != 1:
            buckets["id"] += 1
            continue
        if not a["ok"] or not b["ok"] or not a["focused"] or not b["focused"]:
            buckets["unfocused_or_failed"] += 1
            continue
        if not 0 < a["begin"] <= a["end"] < b["end"] or not a["hz"] or a["hz"] != b["hz"]:
            buckets["clock"] += 1
            continue
        if a["reset"] or b["reset"]:
            buckets["reset_boundary"] += 1
            continue
        clocks.append(n)
        intervals.append((b["end"] - a["end"]) * 1000 / a["hz"])
        if 0 <= a["last"] <= b["last"]:
            submitted[b["last"] - a["last"]] += 1
        if not a["tagged"] and not b["tagged"]:
            buckets["untagged"] += 1
            continue
        if not a["tagged"] or not b["tagged"] or a["previous_outputs"] < 0 or b["previous_outputs"] < 0:
            buckets["sdk_gap"] += 1
            continue
        if not a["hudless"] or len(inputs[a["id"]]) != 1:
            buckets["missing_or_duplicate_inputs"] += 1
            continue
        source = inputs[a["id"]][0]
        if not (source["list"] and source["fence"] and source["hudless"] and
                0 < source["recorded"] <= source["submitted"] <= source["tagged"] <= a["begin"]):
            buckets["source_order"] += 1
            continue
        buckets["joined_sdk"] += 1
        sdk[b["previous_outputs"]] += 1
    # Gaps from different focused periods cannot form a consecutive streak.
    details = timing(intervals)
    if details:
        lengths = [timing([x[1] for x in part])["streak40"] for _, part in itertools.groupby(
            zip(enumerate(clocks), intervals), lambda v: v[0][1] - v[0][0])]
        details["streak40"] = max(lengths)
    return dict(first=first, end=end, expected=end-first, missing=end-first-len(seen),
                duplicate_frames=sum(n-1 for n in by_frame.values()),
                duplicate_ids=sum(n-1 for n in by_id.values()), loss_marker=loss, failed=failed,
                buckets=dict(buckets), app=details, sdk_outputs=dict(sdk),
                submitted_delta=dict(submitted), dxgi=counts(output, "dx", "refresh", "valid"),
                snapshots=snapshots(frames, output, end),
                media=counts(output, "count", "screen", "media"),
                modes=dict(collections.Counter(x["mode"] for x in output if x["media"])),
                visible_identity="unmeasured")


if __name__ == "__main__":
    cli = argparse.ArgumentParser(description=__doc__)
    cli.add_argument("log", type=Path)
    cli.add_argument("--first", type=int, default=1501)
    cli.add_argument("--end", type=int, default=6001)
    args = cli.parse_args()
    with args.log.open(encoding="utf-8", errors="replace") as stream:
        report = audit(stream, args.first, args.end)
    print(json.dumps(report, indent=2))
    if report["failed"] or report["loss_marker"] or not report["app"]:
        raise SystemExit(2)
