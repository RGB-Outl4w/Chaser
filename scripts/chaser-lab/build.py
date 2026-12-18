"""Build the file:// dashboard from local Chaser logs. No network or title access."""
import argparse
from adaptive import Replay, hint_slack
from bisect import bisect_right
from collections import Counter, defaultdict, deque
import csv
from datetime import datetime
import json
import os
from pathlib import Path
import re
from statistics import median
import tempfile

HERE = Path(__file__).resolve().parent
NAME = re.compile(r"(\d{8}-\d{6}-\d{3})-chaser(-portable)?-Play\.log")
WINDOW = re.compile(r"times between presents over (\d+) frames: .*?median ([\d.]+), 95th percentile ([\d.]+), 99th ([\d.]+), longest ([\d.]+)")
FIELDS = re.compile(r"\b(\w+)=(\d+)")
SIZE = re.compile(r"\brender=(\d+x\d+)")
STAGES = ("submission stages", "texture stages", "mip stages", "slow submission", "command list stages",
          "buffer view stages")
DRIVER_CALLS = {"Chaser depth twin": "Depth companion", "Chaser slow list reset": "Command list reset",
                "Chaser slow texture creation": "Texture creation"}
VERSION = 1


def correlate(path, stalls, timestamps):
    """Keep whole counter intervals that overlap the frame, without interpolation."""
    for trace in sorted(path.parent.glob(path.stem + "-trace-*.csv")):
        rows = []
        with trace.open(encoding="utf-8-sig", errors="replace", newline="") as stream:
            for row in csv.DictReader(stream):
                try:
                    at = datetime.fromisoformat(row["utc"].replace("Z", "+00:00")).timestamp()
                    values = [int(row[k]) for k in ("elapsedMs", "cpuMs", "gpu3Dms",
                                                     "ioReadBytes", "ioWriteBytes", "systemPagesIn")]
                except (KeyError, AttributeError, TypeError, ValueError):
                    continue
                if values[0] > 0 and min(values) >= 0:
                    rows.append((at, values))
        rows.sort()
        ends = [t for t, _ in rows]
        for stall in stalls:
            end = timestamps.get(stall[0])
            if not end or len(stall) > 5:
                continue
            start = bisect_right(ends, end - stall[1] / 1000)
            samples = []
            for i in range(start, len(rows)):
                at, values = rows[i]
                if at - values[0] / 1000 >= end:
                    break
                samples.append([round((at - end) * 1000), *values])
            if samples:
                stall.append([sum(col) for col in zip(*samples)][1:])
                stall.append(samples)


def storage_delta(path):
    """Keep process I/O, cache growth and whole-system counters separate."""
    try:
        sample = json.loads(path.read_text(encoding="utf-8-sig"))
        start, end = sample["start"], sample["end"]
        if not isinstance(start, dict) or not isinstance(end, dict):
            return {}
        seconds = (datetime.fromisoformat(end["utc"].replace("Z", "+00:00")) -
                   datetime.fromisoformat(start["utc"].replace("Z", "+00:00"))).total_seconds()
    except (OSError, KeyError, TypeError, AttributeError, ValueError):
        return {}
    if seconds <= 0:
        return {}
    result = {"seconds": round(seconds, 1)}
    if end.get("memoryStop") in ("Time limit", "Close check", "Low available RAM", "Low free commit",
                                 "Memory sampler stopped", "Memory counters unavailable", "Early exit"):
        result["memoryStop"] = end["memoryStop"]
        for key in ("launchRamMiB", "minRamMiB", "minCommitMiB"):
            if type(end.get(key)) is int and 0 <= end[key] <= 2**31 - 1:
                result[key] = end[key]
    written = end.get("processWrittenBytes")
    if type(written) is int and written >= 0:
        result["processWrittenBytes"] = written
    for k in sorted(start.keys() & end.keys()):
        if k not in ("data.bin", "index.bin", "pagesOut") and not re.fullmatch(r"disk \d+(?: [A-Z]:)+", k):
            continue
        if type(start[k]) is int and type(end[k]) is int and 0 <= start[k] <= end[k]:
            result[k] = end[k] - start[k]
    return result


def memory_change(samples):
    """Compare two disjoint 30-second medians. Changing scenes can move both."""
    if not samples or samples[-1][0] < 180:
        return None
    end = samples[-1][0]
    start = 600 if end >= 660 else 120
    early = [row for row in samples if start <= row[0] < start + 30]
    late = [row for row in samples if end - 30 < row[0] <= end]
    if min(len(early), len(late)) < 3:
        return None
    def delta(i):
        return median(row[i] for row in late) - median(row[i] for row in early)
    return dict(start=start, end=end, private=delta(1), gpu=delta(2))


