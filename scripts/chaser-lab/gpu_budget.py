"""Read the exclusive work reported by cardzones::report. No queue addition."""
import argparse
from collections import Counter
import json
from pathlib import Path
import re

SUMMARY = re.compile(
    r"per frame over (\d+) frames: graphics queue ([\d.]+) ms in (\d+) kinds, "
    r"compute queue ([\d.]+) ms in (\d+) kinds, ([\d.]+) marks not taken")
ZONE = re.compile(r"^(.+) ([\d.]+) \(([\d.]+), ([\d.]+)\)$")


def kind(label):
    if label.startswith("draws: "):
        return "draws/" + label[7:].split()[0]
    if label.startswith("compute "):
        return "dispatch"
    if label.startswith("layer: "):
        return label[7:]
    return label


def sample(line):
    m = SUMMARY.search(line)
    if not m:
        return None
    n, graphics, sets, compute, csets, missed = m.groups()
    work = [Counter(), Counter()]
    gaps = [{}, {}]
    entries = []
    sizes = Counter()
    # The last-stage table repeats time from the first table. Gap
    # subcategories, including query readback, overlap their parent gap.
    for field in line.split("longest stretch in ms): ", 1)[-1].split("; "):
        row = ZONE.match(field.strip())
        if not row:
            continue
        name, ms, repeats, peak = row.groups()
        q = int(name.endswith(" (compute queue)"))
        name = name.removesuffix(" (compute queue)")
        if name.startswith("between lists"):
            gaps[q][name] = float(ms)
            continue
        label, _, desc = name.partition(" @ draws ")
        size = desc.split(",")[0] if desc else None
        work[q][kind(label)] += float(ms)
        if q == 0 and label.startswith("draws: "):
            sizes[size or "unknown"] += float(ms)
        entries.append(dict(queue=q, name=label, target=size, ms=float(ms),
                            stretches=float(repeats), max_stretch=float(peak)))
    def queue(i, total, kinds):
        # Most workloads have more than 40 zones. Preserve the unknown tail.
        return dict(active=float(total), kinds=int(kinds), known=dict(work[i]),
                    other=round(float(total)-sum(work[i].values()), 3), gaps=gaps[i])
    return dict(utc=line.split(" ")[0], frames=int(n), missed_per_frame=float(missed),
                graphics=queue(0, graphics, sets), compute=queue(1, compute, csets),
                draw_allocations=dict(sizes), entries=entries)


if __name__ == "__main__":
    cli = argparse.ArgumentParser(description=__doc__)
    cli.add_argument("log", type=Path)
    args = cli.parse_args()
    with args.log.open(encoding="utf-8", errors="replace") as f:
        rows = [r for l in f if "LARP_CARD_TIMES" in l and (r := sample(l))]
    print(json.dumps(rows, indent=2))
    if not rows:
        raise SystemExit(2)
