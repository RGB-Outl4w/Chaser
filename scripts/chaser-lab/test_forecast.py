import unittest
import json
from pathlib import Path
import tempfile
import build

import forecast as fc
from pairs import Point

A, B, C = ("a"*32, "b"*32, "c"*32)


def base(at=1, geom=1, pixel=4):
    return fc.Base(at, geom, pixel, 2, 128, 300, 6, 1)


def point(us, edge="Present", key=A, arg=0, busy=0):
    return Point(us, us, us, key, 0, 0 if edge=="Present" else 1, edge, arg, 0,busy,0,2,0)


def plan():
    return dict(novel=[A,B], recurring=[], triggers={A:[C],B:[]}, seen=[C])


class ForecastTests(unittest.TestCase):
    def test_catalog_bounds_duplicate_and_registration_mismatch(self):
        with tempfile.TemporaryDirectory() as root:
            p = Path(root) / "trace.bases"
            row = fc.ROW.pack(bytes.fromhex(A),*base())
            head = fc.HEADER.pack(b"CHASER12",1,54)
            p.write_bytes(head+row)
            self.assertEqual(fc.catalog(p), {A:base()})
            for raw in (head,head+row[:-1],head+row+b"!",fc.HEADER.pack(b"CHASER12",2,54)+row+row):
                p.write_bytes(raw)
                with self.assertRaises(ValueError):
                    fc.catalog(p)
            p.write_text(",".join(Point._fields)+"\n"+",".join(map(str,point(1,"Bind")._replace(seq=0)))+
                         "\n"+",".join(map(str,point(2)._replace(seq=1)))+"\nend,2,0\n")
            with self.assertRaises(ValueError):
                fc.events(p,{A:base(3)})

    def test_lab_summary_is_numeric_and_rejects_mismatched_counters(self):
        with tempfile.TemporaryDirectory() as root:
            f = Path(root)/"20261216-011111-111-chaser-Play.log"
            f.write_text("Chaser pair trace saved events=3 lost=0 bytes=200\n"
                         "Chaser base catalog saved bases=1 bytes=70 us=34\n"
                         "Chaser observer resources events=7 bases=1 intervals=3 lost=0\n")
            points = [point(i) for i in [2,3,4]]
            report = fc.evaluate(points,{A:base()},plan(),set())
            fc.publish_report(f,report,points)
            target = f.with_name(f.stem+"-forecast.json")
            self.assertNotIn(A,target.read_text())
            portable = f.with_name(f.name.replace("-chaser-", "-chaser-portable-"))
            portable.write_text(f.read_text())
            fc.publish_report(portable, report, points)
            self.assertEqual(portable.with_name(portable.stem+"-forecast.json").read_bytes(),target.read_bytes())
            other = f.with_name(f.name.replace("-chaser-", "-chaser-unknown-"))
            other.write_text(f.read_text())
            with self.assertRaises(ValueError):
                fc.publish_report(other, report, points)
            probe = dict(events=3,lost=0,bases=1)
            self.assertEqual(build.forecast_summary(target,probe)["policies"]["family"]["unused"],1)
            with self.assertRaises(FileExistsError):
                fc.publish_report(f,report,points)
            self.assertIsNone(build.forecast_summary(target,dict(probe,lost=1)))
            bad=json.loads(target.read_text())
            bad["policies"]["family"]["unused"]=0
            target.write_text(json.dumps(bad))
            self.assertIsNone(build.forecast_summary(target,probe))

    def test_missing_catalog_or_loss_in_either_stream_blocks_publication(self):
        points = [point(2)]
        report = fc.evaluate(points, {A: base()}, plan(), set())
        with tempfile.TemporaryDirectory() as root:
            log = Path(root) / "20261216-011111-111-chaser-Play.log"
            for pair_loss, observer_loss, catalog in [(0, 0, ""), (0, 1, "bases=1"),
                                                      (1, 0, "bases=1"), (0, 0, "bases=2")]:
                log.write_text(f"Chaser pair trace saved events=1 lost={pair_loss}\n"
                               f"Chaser base catalog saved {catalog}\n"
                               f"Chaser observer resources bases=1 intervals=1 lost={observer_loss}\n")
                with self.assertRaises(ValueError):
                    fc.publish_report(log, report, points)

    def test_registration_lead_is_a_post_hoc_upper_bound(self):
        data = [point(2, "Bind"), point(3, "Start"), point(4, "Demand"),
                point(6, "Publish", arg=1), point(7, "Wait", arg=2)]
        report = fc.evaluate(data, {A: base()}, plan(), set())
        miss, = report["first_misses"]
        self.assertEqual((miss["registration_lead_us"], miss["bind_lead_us"]), (3, 2))
        self.assertTrue(miss["shortlisted"])
        self.assertFalse(miss["fits_from_registration"])
        incomplete = fc.evaluate(data[:-2] + [data[-1]], {A: base()}, plan(), set())
        self.assertIsNone(incomplete["first_misses"][0]["fits_from_registration"])
        self.assertFalse(report["policies"]["family"]["picks"])

    def test_pool_excludes_seen_and_frozen_warm_keys(self):
        bases = {k:base() for k in (A,B,C)}
        history = [[point(2,"Demand",C),point(4,"Wait",C,5)]]
        model = fc.learn(bases, history, {B})
        self.assertEqual(model["novel"],[A])
        self.assertEqual(model["recurring"],[C])
        self.assertNotIn(C,model["novel"])
        with self.assertRaises(ValueError):
            fc.evaluate([],bases,model,{A})

    def test_registration_order_and_worker_exclusion(self):
        data = [point(t) for t in (2,3,4,5,6,7,8)]
        picks = fc.schedule(data,{A:base(9),B:base(4)},plan(),"family")
        self.assertEqual(picks,{B:(5,5)})
        data.extend([point(fc.RESERVE_US+5)])
        self.assertEqual(len(fc.schedule(data,{A:base(9),B:base(4)},plan(),"family")),2)

    def test_markov_requires_prior_trigger_not_a_future_demand(self):
        data = [point(2),point(3),point(4),point(5,"Demand",C),point(5),point(6)]
        self.assertEqual(fc.schedule(data,{A:base()},plan(),"transition"),{A:(6,6)})
        stale = data[:-2]+[point(1_000_006)]
        self.assertFalse(fc.schedule(stale,{A:base()},plan(),"transition"))

    def test_two_distinct_cues_required_and_stale_cues_expire(self):
        strategy = dict(plan(),gated={A:[B,C],B:[]})
        lead = [point(2),point(3),point(4),point(5,"Demand",B),point(6)]
        self.assertFalse(fc.schedule(lead,{A:base()},strategy,"context"))
        lead.append(point(7,"Demand",C))
        self.assertFalse(fc.schedule(lead+[point(600006)],{A:base()},strategy,"context"))
        self.assertEqual(fc.schedule(lead+[point(8)],{A:base()},strategy,"context"),{A:(8,8)})

    def test_bounded_distinct_candidates_and_abstention(self):
        bases = {f"{i:032x}":base() for i in range(260)}
        bases[A] = base()
        history = [[point(2,"Demand")]]
        strategy = fc.learn(bases, history, set())
        self.assertEqual(len(strategy["novel"]),fc.LIMIT)
        data = [point(1),point(2)] + [point(3+i*fc.RESERVE_US) for i in range(16)]
        self.assertEqual(len(fc.schedule(data,bases,strategy,"family")),fc.JOBS)
        self.assertFalse(fc.schedule(data,bases,strategy,"context"))

    def test_missing_shader_not_a_shared_family(self):
        x=fc.Base(1,0,0,1,1,1,1,1)
        self.assertEqual(x.features()[:5],(None,)*5)

    def test_queued_or_bound_job_never_claimed(self):
        for edge in ("Queue","Bind","Publish","Start","Demand"):
            data = [point(2),point(3),point(4,edge),point(5)]
            self.assertFalse(fc.schedule(data,{A:base()},plan(),"family"))

    def test_memory_capacity_and_worker_veto(self):
        for p in (point(4,arg=128),point(4,arg=65536),point(4,busy=1)):
            data=[point(2),point(3),p,point(5),point(6)]
            self.assertFalse(fc.schedule(data,{A:base()},plan(),"family"))

    def test_future_competition_changes_credit_only(self):
        data = [point(2),point(3),point(4),point(7),point(9,"Bind"),
                point(10,"Queue"),point(11,"Demand"),point(12,"Start"),
                point(15,"Publish",arg=1),point(16,"Wait",arg=4)]
        def decision(stream):
            return fc.evaluate(stream,{A:base()},plan(),set())["policies"]["family"]["decisions"][0]
        self.assertEqual(decision(data)["verdict"],"possible")
        data.insert(3,point(5,"Queue",B))
        self.assertEqual(decision(data)["verdict"],"conflict")
        self.assertEqual(decision(data)["pick_us"],4)

    def test_unseen_never_used_candidates_still_cost_a_slot(self):
        data=[point(2),point(3),point(4)]
        summary=fc.evaluate(data,{A:base()},plan(),set())
        self.assertEqual(summary["policies"]["family"]["outcomes"],{"unused":1})
