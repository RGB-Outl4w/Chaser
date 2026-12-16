import unittest

import scene
from test_forecast import A, B, C, base, point


class SceneTests(unittest.TestCase):
    def test_exact_late_registration_waits_for_a_clear_present(self):
        bases = {A: base(30_000_001), B: base(30_000_002), C: base(30_000_003)}
        data = [point(1), point(2), point(30_000_001), point(30_000_002)]
        result = scene.replay(data, bases, {}, {B}, {C})["combined"]
        self.assertEqual(result["pool"], 1)
        self.assertEqual(result["decisions"][0]["pick_us"], 30_000_002)
        self.assertEqual(result["outcomes"], {"unused": 1})

    def test_past_neighbor_only_and_expiry(self):
        prior = {A: base(), B: base(), C: base(geom=9, pixel=10)}
        signals = [point(5, "Demand")]
        self.assertEqual(scene.cues(signals, prior, prior, set(), set())["neighbor"],
                         {B: (5, 5_000_005)})
        for prefix in ([], [point(2), point(3), point(4)]):
            events = prefix + signals + [point(5_000_006), point(5_000_007), point(5_000_008)]
            self.assertEqual(scene.replay(events, prior, prior, set(), set())["neighbor"]["picks"], 0)
        self.assertFalse(scene.cues(signals, prior, prior, {A}, set())["neighbor"])

    def test_joint_policy_spends_one_slot_and_respects_pressure(self):
        prior = {A: base(), B: base()}
        bases = dict(prior, **{C: base(30_000_001)})
        data = [point(30_000_002, "Demand"), point(30_000_003, arg=65536)]
        data.extend(point(t) for t in range(30_000_004, 30_000_010))
        result = scene.replay(data, bases, prior, set(), set())
        self.assertEqual([x["picks"] for x in result.values()], [1, 1, 1])
        first, = result["combined"]["decisions"]
        self.assertEqual((first["key"], first["pick_us"]), (C, 30_000_006))