def transition_window(samples, first, last):
    """Inclusive interval window. Reject missing or ambiguous frame tokens."""
    values = [samples.get(i) for i in range(first, last + 1)]
    if not values or any(t is None or t <= 0 for t in values):
        return None
    peak = max(values)
    streak = longest = 0
    for us in values:
        streak = streak + 1 if us >= 40000 else 0
        longest = max(streak, longest)
    p99 = sorted(values)[(99 * len(values) - 1) // 100]
    return dict(first=first, last=last, peak=peak / 1000, at=first + values.index(peak),
                p99=p99 / 1000, late=sum(t >= 40000 for t in values), streak=longest,
                hitches=sum(t >= 45000 for t in values), overBudget=sum(t > 33333 for t in values))


def event_time(line):
    try:
        return datetime.fromisoformat(line.split()[0].replace("Z", "+00:00")).timestamp()
    except ValueError:
        return None


def transition_results(result, samples, cpu, gpu, entry, waits=None, events=()):
    rows = []
    def add(name, first, last):
        row = transition_window(samples, first, last)
        if row:
            following = samples.get(row["at"] + 1)
            # One compile can block several workers. Avoid adding overlapping waits.
            longest = max((max(kinds.values()) for frame, kinds in (waits or {}).items()
                           if first <= frame <= last), default=None)
            rows.append(dict(name=name, following=following / 1000 if following else None,
                             pipelineWait=longest, **row))
            if gpu and result.get("frameCheck"):
                marks = [gpu.get(i, {}).get("0") for i in range(first, last + 1)]
                if all(m and "sun_marks" in m for m in marks):
                    rows[-1]["graphics"] = dict(
                        active=sum(m["active_us"] for m in marks) / len(marks),
                        sun=sum(m["sun_us"] for m in marks) / len(marks),
                        paired=sum(m["sun_marks"] == 2 for m in marks),
                        over=sum(m["active_us"] > 33333 for m in marks))

    if samples:
        if entry is not None:
            add("After entry", entry + 1, entry + 120)
            if result.get("fpsCap") == 30 and not result.get("frameCheck"):
                add("Camera change", entry + 3510, entry + 3839)
        if result.get("cameraTurn"):
            add("Scripted stick turn", 5115, 5505)
        elif result.get("frameCheck"):
            add("Quiet", 1501, 3600)
            add("Camera change", 4081, 4440)
            add("After camera change", 4441, 6000)
        markers = result.get("restartFrames", [])
        for i in range(0, len(markers), 6):
            cycle = 1 + i // 6
            a, b, c, d, e, f = markers[i:i + 6]
            add(f"{cycle} · Checkpoint 1", a, b)
            add(f"{cycle} · Checkpoint 2", c, d)
            add(f"{cycle} · Mission", e, f)
            add(f"{cycle} · Mission handoff", f + 1, f + 84)
            add(f"{cycle} · Cutscene", f + 85, f + 404)
            add(f"{cycle} · Streaming approach", f + 2495, f + 2794)
            add(f"{cycle} · Streaming", f + 2795, f + 3094)
    if rows:
        result["transitionWindows"] = rows
    if cpu:
        # A wait can start on an older frame and end beside another waiter
        # on the same pipeline. Match log completion times, never add them.
        completed = sorted(events)
        ends = [event[0] for event in completed]
        previous = 0
        for row in cpu:
            at = row.pop("_at", None)
            if at is not None:
                first = bisect_right(ends, max(previous, at - row["interval_us"] / 1e6))
                for _, key, us in completed[first:bisect_right(ends, at)]:
                    row[key] = max(row.get(key, 0), us)
                previous = at
            if row["frame"] in gpu:
                row["queues"] = gpu[row["frame"]]
        result["transitionTrace"] = sorted(cpu, key=lambda a: -a["interval_us"])[:100]
    elif gpu and samples:
        # GPU-only diagnostics have no CPU events. Use the logged present
        # intervals without manufacturing zero-valued CPU stage timings.
        candidates = (i for i in gpu if "0" in gpu[i] and samples.get(i)
                      and (not result.get("frameCheck") or 1501 <= i <= 6000))
        result["gpuTrace"] = [dict(frame=i, interval_us=samples[i], queues=gpu[i])
                              for i in sorted(candidates, key=samples.get, reverse=True)[:100]]


DELIVERY_KEYS = ("focused", "ok", "ids", "ticks", "tick_us", "peak_tick_us", "fg_us", "present_us",
                 "covered", "outputs", "singles", "doubles", "hudless", "resets", "dxgi", "presents", "refreshes")


def delivery_window(samples, blocks, entry, fg):
    """Same 4,500 rendered frames in both arms. Never fill gaps with the requested multiplier."""
    first, last = 1501, 6000
    timing = transition_window(samples, first, last)
    if not timing or not entry or entry >= first:
        return None
    rows = [blocks.get(i) for i in range(first, last + 1, 60)]
    for row in rows:
        if not row or any(k not in row for k in DELIVERY_KEYS):
            return None
        if any(row[k] > 60 for k in ("focused", "ok", "ids", "ticks", "covered", "hudless", "resets", "dxgi")):
            return None
        known = row["singles"] + row["doubles"]
        outputs = row["singles"] + 2 * row["doubles"]
        if known > row["covered"] or outputs > row["outputs"] or (known == row["covered"] and outputs != row["outputs"]):
            return None
    total = Counter()
    for row in rows:
        total.update({k: row[k] for k in DELIVERY_KEYS})
    n = last - first + 1
    seconds = sum(samples[i] for i in range(first, last + 1)) / 1e6
    span = sum(samples[i] for i in range(first, first + 60))
    worst, at = span, first
    for i in range(first + 60, last + 1):
        span += samples[i] - samples[i - 60]
        if span > worst:
            worst, at = span, i - 59

    def rate(value):
        return round(value / seconds, 3)

    result = dict(timing, frames=n, fps=rate(n), seconds=round(seconds, 3),
                  slowest=round(60e6 / worst, 3), slowestAt=at,
                  tickMs=round(total["tick_us"] / total["ticks"] / 1000, 3) if total["ticks"] else None,
                  peakTickMs=max(r["peak_tick_us"] for r in rows) / 1000,
                  fgMs=round(total["fg_us"] / n / 1000, 3), presentMs=round(total["present_us"] / n / 1000, 3))
    for k in DELIVERY_KEYS:
        if not k.endswith("_us"):
            result[k] = total[k]
    if fg == 2 and total["covered"] == n:
        result["streamline"] = rate(total["outputs"])
        if total["singles"] + total["doubles"] == n:
            result["extra"] = rate(total["doubles"])
    if (total["dxgi"] == total["focused"] == total["ok"] == n
            and all(row["presents"] and row["refreshes"] for row in rows)):
        result["dxgiRate"] = rate(total["presents"])
        if "streamline" in result:
            cuts = [row for row in rows if row["resets"]]
            result["resetBlocks"] = len(cuts)
            result["resetDelta"] = sum(row["outputs"] - row["presents"] for row in cuts)
            result["otherDelta"] = total["outputs"] - total["presents"] - result["resetDelta"]
    return result


def pose_stats(scores, signals=()):
    # Keep stops and reversals. Dropping quiet frames hides overshoot.
    n = len(scores)
    if not n:
        return dict(count=0)
    peak_frame, _, peak = max(scores, key=lambda s: s[2])
    result = dict(count=n, peak=peak, peakFrame=peak_frame, moving=sum(h >= 10000 for _, h, e in scores),
                better=sum(e < h for _, h, e in scores), worse=sum(e > h for _, h, e in scores),
                hold=sum(h for _, h, e in scores) / n, error=sum(e for _, h, e in scores) / n,
                hold95=sorted(h for _, h, e in scores)[(95*n-1)//100],
                error95=sorted(e for _, h, e in scores)[(95*n-1)//100])
    if len(signals) == n:
        # A stop means a zero-motion prediction, so its error equals the
        # held-view error. The mask is frozen at the preceding observation.
        forecasts = {}
        for name, bit in (("step", 0), ("poll", 1), ("pollLag", 2), ("read", 4), ("readLag", 8)):
            errors = [h if s[1] & bit else s[0] for (_, h, _), s in zip(scores, signals)]
            peak = max(errors)
            forecasts[name] = dict(mean=sum(errors)/n, p95=sorted(errors)[(95*n-1)//100],
                                   peak=peak, peakFrame=scores[errors.index(peak)][0],
                                   changed=sum(bool(s[1] & bit) for s in signals))
        if all(s[2] is not None and s[3] is not None for s in signals):
            errors = [s[2] for s in signals]
            peak = max(errors)
            forecasts["adjusted"] = dict(mean=sum(errors)/n, p95=sorted(errors)[(95*n-1)//100],
                                         peak=peak, peakFrame=scores[errors.index(peak)][0],
                                         changed=sum(s[3] < 1000000 for s in signals))
            # Validate the causal decision against the two possible outcomes.
            # Old or incomplete logs still retain their original forecast table.
            if all(len(s) == 6 and s[4] in (0, 1) and s[5] == (s[2] if s[4] else h)
                   for (_, h, _), s in zip(scores, signals)):
                errors = [s[5] for s in signals]
                peak = max(errors)
                forecasts["guarded"] = dict(mean=sum(errors)/n, p95=sorted(errors)[(95*n-1)//100],
                                            peak=peak, peakFrame=scores[errors.index(peak)][0],
                                            changed=sum(not s[4] or s[3] < 1000000 for s in signals),
                                            eligible=sum(s[4] for s in signals))
        result["forecasts"] = forecasts
    return result


def heap_window(sweeps, delivery):
    """Pair usage and budget at the same instant, within the rendered interval window."""
    valid = [s for s in sweeps if delivery["first"] <= s.get("frame", -1) <= delivery["last"]
             and "used" in s and s.get("budget", 0) > 0]
    if not valid:
        return None
    tightest = min(valid, key=lambda s: s["budget"] - s["used"])
    return dict(samples=len(valid), median=median(s["used"] for s in valid),
                peak=max(s["used"] for s in valid), margin=tightest["budget"] - tightest["used"],
                closest=tightest["frame"])


def heap_summary(sweeps, rotations, slow_waits, growth):
    # A spare can survive many sweeps. Never add repeated observations
    # together as reclaimed memory. Missing list locks are missing samples.
    def peak(key):
        return max((s[key] for s in sweeps if key in s), default=None)

    def p95(values):
        return sorted(values)[(95 * len(values) - 1) // 100] if values else None

    return dict(sweeps=len(sweeps), **{k: sum(s[k] for s in sweeps) for k in
                ("hot", "over", "eligible", "busy", "released")},
                peak=peak("peak"), attached=peak("attached"), idle=peak("idle_bind"), backs=peak("back_bind"),
                rotations=len(rotations), release95=p95([s["release_ns"] for s in rotations]),
                held95=p95([s["held_ns"] for s in rotations]), slowWaits=slow_waits,
                growth=len(growth), growPeak=max(growth, default=None))


BIND_OWNERS = ("chunks", "oversize", "descriptor", "directory", "indirect", "budget", "constants", "copy")


def bind_summary(samples, scratch, delivery):
    """Keep simultaneous values at peak Bind. Never sum independent peaks or cumulative counters."""
    first, last = (delivery["first"], delivery["last"]) if delivery else (0, 2**64 - 1)
    result = {}
    for place, name in enumerate(("card", "pc")):
        rows = [r for r in samples if r["place"] == place and first <= r["frame"] <= last]
        if not rows:
            continue
        peak = max(rows, key=lambda r: r["total"])
        idle = [r["idle"] for r in rows if "idle" in r and r["idle"] <= r["chunks"]]
        result[name] = dict(peak=peak, samples=len(rows), idleSamples=len(idle),
                            idleMedian=median(idle) if idle else None,
                            exact=sum(sum(r[k] for k in BIND_OWNERS) == r["total"] for r in rows))
    use = [r for r in scratch if first <= r["frame"] <= last]
    if len(use) >= 2:
        delta = {k: use[-1][k] - use[0][k] for k in
                 ("created", "tiny", "small", "medium", "large", "capacity", "occupied")}
        if min(delta.values()) >= 0 and delta["capacity"] >= delta["occupied"]:
            result["use"] = dict(delta, first=use[0]["frame"], last=use[-1]["frame"])
    return result


def forecast_summary(path, probe):
    if not probe.get("events") or probe.get("lost") != 0:
        return None
    try:
        if path.stat().st_size > 8192:
            return None
        raw = json.loads(path.read_text(encoding="ascii"))
        def count(obj, key):
            n = obj[key]
            if type(n) is not int or not 0 <= n <= 100000:
                raise ValueError("invalid forecast count")
            return n
        if count(raw,"events") != probe["events"] or count(raw,"bases") != probe.get("bases"):
            return None
        data = dict(blocked=count(raw,"blocked"), new_blocked=count(raw,"new_blocked"), policies={})
        methods = ["family","transition","recurring"]
        if "combined" in raw["policies"]:
            methods = ["late", "neighbor", "combined"]
        elif "context" in raw["policies"]:
            methods.extend(["context","revisit"])
        for name in methods:
            p = raw["policies"][name]
            verdicts = ("possible","conflict","late","unused","redundant","unknown")
            row = {k:count(p,k) for k in (*verdicts,"picks","pool","used","pool_misses","near_slow")}
            if (row["picks"] > 8 or row["picks"] != sum(row[k] for k in verdicts)
                    or row["near_slow"] > row["possible"]):
                return None
            data["policies"][name] = row
        return data
    except (OSError, ValueError, TypeError, KeyError):
        return None


def parse(path):
    stamp, portable = NAME.fullmatch(path.name).groups()
    result = dict(id=stamp, portable=bool(portable), windows=[], stalls=[], warm=None, size="", errors=0,
                  fg=None, warnings=0, end="Open / interrupted", gpu=None,
                  ram=None, writes=None, waits=0, dof=True, diagnostics=False, gpuTrend=[])
    stages = {}
    mip_batches = {}
    buffer_batches = {}
    wait_kinds = {}
    list_ops = {}
    last_worker = {}
    samples_us, transition_cpu, transition_gpu = {}, [], {}
    adaptive = None
    memory_samples = {}
    pose_scores, pose_skips, pose_cost, pose_signals = [], Counter(), [], []
    pose_context = []
    sweeps, rotations, slow_waits, growth = [], [], 0, []
    owners, scratch, residency = [], [], []
    completions = []
    delivery = {}
    timestamps = {}
    hitch = None
    hitch_samples = []
    result["revision"] = ""
    meta = path.with_suffix(".json")
    if meta.is_file():
        try:
            config = json.loads(meta.read_text(encoding="utf-8-sig"))
            if isinstance(config, dict) and re.fullmatch(r"[0-9A-F]{12}", str(config.get("binary", ""))):
                result["binary"] = str(config["binary"])
                if config.get("frameCheck") is True:
                    result["frameCheck"] = True
                    result["cameraTurn"] = config.get("cameraTurn") is True
                    if result["cameraTurn"]:
                        route = config.get("turnPattern", "original")
                        result["turnPattern"] = route if route in ("original", "mixed", "short", "ramp") else "unknown"
                if type(config.get("storageWorkers")) is int and 1 <= config["storageWorkers"] <= 64:
                    result["storageWorkers"] = config["storageWorkers"]
                if config.get("reflexRequested") == "off":
                    result["reflex"] = "Off requested"
                if config.get("portwatch") in ("Off", "Hardware"):
                    result["portwatch"] = config["portwatch"]
                if type(config.get("frameGeneration")) is int and config["frameGeneration"] in (0, 2, 3, 4):
                    result["fgSetting"] = config["frameGeneration"]
                for key in ("keptMipsMiB", "hitchMs"):
                    if type(config.get(key)) is int and 0 <= config[key] <= 99999:
                        result[key] = config[key]
                result["pieceSkip"] = config.get("pieceSkip") is True
                if type(config.get("replayProtocol")) is int and config["replayProtocol"] == 1:
                    result["protocol"] = 1
                if type(config.get("fpsCap")) is int and 1 <= config["fpsCap"] <= 240:
                    result["fpsCap"] = config["fpsCap"]
                result["zlibRecycle"] = config.get("zlibRecycle") is True
                result["heapIndex"] = config.get("heapIndex") is True
                if config.get("rampCache") in ("1", "verify"):
                    result["rampCache"] = config["rampCache"]
                if config.get("depthPaging") in ("off", "twins", "both"):
                    result["depthPaging"] = config["depthPaging"]
                if type(config.get("listThreads")) is int:
                    result["listThreads"] = config["listThreads"]
                result["primeBinds"] = config.get("primeBinds") is True
                for key in ("earlyPriority", "largestFirst", "thinTrace", "primeScratch", "primeBuffers", "primeAllocators",
                            "primeTargets", "parallelTextures", "transfers", "earlyTrim", "tryMipTrim", "mipPages",
                            "compactBudget", "fedGrid", "relayReuse", "sunPairs", "heapProbe", "trimCardSpares", "slabUnlock",
                            "scratchTiers", "indirectPool", "streamProbe", "bindingProbe", "detileReuse"):
                    result[key] = config.get(key) is True
                result["tryMipTrim"] |= result["transfers"]
                result["compactBudget"] |= result["transfers"]
                result["diagnostics"] = result.get("rampCache") == "verify" or any(config.get(key) is True for key in
                                            ("observer", "bindTiming", "gpuTimings", "displayTimings", "frameProbe", "heapProbe", "streamProbe", "bindingProbe", "cameraTurn", "frameCapture", "stageTiming", "thinTrace", "traceSuspend"))
                if config.get("warpCoverage") is True:
                    result["warpCoverage"] = result["diagnostics"] = True
                if config.get("adaptiveObserver") is True:
                    result["diagnostics"] = True
                    adaptive = Replay()
                if config.get("rtLifetime") is True:
                    result["rtLifetime"] = result["diagnostics"] = True
                if config.get("temporalGI") in ("probe", "on"):
                    result["temporalGI"] = config["temporalGI"]
                    result["diagnostics"] = True
                seconds = config.get("closeCheckSeconds")
                if type(seconds) is int and 45 <= seconds <= 234:
                    result["diagnostics"] = True
                seconds = config.get("stabilitySeconds")
                if type(seconds) is int and 45 <= seconds <= 5400:
                    result["stabilitySeconds"] = seconds
                    result["diagnostics"] = True
                    markers = config.get("restartFrames")
                    if (isinstance(markers, list) and 6 <= len(markers) <= 48 and len(markers) % 6 == 0
                            and all(type(n) is int and 1 <= n <= 1000000 for n in markers)
                            and markers == sorted(set(markers))):
                        result["restartFrames"] = markers
                if config.get("frameCapture") is True:
                    folder = path.parent.parent / "captures" / stamp
                    result["screenshots"] = config.get("screenshots") is True
                    minimum = 1 if result["screenshots"] else 800
                    result["captures"] = sorted(int(m[1]) for p in folder.glob("frame-*.png")
                                                if (m := re.fullmatch(r"frame-([1-9]\d{0,7})\.png", p.name))
                                                and int(m[1]) >= minimum and p.is_file())
        except (OSError, ValueError):
            pass
    count = 0
    start = prev = first_dlss = None
    launch = entry_id = None
    rendered = shown = us = 0
    with path.open(encoding="utf-8-sig", errors="replace") as log:
        for line in log:
            if "larp_gpu::streamline:" in line and (" WARN " in line or "eWarnOutOfVRAM" in line):
                for key, message in (("extent", "Invalid backbuffer resource extent"),
                                     ("alignment", "unsupported alignment"),
                                     ("sync", "slDLSSGGetState must be synchronized"),
                                     ("vram", "eWarnOutOfVRAM"),
                                     ("reset", "frame timer")):
                    if message in line:
                        counts = result.setdefault("streamline", {})
                        counts[key] = counts.get(key, 0) + 1
                        break
            if "Chaser warp coverage " in line or "Chaser warp unmatched " in line:
                result["warpCoverage"] = result["diagnostics"] = True
                continue
            if "Chaser RT lifetime " in line:
                result["rtLifetime"] = result["diagnostics"] = True
                continue
            if "Chaser temporal GI ready " in line or "Chaser temporal GI binds " in line:
                result["diagnostics"] = True
                if "Chaser temporal GI ready " in line:
                    result["temporalGI"] = "on" if "apply=true" in line else "probe"
                continue
            if "Chaser binding probe enabled" in line or "Chaser binding eligibility " in line or "Chaser binding range " in line:
                result["diagnostics"] = True
                result["bindingProbe"] = True
                continue
            if "Chaser texture blocks " in line or "Chaser detile requests " in line or "Chaser stream overflow " in line:
                result["diagnostics"] = True
                result["streamProbe"] = True
                continue
            if " INFO " not in line:
                result["errors"] += int(" ERROR " in line)
                result["warnings"] += int(" WARN " in line)
                if "slDLSSGGetState returned eWarnOutOfVRAM" in line:
                    result["fgVramWarning"] = True
                if "hitch: frame interval exceeded threshold" in line:
                    try:
                        at = datetime.fromisoformat(line.split()[0].replace("Z", "+00:00")).timestamp()
                        times = {key: float(value) for key, value in re.findall(r"\b(\w+)_ms=(\d+\.\d+)", line)}
                        hitch = (at, dict(FIELDS.findall(line)).get("draws"), times)
                        if "dt" in times and first_dlss is not None and 55 <= at - first_dlss <= 201:
                            hitch_samples.append((at, times))
                    except ValueError:
                        hitch = None
                continue
            if "Chaser indirect sets " in line:
                result["diagnostics"] = True
                d = {k: int(v) for k, v in FIELDS.findall(line) if len(v) <= 16}
                if all(k in d for k in ("hits", "misses", "full")):
                    result["indirectSets"] = d
                continue
            if "Chaser bind owners " in line or "Chaser scratch use " in line or "Chaser cache residency " in line:
                result["diagnostics"] = True
                d = {k: int(v) for k, v in FIELDS.findall(line) if len(v) <= 16}
                if "Chaser bind owners " in line:
                    if all(k in d for k in ("frame", "place", "total", "missed", *BIND_OWNERS)):
                        owners.append(d)
                elif "Chaser scratch use " in line:
                    if all(k in d for k in ("frame", "created", "tiny", "small", "medium", "large", "capacity", "occupied")):
                        scratch.append(d)
                elif (phase := re.search(r'\bphase="?(before|after|later)\b', line)):
                    if (all(k in d for k in ("look", "index", "bytes", "sampled", "valid", "us"))
                            and 0 <= d["valid"] <= d["sampled"] <= 1024 and d["sampled"]):
                        residency.append(dict(d, phase=phase[1]))
                continue
            if "Chaser heap sweep " in line or "Chaser slab placement " in line or "Chaser card growth " in line:
                result["diagnostics"] = True
                d = {k: int(v) for k, v in FIELDS.findall(line) if len(v) <= 16}
                if "Chaser heap sweep " in line and all(k in d for k in
                        ("hot", "over", "eligible", "busy", "peak", "released", "attached")):
                    sweeps.append(d)
                elif "Chaser slab placement " in line:
                    slow_waits += d.get("wait_ns", 0) >= 50000
                    if "release_ns" in d and "held_ns" in d:
                        rotations.append(d)
                elif "Chaser card growth " in line and "us" in d:
                    growth.append(d["us"])
                continue
            if "Chaser pose " in line:
                result["diagnostics"] = True
                d = {k: int(v) for k, v in FIELDS.findall(line) if len(v) <= 16}
                if 1501 <= d.get("frame", 0) <= 6000:
                    if "Chaser pose skip " in line and (m := re.search(r'reason="?([a-z]+)', line)):
                        pose_skips[m[1]] += 1
                    elif "Chaser pose score " in line and all(k in d for k in ("hold_udeg", "error_udeg")):
                        pose_scores.append((d["frame"], d["hold_udeg"], d["error_udeg"]))
                        if m := re.search(r'\bcontext=(Unknown|Inactive|Cinematic|FirstPerson|OnFoot|Vehicle)\b', line):
                            pose_context.append(m[1])
                        if "step_udeg" in d and d.get("edges", 16) < 16:
                            pose_signals.append((d["step_udeg"], d["edges"], d.get("adjusted_udeg"), d.get("gain_ppm"),
                                                 d.get("eligible"), d.get("guarded_udeg")))
                    else:
                        continue
                    if "cpu_ns" in d:
                        pose_cost.append(d["cpu_ns"])
                continue
            if "Chaser DXGI cadence " in line:
                counters = {k: int(v) for k, v in FIELDS.findall(line) if len(v) <= 16}
                histogram = re.search(r"refresh_intervals=\[([\d, ]{1,200})\]", line)
                if histogram and all(k in counters for k in ("last", "missed", "disjoint", "longest")):
                    values = [s.strip() for s in histogram[1].split(",")]
                    if len(values) == 18 and all(s.isdigit() for s in values):
                        result["cadence"] = dict(counters, histogram=list(map(int, values)))
                        result["diagnostics"] = True
                continue
            if "Chaser delivery " in line:
                row = {k: int(v) for k, v in FIELDS.findall(line) if len(v) <= 16}
                if "first" in row:
                    key = row["first"]
                    delivery[key] = row if key not in delivery else None
                continue
            if "Chaser adaptive v1 " in line or "Chaser adaptive v2 " in line:
                result["diagnostics"] = True
                if adaptive is None:
                    adaptive = Replay()
                adaptive.add(line)
                continue
            if "Chaser present block " in line:
                block = re.search(r"first=(\d{1,9}) intervals_us=\[([\d, ]{1,1200})\]", line)
                if block:
                    values = [s.strip() for s in block[2].split(",")]
                    if len(values) <= 60 and all(s.isdigit() and len(s) <= 16 for s in values):
                        for frame, value in enumerate(values, int(block[1])):
                            samples_us[frame] = int(value) if frame not in samples_us else None
                continue
            if "Chaser transition CPU " in line:
                fields = {k: int(v) for k, v in FIELDS.findall(line)}
                if "frame" in fields and "interval_us" in fields:
                    fields["_at"] = event_time(line)
                    transition_cpu.append(fields)
                continue
            if "Chaser relay scans " in line:
                result["diagnostics"] = True
                fields = dict(FIELDS.findall(line))
                keys = ("scans", "blocked", "taken", "total_ns")
                if all(k in fields and len(fields[k]) <= 16 for k in keys) and int(fields["scans"]):
                    totals = result.setdefault("relayScans", dict.fromkeys(keys, 0))
                    for k in keys:
                        totals[k] += int(fields[k])
                continue
            if "Chaser relay wait " in line and 'reason="capacity"' in line:
                if (at := event_time(line)) is not None and (m := re.search(r"\bus=(\d{1,12})\b", line)):
                    completions.append((at, "capacity_peak_us", int(m[1])))
                continue
            if "Chaser memory sample " in line:
                result["diagnostics"] = True
                fields = {k: int(v) for k, v in FIELDS.findall(line) if len(v) <= 16}
                if all(k in fields for k in ("frame", "used", "budget", "target")) and fields["budget"]:
                    memory_samples[fields["frame"]] = (fields["budget"] - fields["used"],
                                                        fields["target"] - fields["used"])
                continue
            if "Chaser device spans " in line:
                result["diagnostics"] = True
                fields = {k: int(v) for k, v in FIELDS.findall(line)}
                if all(k in fields for k in ("frame", "queue", "delay_us", "active_us")):
                    queues = transition_gpu.setdefault(fields["frame"], {})
                    q = queues.setdefault(str(fields["queue"]), dict(delay_us=0, active_us=0))
                    q["delay_us"] = max(q["delay_us"], fields["delay_us"])
                    q["active_us"] += fields["active_us"]
                    if "sun_marks" in fields and "sun_us" in fields:
                        for k in ("sun_us", "sun_marks"):
                            q[k] = q.get(k, 0) + fields[k]
                    if fields.get("peak_us", 0) > q.get("peak_us", 0):
                        q["peak_us"] = fields["peak_us"]
                        name = line.partition(" peak_name=")[2].strip()
                        q["peak_name"] = name[:120]
                continue
            if "Chaser mip read allocations " in line:
                totals = result.setdefault("mipReadTotals", dict(misses=0, bytes=0, alloc_us=0, fallbacks=0))
                for k, v in FIELDS.findall(line):
                    if k in totals:
                        totals[k] += int(v)
                continue
            if "Chaser stream transfers " in line:
                totals = result.setdefault("transferTotals", {})
                for k, v in FIELDS.findall(line):
                    if k in ("early", "merged", "duplicates", "deferred", "retired", "limited"):
                        totals[k] = totals.get(k, 0) + int(v)
                continue
            if "vodka: chaser build " in line and launch is None:
                try:
                    launch = datetime.fromisoformat(line.split()[0].replace("Z", "+00:00")).timestamp()
                except ValueError:
                    pass
            if "Chaser first scripted press " in line:
                fields = dict(FIELDS.findall(line))
                if "frame" in fields and "process_ms" in fields:
                    result.setdefault("firstPress", dict(frame=int(fields["frame"]), seconds=int(fields["process_ms"]) / 1000))
            elif "Chaser startup scratch " in line or "Chaser startup allocators " in line or "Chaser startup buffers " in line:
                fields = dict(FIELDS.findall(line))
                counts = {"ready": "scratch", "count": "allocators", "owned": "owned", "uploaded": "uploaded"}
                result.setdefault("reserves", {}).update({name: int(fields[k]) for k, name in counts.items() if k in fields})
            elif "Chaser entry texture batch " in line:
                fields = dict(FIELDS.findall(line))
                if "prepared" in fields and "candidates" in fields:
                    work = result.setdefault("entryTextures", dict(batches=0, prepared=0, candidates=0))
                    work["batches"] += 1
                    work["prepared"] += int(fields["prepared"])
                    work["candidates"] += int(fields["candidates"])
            elif "Chaser startup target heaps " in line or "Chaser entry target ranges " in line:
                fields = dict(FIELDS.findall(line))
                values = result.setdefault("entryTargets", {})
                values.update({k: int(fields[k]) for k in ("ready", "kib", "us", "ranges") if k in fields})
            elif "Chaser world entry " in line and entry_id is None:
                fields = dict(FIELDS.findall(line))
                if "frame" in fields and "interval_us" in fields:
                    entry_id = int(fields["frame"])
                    result["entryFrame"] = int(fields["interval_us"]) / 1000
                    if launch is not None:
                        try:
                            at = datetime.fromisoformat(line.split()[0].replace("Z", "+00:00")).timestamp()
                            if at >= launch:
                                result["launchToWorld"] = round(at - launch, 3)
                        except ValueError:
                            pass
            elif "Chaser after entry " in line and entry_id is not None:
                fields = dict(FIELDS.findall(line))
                if all(k in fields for k in ("frames", "max_us", "over_45")):
                    result["afterEntry"] = dict(frames=int(fields["frames"]), peak=int(fields["max_us"]) / 1000,
                                                over45=int(fields["over_45"]))
            elif "host ray tracing: LARP_RT=off" in line:
                result["rt"] = "Off"
            elif "Reflex: through Streamline;" in line and (mode := re.search(r"\bmode=(Off|On|Boost)\b", line)):
                result["reflex"] = mode[1]
                result["streamlineReflex"] = True
            elif "Reflex: low latency mode on;" in line and "boost=" in line:
                result["reflex"] = "Boost" if "boost=true" in line else "On"
            elif "Reflex: low latency mode off" in line:
                result["reflex"] = "Off"
            elif "submit ahead (LARP_SUBMIT_AHEAD=1): title queue calls" in line:
                result["submitAhead"] = True
            elif "LARP_MIP_BIAS:" in line:
                if m := re.search(r"LARP_MIP_BIAS: (auto-soft|auto|offset [+-]\d+\.\d+)\b", line):
                    result["mipBias"] = m[1]
                elif m := re.search(r"LARP_MIP_BIAS: (\d+) samplers; .*changed (\d+), unchanged", line):
                    result["mipSamplers"] = [int(m[2]), int(m[1])]
            elif "jitter negated (LARP_DLSS_JITTER=negate)" in line:
                result["negateJitter"] = True
            elif "Chaser: water target isolation" in line:
                if m := re.search(r"enabled=(true|false) targets=(\d+) .*pool_mib=(\d+)", line):
                    result["water"] = dict(enabled=m[1] == "true", targets=int(m[2]), pool=int(m[3]))
            elif "sharpening:" in line and "scratch target made" in line:
                if m := re.search(r'filter="AMD (RCAS|CAS)".*strength=(\d+(?:\.\d+)?)', line):
                    result["sharpen"] = [m[1], round(float(m[2]), 3)]
            elif "host ray tracing: on," in line:
                result["rt"] = "Hardware"
            elif "swap chain: presenting to a window" in line:
                if m := re.search(r"width=(\d+) height=(\d+)", line):
                    result["surface"] = f"{m[1]}x{m[2]}"
            elif "DLSS: first frame evaluated" in line:
                if "evaluated" not in result:
                    try:
                        first_dlss = datetime.fromisoformat(line.split()[0].replace("Z", "+00:00")).timestamp()
                    except ValueError:
                        pass
                if m := re.search(r"input=(\d+x\d+) output=(\d+x\d+) perf_quality=(\d+)", line):
                    result["evaluated"] = [m[1], m[2], int(m[3])]
            elif "dstorage: decoded zlib working set" in line:
                if m := re.search(r"\bmb=(\d+)", line):
                    result["inflateMiB"] = int(m[1])
            elif "dstorage: zlib reuse" in line:
                fields = dict(FIELDS.findall(line))
                if all(k in fields for k in ("requests", "hits", "reused_mb")):
                    totals = [int(fields[k]) for k in ("requests", "hits", "reused_mb")]
                    if totals[0] > result.get("inflateTotals", [0])[0]:
                        result["inflateTotals"] = totals
                        if "recycled" in fields and "recycled_mb" in fields:
                            result["buffersReused"] = [int(fields["recycled"]), int(fields["recycled_mb"])]
            elif "streamed memory:" in line:
                if m := re.search(r"up to (\d+) MB of returned arena pages", line):
                    result["arenaMiB"] = int(m[1])
                if m := re.search(r"category target (\d+) MB \((auto|--stream-budget)\b", line):
                    result["streamTarget"] = int(m[1])
                    result["streamOverride"] = m[2] == "--stream-budget"
            elif "card memory summary" in line:
                # The renderer reports cumulative compaction counters every 900 frames.
                fields = dict(FIELDS.findall(line))
                if "card_mb" in fields and int(fields.get("budget_mb", 0)) > 0:
                    free = int(fields["budget_mb"]) - int(fields["card_mb"])
                    result["minGpuMargin"] = min(result.get("minGpuMargin", free), free)
                if all(k in fields for k in ("moved_mb", "no_room", "level", "kept_mb")):
                    summary = result.setdefault("compaction", {})
                    for k in ("moved_mb", "no_room", "level", "kept_mb"):
                        summary[k] = max(summary.get(k, 0), int(fields[k]))
            elif "placed textures:" in line and (block := re.search(r"top block (\d+) MiB", line)):
                result["textureBlock"] = int(block[1])
            elif "Chaser decoded cache limits" in line:
                limits = dict(FIELDS.findall(line))
                if "append_bytes" in limits and "queue_bytes" in limits:
                    result["cacheLimits"] = [int(limits[k]) for k in ("append_bytes", "queue_bytes")]
            elif "dstorage store: append limit reached" in line:
                result["cacheLimited"] = True
            elif "VODKA-BUILD-ID:" in line:
                if m := re.search(r"VODKA-BUILD-ID:chaser-([a-f0-9]{7,40});", line):
                    result["revision"] = m[1]
            elif "times between presents over" in line:
                m = WINDOW.search(line)
                if not m:
                    continue
                try:
                    t = datetime.fromisoformat(line.split()[0].replace("Z", "+00:00")).timestamp()
                except ValueError:
                    continue
                start = start or t
                frames = int(m[1])
                count += frames
                fps = round(frames / (t - prev), 2) if prev and t > prev else None
                # Wall-clock corrections can shorten a report below the sum
                # of even its fastest presents. Keep the monotonic percentiles.
                shortest = re.search(r"shortest (\d+\.\d+) ms", line)
                if prev and shortest:
                    # Intervals are rounded to 0.1 ms. Allow 100 ms of log skew.
                    duration_ms = (t - prev) * 1000
                    if not (frames * (float(shortest[1]) - .05) - 100 <= duration_ms
                            <= frames * (float(m[5]) + .05) + 100):
                        fps = None
                result["windows"].append([round(t - start, 3), count, *map(float, m.groups()[1:]), fps])
                prev = t
            elif "window focus regained; DLSS-G re-enable scheduled" in line:
                result["focusRearms"] = result.get("focusRearms", 0) + 1
            elif "Chaser DLSS-G interval" in line:
                fields = dict(FIELDS.findall(line))
                inputs = int(fields.get("rendered", 0))
                elapsed = int(fields.get("elapsed_us", 0))
                if not inputs or not elapsed or "presented" not in fields:
                    continue
                outputs = int(fields["presented"])
                samples = result.setdefault("fgIntervals", dict(single=0, partial=0, doubled=0))
                samples["single" if outputs == inputs else "doubled" if outputs == inputs * 2 else "partial"] += 1
                rendered += inputs
                shown += outputs
                us += elapsed
            elif "deferred lists: submission time" in line or "deferred lists: lifetime of the last recording" in line:
                result["thinTrace"] = result["diagnostics"] = True
                if (m := re.search(r"\bsleep_us=(\d{1,12})\b", line)) and (at := event_time(line)) is not None:
                    completions.append((at, "worker_peak_us", int(m[1])))
            elif "Chaser ramp check" in line:
                result["diagnostics"] = True
                counts = result.setdefault("rampChecks", [0, 0, 0])
                counts[0] += 1
                if "cached=true" in line:
                    counts[1 if "matched=true" in line else 2] += 1
            elif "Chaser ramp cache" in line:
                result["rampCache"] = "1"
                if m := re.search(r"\bhits=(\d+)", line):
                    result["rampHits"] = max(int(m[1]), result.get("rampHits", 0))
            elif "Chaser sampling stalled update" in line:
                result["diagnostics"] = True
                fields = dict(FIELDS.findall(line))
                keys = ("tick", "thread", "elapsed_us", "at_ms")
                if all(k in fields for k in keys):
                    result["updateSample"] = {k: int(fields[k]) for k in keys}
            elif "Chaser frame stages" in line:
                result["diagnostics"] = True
                fields = dict(FIELDS.findall(line))
                if "frame" not in fields or "interval_us" not in fields or first_dlss is None:
                    continue
                try:
                    at = datetime.fromisoformat(line.split()[0].replace("Z", "+00:00")).timestamp()
                except ValueError:
                    continue
                # FIELDS deliberately skips negative durations (absent markers).
                frame = int(fields["frame"])
                timing = {k[:-3]: round(int(v) / 1000, 2) for k, v in fields.items() if k.endswith("_us")}
                # The first tracer logged zero sleep even without a tick start.
                if "lead" not in timing and "simulation" not in timing and "to_flip" not in timing:
                    timing.pop("sleep", None)
                stages.setdefault(frame, {})["frame stages"] = timing
                result.setdefault("frameStages", []).append(dict(
                    timing, at=round(at - first_dlss, 3), frame=frame, tick=int(fields.get("tick", 0))))
            elif "Chaser slow frame" in line:
                fields = dict(FIELDS.findall(line))
                if "frame" in fields and "interval_us" in fields:
                    frame = int(fields["frame"])
                    if "observer_ns" in fields and len(fields["observer_ns"]) <= 16:
                        result["diagnostics"] = True
                        obs = result.setdefault("observer", {})
                        ns = int(fields["observer_ns"])
                        if ns > obs.get("slowPeak", {}).get("ns", -1):
                            obs["slowPeak"] = dict(frame=frame, ns=ns, ms=round(int(fields["interval_us"]) / 1000, 2))
                    try:
                        timestamps[frame] = datetime.fromisoformat(
                            line.split()[0].replace("Z", "+00:00")).timestamp()
                    except ValueError:
                        pass
                    # The upstream warning lacks a frame ID. Only join an adjacent,
                    # matching present. Reject old warnings or mismatched draws.
                    if hitch:
                        at, draws, times = hitch
                        hitch = None
                        if (draws == fields.get("draws") and 0 <= timestamps.get(frame, 0) - at <= 0.005
                                and abs(times.get("dt", 0) - int(fields["interval_us"]) / 1000) <= 2):
                            extra = {k: times[k] for k in ("thin_wait", "pre_prep", "heapfeed", "dlssfg",
                                                         "reflex", "frame_wait") if k in times}
                            if extra:
                                stages.setdefault(frame, {})["upstream counters"] = extra
                    result["stalls"].append([int(fields["frame"]), round(int(fields["interval_us"]) / 1000, 2),
                                             int(fields.get("draws", 0)), {k[:-3]: round(int(v) / 1000, 2)
                                             for k, v in fields.items() if k.endswith("_us") and k != "interval_us"}])
            elif "Chaser slow list operation" in line:
                result["diagnostics"] = True
                op = re.search(r'frame=(\d{1,10}) op=\d+ name="([A-Z_0-9]{1,40})" us=(\d{1,10}) '
                               r'worker="(larp-list-\d{1,3}|title)"', line)
                if op:
                    try:
                        at = datetime.fromisoformat(line.split()[0].replace("Z", "+00:00")).timestamp()
                    except ValueError:
                        continue
                    list_ops.setdefault(int(op[1]), []).append((at, int(op[3]) / 1000, op[2], op[4]))
            elif "Chaser " in line and any("Chaser " + s in line for s in STAGES):
                fields = dict(FIELDS.findall(line))
                frame = int(fields.get("frame", 0))
                timings = {k[:-3]: round(int(v) / 1000, 2) for k, v in fields.items() if k.endswith("_us")}
                group = next(s for s in STAGES if "Chaser " + s in line)
                # Initial copies, page checks and list execution are part of
                # prepare. Object updates and small sends are in transfers.
                if group == "submission stages":
                    detail = {k: timings.pop(k) for k in ("initial", "ask", "run", "objects", "small") if k in timings}
                if group == "buffer view stages":
                    result["diagnostics"] = True
                if group == "command list stages" and "worker_wait" in timings:
                    last_worker[frame] = timings["worker_wait"]
                per_frame = stages.setdefault(frame, {})
                if sum(timings.values()) > sum(per_frame.get(group, {}).values()):
                    per_frame[group] = timings
                    if group == "submission stages":
                        per_frame.pop("submission detail", None)
                        if detail:
                            per_frame["submission detail"] = detail
                    if group == "mip stages":
                        mip_batches[frame] = {k: int(fields[k]) for k in ("number", "uploads", "unique") if k in fields}
                    elif group == "buffer view stages" and "slots" in fields:
                        buffer_batches[frame] = dict(slots=int(fields["slots"]), overlapped="overlapped=true" in line)
            elif "Chaser " in line and (call := next((label for key, label in DRIVER_CALLS.items() if key in line), None)):
                fields = dict(FIELDS.findall(line))
                if "frame" not in fields or "us" not in fields:
                    continue
                result["diagnostics"] = True
                ms = int(fields["us"]) / 1000
                group = stages.setdefault(int(fields["frame"]), {}).setdefault("Longest driver calls", {})
                group[call] = max(group.get(call, 0), ms)
                peak = result.setdefault("driverCalls", {})
                peak[call] = max(peak.get(call, 0), ms)
            elif "Chaser startup binds" in line:
                fields = dict(FIELDS.findall(line))
                result["binds"] = {key: int(fields.get(key, 0)) for key in ("bound", "elapsed_us", "longest_us")}
            elif "Chaser slow pipeline bind" in line:
                result["diagnostics"] = True
                fields = dict(FIELDS.findall(line))
                frame = int(fields.get("frame", 0))
                ms = int(fields.get("us", 0)) / 1000
                result["maxBind"] = max(result.get("maxBind", 0), ms)
                group = stages.setdefault(frame, {}).setdefault("Longest pipeline bind", {})
                group["SetPipelineState"] = max(group.get("SetPipelineState", 0), ms)
            elif "Chaser base catalog saved " in line:
                result["diagnostics"] = True
                probe = result.setdefault("observer", {}).setdefault("pairs", {})
                fields = dict(FIELDS.findall(line))
                if "bases" in fields and "us" in fields:
                    probe.update(bases=int(fields["bases"]), catalogUs=int(fields["us"]))
            elif "Chaser pair trace " in line:
                result["diagnostics"] = True
                probe = result.setdefault("observer", {}).setdefault("pairs", {})
                if "Chaser pair trace saved " in line:
                    probe.update({k: int(v) for k, v in FIELDS.findall(line)
                                  if k in ("events", "lost", "bytes") and v.isdigit()})
            elif "Chaser Adaptive Observer shadow enabled" in line or "Chaser observer " in line:
                result["diagnostics"] = True
                observer = result.setdefault("observer", {})
                if match := re.search(r'Chaser observer (warmup|resources|hints|shadow method="(markov|frequency)"|'
                                      r'horizon method="(next|ahead|window)"|plan kind="(graphics|mask)") ', line):
                    section = match[2] or match[3] or match[4] or match[1]
                    observer[section] = {k: int(v) for k, v in FIELDS.findall(line[match.end():]) if len(v) <= 16}
                elif "Chaser observer planned use " in line and "pairs" in observer:
                    match = re.search(r'kind="(graphics|mask)"', line)
                    fields = {k: int(v) for k, v in FIELDS.findall(line)
                              if k in ("demand", "start", "finish", "wait", "frame")}
                    if match and fields.get("demand", -1) >= 0:
                        ready = " ready=true" in line
                        end = fields.get("finish", -1)
                        lead = fields["demand"] - end if ready and 0 <= end <= fields["demand"] else None
                        observer["pairs"].setdefault("uses", []).append(dict(
                            kind=match[1], ready=ready, frame=fields.get("frame"),
                            leadUs=lead, waitUs=max(0, fields.get("wait", 0))))
                elif "Chaser observer retry " in line:
                    fields = {k: int(v) for k, v in FIELDS.findall(line.split("Chaser observer retry ", 1)[1])}
                    if fields.get("recovery") in (3, 15):
                        observer.setdefault("retry", []).append(fields)
                elif "Chaser observer timeline us" in line:
                    # Keep only timing deltas. Missing timestamps are logged as -1.
                    fields = {k: int(v) for k, v in FIELDS.findall(line) if k in
                              ("demand", "available", "candidate", "markov", "frequency", "hint", "start",
                               "finish", "wait") and len(v) <= 16}
                    # Shutdown emits one timeline per mask, even with multiple waiters.
                    if " ready=false " in line and "demand" in fields and fields.get("wait", 0) > 0:
                        totals = observer.setdefault("blocking", dict(absent=0, blocked=0, short=0, fit=0, unknown=0))
                        if "hint=" not in line:
                            reason = "unknown"
                        elif "hint" not in fields or fields["hint"] > fields["demand"]:
                            reason = "absent"
                        elif " hint_spare=false" in line:
                            reason = "blocked"
                            if fields["wait"] >= 50000 and (slack := hint_slack(fields)) is not None:
                                margins = observer.setdefault("blockedSlackUs", [])
                                if len(margins) < 96:
                                    margins.append(slack)
                        elif (" hint_spare=true" not in line or "start" not in fields or
                              fields.get("finish", -1) < fields["start"]):
                            reason = "unknown"
                        elif fields["finish"] - fields["start"] > fields["demand"] - fields["hint"]:
                            reason = "short"
                        else:
                            reason = "fit"
                        totals[reason] += 1
                    if "markov" in fields and " demand=-1 " in line and (m := re.search(r" key=([a-f0-9]{32}) ", line)):
                        unused = result.setdefault("_unusedMasks", set())
                        if len(unused) < 32:
                            unused.add(m[1])
                    for key in ("available", "markov", "frequency"):
                        if key in fields and fields.get("demand", -1) >= fields[key]:
                            observer.setdefault("leads", {}).setdefault(key, []).append(fields["demand"] - fields[key])
            elif "Chaser startup batch" in line:
                fields = dict(FIELDS.findall(line))
                keys = ("done", "queued", "total", "hits", "translated")
                if all(k in fields for k in keys):
                    result["shaders"] = {k: int(fields[k]) for k in keys}
            elif "Chaser startup priorities" in line and "predictive=true" in line:
                fields = dict(FIELDS.findall(line))
                result["priority"] = {key: int(fields.get(key, 0)) for key in
                                      ("ready", "important", "priority_ms", "predicted_ready", "predicted")}
                result["priority"]["limited"] = "limited=true" in line
            elif "Chaser startup finished" in line:
                result["warm"] = int(dict(FIELDS.findall(line)).get("ms", 0))
            elif "DLSS: feature made" in line and (m := SIZE.search(line)):
                result["size"] = m[1]
                if preset := re.search(r'preset="([A-O])"', line):
                    result["preset"] = preset[1]
                if output := re.search(r"output=(\d+x\d+)", line):
                    result["output"] = output[1]
                result["dlaa"] = bool(output and output[1] == result["size"] and re.search(r"\bperf_quality=5\b", line))
                if first_dlss is None:
                    try:
                        first_dlss = datetime.fromisoformat(line.split()[0].replace("Z", "+00:00")).timestamp()
                    except ValueError:
                        pass
            elif "screen effects left out" in line:
                result["dof"] = "depth_of_field=false" not in line
            elif "pipeline: stall on draw/dispatch" in line:
                result["waits"] += 1
                match = re.search(r'ms=(\d+) kind="([a-z_]+)".*?\bframe=(\d+)\b', line)
                if match:
                    ms, kind, frame = match.groups()
                    if (at := event_time(line)) is not None:
                        completions.append((at, "pipeline_peak_us", int(ms) * 1000))
                    waits = wait_kinds.setdefault(int(frame), {})
                    waits[kind] = max(waits.get(kind, 0), int(ms))
                    if int(ms) >= 50 and (key := re.search(r'\bkey="([a-f0-9]{32})"', line)):
                        by_key = result.setdefault("_waitsByKey", {})
                        by_key[key[1]] = max(by_key.get(key[1], 0), int(ms))
            elif "Chaser sampling long frame" in line or "Chaser sampling slow suspend" in line:
                result["diagnostics"] = True
            elif "title: suspending" in line and "limit_ms=" in line:
                fields = dict(FIELDS.findall(line))
                result["suspend"] = dict(routines=int(fields.get("routines", 0)),
                                         limitMs=int(fields.get("limit_ms", 0)), completed=0)
                if "constraints" in fields:
                    result["suspend"].update(constraints=int(fields["constraints"]), constrained=0)
            elif "title: constrain callback finished" in line and "constrained" in result.get("suspend", {}):
                result["suspend"]["constrained"] += 1
            elif "title: suspend callback finished" in line and "suspend" in result and "elapsedMs" not in result["suspend"]:
                result["suspend"]["completed"] += 1
            elif "title: save store " in line and "suspend" in result:
                status = re.search(r"title: save store (idle|busy at exit) wait_ms=(\d+)", line)
                if status:
                    result["suspend"]["store"] = "Idle" if status[1] == "idle" else "Busy"
                    result["suspend"]["storeMs"] = int(status[2])
            elif "title: ending" in line:
                result["end"] = "Suspend timeout" if "did not finish" in line else "Ended"
                if "suspend" in result and (elapsed := re.search(r"\belapsed_ms=(\d+)", line)):
                    result["suspend"]["elapsedMs"] = int(elapsed[1])
    if us:
        result["fg"] = [round(shown * 1e6 / us, 2), rendered, shown, round(us / 1e6, 1)]
    if "portwatch" in result:
        result["localMatch"] = (
            result.get("evaluated") == ["2560x1440", "3840x2160", 2]
            and result["size"] == "2560x1440" and result.get("output") == "3840x2160"
            and result.get("surface") == "3840x2160" and result.get("rt") == result["portwatch"]
            and result.get("fgSetting") == 0 and not result["fg"])
    transition_results(result, samples_us, transition_cpu, transition_gpu, entry_id, wait_kinds, completions)
    if sweeps or rotations or slow_waits or growth:
        result["heaps"] = heap_summary(sweeps, rotations, slow_waits, growth)
    if pose_scores or pose_skips:
        result["pose"] = dict(**pose_stats(pose_scores, pose_signals), skips=dict(pose_skips),
                              cpuNs=median(pose_cost) if pose_cost else None)
        if pose_context and len(pose_context) == len(pose_scores):
            result["pose"]["contexts"] = dict(Counter(pose_context))
        if result.get("cameraTurn"):
            turn = [i for i, s in enumerate(pose_scores) if 5115 <= s[0] <= 5505]
            signals = [pose_signals[i] for i in turn] if len(pose_signals) == len(pose_scores) else []
            result["pose"]["turn"] = pose_stats([pose_scores[i] for i in turn], signals)
            if "contexts" in result["pose"]:
                result["pose"]["turn"]["contexts"] = dict(Counter(pose_context[i] for i in turn))
    if memory_samples:
        closest = min(memory_samples, key=lambda f: memory_samples[f][0])
        result["videoMemory"] = dict(samples=len(memory_samples), closest=closest,
            margin=memory_samples[closest][0], overBudget=sum(b < 0 for b, _ in memory_samples.values()),
            overTarget=sum(t < 0 for _, t in memory_samples.values()))
        for row in result.get("transitionTrace", result.get("gpuTrace", [])):
            if row["frame"] in memory_samples:
                row["budgetBytes"], row["targetBytes"] = memory_samples[row["frame"]]
    if result.get("frameCheck"):
        result["delivery"] = delivery_window(samples_us, delivery, entry_id, result.get("fgSetting"))
        if result["delivery"] and sweeps:
            result["heapWindow"] = heap_window(sweeps, result["delivery"])
    if owners:
        result["bindOwners"] = bind_summary(owners, scratch, result.get("delivery"))
    if residency:
        result["cacheResidency"] = residency
    for stall in result["stalls"]:
        stall.append(stages.get(stall[0], {}))
    result["stalls"].sort(key=lambda s: -s[1])
    result["stalls"] = result["stalls"][:100]
    result["mipBatches"] = {str(s[0]): mip_batches[s[0]] for s in result["stalls"] if s[0] in mip_batches}
    result["bufferBatches"] = {str(s[0]): buffer_batches[s[0]] for s in result["stalls"] if s[0] in buffer_batches}
    result["waitKinds"] = {str(s[0]): wait_kinds[s[0]] for s in result["stalls"] if s[0] in wait_kinds}
    # Each operation logs on completion. Keep the end offset and duration
    # separately so the viewer can show overlap instead of summing workers.
    for frame, ms, *_ in result["stalls"]:
        if frame not in timestamps or frame not in list_ops:
            continue
        ops = [[round(1000 * (at - timestamps[frame]), 3), duration, name, worker]
               for at, duration, name, worker in list_ops[frame]]
        visible = [op for op in ops if -ms < op[0] <= 0 and op[1] > 0]
        if visible:
            longest = sorted(visible, key=lambda op: -op[1])[:24]
            result.setdefault("listOps", {})[str(frame)] = sorted(longest)
    if start is not None and first_dlss is not None:
        # Use the first report inside the interval only as the left boundary.
        # Both endpoints of each measured window must be inside the replay.
        offset = round(first_dlss - start, 3)
        # Only attribute an entry hitch when the first DLSS event actually
        # falls within the logged frame. Absent is different from zero.
        if entry_id in last_worker:
            result["entryWorker"] = last_worker[entry_id]
        for stall in result["stalls"] if entry_id is None else ():
            end = timestamps.get(stall[0])
            if end is not None and 0 <= end - first_dlss <= stall[1] / 1000:
                result["entryFrame"] = stall[1]
                if stall[0] in last_worker:
                    result["entryWorker"] = last_worker[stall[0]]
                break
        replay = [i for i, w in enumerate(result["windows"]) if offset + 55 <= w[0] <= offset + 201]
        if len(replay) >= 2:
            left, right = (result["windows"][i][0] for i in (replay[0], replay[-1]))
            if left <= offset + 61 and right >= offset + 195:
                result["replay"] = dict(start=replay[0], end=replay[-1],
                    frames=[s[0] for s in result["stalls"] if start + left < timestamps.get(s[0], 0) <= start + right])
                if result.get("hitchMs"):
                    samples = [(at, times) for at, times in hitch_samples if start + left < at <= start + right]
                    samples.sort(key=lambda row: -row[1]["dt"])
                    # Excess in logged hitches only. Component waits can overlap.
                    excess = sum(max(0, v["dt"] - 1000 / 30) for _, v in samples)
                    transition = sum(117 <= at - first_dlss <= 128 for at, _ in samples)
                    result["replayHitches"] = dict(count=len(samples), transition=transition, overBudgetMs=round(excess, 1), worst=[
                        [round(at - first_dlss, 2), times] for at, times in samples[:6]])
    if timestamps:
        try:
            correlate(path, result["stalls"], timestamps)
        except (OSError, csv.Error):
            pass  # An optional trace may still be open in the sampler.
    result["storage"] = storage_delta(path.with_name(path.stem + "-storage.json"))
    for key, col in (("ramFree", "minRamMiB"), ("commitFree", "minCommitMiB")):
        if col in result["storage"]:
            result[key] = result["storage"][col]
    memory = path.with_suffix(".csv")
    readings = []
    timeline = []
    previous_io = None
    if memory.is_file():
        with memory.open(encoding="utf-8-sig", errors="replace", newline="") as stream:
            for row in csv.DictReader(stream):
                counters = [row.get(k) for k in ("seconds", "allDriveWrittenBytes", "processWrittenBytes", "pagesOut")]
                current = tuple(map(int, counters)) if all(x and x.isdecimal() for x in counters) else None
                rates = [None, None, None]
                if current and previous_io:
                    dt, drive, process, pages = (x - y for x, y in zip(current, previous_io))
                    if 0 < dt <= 10 and min(drive, process, pages) >= 0:
                        rates = [round(process / dt / 1048576, 3), round(drive / dt / 1048576, 3),
                                 round(pages / dt, 1)]
                        if drive > result.get("driveBurst", {}).get("bytes", 0):
                            result["driveBurst"] = dict(start=previous_io[0], end=current[0],
                                                        bytes=drive, process=process, pages=pages)
                previous_io = current
                if counters[0] and counters[0].isdecimal():
                    at = int(counters[0])
                    if not timeline or at > timeline[-1][0]:
                        columns = ("privateMiB", "workingMiB", "dedicatedGpuMiB", "availableMiB", "freeCommitMiB")
                        values = [int(v) if (v := row.get(k)) and v.isdecimal() else None for k in columns]
                        timeline.append([at, *values, *rates])
                    else:
                        previous_io = None
                sample = [row.get(k) for k in ("seconds", "privateMiB", "dedicatedGpuMiB")]
                if all(v and v.isdecimal() for v in sample):
                    readings.append(tuple(map(int, sample)))
                for key, col in (("commitFree", "freeCommitMiB"), ("ramFree", "availableMiB")):
                    v = row.get(col)
                    if v and v.isdecimal():
                        result[key] = min(result.get(key, int(v)), int(v))
                v = row.get("workingMiB")
                if v and v.isdecimal():
                    result["workingPeak"] = max(result.get("workingPeak", 0), int(v))
                v = row.get("processWrittenBytes")
                if v and v.isdecimal():
                    result["ioBytes"] = max(result.get("ioBytes", 0), int(v))
                for key, col in (("ram", "privateMiB"), ("gpu", "dedicatedGpuMiB"), ("writes", "processWrittenMiB")):
                    v = row.get(col)
                    if v and v.isdecimal():
                        result[key] = max(result[key] or 0, int(v))
                        if key == "gpu":
                            result["gpuTrend"].append(int(v))
    final = result["storage"].get("processWrittenBytes")
    if final is not None and final >= result.get("ioBytes", 0):
        result["ioFinal"] = True
        result["ioBytes"] = final
        result["writes"] = round(final / 1048576)
    if "leads" in result.get("observer", {}):
        leads = result["observer"].pop("leads")
        result["observer"]["leadMs"] = {k: round(median(v) / 1000, 3) for k, v in leads.items()}
    if adaptive is not None:
        result["adaptive"] = adaptive.summary()
    probe = result.get("observer", {}).get("pairs", {})
    if probe.get("bases"):
        summary = forecast_summary(path.with_name(path.stem + "-forecast.json"), probe)
        if summary:
            probe["forecast"] = summary
    result["memoryChange"] = memory_change(readings)
    if timeline:
        result["timeline"] = timeline
    samples = result["gpuTrend"]
    step = max(1, (len(samples) + 63) // 64)
    result["gpuTrend"] = [max(samples[i:i + step]) for i in range(0, len(samples), step)]
    return result


def observer_horizons(path):
    """Compare ordering horizons on the last stored run, independent of actual scheduling."""
    try:
        if path.stat().st_size > 1024 * 1024:
            return None
        runs = []
        for line in path.read_text(encoding="ascii").splitlines():
            if line == "run":
                if len(runs) >= 4:
                    return None
                runs.append([])
                at = 0
                seen = set()
                continue
            if not runs or len(runs[-1]) >= 2048:
                return None
            key, gap, wait, cost = line.split()
            if not re.fullmatch("[0-9a-f]{32}", key) or key in seen:
                return None
            gap, wait, cost = map(int, (gap, wait, cost))
            if gap < 0 or min(wait, cost) < -1 or max(gap, wait, cost) > 86400000000:
                return None
            seen.add(key)
            at += gap
            runs[-1].append((at, key, cost))
    except (OSError, ValueError):
        return None
    if len(runs) < 2 or not all(runs):
        return None
    test = runs[-1]
    counts = Counter(k for run in runs[:-1] for _, k, _ in run)
    result = {"longLead": {}}
    for label, horizon in (("next", 0), ("ahead", 33333), ("window", 33333), ("early", 250000)):
        bounded = label in ("window", "early")
        edges = defaultdict(Counter)
        gaps = defaultdict(Counter)
        for train in runs[:-1]:
            times = [t for t, _, _ in train]
            for i, (t, key, _) in enumerate(train):
                j = bisect_right(times, t + horizon - 1, lo=i + 1)
                if bounded:
                    # Preserve the budget across long scene gaps. Learn up to
                    # two alternatives but still forecast only one at a time.
                    for future, other, _ in train[j:j+2]:
                        if future - t <= 1000000:
                            edges[key][other] += 1
                            gaps[key][other] += future - t
                elif j < len(train):
                    edges[key][train[j][1]] += 1
        # Include the last event. At prediction time we cannot know it is last.
        excluded = set()
        picks = {}
        free = 0
        for t, key, _ in test:
            excluded.add(key)
            if t < free or len(picks) >= 32:
                continue
            options = edges[key]
            guess = max(options.keys() - excluded, default=None,
                        key=lambda k: (options[k], counts[k], -gaps[key][k], k))
            if guess is None:
                continue
            picks[guess] = t
            excluded.add(guess)
            free = t + 33333
        near = fits = long_lead = 0
        for demand, key, cost in test:
            if key in picks and 0 <= demand - picks[key] <= 1000000:
                near += 1
                fits += 0 <= cost <= demand - picks[key]
                long_lead += demand - picks[key] >= 500000
        result[label] = dict(proposed=len(picks), near=near, fits=fits)
        if bounded:
            result["longLead"][label] = long_lead
    return result


RENDER_SETTINGS = ("portable", "fpsCap", "size", "output", "surface", "evaluated", "preset", "rt", "dof", "sharpen",
                "mipBias", "negateJitter", "reflex", "submitAhead", "listThreads", "storageWorkers",
                "streamOverride", "cacheLimits", "keptMipsMiB", "inflateMiB", "arenaMiB", "zlibRecycle",
                "depthPaging", "pieceSkip", "rampCache", "heapIndex", "primeBinds", "earlyPriority", "largestFirst",
                "primeScratch", "primeBuffers", "primeAllocators", "primeTargets", "parallelTextures", "transfers",
                "earlyTrim", "tryMipTrim", "mipPages", "compactBudget", "fedGrid", "relayReuse", "sunPairs",
                "trimCardSpares", "slabUnlock", "textureBlock", "scratchTiers", "indirectPool", "detileReuse")


def frame_issues(r):
    problems = []
    d = r.get("delivery")
    if not d:
        return ["incomplete window"]
    if r.get("diagnostics"):
        problems.append("diagnostic run")
    # A faster replay shifts the camera change out of the comparison
    # window. Allow small end effects over the 4,500 intervals.
    if r.get("fpsCap") == 30 and d.get("fps", 0) > 30.3:
        problems.append("render rate above cap")
    suspend = r.get("suspend", {})
    if (r.get("errors") or r.get("end") != "Ended" or r.get("storage", {}).get("memoryStop") != "Time limit"
            or suspend.get("store") != "Idle" or not suspend.get("routines")
            or suspend.get("completed") != suspend["routines"]
            or suspend.get("constrained", 0) != suspend.get("constraints", 0)):
        problems.append("session or shutdown")
    if d["focused"] != d["frames"] or r.get("focusRearms"):
        problems.append("focus change")
    if r.get("fgVramWarning"):
        problems.append("Streamline VRAM warning")
    if any(d[k] != d["frames"] for k in ("ok", "ids", "ticks")):
        problems.append("Present or Reflex gaps")
    if (r.get("fgSetting") == 2 and ("streamline" not in d or d["hudless"] != d["frames"]
                                     or not r.get("streamlineReflex"))) or (not r.get("fgSetting") and r.get("fg")):
        problems.append("FG coverage")
    priority, shaders = r.get("priority", {}), r.get("shaders", {})
    if (not priority.get("important") or priority.get("ready") != priority["important"]
            or not shaders.get("total") or shaders.get("done") != shaders["total"]
            or shaders.get("translated") != 0 or r.get("waits")):
        problems.append("warmup or pipeline waits")
    if (not r.get("binary") or r.get("fpsCap") != 30 or r.get("fgSetting") not in (0, 2)
            or r.get("preset") != "M" or r.get("rt") != "Hardware" or r.get("reflex") != "On"
            or r.get("evaluated") != ["1280x720", "1920x1080", 2] or r.get("surface") != "1920x1080"
            or r.get("firstPress", {}).get("frame") != 150 or r.get("water", {}).get("targets") != 6
            or r.get("rampCache") != "1" or r.get("depthPaging") != "both"
            or not all(r.get(k) for k in ("heapIndex", "primeBinds", "primeScratch", "primeBuffers", "primeAllocators", "mipPages"))):
        problems.append("route or settings")
    return problems


def match_frame_checks(records):
    groups = defaultdict(dict)
    for r in records:
        if not r.get("frameCheck"):
            continue
        r["frameIssues"] = frame_issues(r)
        if not r["frameIssues"]:
            key = [r.get(k) for k in RENDER_SETTINGS] + [r["binary"], r["water"], r["priority"]["important"], r["shaders"]["total"]]
            groups[json.dumps(key, sort_keys=True)].setdefault(r["fgSetting"], []).append(r)
    for group in groups.values():
        for native, fg in zip(group.get(0, []), group.get(2, [])):
            native["framePeer"], fg["framePeer"] = fg["id"], native["id"]


def compare_replays(records):
    """Newest clean, controlled replay versus the preceding matching binary."""
    profiles = {}
    for r in records:
        replay = r.get("replay")
        if (not replay or not r.get("binary") or r.get("protocol") != 1 or r.get("diagnostics")
                or r.get("errors") or r.get("portwatch") or r.get("end") != "Ended" or r.get("fg")
                or r.get("fgSetting") != 0 or r.get("storage", {}).get("memoryStop") != "Time limit"
                or not all(r.get(k) for k in ("fpsCap", "size", "output", "rt"))):
            continue
        windows = r["windows"][replay["start"]:replay["end"]+1]
        if len(windows) < 2 or any(w[6] is None for w in windows[1:]):
            continue
        seconds = windows[-1][0] - windows[0][0]
        if seconds <= 0:
            continue
        key = [r.get(k) for k in RENDER_SETTINGS] + [r.get("water", {}).get("enabled"),
                                             r.get("streamTarget") if r.get("streamOverride") else None]
        # Configs include arrays and maps. Preserve most-recent-first order,
        # including when a new profile does not have a second build yet.
        groups = profiles.setdefault(json.dumps(key, sort_keys=True), {})
        binary = r["binary"]
        if len(groups) == 2 and binary not in groups:
            continue
        group = groups.setdefault(binary, [])
        if len(group) < 5:
            group.append(dict(id=r["id"], fps=(windows[-1][1]-windows[0][1])/seconds,
                              p99=max(w[4] for w in windows[1:]), longest=max(w[5] for w in windows[1:])))
    groups = next((g for g in profiles.values() if len(g) == 2), None)
    if not groups:
        return None
    candidate, reference = groups
    a, b = groups[reference], groups[candidate]
    metrics = {}
    for name, floor, fraction in (("fps", 0.5, .02), ("p99", 4, .10), ("longest", 20, .20)):
        before, after = [median(row[name] for row in group) for group in (a, b)]
        loss = before-after if name == "fps" else after-before
        flagged = min(len(a), len(b)) >= 3 and loss >= max(floor, fraction*before)
        metrics[name] = [round(before, 2), round(after, 2), flagged]
    return dict(candidate=candidate, reference=reference, metrics=metrics,
                runs=[[row["id"] for row in group] for group in (a, b)])


def publish(dest, text):
    if dest.exists() and dest.read_text(encoding="utf8") == text:
        return
    with tempfile.NamedTemporaryFile("w", dir=dest.parent, delete=False, encoding="utf8", newline="\n") as f:
        f.write(text)
    try:
        os.replace(f.name, dest)
    finally:
        Path(f.name).unlink(missing_ok=True)


def build(root):
    site = root / "lab"
    site.mkdir(exist_ok=True, parents=True)
    records = []
    for path in sorted((root / "logs").glob("*-Play.log"), reverse=True):
        if not NAME.fullmatch(path.name):
            continue
        try:
            run = parse(path)
        except (OSError, ValueError, csv.Error) as err:
            print("Skipped", path.name, type(err).__name__)
            continue
        if run["windows"]:
            records.append(run)
    # One pipeline can stall several workers on adjacent frames. Keep the
    # maximum per key for the history and publish only aggregate counts.
    seen = set()
    unused_history = deque(maxlen=4)
    for r in reversed(records):
        unused = r.pop("_unusedMasks", set())
        observer = r.get("observer", {})
        if observer.get("resources", {}).get("lost") == 0:
            observer["repeatUnused"] = len(unused.intersection(set().union(*unused_history)))
            unused_history.append(unused)
        slow = r.pop("_waitsByKey", {})
        if slow:
            r["slowKeys"] = dict(new=len(slow.keys() - seen), repeat=len(slow.keys() & seen),
                                 peak=max(slow.values()))
            seen.update(slow)
    layout = (HERE / "dashboard.html.in").read_text(encoding="utf8")
    for marker, file in (("LOGO", "../chaser-juice.svg"), ("COAST", "coast.svg"),
                         ("STYLE", "style.css"), ("APP", "lab.js")):
        layout = layout.replace("{{" + marker + "}}", (HERE / file).read_text(encoding="utf8"))
    match_frame_checks(records)
    data = dict(version=VERSION, runs=records, comparison=compare_replays(records),
                horizons=observer_horizons(root / "cache/pipelines/chaser-observer-v1.txt"),
                reports=[f.name for f in sorted(root.glob("chaser-*.html"), reverse=True)
                         if re.fullmatch(r"chaser-[a-z0-9-]+\.html", f.name)],
                rtShots=all((root / "captures" / "compare-rt" / name).is_file()
                            for name in ("on.png", "off.png")),
                shots=all((root / "runs" / ("compare-" + key) / "frame-6600.png").exists()
                          for key in ("quality", "sharp")))
    # Embed the initial snapshot so file previews need no sibling script.
    # The separate copy feeds live refreshes after subsequent test sessions.
    payload = json.dumps(data, separators=(",", ":"), allow_nan=False).replace("<", r"\u003c")
    bundle = "receive(" + payload + ");"
    layout = layout.replace("{{RUNS}}", bundle)
    publish(site / "runs.js", bundle)
    page = site / "Chaser-Lab.html"
    publish(page, layout)
    publish(site / "index.html", layout)
    print(f"Chaser Lab - {len(records)} runs - {page}")
    return page


if __name__ == "__main__":
    cli = argparse.ArgumentParser()
    cli.add_argument("--root", type=Path)
    root = cli.parse_args().root
    page = build(root or Path(os.environ["LOCALAPPDATA"]) / "Chaser/test")
    if root is None:
        # Only the local destination belongs in the checkout, never run data.
        try:
            publish(HERE / "local.js", "openLab(" + json.dumps(page.resolve().as_uri()) + ");\n")
        except OSError as err:
            print("Could not update the project shortcut.", err)
