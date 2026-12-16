import json
from pathlib import Path
import tempfile
import unittest

import adaptive
import build


def block(end, flags):
    return f"Chaser adaptive v1 end={end} ns=60000 peak_ns=2000 flags={flags}"


CLEAR = [256 if n >= 15 and n % 3 == 0 else 0 for n in range(1, 61)]


class AdaptiveTests(unittest.TestCase):
    def test_memory_episode_spans_batches_and_waits_for_real_offer(self):
        replay = adaptive.Replay()
        replay.add(block(60, CLEAR[:-2] + [16, 16]))
        self.assertIsNone(replay.summary()["longestMemory"]["resumed"])
        replay.add(block(120, [32, 64, 128] + [0]*14 + CLEAR[17:]))
        result = replay.summary()
        self.assertEqual(result["memoryRuns"], 1)
        self.assertEqual(result["longestMemory"], dict(first=59, last=62, count=4, resumed=78))

    def test_shutdown_trace_requires_one_matching_footer(self):
        line = block(60, CLEAR).replace("v1", "v2")
        footer = "Chaser adaptive v2 end_of_trace blocks=1 invalid=false bytes=1000 flush_us=120"
        for suffix in [[], [footer, footer], [footer.replace("false", "true")],
                       [footer.replace("blocks=1", "blocks=2")], [block(120, CLEAR)]]:
            replay = adaptive.Replay()
            for entry in [line] + suffix:
                replay.add(entry)
            self.assertFalse(replay.summary()["valid"])
        replay = adaptive.Replay()
        replay.add(line)
        replay.add(footer)
        self.assertEqual(replay.summary()["shutdown"]["flushUs"], 120)

    def test_outcome_starts_after_decision_and_crosses_block(self):
        r = adaptive.Replay()
        r.add(block(60, CLEAR))
        first = r.summary()
        self.assertEqual([p["offers"] for p in first["policies"]], [19, 19, 15, 0])
        self.assertEqual(first["unscored"], [1, 3, 15, 60])
        self.assertEqual([p["offers"] for p in first["extended"]], [2, 2, 2, 0])
        r.add(block(120, [2, 4, 64] + [1] * 57))
        result = r.summary()
        self.assertTrue(result["valid"])
        self.assertEqual(result["meanUs"], 1)
        self.assertEqual(result["peakUs"], 2)
        self.assertEqual(result["extended"][2]["late"], 1)
        for row in result["policies"]:
            self.assertEqual(row["offers"] - row["clear"], 1)
            self.assertEqual((row["late"], row["memory"], row["pipeline"]), (1, 1, 1))

    def test_deadline_requires_both_base_and_candidate(self):
        times = dict(hint=5, available=15, candidate=10, demand=50, start=50, finish=80)
        self.assertEqual(adaptive.hint_slack(times), 5)
        self.assertEqual(adaptive.hint_slack(dict(times, candidate=30)), -10)
        for k in times:
            self.assertIsNone(adaptive.hint_slack(dict(times, **{k: -1})))

    def test_early_recovery_is_a_separate_policy(self):
        replay = adaptive.Horizon(3)
        for end in range(1, 7):
            replay.observe(end, max(end-2, 0), int(end <= 2))
        self.assertEqual(replay.rows[1]["offers"], 1)
        self.assertEqual(replay.rows[3]["offers"], 0)

    def test_reject_gap_duplicate_false_offer_or_bad_data(self):
        for lines in [[], [block(120, CLEAR)], [block(60, CLEAR)] * 2,
                      [block(60, [0] * 60)], [block(60, [256] * 60)],
                      [block(60, [257] * 60)], [block(60, [0])], ["broken"]]:
            r = adaptive.Replay()
            for line in lines:
                r.add(line)
            self.assertEqual(r.summary(), {"valid": False})

    def test_lab_diagnostic_and_missing_blocks(self):
        with tempfile.TemporaryDirectory() as root:
            path = Path(root) / "20261215-120000-000-chaser-Play.log"
            path.with_suffix(".json").write_text(json.dumps(dict(binary="A"*12, adaptiveObserver=True)))
            path.write_text("")
            self.assertFalse(build.parse(path)["adaptive"]["valid"])
            path.write_text("2026-12-15T12:00:00Z  INFO gpu: " + block(60, CLEAR) + "\n")
            row = build.parse(path)
            self.assertTrue(row["diagnostics"])
            self.assertTrue(row["adaptive"]["valid"])
            self.assertNotIn("observer", row)
