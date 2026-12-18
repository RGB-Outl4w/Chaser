"""Compare hypothetical border budgets with the estimated midpoint request.

The scene is the complete base plane. Its dimensions alone cannot demonstrate
valid pixels outside the viewport. No policy here changes the renderer.
"""
import argparse
import json
import math
import re
from collections import Counter
from pathlib import Path


def budgets(plan):
    yield "viewport", [0] * 4
    yield "forecast", plan
    yield "horizontal_tile", [min(64, n + 8) if i < 2 and n else n for i, n in enumerate(plan)]
    yield "one_extra_tile", [min(64, n + 8) if n else 0 for n in plan]
    # Horizontal controller turns only. Chosen on the exploratory Mixed run.
    yield "fixed40x16", [40, 40, 16, 16]
    yield "fixed32", [32] * 4
    yield "fixed64", [64] * 4


def percentiles(values):
    ordered = sorted(values)
    return [ordered[math.ceil(q*len(ordered))-1] for q in (.5, .95)] if ordered else []


def paired_results(samples):
    """Keep resource identity, timing, angular coverage and translation independent."""
    groups = {k: Counter() for k in ("bound", "guard", "geometry", "planes")}
    values = {k: [] for k in ("newer_us", "travel_micro_units", "midpoint_udeg", "error_udeg")}
    hypothetical = Counter()
    complete = matched = alive = same = valid = 0
    motion, current = [], []
    for pair, plan, observation in samples:
        for k, counter in groups.items():
            counter[pair[k].strip('"')] += 1
        alive += int(pair["depth_alive"] == "1")
        same += int(pair["same"] == "1")
        if pair["geometry"] == '"unknown"':
            continue
        matched += 1
        for k, series in values.items():
            series.append(int(pair[k]))
        motion.append((int(pair["midpoint_udeg"]), int(pair["error_udeg"])))
        if pair["guard"] == '"current"':
            current.append(motion[-1])
        if pair["valid"] != "1":
            continue
        pad = json.loads(pair["border"])
        if len(pad) != 4 or any(type(n) is not int or n not in range(0, 65, 8) for n in pad):
            raise ValueError("Invalid measured midpoint border")
        valid += 1
        for policy, budget in budgets(plan):
            if all(a >= b for a, b in zip(budget, pad)):
                hypothetical[policy] += 1
        # A useful angle and an apparent binding alone cannot establish
        # fresh input. Cross-check the independent presentation record too.
        complete += int(pair["bound"] == '"same"' and pair["same"] == "1"
                        and pair["depth_alive"] == "1" and int(pair["list"]) > 0
                        and int(pair["submission"]) > 0 and pair["guard"] == '"current"'
                        and observation["fresh"] == "1" and observation["status"] == '"request"'
                        and int(observation["token"]) == int(pair["origin"]) + 1
                        and int(observation["age_us"]) <= 55000
                        and pair["geometry"] == '"rotation"' and not any(pad))
    def errors(series):
        return dict(n=len(series), improved=sum(b < a for a, b in series),
                    mean_hold_forecast_deg=[round(sum(column)/len(series)/1e6, 6)
                                            for column in zip(*series)])

    return dict(samples=len(samples), same_scene=same, depth_alive=alive, angular_pairs=matched,
                all_errors=errors(motion), current_errors=errors(current),
                valid_projection=valid, viewport_candidates=complete, angular_coverage=hypothetical,
                **groups, **{k: percentiles(v) for k, v in values.items()})


