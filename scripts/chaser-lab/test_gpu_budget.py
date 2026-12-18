import unittest

from gpu_budget import sample


class BudgetTests(unittest.TestCase):
    def test_non_additive_summaries_and_queue_separation(self):
        r = sample("time per frame over 30 frames: graphics queue 32.25 ms in 84 kinds, "
                   "compute queue 2.00 ms in 1 kinds, 0.0 marks not taken; "
                   "longest stretch in ms): draws: mesh aa + pixel bb @ draws 640x480, "
                   "1 target and depth 3.000 (8.0, 0.512); between lists 1.000 (1.0, 1.000); "
                   "between lists: lists of one submission 0.500 (2.0, 0.300); "
                   "compute cc (compute queue) 2.000 (1.0, 2.000); pixel bb 3.000")
        self.assertEqual(r["graphics"]["other"], 29.25)
        self.assertEqual(r["graphics"]["known"], {"draws/mesh": 3.0})
        self.assertEqual(r["draw_allocations"], {"640x480": 3.0})
        self.assertEqual(r["compute"]["other"], 0)
        self.assertEqual(r["entries"][0]["stretches"], 8)
        self.assertIsNone(sample("Chaser device spans"))


if __name__ == "__main__":
    unittest.main()
