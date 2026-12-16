import io
import unittest

from pairs import Point, read, replay, summarize

K = "c" * 32


def event(us, edge, arg=0, mask=0, key=K, busy=0):
    return Point(us, us, 5, key, mask, 1 if edge != "Present" else 0,
                 edge, arg, 0, busy, 0, 2, 0)


def clean():
    return [event(i, "Present") for i in [1, 2, 3]]


class PairTests(unittest.TestCase):
    def test_validate_stream_and_reorder_delayed_publication(self):
        points = [event(12, "Present")._replace(seq=0), event(7, "Bind")._replace(seq=1)]
        stream = ",".join(Point._fields) + "\n" + "".join(",".join(map(str, p)) + "\n" for p in points)
        self.assertEqual(read(io.StringIO(stream+"end,2,0\n")), list(reversed(points)))
        for tail in ("", "end,3,1", "end,2,0\nother"):
            with self.assertRaises(ValueError):
                read(io.StringIO(stream + tail))

    def test_waiters_overlap_and_signal_is_not_demand(self):
        rows = replay(clean() + [event(4,"Bind"), event(6,"Present"), event(12,"Demand"),
                      event(13,"Queue"),event(14,"ClaimHere"),event(15,"Start"),
                      event(17,"Publish",1),event(17,"Wait",4),event(18,"Wait",5)])
        base = rows[K,0]
        self.assertEqual((base["longest"],base["waiters"],base["slack"]), (5,2,6))
        self.assertEqual(base["verdict"],"possible")
        self.assertEqual(summarize(rows)["totals"]["base"]["blocked"],1)

    def test_claimed_and_released_work_is_never_counted_ready(self):
        rows = replay(clean() + [event(5,"Queue"),event(6,"Bind"),event(7,"Start"),
                      event(9,"Release"),event(10,"Demand"),event(11,"Start"),event(14,"Publish",1)])
        self.assertNotIn("pick",rows[K,0])
        self.assertEqual(rows[K,0]["cost"],3)
        self.assertFalse(rows[K,0]["ready"])

    def test_first_signal_distinguishes_warm_reuse_from_queue_lead(self):
        rows = replay([event(1, "Queue"),event(2, "Publish",1),event(4,"Bind"),
                       event(5,"Demand",1),event(6,"Hint",mask=1),event(8,"Queue",mask=1),
                       event(10,"Publish",1,mask=1),event(11,"Demand",1,mask=1)])
        totals = summarize(rows)["totals"]
        self.assertEqual(totals["base"]["published_before_signal"],1)
        self.assertIsNone(totals["base"]["max_advance_us"])
        self.assertEqual(totals["mask"]["max_advance_us"],2)
        self.assertEqual(totals["mask"]["ready"],1)

    def test_requires_base_publication_and_idle_worker_between_presents(self):
        rows = replay(clean() + [event(4,"Hint",mask=1), event(5,"Start"),
                      event(6,"Publish",1,busy=1),event(7,"Drained"),
                      event(8,"Bind",key="b"*32),event(9,"Demand",1,mask=1)])
        self.assertEqual(rows[K,1]["pick"],7)
        self.assertEqual(rows[K,1]["verdict"],"redundant")
        self.assertNotIn("pick",rows["b"*32,0])

    def test_observed_overlap_is_separate_from_hypothetical_lead(self):
        rows = replay([event(1,"Start"),event(2,"Hint",mask=1),event(3,"Start",mask=1),
                       event(5,"Publish",1,mask=1),event(8,"Publish",1),
                       event(9,"Demand",1),event(10,"Demand",1,mask=1)])
        spans = summarize(rows)["overlap"]
        self.assertEqual((spans["concurrent"], spans["mask_first"], spans["could_fit"]), (1,1,0))

    def test_capacity_or_stale_sample_blocks_and_future_busy_cannot_change_pick(self):
        for veto in [event(4,"Present",65536),event(4,"Present",128)]:
            self.assertNotIn("pick",replay(clean()+[veto,event(5,"Bind")])[K,0])
        self.assertNotIn("pick",replay(clean()+[event(40004,"Bind")])[K,0])
        events = clean()+[event(4,"Bind"),event(5,"Queue",key="d"*32),event(8,"Present"),
                        event(10,"Demand"),event(11,"Start"),event(14,"Publish",1),event(14,"Wait",3)]
        row = replay(events)[K,0]
        self.assertEqual((row["pick"],row["verdict"]),(4,"conflict"))
