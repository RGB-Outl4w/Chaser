import unittest

import delivery


def frame(n, outputs=2, reset=False, frame_id=None, source=True):
    token = n if frame_id is None else frame_id
    ts = 100 * n
    lines = []
    if source:
        lines.append(f"Chaser input link id={token} list=50 fence=2 hudless=5 "
                     f"recorded={ts-4} submitted={ts-3} tagged={ts-2}")
    lines.append(f"Chaser frame link frame={n} id={token} begin={ts} end={ts+1} hz=3000 "
                 f"focused=true ok=true reset={str(reset).lower()} tagged=true hudless=true "
                 f"previous_outputs={outputs} last={2*n}")
    return lines


class DeliveryTests(unittest.TestCase):
    def test_qpc_union_only_recovers_observed_intermediate_counts(self):
        frames = [dict(observed=20, count=2, refresh=200, hz=1000, valid=True, frame=1),
                  dict(observed=40, count=5, refresh=223, hz=1000, valid=True, frame=2)]
        polls = [dict(at=31, dx=3, refresh=207, valid=True, frame=1),
                 dict(at=8, dx=1, refresh=193, valid=True, frame=1),
                 dict(at=47, dx=7, refresh=240, valid=True, frame=2)]
        r = delivery.snapshots(frames, polls, 3)
        self.assertEqual((r["observed"], r["skipped"]), (2, 4))
        self.assertEqual((r["same_frame_pair_jumps"], r["within_8ms"]), (1, 1))
        self.assertEqual(r["refresh_gaps"], {7: 2})

    def test_qpc_excludes_end_sentinel_and_ambiguous_order(self):
        frames = [dict(observed=2, count=3, refresh=3, hz=1000, valid=True, frame=2)]
        polls = [dict(at=1, dx=k, refresh=k, valid=True, frame=1) for k in (1, 2)]
        r = delivery.snapshots(frames, polls, 2)
        self.assertEqual(r["observed"], 0)
        self.assertEqual(r["invalid"], 1)

    def test_previous_query_is_not_the_current_output(self):
        r = delivery.audit(frame(1, 1) + frame(2, 2) + frame(3, 0), 1, 3)
        self.assertEqual(r["sdk_outputs"], {2: 1, 0: 1})
        self.assertEqual(r["buckets"], {"joined_sdk": 2})
        self.assertAlmostEqual(r["app"]["rate"], 30)
        self.assertEqual(r["visible_identity"], "unmeasured")

    def test_missing_and_duplicate_source(self):
        r = delivery.audit(frame(1, source=False) + frame(2) + frame(2)[:1] + frame(3), 1, 3)
        self.assertEqual(r["buckets"], {"missing_or_duplicate_inputs": 2})
        self.assertFalse(r["sdk_outputs"])

    def test_duplicate_ids_reset_and_missing_frames(self):
        r = delivery.audit(frame(1) + frame(2, frame_id=1) + frame(3, reset=True) +
                           frame(4) + frame(6) + ["dropped 10 events"], 1, 6)
        self.assertEqual(r["duplicate_ids"], 1)
        self.assertEqual(r["missing"], 1)
        self.assertTrue(r["loss_marker"])
        self.assertFalse(r["sdk_outputs"])
        self.assertIsNone(r["app"])

    def test_no_interpolation_or_join_across_discontinuity(self):
        data = [dict(p=n, r=r, valid=n != 0) for n, r in (
            (2, 3), (3, 6), (3, 6), (5, 14), (3, 4), (0, 0), (12, 72), (13, 72))]
        r = delivery.counts(data, "p", "r", "valid")
        self.assertEqual(r["refresh_gaps"], {3: 1, 0: 1})
        self.assertEqual(r["coverage"], .5)
        self.assertEqual((r["invalid"], r["disjoint"], r["unchanged"]), (1, 1, 1))

    def test_a_host_exception_invalidates_an_earlier_complete_window(self):
        r = delivery.audit(frame(1) + frame(2) + ["larp: unhandled exception 0x0000087d"], 1, 2)
        self.assertTrue(r["failed"])

    def test_fail_closed_on_gpu_failure_or_no_counters(self):
        r = delivery.audit(["host GPU device removed after submission"], 1, 4)
        self.assertTrue(r["failed"])
        self.assertIsNone(r["dxgi"]["coverage"])
        self.assertEqual(r["missing"], 3)


if __name__ == "__main__":
    unittest.main()
