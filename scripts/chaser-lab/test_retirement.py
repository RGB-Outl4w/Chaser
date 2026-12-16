import io
import unittest

from retirement import describe, read, waits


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
