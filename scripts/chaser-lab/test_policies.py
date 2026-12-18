import unittest

import forecast
import pairs
import policies as p


def event(t, edge, key="a", arg=0, busy=0, mask=0):
    return pairs.Point(0, t, t//10, key, mask, 1 if edge != "Present" else 0,
                       edge, arg, 0, busy, 0, 1, 0)


def base(t=1, size=1):
    return forecast.Base(t, 12, 13, 14, size, size, 1, 1)


EMPTY = {k: [] for k in ("chaser-startup.txt", "quad-pipelines.txt",
                          "chaser-related.txt", "chaser-waits.txt")}


def choose(points, bases, method="freq", model=None):
    if model is None:
        model = {method: list(bases)}
    return p.proposals(method, model, EMPTY, {}, bases, points)


class Policies(unittest.TestCase):
    def test_recurring_uses_distinct_consecutive_completed_runs(self):
        slow = [event(10, "Start"), event(14, "Demand"), event(50, "Publish", arg=1),
                event(51, "Wait", arg=37), event(52, "Wait", arg=34)]
        self.assertEqual(p.recurring([slow]), [])
        self.assertEqual(p.recurring([slow, slow]), ["a"])
        self.assertEqual(p.recurring([slow, [], slow]), [])
        self.assertEqual(p.recurring([slow, [e for e in slow if e.edge != "Publish"]]), [])
        self.assertEqual(p.recurring([slow, [e._replace(mask=1) for e in slow]]), [])

    def test_copied_trace_is_not_a_second_session(self):
        import tempfile
        from pathlib import Path
        with tempfile.TemporaryDirectory() as root:
            a, b = [Path(root)/name for name in ("a", "b")]
            a.write_bytes(b"same")
            b.write_bytes(a.read_bytes())
            with self.assertRaises(ValueError):
                p.distinct_runs([a], b)
            b.write_bytes(b"other")
            self.assertEqual(len(p.distinct_runs([a, b])), 2)

    def test_idle_veto_and_no_future_registration(self):
        points = [event(i, "Present", busy=int(i == 3)) for i in range(1, 7)]
        self.assertEqual(choose(points[:-1], {"a": base()}), {})
        self.assertEqual(choose(points, {"a": base(6), "b": base()}), {"b": (6, 0, 512)})
        self.assertEqual(choose(points + [event(7, "Wait", "a", 900)], {"a": base(7)}), {})

    def test_one_worker_no_duplicates_memory_and_queue_gates(self):
        pts = [event(2, "Bind", "a"), event(3, "Queue", "b")]
        pts += [event(t, "Present") for t in (10, 20, 30, 40, 50+p.RESERVE)]
        bases = {k: base(size=(20000 if k == "c" else 2)) for k in "abcdef"}
        jobs = choose(pts, bases)
        self.assertEqual(list(jobs), ["d", "e"])
        self.assertGreaterEqual(jobs["e"][0] - jobs["d"][0], p.RESERVE)

    def test_frozen_markov_and_expiry(self):
        history = [[event(10, "Demand"), event(15, "Demand", "b"), event(21, "Demand", "c")]]
        catalog = {k: base() for k in "abc"}
        model = p.train(history, catalog)
        observed = history[0][:2] + [event(t, "Present") for t in (22, 32, 42)]
        selected = choose(observed, catalog, "markov", model)
        self.assertEqual(list(selected), ["c"])
        self.assertEqual(selected, choose(observed + [event(55, "Demand", "c")], catalog, "markov", model))
        expired = history[0][:2] + [event(t+p.AGE, "Present") for t in (22, 32, 42)]
        self.assertEqual(choose(expired, catalog, "markov", model), {})

    def test_no_double_count_overlapping_workers_or_unrelated_mask(self):
        events = [event(40, "Start"), event(50, "Demand"), event(70, "Publish", arg=1),
                  event(71, "Wait", arg=21), event(72, "Wait", arg=20),
                  event(79, "Wait", arg=19, mask=1)]
        r = p.evaluate(events, {"a": (10, 1, 100)}, set())
        self.assertEqual(r["wait_union_us"], 29)
        self.assertEqual(r["potential_us"], 10)
        self.assertTrue(r["choices"][0]["first"])
        self.assertEqual(p.evaluate(events, {"a": (25, 1, 100)}, set())["potential_us"], 0)

    def test_never_credit_unpublished_or_released_attempt(self):
        events = [event(40, "Start"), event(41, "Release"), event(42, "Start"),
                  event(50, "Demand"), event(70, "Wait", arg=20)]
        r = p.evaluate(events, {"a": (10, 1, 100), "b": (1000, 2, 100)}, set())
        self.assertEqual(r["outcomes"], {"unknown": 1, "unused": 1})
        self.assertEqual(r["potential_us"], 0)
        self.assertEqual(r["unknown_cost"], 2)


if __name__ == "__main__":
    unittest.main()
