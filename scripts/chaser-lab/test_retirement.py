import io
import unittest

from retirement import Event, boundaries, describe, read, waits


class RecorderTests(unittest.TestCase):
    def trace(self):
        events = [
            ("clock", 0, 100, 1, 1000000), ("signal", 0, 7),
            ("enqueue", 42, 0, 7, 2, 257, 99), ("publish", 41, 257),
            ("block", 257, 0, 42, 0, 7, 1500), ("completed", 6),
            ("scan", 42, 7, 0, 1, 257), ("land", 1),
            ("retire", 42, 0, 7, 2, 99), ("list", 42, 0, 201),
            ("list", 42, 1, 202), ("gpu", 99, 0, 103, 105, 100),
            ("publish", 42, 255), ("notify", 42), ("resume", 255),
            ("completed", 7), ("duration", 1500, 11),
        ]
        lines = [f"hz,1000000,last,{len(events)},lost,0,cutoff,200"]
        for i, (kind, *fields) in enumerate(events, 1):
            lines.append(",".join(map(str, [i, i, kind, *fields, *([0]*(6-len(fields)))])))
        return "\n".join(lines)

    def test_match_title_boundaries_on_both_ends(self):
        rows = [Event(1, 0, "title", (201, 202, 3, 5, 2, 2)),
                Event(2, 1, "cut", (201, 202, 500, 13, 0, 4)),
                Event(3, 2, "title", (220, 220, 4, 5, 2, 1))]
        ids = [201, 202, 220]
        first, second = boundaries(rows, ids)
        self.assertEqual((first["through"], first["veto"], first["selected"]), (2, 13, False))
        self.assertNotIn("veto", second)
        reports = [rows[0], Event(2, 1, "cut", (201, 202, 500, 0, 1, 4)),
                   Event(3, 2, "title", (220, 220, 4, 5, 3, 1))]
        self.assertEqual(boundaries(reports, ids)[1]["group"], 3)
        self.assertFalse(boundaries([*rows[:2], reports[-1]], ids))
        self.assertEqual(boundaries(rows, [201, 208, 220]), [])
        self.assertEqual(boundaries(rows, [220, 201, 202]), [])
        self.assertEqual(boundaries(rows + rows[:1], ids), [])
        self.assertEqual(boundaries(rows[1:], ids), [])

    def test_strict_prefix_and_gpu_clock(self):
        hz, rows = read(io.StringIO(self.trace()))
        report = describe(hz, rows, next(waits(rows)))
        self.assertEqual((report["need"], report["gate"]), (2, 42))
        self.assertEqual(report["flights"][0]["gpu"], [[-1, 1, 0]])
        self.assertEqual((report["release"], report["resume"]), (8, 10))

    def test_reject_mismatched_fence_or_count(self):
        for text in (self.trace().replace("signal,0,7", "signal,0,6"),
                     self.trace().replace("publish,42,255", "publish,42,254"),
                     self.trace().replace("completed,6", "missing,6")):
            hz, rows = read(io.StringIO(text))
            with self.assertRaises(ValueError):
                describe(hz, rows, next(waits(rows)))

    def test_reject_incomplete_trace(self):
        for text in (self.trace().replace("lost,0", "lost,1"), self.trace()[:-5]):
            with self.assertRaises(ValueError):
                read(io.StringIO(text))
