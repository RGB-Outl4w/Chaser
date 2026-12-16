"""Audit CHASER_BIND_PROBE post-bind windows. Never opens a game cache."""
import argparse
import json
import re
from collections import Counter, defaultdict
from pathlib import Path


def registers(shader):
    """Only these registers have range telemetry. Typed textures use the summary."""
    folder = Path(__file__).resolve().parents[2] / "shaders" / "chaser-bindings"
    for suffix, kind in [("cbvs", "cbv"), ("srvs", "srv"), ("tsrvs", "table")]:
        for line in (folder / f"{shader}.compute.{suffix}").read_text().splitlines():
            row = line.partition("#")[0].split()
            if not row or row[0] == "shift" or (kind == "table" and row[-1] != "raw"):
                continue
            yield kind, int(row[0]), int(row[3]) if kind == "srv" else 0


def summarize(lines):
    stats = defaultdict(Counter)
    details = defaultdict(Counter)
    pending = defaultdict(Counter)
    expected = {}
    for line in lines:
        if "Chaser binding eligibility " not in line and "Chaser binding range " not in line:
            continue
        fields = {k: v.strip('"') for k, v in re.findall(r'(\w+)=(\S+)', line)}
        h = fields.pop("hash")
        if not re.fullmatch("[0-9a-f]{16}", h):
            raise ValueError("Invalid compute hash")
        if "Chaser binding range " in line:
            n = int(fields["count"])
            if n <= 0:
                raise ValueError("Invalid range count")
            reg = fields["kind"], int(fields["reg"]), int(fields["need"])
            pending[h][reg] += n
            details[h][reg + (fields["source"], int(fields["bytes"]), fields["gpu_mod256"])] += n
            continue
        calls = int(fields["calls"])
        if calls <= 0 or int(fields.get("omitted", 0)):
            raise ValueError(f"{h} incomplete window")
        if "omitted" in fields or pending[h]:
            if h not in expected:
                expected[h] = list(registers(h))
            if pending[h] != Counter({reg: calls for reg in expected[h]}):
                raise ValueError(f"{h} missing or duplicate register samples")
            pending[h].clear()
            stats[h]["detailed_calls"] += calls
        for key in ("cb_ok", "raw_ok", "views_ok", "replaced"):
            if not 0 <= int(fields["clean"]) <= int(fields[key]) <= calls:
                raise ValueError(f"{h} inconsistent {key}")
        for key, value in fields.items():
            if key.endswith("_mask"):
                stats[h][key] |= int(value)
            else:
                stats[h][key] += int(value)
        stats[h]["windows"] += 1
    if any(pending.values()) or not stats:
        raise ValueError("Trace has no summaries or ends in a partial window")
    return {
        h: {"counts": counts, "ranges": [
            dict(kind=k, reg=r, need=need, source=source, bytes=size, gpu_mod256=align, count=n)
            for (k, r, need, source, size, align), n in sorted(details[h].items())
        ]} for h, counts in sorted(stats.items())
    }


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("log", type=Path)
    with parser.parse_args().log.open(encoding="utf-8-sig", errors="replace") as log:
        print(json.dumps(summarize(log), indent=2))
