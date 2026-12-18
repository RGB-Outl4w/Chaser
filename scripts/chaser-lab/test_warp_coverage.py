import unittest

from warp_coverage import summarize


class CoverageTests(unittest.TestCase):
    row = ('Chaser warp coverage frame=99 origin=5115 token=5115 age_us=12000 '
           'render=[1280, 720] output=[1920, 1080] scene=[1920, 1080] '
           'planned=[0, 24, 8, 8] need=[0, 32, 8, 8] fresh=1 status="request"')

    def test_budget_is_charged_for_holds_and_no_future_values_are_used(self):
        held = self.row.replace('99', '100').replace('5115', '5116').replace(
            'need=[0, 32, 8, 8]', 'need=[0, 0, 0, 0]').replace('request', 'edge')
        result = summarize([self.row, held], 5115, 5117)
        self.assertEqual((result["missing"], result["newer_requests"]), (1, 1))
        p = result["policies"]
        self.assertEqual(p["forecast"]["covered"], 0)
        self.assertEqual(p["horizontal_tile"]["covered"], 1)
        self.assertLess(p["horizontal_tile"]["mean_extra_pct"], p["one_extra_tile"]["mean_extra_pct"])
        self.assertEqual(result["reserved_without_request"], 1)
        self.assertEqual(p["one_extra_tile"]["newer_covered"], 1)
        self.assertEqual(p["forecast"]["mean_extra_pct"], p["forecast"]["peak_extra_pct"])
        self.assertEqual(p["viewport"]["covered"], 0)

    def test_midpoint_identity_cannot_be_inferred_from_coverage(self):
        pair = ('Chaser warp pair frame=99 origin=5115 list=7 submission=17 '
                'planes=[[1280, 720], [1280, 720], [1920, 1080]] same=0 depth_alive=1 '
                'bound="other_scene" guard="current" geometry="translation" newer_us=22000 '
                'travel_micro_units=24000 midpoint_udeg=330000 error_udeg=18000 '
                'valid=1 border=[0, 32, 8, 8]')
        row = self.row.replace("fresh=1", "motion=1 fresh=1")
        r = summarize([pair, row])["pairs"]
        self.assertEqual(r["planes"], {"[[1280, 720], [1280, 720], [1920, 1080]]": 1})
        self.assertEqual((r["samples"], r["angular_pairs"], r["depth_alive"]), (1, 1, 1))
        self.assertEqual(r["angular_coverage"]["horizontal_tile"], 1)
        self.assertEqual((r["same_scene"], r["viewport_candidates"]), (0, 0))
        self.assertEqual(r["current_errors"]["mean_hold_forecast_deg"], [0.33, 0.018])
        stale = summarize([pair.replace('"current"', '"stale"'), row])["pairs"]
        self.assertEqual(stale["current_errors"]["n"], 0)
        self.assertEqual(stale["all_errors"]["improved"], 1)
        for rows in ([pair, pair, row], [pair.replace("frame=99", "frame=98"), row],
                     [pair.replace("32, 8", "33, 8"), row]):
            with self.assertRaises(ValueError):
                summarize(rows)
        self.assertIsNone(summarize([self.row])["pairs"])

    def test_midpoint_rechecks_identity_freshness_and_token(self):
        pair = ('Chaser warp pair frame=99 origin=5115 list=7 submission=17 '
                'planes=[[1280, 720], [1280, 720], [1920, 1080]] same=1 depth_alive=1 '
                'bound="same" guard="current" geometry="rotation" newer_us=22000 '
                'travel_micro_units=0 midpoint_udeg=500 error_udeg=300 '
                'valid=1 border=[0, 0, 0, 0]')
        row = self.row.replace("fresh=1", "motion=1 fresh=1").replace("token=5115", "token=5116")

        def candidates(p, r):
            return summarize([p, r], 5115, 5115)["pairs"]["viewport_candidates"]

        self.assertEqual(candidates(pair, row), 1)
        for field in ("same=1", "depth_alive=1", "list=7", "submission=17"):
            self.assertEqual(candidates(pair.replace(field, field.split("=")[0] + "=0"), row), 0)
        stale = row.replace("request", "stale").replace("need=[0, 32, 8, 8]", "need=[0, 0, 0, 0]")
        self.assertEqual(candidates(pair, stale), 0)
        for old, new in (("fresh=1", "fresh=0"), ("5116", "5117"),
                         ("age_us=12000", "age_us=55001")):
            self.assertEqual(candidates(pair, row.replace(old, new)), 0)

    def test_split_each_sample_before_taking_percentiles(self):
        first = self.row.replace("age_us=12000", "age_us=12000 to_host_us=10000 motion=1")
        stale = first.replace("99", "100").replace("5115", "5116").replace(
            "12000 to_host_us=10000", "60000 to_host_us=5000").replace(
            "need=[0, 32, 8, 8]", "need=[0, 0, 0, 0]").replace("request", "stale")
        r = summarize([first, stale])
        self.assertEqual(r["stale_with_motion"], 1)
        self.assertEqual(r["cpu_us"], dict(age=[12000, 60000], to_host=[5000, 10000],
                                           after_host=[2000, 55000]))
        for rows in ([self.row, stale], [first.replace("10000", "13000")]):
            with self.assertRaises(ValueError):
                summarize(rows)

    def test_next_pose_requires_unique_observations_and_precedes_copy(self):
        one = "Chaser pose score frame=5115 dt_us=34000"
        two = "Chaser pose score frame=5116 dt_us=33000"
        skip = "Chaser pose skip frame=5116 reason=gap"
        row = self.row.replace("token=5115 age_us=12000", "token=5116 age_us=56000 motion=1").replace(
            "need=[0, 32, 8, 8]", "need=[0, 0, 0, 0]").replace("request", "stale")
        result = summarize([one, two, row])
        self.assertEqual(result["next_pose_age_us"], [23000, 23000])
        self.assertEqual(result["stale_with_next_pose"], 1)
        for rows in ([one, row, two], [one, skip, row], [one, two, skip, row],
                     [one, one, two, row], [one, two, row.replace("56000", "31000")]):
            self.assertEqual(summarize(rows)["motion_with_next_pose"], 0)

    def test_exclude_both_observations_when_an_origin_is_repeated(self):
        second = self.row.replace("frame=99", "frame=100")
        third = self.row.replace("frame=99", "frame=101").replace("5115", "5117")
        r = summarize([self.row, second, third], 5115, 5117)
        self.assertEqual((r["origins"], r["missing"], r["ambiguous"], r["excluded_rows"]),
                         (1, 1, 1, 2))
        self.assertEqual(r["status"], {"request": 1})

    def test_reject_duplicate_malformed_or_wrong_plane(self):
        for rows in ([self.row, self.row], [self.row.replace('24,', '25,')],
                     [self.row.replace('scene=[1920', 'scene=[2048')], []):
            with self.assertRaises(ValueError):
                summarize(rows)
