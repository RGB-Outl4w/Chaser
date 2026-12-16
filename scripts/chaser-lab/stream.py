"""Summarize a guarded CHASER_STREAM_PROBE trace without reading the game or its cache."""
import argparse
import json
import re
from collections import Counter, defaultdict
from pathlib import Path

BLOCK = re.compile(r'\((\d+), ([0-4]), (\d+), (\d+)\)')
REQUEST = re.compile(r'\((\d+), "([a-z_]+)", (\d+), (\d+), (\d+)\)')
MISS = {"oversize", "creating", "full", "failed", "upload_failed"}


def rows(line, name, pattern):
    data = line.partition(name + "=[")[2].strip()
    if not data.endswith("]") or ", ".join(m[0] for m in pattern.finditer(data)) != data[:-1]:
        raise ValueError(f"Incomplete {name} row")
    yield from pattern.findall(data)


def parse(lines):
    live, blocks, requests = {}, [], []
    for line in lines:
        if "Chaser stream overflow" in line:
            raise ValueError("Incomplete trace. Streaming events were dropped.")
        if "Chaser detile requests " in line:
            for frame, result, size, offset, age in rows(line, "requests", REQUEST):
                requests.append((int(frame), result, int(size), int(offset), int(age)))
        if "Chaser texture blocks " not in line:
            continue
        for fields in rows(line, "blocks", BLOCK):
            frame, op, key, size = map(int, fields)
            if op == 0:
                if key in live:
                    raise ValueError("Repeated live block")
                block = dict(size=size, start=frame, end=None, empty=[], use=[], moves=[])
                live[key] = block
                blocks.append(block)
                continue
            if key not in live:
                raise ValueError("Block event without a live allocation")
            block = live[key]
            if op != 4 and size != block["size"]:
                raise ValueError("Block size changed")
            if op == 1:
                block["end"] = frame
                del live[key]
            elif op == 2:
                block["use"].append(frame)
            elif op == 3:
                block["empty"].append(frame)
            else:
                block["moves"].append((frame, size))
    if not blocks:
        raise ValueError("No streaming trace in this log")
    return blocks, requests


def capacity_replay(requests, first, last):
    """First fit in recorded order. Assume every buffer retires exactly at
    the frame boundary. No intra-frame retirement, contention or budget cap.
    Compare to measured misses before interpreting hypothetical sizes.
    """
    frames = defaultdict(list)
    for frame, outcome, n, _, _ in requests:
        if first <= frame <= last and outcome != "upload_failed":
            frames[frame].append(n)

    def missed(count, mib):
        fallback = 0
        for batch in frames.values():
            space = [mib << 20] * count
            for n in batch:
                aligned = (n + 511) & ~511
                for i, available in enumerate(space):
                    if available >= aligned:
                        space[i] -= aligned
                        break
                else:
                    fallback += n
        return fallback

    return {f"{count}x{mib}MiB": missed(count, mib) for count, mib in [(2, 8), (3, 8), (2, 16), (3, 16)]}


def pressure_replay(lines, requests, first, last):
    """Estimate a third 8 MiB buffer only outside the 256 MiB compaction
    band. A sample is an observation, not an allocation guarantee. Use the
    smallest margin seen in each frame and do not interpolate missing data.
    """
    margins = {}
    for line in lines:
        if "Chaser memory sample " not in line:
            continue
        fields = dict(re.findall(r"\b(frame|used|target)=(\d+)\b", line))
        if len(fields) != 3 or not int(fields["target"]):
            continue
        frame = int(fields["frame"])
        margin = int(fields["target"]) - int(fields["used"])
        margins[frame] = min(margins.get(frame, margin), margin)

    eligible = []
    missing = tight = spare = 0
    for row in requests:
        frame, outcome, n, _, _ = row
        if not first <= frame <= last:
            continue
        if margins.get(frame, 0) > (256 + 8) << 20:
            eligible.append(row)
            if outcome == "full":
                spare += n
        elif outcome == "full":
            if frame in margins:
                tight += n
            else:
                missing += n
    model = capacity_replay(eligible, first, last)
    return dict(fullBytesWithRoom=spare, fullBytesNearTarget=tight, fullBytesWithoutSample=missing,
                simulatedFallbackReductionBytes=model["2x8MiB"] - model["3x8MiB"])


def summarize(trace, first, last):
    if first < 0 or first > last:
        raise ValueError("Invalid frame range")
    blocks, requests = trace
    totals, count, size = Counter(), Counter(), Counter()
    release_lag, move_lag = [], []
    for b in blocks:
        end = b["end"]
        if first <= b["start"] <= last:
            totals["created"] += b["size"]
        for frame in b["empty"]:
            if first <= frame <= last:
                totals["empty"] += 1
        for frame in b["use"][1:]:
            if first <= frame <= last:
                totals["reused"] += 1
        moves = [(f, n) for f, n in b["moves"] if first <= f <= last]
        if moves:
            totals["sources"] += 1
            totals["moved"] += sum(n for _, n in moves)
            if any(moves[-1][0] <= f <= last for f in b["empty"]):
                totals["sourcesEmptied"] += 1
            if end is not None and end <= last:
                totals["sourcesReleased"] += 1
                totals["sourceBytesReleased"] += b["size"]
                move_lag.append(end - moves[-1][0])
        if end is not None and first <= end <= last:
            totals["released"] += b["size"]
            totals["releases"] += 1
            if b["empty"]:
                release_lag.append(end - b["empty"][-1])
    demand = Counter()
    full = Counter()
    for frame, outcome, n, offset, age in requests:
        if first <= frame <= last:
            count[outcome] += 1
            size[outcome] += n
            # An upload failure follows an already recorded reservation.
            if outcome != "upload_failed":
                demand[frame] += n
            if outcome == "full":
                full[frame] += n
            if outcome in MISS:
                totals["fallback"] += n
            if outcome == "repin" and offset >= 4 << 20:
                totals["nearlyFullReused"] += 1
    # A frame may span several retirements. This measures concentration
    # of misses, not a lower bound on the amount that must fall back.
    totals["peakRequestBytesPerFrame"] = max(demand.values(), default=0)
    totals["fullFrames"] = len(full)
    totals["fullBytesAbove16MiBPerFrame"] = sum(n for f, n in full.items() if demand[f] > 16 << 20)
    return dict(first=first, last=last, totals=totals, requests=count, bytes=size,
                emptyToReleaseFrames=Counter(release_lag), lastMoveToReleaseFrames=Counter(move_lag))


if __name__ == "__main__":
    cli = argparse.ArgumentParser(description=__doc__)
    cli.add_argument("log", type=Path)
    cli.add_argument("--first", type=int, default=1501)
    cli.add_argument("--last", type=int, default=6000)
    cli.add_argument("--capacity", action="store_true", help=capacity_replay.__doc__)
    args = cli.parse_args()
    with args.log.open(encoding="utf-8-sig") as file:
        trace = parse(file)
    result = summarize(trace, args.first, args.last)
    if args.capacity:
        result["simulatedFallbackBytes"] = capacity_replay(trace[1], args.first, args.last)
        with args.log.open(encoding="utf-8-sig") as file:
            result["thirdBufferEstimate"] = pressure_replay(file, trace[1], args.first, args.last)
    print(json.dumps(result, indent=2))
