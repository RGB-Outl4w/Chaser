"""Decode Chaser's opt-in D3D12 retirement recorder. All offsets are microseconds."""
import argparse
import csv
import json
from typing import NamedTuple


class Event(NamedTuple):
    seq: int
    tick: int
    kind: str
    data: tuple


def read(stream):
    reader = csv.reader(stream)
    header = next(reader)
    if header[::2] != ["hz", "last", "lost", "cutoff"]:
        raise ValueError("invalid recorder header")
    hz, last, lost, cutoff = map(int, header[1::2])
    if hz <= 0 or lost:
        raise ValueError("invalid clock or dropped events")
    rows = []
    for row in reader:
        if len(row) != 9:
            raise ValueError("truncated event")
        seq, tick, kind, *data = row
        rows.append(Event(int(seq), int(tick), kind, tuple(map(int, data))))
    if len(rows) != min(last, 65536) or any(
        e.seq != last - len(rows) + i for i, e in enumerate(rows, 1)
    ):
        raise ValueError("incomplete recorder window")
    return hz, sorted(rows, key=lambda e: (e.tick, e.seq))


def waits(rows):
    block = resume = None
    for i, e in enumerate(rows):
        if e.kind == "block":
            block, resume = i, None
        elif e.kind == "resume":
            resume = i
        elif e.kind == "duration" and block is not None and resume is not None:
            yield block, resume, e.data[0], e.data[1]
            block = resume = None


def boundaries(rows, ids):
    """Match only complete, unambiguous title spans in actual retirement order."""
    titles = {}
    cuts = {}
    for e in rows:
        first, last = e.data[:2]
        if first and e.kind in ("title", "cut"):
            table = titles if e.kind == "title" else cuts
            table[first] = e.data if first not in table else None
    if not ids or len(ids) != len(set(ids)):
        return []
    at, matches = 0, []
    while at < len(ids):
        row = titles.get(ids[at])
        if not row:
            return []
        first, last, index, length, group, count = row
        at += count
        if not count or at > len(ids) or ids[at - 1] != last or index >= length:
            return []
        if matches:
            prev = matches[-1]
            # Report-only flights contain multiple proposed groups.
            expected = prev["group"] + int(prev.get("selected", False))
            if index != prev["index"] + 1 or length != prev["length"] or group != expected:
                return []
        cut = cuts.get(first)
        item = dict(index=index, length=length, group=group, through=at)
        if cut and cut[1] == last and cut[5] == index + 1 and group:
            item.update(weight=cut[2], veto=cut[3], selected=bool(cut[4]))
        matches.append(item)
    return matches


def describe(hz, rows, wait):
    i, j, frame, total = wait
    block, resume = rows[i], rows[j]

    def us(tick):
        return round((tick - block.tick) * 1e6 / hz, 1)

    def completed(k):
        for e in rows[k+1:]:
            if e.kind in ("block", "resume", "duration"):
                break
            if e.kind == "completed":
                return e.data[:3]
        return None

    start = next((k + 1 for k in range(i - 1, -1, -1)
                  if rows[k].kind == "publish"), 0)
    window = rows[start:j+1]
    releases = [e for e in window if e.kind == "publish" and e.data[1] < 256]
    if not releases or not start or resume.data[0] >= 256 or block.data[0] < 256:
        raise ValueError("missing landing history or release")
    if not completed(i) or not completed(j):
        raise ValueError("missing completion snapshot")
    clocks = {(e.data[0], e.data[1]): e.data[2:4] for e in rows if e.kind == "clock"}
    signals = {e.data[:2]: e for e in rows[:j] if e.kind == "signal"}
    queued = {e.data[0]: e for e in rows[:j] if e.kind == "enqueue"}
    flights = []
    need = block.data[0] - 255
    gate = None
    for e in window:
        if e.tick > releases[0].tick:
            break
        if e.kind != "retire":
            continue
        fid, queue, fence, weight, submission, _ = e.data
        enqueue = queued.get(fid)
        signal = signals.get((queue, fence))
        if (not enqueue or enqueue.data[1:4] != e.data[1:4] or not signal
                or enqueue.data[5] != submission or signal.tick > enqueue.tick):
            raise ValueError("missing flight or queue signal")
        spans = []
        for g in window:
            if g.kind != "gpu" or g.data[:2] != (submission, queue) or not submission:
                continue
            begin, end, clock, behind = g.data[2:]
            calibration = clocks.get((queue, clock))
            if calibration and calibration[1] and end >= begin:
                qpc, freq = calibration
                spans.append([us(qpc + (t-clock)*hz/freq) for t in (begin, end)] + [behind])
        ids = [g.data[2] for g in window if g.kind == "list" and g.data[0] == fid]
        if len(ids) != weight:
            raise ValueError("incomplete list set")
        previous = signals.get((queue, fence - 1))
        commands = [[us(x.tick), x.kind, *x.data[:3]] for x in rows[:j]
                    if x.data[0] == queue and x.kind in ("wait", "execute")
                    and (not previous or previous.tick <= x.tick) and x.tick <= signal.tick]
        flights.append(dict(id=fid, queue=queue, fence=fence, signal=us(signal.tick),
                            commands=commands, previous_signal_known=bool(previous),
                            enqueue=us(enqueue.tick), retire=us(e.tick), lists=ids,
                            submission=submission, gpu=spans,
                      titles=boundaries(rows[:j], ids)))
        need -= max(1, weight)
        if need <= 0 and gate is None:
            gate = fid
    if not gate or any(e.kind == "enqueue" for e in rows[i:j]):
        raise ValueError("cannot infer fixed prefix")
    if (releases[0].data[1] != 255 + need or flights[-1]["id"] != releases[0].data[0]):
        raise ValueError("published count does not match the retired prefix")
    timeline = [[us(e.tick), e.kind, *e.data] for e in window
                if e.kind in {"scan", "sleep", "awake", "land", "back", "hand",
                              "fetch", "fetched", "publish", "notify", "block", "resume"}]
    return dict(frame=frame, total=total, block=block.data, completed=completed(i),
                resumed=completed(j), need=block.data[0]-255, gate=gate,
                release=us(releases[0].tick), resume=us(resume.tick),
                flights=flights, timeline=timeline)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("trace")
    parser.add_argument("--frame", type=int)
    args = parser.parse_args()
    with open(args.trace, encoding="ascii", newline="") as stream:
        hz, rows = read(stream)
    matches = [w for w in waits(rows) if args.frame is None or w[2] == args.frame]
    if not matches:
        parser.error("no complete capacity wait in this window")
    if args.frame is None:
        args.frame = max(matches, key=lambda w: w[3])[2]
    calls = [describe(hz, rows, w) for w in matches if w[2] == args.frame]
    print(json.dumps(dict(frame=args.frame, total_us=sum(c["total"] for c in calls),
                          calls=calls), indent=2))
