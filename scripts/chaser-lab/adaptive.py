"""Score Chaser's shadow offers against subsequent intervals. No title access."""
from collections import Counter
import re

BLOCK = re.compile(r"Chaser adaptive v[12] end=(\d{1,12}) ns=(\d{1,16}) peak_ns=(\d{1,16}) flags=\[([0-9, ]{1,320})\]")
FOOTER = re.compile(r"Chaser adaptive v2 end_of_trace blocks=(\d{1,6}) invalid=false bytes=(\d{1,9}) flush_us=(\d{1,12})")
REASONS = ("outside", "late", "wait", "busy", "ram", "commit", "card", "unknown")
OFFER = 256
RECOVERY = (1, 3, 15, 60)


class Horizon:
    """Keep only one pending non-overlapping period per horizon."""
    def __init__(self, length):
        self.length = length
        self.rows = {n: dict(clean=n, offers=0, clear=0, late=0, pipeline=0,
                             memory=0, incomplete=0) for n in RECOVERY}
        self.pending = []
        self.outcome = 0

    def observe(self, end, clean, flags):
        self.outcome |= flags
        if end % self.length:
            return
        for row in self.pending:
            row["offers"] += 1
            row["clear"] += self.outcome == 0
            row["late"] += bool(self.outcome & 2)
            row["pipeline"] += bool(self.outcome & (4 | 8))
            row["memory"] += bool(self.outcome & (16 | 32 | 64))
            row["incomplete"] += bool(self.outcome & (1 | 128))
        self.pending = [row for n, row in self.rows.items() if clean >= n]
        self.outcome = 0


class Replay:
    def __init__(self):
        self.end = self.clean = self.ns = self.peak = 0
        self.invalid = False
        self.shutdown = self.footer = None
        self.veto = Counter()
        self.short = Horizon(3)
        self.long = Horizon(18)
        self.memory_runs = 0
        self.memory_streak = 0
        self.longest = None

    def add(self, line):
        shutdown = "Chaser adaptive v2 " in line
        if self.footer or self.shutdown not in (None, shutdown):
            self.invalid = True
            return
        self.shutdown = shutdown
        if footer := FOOTER.search(line):
            blocks, size, us = map(int, footer.groups())
            self.invalid |= blocks * 60 != self.end
            self.footer = dict(bufferBytes=size, flushUs=us)
            return
        match = BLOCK.search(line)
        if self.invalid or not match:
            self.invalid = True
            return
        end, ns, peak = map(int, match.groups()[:3])
        fields = [s.strip() for s in match[4].split(",")]
        if (end != self.end + 60 or len(fields) != 60 or not 0 <= peak <= ns <= 60 * peak
                or any(not v or len(v) > 3 or int(v) > OFFER for v in fields)):
            self.invalid = True
            return
        self.ns += ns
        self.peak = max(peak, self.peak)
        for value in map(int, fields):
            self.end += 1
            flags = value & 255
            self.clean = 0 if flags else self.clean + 1
            if (value == OFFER) != (self.end % 3 == 0 and self.clean >= 15):
                self.invalid = True
                return
            if flags & (16 | 32 | 64):
                self.memory_runs += self.memory_streak == 0
                self.memory_streak += 1
                if not self.longest or self.memory_streak > self.longest["count"]:
                    self.longest = dict(first=self.end - self.memory_streak + 1,
                                        last=self.end, count=self.memory_streak, resumed=None)
            else:
                self.memory_streak = 0
                if value == OFFER and self.longest and self.longest["resumed"] is None:
                    self.longest["resumed"] = self.end
            for i, reason in enumerate(REASONS):
                if flags & (1 << i):
                    self.veto[reason] += 1
            self.short.observe(self.end, self.clean, flags)
            self.long.observe(self.end, self.clean, flags)

    def summary(self):
        if self.invalid or not self.end or (self.shutdown and not self.footer):
            return dict(valid=False)
        return dict(valid=True, shutdown=self.footer, frames=self.end, meanUs=round(self.ns / self.end / 1000, 3),
                    peakUs=round(self.peak / 1000, 3), reasons=dict(self.veto),
                    memoryRuns=self.memory_runs, longestMemory=self.longest,
                    policies=list(self.short.rows.values()), extended=list(self.long.rows.values()),
                    unscored=[r["clean"] for r in self.short.pending])


def hint_slack(fields):
    """Optimistic latest-start margin for a blocked mask hint, in microseconds."""
    required = ("hint", "candidate", "available", "demand", "start", "finish")
    if any(fields.get(k, 0) <= 0 for k in required) or fields["finish"] <= fields["start"]:
        return None
    earliest = max(fields[k] for k in ("hint", "candidate", "available"))
    if earliest > fields["demand"]:
        return None
    return fields["demand"] - earliest - (fields["finish"] - fields["start"])
