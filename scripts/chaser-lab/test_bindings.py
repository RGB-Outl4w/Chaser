import unittest

from bindings import registers, summarize


HASH = "34fb51b8a0312e82"
SUMMARY = (f'Chaser binding eligibility hash="{HASH}" calls=2 clean=0 cb_ok=0 '
           'raw_ok=0 views_ok=2 replaced=2 cb_mask=11')
ROWS = [f'Chaser binding range hash="{HASH}" kind="{kind}" reg={reg} source="other" '
        f'bytes=16 need={need} gpu_mod256=None count=2'
        for kind, reg, need in registers(HASH)]


class Bindings(unittest.TestCase):
    def test_windows_and_masks(self):
        result = summarize((ROWS + [SUMMARY + " omitted=0"]) * 2)[HASH]
        self.assertEqual(result["counts"]["cb_mask"], 11)
        self.assertEqual(result["counts"]["detailed_calls"], 4)
        self.assertEqual(len(result["ranges"]), 7)
        self.assertEqual(result["ranges"][0]["count"], 4)

    def test_summary_only_is_not_register_coverage(self):
        result = summarize([SUMMARY])[HASH]
        self.assertEqual(result["counts"]["detailed_calls"], 0)
        self.assertFalse(result["ranges"])

    def test_reject_incomplete_or_impossible_counts(self):
        for bad in [[], ROWS, ROWS[1:] + [SUMMARY], ROWS + ROWS + [SUMMARY],
                    [SUMMARY + " omitted=1"], [SUMMARY.replace("clean=0", "clean=1")]]:
            with self.assertRaises(ValueError):
                summarize(bad)