def summarize(lines, first=5115, last=5505):
    if first > last:
        raise ValueError("Origin range is reversed")
    status, dimensions, unmatched = Counter(), Counter(), Counter()
    origins, presents, fresh, ages = Counter(), set(), 0, []
    timing = {"age": [], "to_host": [], "after_host": []}
    stale_motion = reserved_holds = unplanned = 0
    observations, scores = Counter(), {}
    newer_ages, stale_newer = [], 0
    rows = []
    pairs, selected = {}, []
    costs, hits, fresh_hits, peak = Counter(), Counter(), Counter(), Counter()
    for index, line in enumerate(lines):
        if "Chaser pose score " in line or "Chaser pose skip " in line:
            frame = int(re.search(r"frame=(\d+)", line)[1])
            observations[frame] += 1
            if "Chaser pose score " in line:
                scores[frame] = (index, int(re.search(r"dt_us=(\d+)", line)[1]))
            continue
        if "Chaser warp unmatched " in line:
            unmatched[int(re.search(r"count=(\d+)", line)[1])] += 1
            continue
        if "Chaser warp pair " in line:
            pair = dict(re.findall(r'(\w+)=(\[\[.*?\]\]|\[[^]]+\]|"[^"]+"|\w+)', line))
            key = int(pair["frame"]), int(pair["origin"])
            if first <= key[1] <= last:
                if key in pairs:
                    raise ValueError(f"Duplicate pair at {key}")
                pairs[key] = pair
            continue
        if "Chaser warp coverage " not in line:
            continue
        fields = dict(re.findall(r'(\w+)=(\[[^]]+\]|"[^"]+"|\w+)', line))
        token = int(fields["origin"])
        if not first <= token <= last:
            continue
        frame = int(fields["frame"])
        if frame in presents:
            raise ValueError(f"Duplicate presentation {frame}")
        origins[token] += 1
        presents.add(frame)
        rows.append((token, fields, index))
    if pairs and set(pairs) != {(int(f["frame"]), t) for t, f, _ in rows if f.get("motion") == "1"}:
        raise ValueError("Incomplete pairing between motion observations and presentations")
    # A stalled origin clock can cover multiple different presents.
    # Do not silently choose the first, last or most favorable estimate.
    for token, fields, index in rows:
        if origins[token] != 1:
            continue
        render, output, scene, plan, need = (
            json.loads(fields[key]) for key in ("render", "output", "scene", "planned", "need")
        )
        if pairs and fields.get("motion") == "1":
            selected.append((pairs[int(fields["frame"]), token], plan, fields))
        if any(len(d) != 2 or not all(type(v) is int and v > 0 for v in d)
               for d in (render, output, scene)):
            raise ValueError(f"Invalid dimensions at origin {token}")
        if any(len(p) != 4 or any(type(n) is not int or n not in range(0, 65, 8) for n in p)
               for p in (plan, need)):
            raise ValueError(f"Invalid margins at origin {token}")
        state = fields["status"].strip('"')
        request = state == "request"
        if state not in {"request", "reset", "size", "focus", "stale", "edge", "still", "limit", "hold"}:
            raise ValueError(f"Unknown status at origin {token}")
        if request != any(need) or (request and scene != output):
            raise ValueError(f"Inconsistent request at origin {token}")
        age = int(fields["age_us"])
        timing["age"].append(age)
        # A score at n+1 validates a consecutive interval from n. Only use
        # observations already logged before this present. This tests CPU
        # timing, never whether a newer image or depth buffer is ready.
        if (fields.get("motion") == "1" and int(fields["token"]) == token + 1
                and state in {"request", "stale", "edge", "still", "limit"}
                and observations[token] == observations[token+1] == 1
                and token + 1 in scores):
            position, dt = scores[token+1]
            if position < index and 0 < dt < age:
                newer_ages.append(age - dt)
                stale_newer += int(state == "stale")
        if "to_host_us" in fields:
            before = int(fields["to_host_us"])
            if not 0 <= before <= age:
                raise ValueError(f"Invalid host timestamp at origin {token}")
            timing["to_host"].append(before)
            timing["after_host"].append(age - before)
            stale_motion += int(state == "stale" and fields["motion"] == "1")
        reserved_holds += int(not request and any(plan))
        unplanned += int(request and not any(plan))
        status[state] += 1
        dimensions[f"{render} -> {output} -> {scene}"] += 1
        newer = fields["fresh"] == "1"
        if request:
            ages.append(age)
            fresh += int(newer)
        w, h = output
        for policy, pad in budgets(plan):
            l, r, t, b = pad
            extra = 100 * ((w+l+r) * (h+t+b) / (w*h) - 1)
            costs[policy] += extra
            peak[policy] = max(peak[policy], extra)
            if request and all(a >= n for a, n in zip(pad, need)):
                hits[policy] += 1
                fresh_hits[policy] += int(newer)
    valid = sum(status.values())
    if not valid:
        raise ValueError("No unique coverage samples in the selected origin range")
    if len(timing["to_host"]) not in (0, valid):
        raise ValueError("Inconsistent host timing coverage")
    return dict(origins=valid, missing=last-first+1-len(origins), ambiguous=len(origins)-valid,
                excluded_rows=len(rows)-valid, status=status, pairs=paired_results(selected) if pairs else None,
                unmatched_whole_log=unmatched, sizes=dimensions, newer_requests=fresh,
                reserved_without_request=reserved_holds, requests_without_plan=unplanned,
                stale_with_motion=stale_motion if timing["to_host"] else None,
                motion_with_next_pose=len(newer_ages), stale_with_next_pose=stale_newer,
                next_pose_age_us=percentiles(newer_ages),
                cpu_us={k: percentiles(v) for k, v in timing.items()},
                request_age_us=percentiles(ages),
                policies={key: dict(covered=hits[key], newer_covered=fresh_hits[key],
                                    mean_extra_pct=round(cost/valid,3),
                                    peak_extra_pct=round(peak[key],3)) for key,cost in costs.items()})


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("log", type=Path)
    parser.add_argument("--first", type=int, default=5115)
    parser.add_argument("--last", type=int, default=5505)
    args = parser.parse_args()
    with args.log.open(encoding="utf-8-sig", errors="replace") as stream:
        print(json.dumps(summarize(stream, args.first, args.last), indent=2))
