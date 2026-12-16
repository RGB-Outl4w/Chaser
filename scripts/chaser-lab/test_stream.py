import unittest

import stream


class StreamingTests(unittest.TestCase):
    def test_capacity_requires_local_headroom_and_takes_the_tightest_sample(self):
        samples = [f"Chaser memory sample frame={f} used={used << 20} target={512 << 20}"
                   for f, used in [(1, 247), (2, 247), (2, 248), (3, 520), (5, 0)]]
        requests = [(f, outcome, 8 << 20, 0, 0) for f in range(1, 6) for outcome in ("new", "new", "full")]
        estimate = stream.pressure_replay(samples, requests, 1, 4)
        self.assertEqual(estimate["fullBytesWithRoom"], 8 << 20)
        self.assertEqual(estimate["fullBytesNearTarget"], 16 << 20)
        self.assertEqual(estimate["fullBytesWithoutSample"], 8 << 20)
        self.assertEqual(estimate["simulatedFallbackReductionBytes"], 8 << 20)

    def test_capacity_model_resets_at_frame_boundary_and_aligns_each_reservation(self):
        requests = [(1, "new", 1, 0, 0), (1, "pack", (8 << 20) - 1, 0, 0),
                    (1, "full", 8 << 20, 0, 0), (2, "retired", 8 << 20, 0, 0)]
        model = stream.capacity_replay(requests, 1, 2)
        self.assertEqual(model["2x8MiB"], 8 << 20)
        self.assertEqual(model["3x8MiB"], 0)
        self.assertEqual(model["2x16MiB"], 0)

    def test_address_recycling_and_same_block_reuse_are_distinct(self):
        log = [
            ' INFO Chaser texture blocks frame=1 blocks=[(1, 0, 7, 64), (1, 2, 7, 64), (2, 4, 7, 8), (3, 3, 7, 64)]',
            ' INFO Chaser texture blocks frame=4 blocks=[(4, 2, 7, 64), (5, 3, 7, 64), (7, 1, 7, 64), (7, 0, 7, 32)]',
            ' INFO Chaser detile requests frame=2 requests=[(2, "repin", 128, 4194304, 1), (2, "full", 1024, 0, 0)]',
        ]
        trace = stream.parse(log)
        short = stream.summarize(trace, 2, 5)
        self.assertEqual(short["totals"]["released"], 0)
        self.assertEqual(short["totals"]["reused"], 1)
        self.assertEqual(short["totals"]["fallback"], 1024)
        self.assertEqual(short["totals"]["nearlyFullReused"], 1)
        long = stream.summarize(trace, 2, 7)
        self.assertEqual(long["totals"]["created"], 32)
        self.assertEqual(long["totals"]["sourceBytesReleased"], 64)
        self.assertEqual(long["lastMoveToReleaseFrames"], {5: 1})
        self.assertEqual(long["emptyToReleaseFrames"], {2: 1})

    def test_missing_truncated_or_overflowed_traces_fail_closed(self):
        for log in ["", "Chaser texture blocks frame=3 blocks=[(3, 0, 87, 128)",
                    "Chaser stream overflow frame=1 lost=1", "Chaser detile requests requests=[invalid]"]:
            with self.assertRaises(ValueError):
                stream.parse([log])

    def test_upload_failure_does_not_double_count_the_reservation(self):
        trace = ([], [(1, "pack", 8 << 20, 0, 0), (1, "upload_failed", 8 << 20, 0, 0),
                      (1, "full", 8 << 20, 0, 0), (2, "oversize", 16 << 20, 0, 0), (2, "full", 512, 0, 0)])
        total = stream.summarize(trace, 1, 2)["totals"]
        self.assertEqual(total["peakRequestBytesPerFrame"], (16 << 20) + 512)
        self.assertEqual(total["fullBytesAbove16MiBPerFrame"], 512)
        self.assertEqual(total["fullFrames"], 2)
