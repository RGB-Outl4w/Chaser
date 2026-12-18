import json
from pathlib import Path
import tempfile
import unittest

import build


class LabTests(unittest.TestCase):
    def test_frame_check_only_pairs_same_binary_and_clean_settings(self):
        def run(name, fg, **overrides):
            d = dict.fromkeys(("frames", "ids", "ticks", "focused", "ok"), 4500)
            if fg:
                d.update(hudless=4500, streamline=59.9)
            result = dict(frameCheck=True, id=name, binary="A"*12, end="Ended",
                          suspend=dict(store="Idle", routines=2, completed=2, constraints=1, constrained=1),
                          storage=dict(memoryStop="Time limit"), priority=dict(important=192, ready=192),
                          shaders=dict(done=3404, total=3404, translated=0), fgSetting=fg, preset="M", fpsCap=30,
                          rt="Hardware", reflex="On", streamlineReflex=bool(fg), firstPress=dict(frame=150),
                          evaluated=["1280x720", "1920x1080", 2], surface="1920x1080", water=dict(targets=6),
                          rampCache="1", depthPaging="both", heapIndex=True, primeBinds=True, primeScratch=True,
                          primeBuffers=True, primeAllocators=True, mipPages=True, delivery=d)
            result.update(overrides)
            return result
        native, fg = run("native", 0), run("fg", 2)
        fast = run("fast", 2)
        fast["delivery"]["fps"] = 32.704
        self.assertIn("render rate above cap", build.frame_issues(fast))
        fast["delivery"]["fps"] = 30.007
        self.assertNotIn("render rate above cap", build.frame_issues(fast))
        excluded = [run("old", 2, binary="B"*12), run("lens", 2, dof=True), run("wait", 2, waits=1),
                    run("partial", 2, suspend=dict(store="Idle", routines=2, completed=1)),
                    run("missing", 2, suspend=dict(store="Idle")),
                    run("constraint", 2, suspend=dict(store="Idle", routines=2, completed=2, constraints=1, constrained=0)),
                    run("focus", 2, focusRearms=1), run("trace", 2, diagnostics=True), run("gap", 2)]
        del excluded[-1]["delivery"]["streamline"]
        budget = run("budget", 2, compactBudget=True)
        grid = run("grid", 2, fedGrid=True)
        relay = run("relay", 2, relayReuse=True)
        sun = run("sun", 2, sunPairs=True)
        heap_trials = [run("trim", 2, trimCardSpares=True), run("unlock", 2, slabUnlock=True),
                       run("smaller", 2, textureBlock=64), run("tiers", 2, scratchTiers=True),
                       run("sets", 2, indirectPool=True), run("detile", 2, detileReuse=True)]
        build.match_frame_checks(excluded + heap_trials + [budget, grid, relay, sun, native, fg])
        for r in heap_trials:
            self.assertNotIn("framePeer", r)
        self.assertNotIn("framePeer", sun)
        self.assertNotIn("framePeer", relay)
        self.assertNotIn("framePeer", budget)
        self.assertNotIn("framePeer", grid)
        self.assertEqual((native["framePeer"], fg["framePeer"]), ("fg", "native"))
        for r in excluded:
            self.assertNotIn("framePeer", r)
        for r in excluded[2:]:
            self.assertTrue(r["frameIssues"])

    def test_display_sampling_is_diagnostic_and_parses_streamline_mode(self):
        with tempfile.TemporaryDirectory() as folder:
            log = Path(folder) / "20261213-121212-222-chaser-Play.log"
            log.with_suffix(".json").write_text(json.dumps(dict(binary="A"*12, frameCheck=True, frameGeneration=2)))
            log.write_text(" INFO Reflex: through Streamline; mode=On\n"
                           " WARN Streamline: slDLSSGGetState returned eWarnOutOfVRAM (39)\n"
                           f" INFO Chaser DXGI cadence last=6000 missed=5 disjoint=0 longest=6 refresh_intervals={[1]*18}\n")
            r = build.parse(log)
            self.assertTrue(r["diagnostics"] and r["streamlineReflex"] and r["fgVramWarning"])
            self.assertEqual((r["reflex"], r["cadence"]["missed"], r["cadence"]["histogram"][6]), ("On", 5, 1))

    def test_delivery_matches_complete_frames_and_separates_output_from_display(self):
        samples = dict.fromkeys(range(1501, 6001), 33333)
        row = dict.fromkeys(build.DELIVERY_KEYS, 0)
        row.update(covered=60, outputs=119, singles=1, doubles=59, focused=60, ok=60, dxgi=60, ticks=60, tick_us=60000)
        blocks = {n: row.copy() for n in range(1501, 6001, 60)}
        def window():
            return build.delivery_window(samples, blocks, 578, 2)
        r = window()
        self.assertEqual((r["frames"], r["extra"], r["streamline"], r["tickMs"]), (4500, 29.5, 59.501, 1))
        self.assertNotIn("dxgiRate", r)
        samples[1560] = samples[1619] = 66666
        self.assertEqual((window()["slowestAt"], window()["slowest"]), (1560, 29.033))
        samples[1560] = samples[1619] = 33333
        for b in blocks.values():
            b.update(presents=60, refreshes=480)
        self.assertEqual(window()["dxgiRate"], 30)
        blocks[1501].update(resets=1, presents=118)
        blocks[1561]["presents"] = 120
        self.assertEqual((window()["resetBlocks"], window()["resetDelta"], window()["otherDelta"]), (1, 1, 73 * 59 - 1))
        blocks[1501]["presents"] = 0
        self.assertNotIn("dxgiRate", window())
        blocks[1501]["presents"] = 60
        blocks[1501]["outputs"] = 120
        self.assertIsNone(window())
        blocks[1501].update(covered=59, singles=0, outputs=118, focused=59)
        self.assertNotIn("dxgiRate", window())
        self.assertNotIn("streamline", window())
        self.assertEqual(window()["focused"], 4499)
        self.assertIsNone(build.delivery_window(samples, blocks, 1501, 2))
        blocks[1501] = None
        self.assertIsNone(window())
        blocks[1501] = row
        samples[6000] = None
        self.assertIsNone(window())

    def test_exact_transition_ranges_require_unique_contiguous_samples(self):
        samples = {i: 33000 for i in range(100, 200)}
        samples.update({111: 80000, 112: 41000, 114: 45000})
        row = build.transition_window(samples, 100, 199)
        self.assertEqual((row["peak"], row["at"], row["p99"]), (80, 111, 45))
        self.assertEqual((row["late"], row["streak"], row["hitches"]), (3, 2, 2))
        samples[147] = None
        self.assertIsNone(build.transition_window(samples, 100, 199))
        del samples[147]
        self.assertIsNone(build.transition_window(samples, 100, 199))
        samples[147] = 0
        self.assertIsNone(build.transition_window(samples, 100, 199))

    def test_restart_includes_handoff_and_streaming_approach(self):
        run = dict(restartFrames=[5468, 5915, 6970, 7530, 8586, 9205])
        samples = dict.fromkeys(range(9206, 12300), 33333)
        samples.update({9260: 82000, 9261: 72000, 11861: 79000, 12299: 55000})
        build.transition_results(run, samples, [], {}, None)
        handoff, cutscene, approach, stream = run["transitionWindows"]
        self.assertEqual((handoff["peak"], handoff["following"], handoff["streak"]), (82, 72, 2))
        self.assertEqual((cutscene["first"], approach["peak"], stream["first"]), (9290, 79, 12000))
        self.assertEqual(approach["last"] + 1, stream["first"])
        self.assertIsNone(stream["following"])

    def test_transition_correlates_device_and_cpu_by_dispatch_frame(self):
        self.log.with_suffix(".json").write_text(json.dumps(dict(binary="ABCDEF012345", stabilitySeconds=515,
            restartFrames=[5468,5915,6970,7530,8586,9205], transfers=True, earlyTrim=True)))
        self.log.write_text(self.report(5) +
            ' INFO Chaser transition CPU frame=9291 interval_us=51000 relay_us=16100 fence_us=2100\n' +
            ' INFO pipeline: stall on draw/dispatch ms=93 kind="graphics_no_depth" frame=9310\n' +
            ' INFO pipeline: stall on draw/dispatch ms=124 kind="graphics_no_depth" frame=9310\n' +
            ' INFO pipeline: stall on draw/dispatch ms=150 kind="quad_mask" frame=9289\n' +
            ' INFO Chaser stream transfers early=81 merged=23 duplicates=1 deferred=7 retired=0\n' +
            ''.join(f' INFO Chaser present block first={n} intervals_us={[33333]*60}\n'
                    for n in range(9290, 9610, 60)) +
            ' INFO Chaser device spans frame=9291 queue=0 delay_us=3000 active_us=19100 lists=12\n')
        row = build.parse(self.log)
        self.assertTrue(row["transfers"])
        self.assertTrue(row["earlyTrim"])
        self.assertTrue(row["tryMipTrim"])
        self.assertTrue(row["compactBudget"])
        self.assertEqual(row["transferTotals"]["merged"], 23)
        self.assertEqual(row["transitionWindows"][0]["first"], 9290)
        self.assertEqual(row["transitionWindows"][0]["peak"], 33.333)
        self.assertEqual(row["transitionWindows"][0]["pipelineWait"], 124)
        self.assertEqual(row["transitionTrace"][0]["relay_us"], 16100)
        self.assertEqual(row["transitionTrace"][0]["queues"]["0"]["active_us"], 19100)

    def test_transition_peaks_use_completion_time_and_keep_overlapping_waits_separate(self):
        self.log.with_suffix(".json").write_text(json.dumps(dict(binary="ABCDEF012345", relayReuse=True)))
        self.log.write_text(self.report(5) +
            '2026-12-14T10:00:00.001Z INFO Chaser relay wait frame=9 reason="capacity" us=30000\n'
            '2026-12-14T10:00:00.095Z INFO pipeline: stall on draw/dispatch ms=560 kind="quad_mask" frame=8\n'
            '2026-12-14T10:00:00.094Z INFO pipeline: stall on draw/dispatch ms=527 kind="quad_mask" frame=9\n'
            '2026-12-14T10:00:00.096Z INFO deferred lists: submission time on the calling thread sleep_us=11500\n'
            '2026-12-14T10:00:00.097Z INFO Chaser relay wait frame=9 reason="capacity" us=4000\n'
            '2026-12-14T10:00:00.098Z INFO Chaser relay wait frame=9 reason="run" us=5000\n'
            '2026-12-14T10:00:00.100Z INFO Chaser transition CPU frame=9 interval_us=60000 relay_us=9000\n'
            '2026-12-14T10:00:00.145Z INFO Chaser transition CPU frame=10 interval_us=45000 relay_us=0\n'
            ' INFO Chaser relay scans scans=4096 blocked=82 taken=9141 total_ns=500000\n'
            ' INFO Chaser relay scans scans=4096 blocked=17 taken=1241 total_ns=300000\n')
        row = build.parse(self.log)
        self.assertTrue(row["relayReuse"] and row["diagnostics"])
        self.assertEqual(row["relayScans"], dict(scans=8192, blocked=99, taken=10382, total_ns=800000))
        first, second = row["transitionTrace"]
        self.assertEqual(first["pipeline_peak_us"], 560000)
        self.assertEqual(first["worker_peak_us"], 11500)
        self.assertEqual(first["capacity_peak_us"], 4000)
        self.assertNotIn("pipeline_peak_us", second)
        self.assertNotIn("capacity_peak_us", second)

    def test_frame_check_camera_window_and_gpu_without_cpu_trace(self):
        samples = dict.fromkeys(range(1501, 6001), 33333)
        samples[4440] = 47000
        samples[4441] = 57000
        spans = {"0": dict(active_us=35200, sun_us=600, sun_marks=2)}
        gpu = dict.fromkeys(range(4081, 4441), spans)
        gpu[4441] = {"1": dict(active_us=100)}
        r = dict(frameCheck=True, fpsCap=30)
        build.transition_results(r, samples, [], gpu, 563)
        quiet, camera, later = r["transitionWindows"]
        self.assertEqual((quiet["first"], quiet["last"], camera["first"], camera["last"],
                          later["first"], later["last"]), (1501, 3600, 4081, 4440, 4441, 6000))
        self.assertEqual((camera["peak"], later["peak"]), (47, 57))
        self.assertNotIn("graphics", later)
        self.assertEqual(camera["graphics"], dict(active=35200, sun=600, paired=360, over=360))
        self.assertEqual(r["gpuTrace"][0]["frame"], 4440)
        self.assertNotIn("transitionTrace", r)
        del gpu[4140]
        r = dict(frameCheck=True)
        build.transition_results(r, samples, [], gpu, None)
        self.assertNotIn("graphics", r["transitionWindows"][1])

    def test_pose_observation_counts_stops_skips_and_turns(self):
        self.log.with_suffix(".json").write_text(json.dumps(dict(binary="ABCDEF012345", frameCheck=True,
                                                                  frameProbe=True, cameraTurn=True)))
        self.log.write_text(self.report(5) +
            ' INFO Chaser pose score frame=5114 cpu_ns=250 dt_us=33332 hold_udeg=900000 error_udeg=0\n'
            ' INFO Chaser pose score frame=5115 cpu_ns=200 dt_us=33333 hold_udeg=40000 error_udeg=10000\n'
            ' INFO Chaser pose score frame=5161 cpu_ns=100 dt_us=33334 hold_udeg=0 error_udeg=50000\n'
            ' INFO Chaser pose skip frame=5162 cpu_ns=150 reason="reset"\n'
            ' INFO Chaser pose score frame=5163 cpu_ns=0 dt_us=0 hold_udeg=9\n')
        row = build.parse(self.log)
        self.assertTrue(row["diagnostics"])
        self.assertTrue(row["cameraTurn"])
        self.assertEqual(row["pose"]["skips"], {"reset": 1})
        self.assertEqual(row["pose"]["count"], 3)
        turn = row["pose"]["turn"]
        self.assertEqual((turn["count"], turn["moving"], turn["better"], turn["worse"]), (2, 1, 1, 1))
        self.assertEqual((turn["hold"], turn["error"]), (20000, 30000))
        self.assertEqual((turn["peak"], turn["peakFrame"]), (50000, 5161))
        build.transition_results(row, dict.fromkeys(range(1501, 6001), 33333), [], {}, None)
        self.assertEqual([w["name"] for w in row["transitionWindows"]], ["Scripted stick turn"])

    def test_camera_forecasts_respect_input_timing_and_route(self):
        self.log.with_suffix(".json").write_text(json.dumps(dict(binary="ABCDEF012345", frameCheck=True,
                                                                  frameProbe=True, cameraTurn=True, turnPattern="mixed")))
        self.log.write_text(self.report(5) +
            ' INFO Chaser pose score frame=5114 hold_udeg=60 error_udeg=50 step_udeg=10 edges=1\n'
            ' INFO Chaser pose score frame=5115 hold_udeg=80 error_udeg=30 step_udeg=20 edges=5\n'
            ' INFO Chaser pose score frame=5116 hold_udeg=0 error_udeg=70 step_udeg=65 edges=10\n')
        row = build.parse(self.log)
        self.assertEqual(row["turnPattern"], "mixed")
        forecasts = row["pose"]["turn"]["forecasts"]
        self.assertEqual(forecasts["step"]["mean"], 42.5)
        self.assertEqual(forecasts["poll"]["mean"], 72.5)
        self.assertEqual(forecasts["readLag"]["mean"], 10)
        self.assertEqual(forecasts["pollLag"]["changed"], 1)
        self.assertEqual(forecasts["read"]["peakFrame"], 5115)
        self.assertEqual(forecasts["pollLag"]["peak"], 20)
        self.assertNotIn("adjusted", forecasts)
        adjusted = build.pose_stats([(1, 60, 50), (2, 70, 40)],
                                    [(10, 0, 10, 1000000), (40, 0, 20, 500000)])["forecasts"]["adjusted"]
        self.assertEqual((adjusted["mean"], adjusted["changed"]), (15, 1))
        self.assertNotIn("forecasts", build.pose_stats([(1, 0, 0)]))

    def test_pose_control_gate_requires_complete_consistent_decisions(self):
        scores = [(1, 60, 50), (2, 0, 40)]
        active = (10, 0, 10, 1000000, 1, 10)
        held = (40, 0, 20, 500000, 0, 0)
        guarded = build.pose_stats(scores, [active, held])["forecasts"]["guarded"]
        self.assertEqual((guarded["mean"], guarded["eligible"], guarded["changed"]), (5, 1, 1))
        for invalid in [held[:4], held[:5] + (20,), held[:4] + (None, None)]:
            self.assertNotIn("guarded", build.pose_stats(scores, [active, invalid])["forecasts"])

    def test_control_context_is_scoped_to_the_scored_window(self):
        self.log.with_suffix(".json").write_text(json.dumps(dict(binary="ABCDEF012345", frameCheck=True,
                                                                  frameProbe=True, cameraTurn=True)))
        line = (' INFO Chaser pose score frame={} hold_udeg=60 error_udeg=50 step_udeg=10 edges=0 '
                'adjusted_udeg=10 gain_ppm=1000000 context={} eligible={} guarded_udeg={}\n')
        self.log.write_text(self.report(5) + line.format(5114, "Inactive", 0, 60)
                            + line.format(5115, "Vehicle", 1, 10))
        pose = build.parse(self.log)["pose"]
        self.assertEqual(pose["contexts"], {"Inactive": 1, "Vehicle": 1})
        self.assertEqual(pose["turn"]["contexts"], {"Vehicle": 1})
        self.assertEqual(pose["turn"]["forecasts"]["guarded"]["mean"], 10)

    def test_heap_probe_distinguishes_spares_from_actual_releases(self):
        self.log.with_suffix(".json").write_text(json.dumps(dict(binary="ABCDEF012345", slabUnlock=True, trimCardSpares=False)))
        self.log.write_text(self.report(5) +
            ' INFO Chaser heap sweep hot=4 over=1 eligible=1 busy=0 peak=4194304 released=0 attached=40 idle_bind=9\n'
            ' INFO Chaser heap sweep hot=2 over=0 eligible=1 busy=1 peak=4194304 released=0 attached=39\n'
            ' INFO Chaser heap sweep hot=5\n'
            ' INFO Chaser slab placement wait_ns=50000 held_ns=900 release_ns=0\n'
            ' INFO Chaser slab placement wait_ns=49999 held_ns=1900 release_ns=600\n'
            ' INFO Chaser slab placement wait_ns=80000 held_ns=90\n'
            ' INFO Chaser card growth bytes=4194304 us=80 ok=true\n')
        row = build.parse(self.log)
        self.assertTrue(row["diagnostics"] and row["slabUnlock"] and not row["trimCardSpares"])
        self.assertEqual(row["heaps"], dict(sweeps=2, hot=6, over=1, eligible=2, busy=1, peak=4194304,
                         released=0, attached=40, idle=9, backs=None, rotations=2, release95=600, held95=1900,
                         slowWaits=2, growth=1, growPeak=80))

    def test_bind_peaks_keep_their_owners_and_cumulative_scratch_uses_deltas(self):
        def row(frame, total, chunks, descriptor, **extra):
            return dict(frame=frame, place=0, total=total, chunks=chunks, descriptor=descriptor, directory=0,
                        oversize=0, indirect=0, constants=0, copy=0, budget=0, missed=0, **extra)
        samples = [row(1500, 100, 100, 0), row(1501, 80, 60, 20, idle=20), row(6000, 86, 45, 40),
                   row(6001, 120, 110, 10)]
        use = [dict(frame=f, tiny=i, small=i, medium=i, large=i, occupied=i*10, capacity=i*100, created=i)
               for f, i in [(1500, 1), (1520, 5), (5980, 9), (6001, 20)]]
        result = build.bind_summary(samples, use, dict(first=1501, last=6000))
        card = result["card"]
        self.assertEqual((card["samples"], card["exact"], card["idleMedian"], card["idleSamples"]), (2, 1, 20, 1))
        self.assertEqual(card["peak"], samples[2])
        self.assertNotIn("pc", result)
        self.assertEqual((result["use"]["created"], result["use"]["capacity"]), (4, 400))

    def test_warp_probe_is_diagnostic_with_or_without_metadata(self):
        self.log.write_text(self.report(5) + ' INFO Chaser warp unmatched frame=1 count=0\n')
        row = build.parse(self.log)
        self.assertTrue(row["diagnostics"] and row["warpCoverage"])
        self.log.write_text(self.report(5))
        self.log.with_suffix(".json").write_text(json.dumps(dict(binary="ABCDEF012345", warpCoverage=True)))
        row = build.parse(self.log)
        self.assertTrue(row["diagnostics"] and row["warpCoverage"])

    def test_rt_trial_excluded_even_when_no_publication_is_logged(self):
        self.log.write_text(self.report(5) + ' INFO Chaser RT lifetime published=1 rejected=0 copied=0\n')
        row = build.parse(self.log)
        self.assertTrue(row["diagnostics"] and row["rtLifetime"])
        self.log.write_text(self.report(5))
        self.log.with_suffix(".json").write_text(json.dumps(dict(binary="ABCDEF012345", rtLifetime=True)))
        row = build.parse(self.log)
        self.assertTrue(row["diagnostics"] and row["rtLifetime"])

    def test_temporal_experiments_separated_from_ordinary_runs(self):
        self.log.write_text(self.report(5) + ' INFO Chaser temporal GI ready apply=true\n')
        row = build.parse(self.log)
        self.assertTrue(row["diagnostics"])
        self.assertEqual(row["temporalGI"], "on")
        self.log.write_text(self.report(5))
        self.log.with_suffix(".json").write_text(json.dumps(dict(binary="ABCDEF012345", temporalGI="probe")))
        row = build.parse(self.log)
        self.assertTrue(row["diagnostics"])
        self.assertEqual(row["temporalGI"], "probe")

    def test_binding_traces_excluded_by_log_or_config(self):
        self.log.write_text(self.report(5) + ' INFO Chaser binding eligibility calls=1\n')
        row = build.parse(self.log)
        self.assertTrue(row["diagnostics"] and row["bindingProbe"])
        self.log.write_text(self.report(5))
        self.log.with_suffix(".json").write_text(json.dumps(dict(binary="ABCDEF012345", bindingProbe=True)))
        row = build.parse(self.log)
        self.assertTrue(row["diagnostics"] and row["bindingProbe"])

    def test_stream_traces_excluded_even_when_metadata_is_missing(self):
        self.log.write_text(self.report(5) + ' INFO Chaser texture blocks frame=1 blocks=[]\n')
        self.assertTrue(build.parse(self.log)["diagnostics"])
        self.log.write_text(self.report(5))
        self.log.with_suffix(".json").write_text(json.dumps(dict(binary="ABCDEF012345", streamProbe=True, detileReuse=True)))
        row = build.parse(self.log)
        self.assertTrue(row["diagnostics"] and row["streamProbe"] and row["detileReuse"])

    def test_bind_diagnostics_validate_cache_pages_and_missing_samples(self):
        self.log.with_suffix(".json").write_text(json.dumps(dict(binary="ABCDEF012345", scratchTiers=True)))
        self.log.write_text(self.report(5) +
            ' INFO Chaser bind owners frame=5 place=1 total=70 chunks=0 oversize=0 descriptor=0 directory=70 '
            'indirect=0 budget=0 constants=0 copy=0 missed=0\n'
            ' INFO Chaser bind owners frame=6 place=1 total=1000\n'
            ' INFO Chaser indirect sets frame=5 idle=12 hits=85 misses=23 full=0\n'
            ' INFO Chaser cache residency look=1 index=0 phase="before" bytes=4096 sampled=1 valid=1 us=10\n'
            ' INFO Chaser cache residency look=1 index=0 phase="after" bytes=4096 sampled=1 valid=0 us=12\n'
            ' INFO Chaser cache residency look=2 index=0 phase="later" bytes=4096 sampled=1 valid=2 us=10\n')
        row = build.parse(self.log)
        self.assertTrue(row["diagnostics"] and row["scratchTiers"])
        self.assertEqual(row["indirectSets"]["hits"], 85)
        self.assertIsNone(row["bindOwners"]["pc"]["idleMedian"])
        self.assertEqual(row["bindOwners"]["pc"]["peak"]["directory"], 70)
        self.assertEqual([v["valid"] for v in row["cacheResidency"]], [1, 0])

    def test_heap_window_uses_matching_budgets_and_excludes_invalid_samples(self):
        window = dict(first=1501, last=6000)
        sweeps = [dict(frame=1500, used=999, budget=10), dict(frame=6001, used=999, budget=10),
                  dict(frame=1600, used=999, budget=0), dict(frame=2500, budget=5)]
        self.assertIsNone(build.heap_window(sweeps, window))
        sweeps.extend([dict(frame=1501, used=95, budget=90), dict(frame=6000, used=105, budget=120)])
        self.assertEqual(build.heap_window(sweeps, window),
                         dict(samples=2, median=100, peak=105, margin=-5, closest=1501))

    def test_video_memory_headroom_and_split_gpu_reports(self):
        self.log.write_text(self.report(5) +
            ' INFO Chaser memory sample frame=7 used=90 budget=95 target=88\n'
            ' INFO Chaser memory sample frame=8 used=110 budget=100 target=80\n'
            ' INFO Chaser memory sample frame=9 used=77 budget=0 target=0\n'
            ' INFO Chaser transition CPU frame=8 interval_us=45000\n'
            ' INFO Chaser device spans frame=8 queue=0 delay_us=100 active_us=19000 peak_us=99 sun_marks=1 sun_us=90 peak_name=draws: pixel abc\n'
            ' INFO Chaser device spans frame=8 queue=0 delay_us=120 active_us=18000 peak_us=80 sun_marks=1 sun_us=70 peak_name=other\n')
        row = build.parse(self.log)
        self.assertTrue(row["diagnostics"])
        self.assertEqual(row["videoMemory"], dict(samples=2, closest=8, margin=-10, overBudget=1, overTarget=2))
        trace = row["transitionTrace"][0]
        self.assertEqual((trace["budgetBytes"], trace["targetBytes"]), (-10, -30))
        self.assertEqual(trace["queues"]["0"], dict(delay_us=120, active_us=37000, peak_us=99,
                         peak_name="draws: pixel abc", sun_marks=2, sun_us=160))

    def test_compaction_only_does_not_imply_other_transfer_controls(self):
        self.log.with_suffix(".json").write_text(json.dumps(dict(binary="ABCDEF012345", compactBudget=True)))
        self.log.write_text(self.report(5) + ' INFO Chaser stream transfers frame=300 limited=4\n')
        row = build.parse(self.log)
        self.assertTrue(row["compactBudget"])
        self.assertFalse(row["transfers"] or row["tryMipTrim"] or row["earlyTrim"])
        self.assertEqual(row["transferTotals"]["limited"], 4)

    def test_large_mip_read_batches_count_only_pool_misses(self):
        self.log.with_suffix(".json").write_text(json.dumps(dict(binary="ABCDEF012345", mipPages=True)))
        self.log.write_text(self.report(5) +
            ' INFO Chaser mip read allocations frame=300 pages=true misses=3 bytes=524288 alloc_us=165 fallbacks=1\n' +
            ' INFO Chaser mip read allocations frame=600 pages=true misses=2 bytes=524288 alloc_us=14 fallbacks=0\n')
        row = build.parse(self.log)
        self.assertTrue(row["mipPages"])
        self.assertEqual(row["mipReadTotals"], dict(misses=5, bytes=1048576, alloc_us=179, fallbacks=1))

    def test_submission_substeps_do_not_inflate_the_parent_duration(self):
        self.log.write_text(self.report(5) +
            " INFO Chaser submission stages frame=9 prepare_us=33000 initial_us=31000 run_us=2000\n"
            " INFO Chaser submission stages frame=9 prepare_us=16000 pieces_us=26000 initial_us=12000 run_us=4000\n"
            "2026-12-12T08:00:06Z INFO Chaser slow frame frame=9 interval_us=90000 draws=8\n")
        stages = build.parse(self.log)["stalls"][0][4]
        self.assertEqual(stages["submission stages"], dict(prepare=16, pieces=26))
        self.assertEqual(stages["submission detail"], dict(initial=12, run=4))

    def test_world_entry_includes_fast_frames_and_excludes_the_splash_from_followup(self):
        self.log.write_text(
            '2026-12-12T08:00:00Z INFO vodka: chaser build build="VODKA-BUILD-ID:chaser-a1a2a3a;"\n' + self.report(5) +
            '2026-12-12T08:00:06Z INFO DLSS: feature made render=1280x720\n'
            '2026-12-12T08:00:06.010Z INFO Chaser slow frame frame=8 interval_us=90000 draws=0\n'
            '2026-12-12T08:00:11.513Z INFO Chaser first scripted press frame=150 process_ms=11532\n'
            ' INFO Chaser startup target heaps ready=8 us=9300\n'
            ' INFO Chaser entry target ranges ranges=167 kib=43776\n'
            '2026-12-12T08:00:26Z INFO DLSS: first frame evaluated input=1280x720 output=1920x1080 perf_quality=2\n'
            '2026-12-12T08:00:26.035Z INFO Chaser world entry frame=574 interval_us=41500\n'
            ' INFO Chaser after entry frames=120 max_us=52003 over_45=2\n')
        run = build.parse(self.log)
        self.assertEqual(run["entryFrame"], 41.5)
        self.assertEqual(run["revision"], "a1a2a3a")
        self.assertEqual(run["firstPress"], dict(frame=150, seconds=11.532))
        self.assertEqual(run["entryTargets"], dict(ready=8, kib=43776, us=9300, ranges=167))
        self.assertEqual(run["launchToWorld"], 26.035)
        self.assertEqual(run["afterEntry"], dict(frames=120, peak=52.003, over45=2))

    def test_prepared_feature_does_not_mark_world_entry(self):
        self.log.write_text(self.report(5) +
            '2026-12-12T08:00:06Z INFO DLSS: feature made render=1280x720\n'
            '2026-12-12T08:00:06.010Z INFO Chaser slow frame frame=8 interval_us=90000 draws=0\n'
            '2026-12-12T08:00:26Z INFO DLSS: first frame evaluated input=1280x720 output=1920x1080 perf_quality=2\n'
            '2026-12-12T08:00:26.105Z INFO Chaser slow frame frame=9 interval_us=201000 draws=8\n')
        run = build.parse(self.log)
        self.assertEqual(run["entryFrame"], 201)
        self.assertNotIn("launchToWorld", run)
        self.assertNotIn("afterEntry", run)

    def test_partial_reserves_and_actual_work_are_distinct_from_requested_settings(self):
        self.log.write_text(self.report(5) +
            ' INFO Chaser startup scratch ready=105 us=56431\n'
            ' INFO Chaser startup buffers owned=2048 uploaded=1650 us=40420\n'
            ' INFO Chaser entry texture batch skipped records=136 candidates=1\n'
            ' INFO Chaser entry texture batch records=150 candidates=135 prepared=133 us=3821\n'
            ' INFO Chaser entry texture batch records=45 candidates=38 prepared=32 us=1220\n')
        run = build.parse(self.log)
        self.assertEqual(run["reserves"], dict(scratch=105, owned=2048, uploaded=1650))
        self.assertEqual(run["entryTextures"], dict(batches=2, prepared=165, candidates=173))

    def test_pipeline_history_deduplicates_workers_and_uses_chronological_order(self):
        wait = ' INFO pipeline: stall on draw/dispatch ms={} kind="graphics_depth" frame={} key="{}"\n'
        earlier = self.log.with_name("20261212-120000-999-chaser-Play.log")
        earlier.write_text(self.report(5) + wait.format(975, 2, 'a'*32) + wait.format(1013, 1, 'a'*32))
        self.log.write_text(self.report(5) + wait.format(65, 1, 'a'*32) + wait.format(80, 2, 'b'*32)
                            + wait.format(11, 3, 'c'*32))
        build.build(self.root)
        bundle = (self.root / "lab/runs.js").read_text(encoding="utf8")
        last, first = json.loads(bundle.removeprefix("receive(").removesuffix(");"))["runs"]
        self.assertNotIn('a'*32, bundle)
        self.assertEqual(first["waits"], 2)
        self.assertEqual(first["slowKeys"], dict(new=1, repeat=0, peak=1013))
        self.assertEqual(last["slowKeys"], dict(new=1, repeat=1, peak=80))

    def test_build_comparison_matches_replays_and_requires_repeats(self):
        def replay(binary, p99, **options):
            run = dict(binary=binary, id=binary+str(p99), protocol=1, fpsCap=30, preset="M",
                       size="1280x720", output="1920x1080", fgSetting=0, rt="Hardware",
                       diagnostics=False, errors=0, end="Ended", storage=dict(memoryStop="Time limit"),
                       replay=dict(start=0, end=2), windows=[[1, 150], [6, 300, 33, 38, p99, 80, 30],
                                                            [11, 450, 33, 38, 40, 60, 30]])
            return dict(run, **options)
        recent = [replay("B", i) for i in [51, 52, 200]]
        old = [replay("A", i) for i in [40, 41, 42]]
        excluded = [replay("C", 85, **o) for o in (dict(protocol=None), dict(diagnostics=True),
                    dict(errors=1), dict(storage={}), dict(end="Suspend timeout"))]
        mismatch = [replay("Z", 85, preset="K"), replay("Z", 86, fpsCap=40), replay("Z", 87, zlibRecycle=True),
                    replay("Z", 88, heapIndex=True), replay("Z", 89, primeScratch=True),
                    replay("Z", 90, primeBuffers=True), replay("Z", 91, primeAllocators=True),
                    replay("Z", 92, primeTargets=True), replay("Z", 93, parallelTextures=True),
                    replay("Z", 94, transfers=True), replay("Z", 95, earlyTrim=True), replay("Z", 96, tryMipTrim=True),
                    replay("Z", 97, mipPages=True)]
        result = build.compare_replays(excluded + recent + mismatch + old)
        self.assertEqual((result["candidate"], result["reference"]), ("B", "A"))
        self.assertEqual(result["metrics"]["p99"], [41, 52, True])
        self.assertEqual(result["metrics"]["fps"], [30, 30, False])
        # A new isolated setting has no baseline yet. Keep the latest
        # matched pair visible without mixing it with the new profile.
        self.assertEqual(build.compare_replays([replay("C", 85, heapIndex=True)] + recent + old), result)
        self.assertFalse(build.compare_replays(recent[:2] + old)["metrics"]["p99"][2])
        self.assertIsNone(build.compare_replays(recent + mismatch))
        recent[0]["windows"][1][-1] = None
        self.assertFalse(build.compare_replays(recent + old)["metrics"]["p99"][2])

    def test_shader_history_and_verified_replay_metadata(self):
        self.log.write_text(self.report(5) + " INFO Chaser startup batch done=11 queued=12 total=13 hits=18 translated=4\n")
        sidecar = self.log.with_suffix(".json")
        sidecar.write_text(json.dumps(dict(binary="ABCDEF012345", replayProtocol=1, fpsCap=30)))
        run = build.parse(self.log)
        self.assertEqual(run["shaders"], dict(done=11, queued=12, total=13, hits=18, translated=4))
        self.assertEqual((run["protocol"], run["fpsCap"]), (1, 30))
        self.log.write_text(self.report(5) + " INFO Chaser startup batch done=5 queued=12\n")
        sidecar.write_text(json.dumps(dict(binary="ABCDEF012345", replayProtocol=True, fpsCap="30")))
        run = build.parse(self.log)
        self.assertFalse({"shaders", "protocol", "fpsCap"} & run.keys())

    def test_memory_timeline_preserves_gaps_and_resets_rates(self):
        self.log.write_text(self.report(5))
        self.log.with_suffix(".csv").write_text(
            "seconds,privateMiB,workingMiB,dedicatedGpuMiB,availableMiB,freeCommitMiB,processWrittenBytes,allDriveWrittenBytes,pagesOut\n"
            "5,120,110,80,9000,12000,0,500,40\n"
            "10,140,130,90,8000,11000,5242880,10486260,45\n"
            "15,141,131,,7500,10500,0,100,0\n"
            "35,150,144,99,7400,10200,1,200,30\n")
        rows = build.parse(self.log)["timeline"]
        self.assertEqual(rows[1], [10, 140, 130, 90, 8000, 11000, 1, 2, 1])
        self.assertIsNone(rows[2][3])
        for i in [0, 2, 3]:
            self.assertEqual(rows[i][6:], [None, None, None])

    def test_suspend_deadline_and_completed_callbacks(self):
        begin = (self.report(5) + " INFO title: suspending (window closed) routines=2 limit_ms=1000\n"
                 " INFO title: suspend callback finished id=1 elapsed_ms=8\n")
        self.log.write_text(begin + " INFO title: ending (did not finish suspending in time) elapsed_ms=1001\n")
        run = build.parse(self.log)
        self.assertEqual(run["end"], "Suspend timeout")
        self.assertEqual(run["suspend"], dict(routines=2, limitMs=1000, elapsedMs=1001, completed=1))
        self.log.write_text(begin + " INFO title: suspend callback finished id=2 elapsed_ms=100\n"
                            " INFO title: ending (suspended) elapsed_ms=109\n")
        run = build.parse(self.log)
        self.assertEqual((run["end"], run["suspend"]["completed"]), ("Ended", 2))
        self.assertFalse(run["diagnostics"])
        self.log.with_suffix(".json").write_text(json.dumps(dict(binary="ABCDEF012345", closeCheckSeconds=60)))
        self.assertTrue(build.parse(self.log)["diagnostics"])

    def test_constraint_stage_and_stability_runs(self):
        self.log.with_suffix(".json").write_text(json.dumps(dict(binary="ABCDEF012345", stabilitySeconds=1800)))
        self.log.write_text(self.report(5) +
            " INFO title: suspending (window closed) routines=2 constraints=1 limit_ms=1000\n"
            " INFO title: constrain callback finished id=2 elapsed_ms=120\n"
            " INFO title: suspend callback finished id=1 elapsed_ms=10\n"
            " INFO title: suspend callback finished id=3 elapsed_ms=11\n"
            " INFO title: ending (suspended) elapsed_ms=141\n")
        run = build.parse(self.log)
        self.assertEqual(run["suspend"], dict(constraints=1, constrained=1, routines=2,
                                               completed=2, limitMs=1000, elapsedMs=141))
        self.assertEqual(run["stabilitySeconds"], 1800)
        self.assertTrue(run["diagnostics"])

    def test_restart_review_requires_ordered_six_frame_groups_in_isolated_runs(self):
        self.log.write_text(self.report(5))
        markers = [5468, 5915, 6970, 7530, 8586, 9205]
        for duration, frames in [(515, markers), (0, markers), (515, markers[:-1]),
                                 (515, markers[::-1]), (515, [True, *markers[1:]]),
                                 (515, ["5400", *markers[1:]]), (515, [1] * 6),
                                 (515, list(range(54))), (515, None)]:
            self.log.with_suffix(".json").write_text(json.dumps(dict(
                binary="ABCDEF012345", stabilitySeconds=duration, restartFrames=frames)))
            run = build.parse(self.log)
            self.assertEqual(run.get("restartFrames"), markers if duration and frames == markers else None)

    def test_save_store_status_is_independent_of_suspend_timeout(self):
        begin = (self.report(5) + " INFO title: suspending (window closed) routines=2 limit_ms=1000\n"
                 " INFO title: ending (did not finish suspending in time) elapsed_ms=1000\n")
        for label, expected in (("idle", "Idle"), ("busy at exit", "Busy")):
            self.log.write_text(begin + f" INFO title: save store {label} wait_ms=14\n")
            run = build.parse(self.log)
            self.assertEqual(run["end"], "Suspend timeout")
            self.assertEqual((run["suspend"]["store"], run["suspend"]["storeMs"]), (expected, 14))
            self.assertFalse(run["diagnostics"])

    def test_interpolation_intervals_show_focus_loss_without_assuming_the_cause(self):
        self.log.write_text(self.report(5) +
            " INFO Chaser DLSS-G interval rendered=30 presented=30 elapsed_us=1000000\n"
            " INFO DLSS frame generation: window focus regained; DLSS-G re-enable scheduled\n"
            " INFO Chaser DLSS-G interval rendered=31 presented=48 elapsed_us=1030000\n"
            " INFO Chaser DLSS-G interval rendered=30 presented=60 elapsed_us=1000000\n"
            " INFO Chaser DLSS-G interval rendered=30 presented=60\n")
        r = build.parse(self.log)
        self.assertEqual(r["fgIntervals"], dict(single=1, partial=1, doubled=1))
        self.assertEqual(r["focusRearms"], 1)
        self.assertEqual(r["fg"][1:3], [91, 138])

    def test_native_dlaa_requires_ngx_confirmation(self):
        for size, mode, native in (("1280x720", 2, False), ("1920x1080", 2, False),
                                   ("1920x1080", 5, True)):
            self.log.write_text(self.report(5) +
                f' INFO DLSS: feature made render={size} output=1920x1080 perf_quality={mode} preset="M"\n')
            self.assertEqual(build.parse(self.log)["dlaa"], native)

    def test_streamline_diagnostics_separate_startup_notices_from_resets(self):
        self.log.write_text(self.report(5) +
            " WARN larp_gpu::streamline: [sanitizeResourceExtent] Invalid backbuffer resource extent\n"
            " WARN larp_gpu::streamline: [cloneResource] One or more tagged resources use an unsupported alignment\n"
            " WARN larp_gpu::streamline: [slGetData] slDLSSGGetState must be synchronized\n"
            " INFO larp_gpu::streamline: Streamline: slDLSSGGetState returned eWarnOutOfVRAM (39)\n"
            " WARN unrelated: Invalid backbuffer resource extent\n" +
            " WARN larp_gpu::streamline: [presentCommon] Frame rate over 100.00ms, reseting frame timer\n" * 2)
        self.assertEqual(build.parse(self.log)["streamline"], dict(extent=1, alignment=1, sync=1, vram=1, reset=2))

    def test_deferred_list_settings_and_trace_exclusion(self):
        self.log.write_text(self.report(5))
        meta = dict(binary="ABCDEF012345", earlyPriority=True, largestFirst=False)
        sidecar = self.log.with_suffix(".json")
        sidecar.write_text(json.dumps(meta))
        r = build.parse(self.log)
        self.assertTrue(r["earlyPriority"])
        self.assertFalse(r["largestFirst"] or r["diagnostics"])
        sidecar.write_text(json.dumps(dict(meta, largestFirst=True, thinTrace=True)))
        r = build.parse(self.log)
        self.assertTrue(r["largestFirst"] and r["thinTrace"] and r["diagnostics"])
        sidecar.unlink()
        for event in ("submission time on the calling thread", "lifetime of the last recording to finish in this batch"):
            self.log.write_text(self.report(5) + " INFO deferred lists: " + event + "\n")
            self.assertTrue(build.parse(self.log)["diagnostics"])

    def test_ramp_verification_distinguishes_fallback_from_mismatch(self):
        self.log.write_text(self.report(5) +
            " INFO Chaser ramp check cached=true matched=true\n"
            " INFO Chaser ramp check cached=false matched=false\n"
            " INFO Chaser ramp check cached=true matched=false\n")
        r = build.parse(self.log)
        self.assertTrue(r["diagnostics"])
        self.assertEqual(r["rampChecks"], [3, 1, 1])
        self.log.write_text(self.report(5) + " INFO Chaser ramp cache hits=64 retained=2048\n")
        r = build.parse(self.log)
        self.assertFalse(r["diagnostics"])
        self.assertEqual((r["rampCache"], r["rampHits"]), ("1", 64))

    def test_stack_sample_excludes_run_without_metadata_and_keeps_trigger_time(self):
        self.log.write_text(self.report(5) +
            "2026-12-13T00:02:05Z INFO Chaser sampling stalled update tick=4400 thread=50 elapsed_us=36004 at_ms=125517\n")
        r = build.parse(self.log)
        self.assertTrue(r["diagnostics"])
        self.assertEqual(r["updateSample"], dict(tick=4400, thread=50, elapsed_us=36004, at_ms=125517))

    def test_stage_trace_uses_frame_number_and_excludes_missing_markers(self):
        self.log.write_text(self.report(5) +
            "2026-12-12T08:00:10Z INFO DLSS: feature made render=1280x720\n"
            "2026-12-12T08:02:15.600Z INFO Chaser frame stages frame=91 tick=19 interval_us=72001 "
            "simulation_us=-1 to_flip_us=0 cpu_us=15625 poll_us=0 handoff_us=2500 list_us=15050 gap_us=30000 calls=12 lists=834\n"
            "2026-12-12T08:02:15.601Z INFO Chaser frame stages frame=92 tick=0 interval_us=42000 sleep_us=0 cpu_us=-1 poll_us=-1 lead_us=-1\n"
            "2026-12-12T08:02:15.601Z INFO Chaser slow frame frame=91 interval_us=72100 draws=9\n")
        r = build.parse(self.log)
        self.assertTrue(r["diagnostics"])
        frame = r["frameStages"][0]
        self.assertEqual((frame["frame"], frame["tick"], frame["at"]), (91, 19, 125.6))
        self.assertEqual((frame["interval"], frame["to_flip"], frame["list"]), (72, 0, 15.05))
        self.assertNotIn("simulation", frame)
        self.assertEqual((frame["cpu"], frame["poll"]), (15.62, 0))
        self.assertFalse({"sleep", "poll", "cpu"}.intersection(r["frameStages"][1]))
        self.assertEqual(r["stalls"][0][4]["frame stages"]["gap"], 30)
        self.log.with_suffix(".json").write_text(json.dumps(dict(binary="ABCDEF012345", stageTiming=True)))
        self.log.write_text(self.report(5))
        self.assertTrue(build.parse(self.log)["diagnostics"])

    def test_reflex_and_queue_modes_come_from_active_settings(self):
        on = " INFO Reflex: low latency mode on; the update thread sleeps before each game tick for as long as the driver says boost="
        self.log.write_text(self.report(5) + on + "false\n")
        self.assertEqual(build.parse(self.log)["reflex"], "On")
        self.log.write_text(self.report(5) + on + "true\n INFO submit ahead (LARP_SUBMIT_AHEAD=1): title queue calls run in order\n")
        run = build.parse(self.log)
        self.assertEqual(run["reflex"], "Boost")
        self.assertTrue(run["submitAhead"])
        self.log.write_text(self.report(5) + " INFO Reflex: low latency mode off\n")
        self.assertEqual(build.parse(self.log)["reflex"], "Off")
        self.log.write_text(self.report(5) + " INFO Reflex: not available: NVAPI\n")
        self.assertNotIn("reflex", build.parse(self.log))
        meta = dict(binary="ABCDEF012345", storageWorkers=4, reflexRequested="off")
        self.log.with_suffix(".json").write_text(json.dumps(meta))
        self.log.write_text(self.report(5))
        run = build.parse(self.log)
        self.assertEqual((run["storageWorkers"], run["reflex"]), (4, "Off requested"))
        self.log.write_text(self.report(5) + on + "false\n")
        self.assertEqual(build.parse(self.log)["reflex"], "On")

    def test_texture_sampling_and_jitter_require_log_evidence(self):
        self.log.write_text(self.report(5) +
            ' INFO LARP_MIP_BIAS: offset -0.500; offset now -0.500 (render/display n/a, upscaler off)\n'
            " INFO LARP_MIP_BIAS: 120 samplers; the title's own biases 0: 80; changed 40, unchanged by the sum 0\n"
            ' INFO DLSS: feature made render=1280x720 output=1920x1080 perf_quality=2 preset="K"\n'
            ' INFO DLSS: jitter negated (LARP_DLSS_JITTER=negate)\n')
        r = build.parse(self.log)
        self.assertEqual((r["mipBias"], r["mipSamplers"], r["preset"], r["negateJitter"]),
                         ("offset -0.500", [40, 120], "K", True))

    def test_visual_settings_and_only_local_frame_files(self):
        self.log.with_suffix(".json").write_text(json.dumps(dict(binary="ABCDEF012345", frameCapture=True)))
        self.log.write_text(self.report(5) +
            ' INFO Chaser: water target isolation enabled=true targets=6 target_bytes=5898240 pool_mib=323\n'
            ' INFO sharpening: AMD RCAS on DLSS scratch target made filter="AMD RCAS" space="linear HDR" strength=0.20000000298023224\n'
            ' INFO screen effects left out depth_of_field=false\n')
        folder = self.root / "captures/20261212-120001-999"
        folder.mkdir(parents=True)
        for name in ("frame-4096.png", "frame-32.png", "frame-bad.png", "frame-840.png"):
            (folder / name).touch()
        r = build.parse(self.log)
        self.assertTrue(r["diagnostics"])
        self.assertEqual(r["captures"], [840, 4096])
        self.assertEqual(r["water"], dict(enabled=True, targets=6, pool=323))
        self.assertEqual(r["sharpen"], ["RCAS", 0.2])
        self.assertFalse(r["dof"])
        self.log.with_suffix(".json").write_text(json.dumps(dict(binary="ABCDEF012345", frameCapture=True, screenshots=True)))
        manual = build.parse(self.log)
        self.assertTrue(manual["screenshots"] and manual["diagnostics"])
        self.assertEqual(manual["captures"], [32, 840, 4096])

    def test_local_4k_profile_needs_evaluated_quality_surface_rt_and_fg(self):
        config = dict(binary="ABCDEF012345", portwatch="Off", frameGeneration=0)
        lines = (self.report(5) +
            " INFO host ray tracing: LARP_RT=off, rays trace against an empty TLAS\n"
            " INFO swap chain: presenting to a window width=3840 height=2160 format=28\n"
            " INFO DLSS: feature made render=2560x1440 output=3840x2160 perf_quality=2\n"
            " INFO DLSS: first frame evaluated input=2560x1440 output=3840x2160 perf_quality=2\n")
        def check(text, **overrides):
            self.log.with_suffix(".json").write_text(json.dumps({**config, **overrides}))
            self.log.write_text(text)
            return build.parse(self.log)["localMatch"]
        self.assertTrue(check(lines))
        self.assertTrue(check(lines.replace("LARP_RT=off,", "on,"), portwatch="Hardware"))
        self.assertFalse(check(lines, portwatch="Hardware"))
        self.assertFalse(check(lines, frameGeneration=2))
        self.assertFalse(check(lines.replace("input=2560", "input=1920")))
        self.assertFalse(check(lines.replace("width=3840", "width=1920")))
        self.assertFalse(check(lines.replace("perf_quality=2", "perf_quality=1")))
        self.assertFalse(check(lines + " INFO Chaser DLSS-G interval rendered=30 presented=60 elapsed_us=1000000\n"))

    def test_zlib_reports_are_cumulative_and_can_arrive_out_of_order(self):
        self.log.write_text(self.report(5) +
            " INFO dstorage: decoded zlib working set mb=192\n"
            " INFO streamed memory: up to 64 MB of returned arena pages stay committed mb=64\n"
            " INFO dstorage: zlib reuse requests=2048 memory=122 hits=115 reused_mb=65 recycled=865 recycled_mb=54\n"
            " INFO dstorage: zlib reuse requests=1024 memory=72 hits=80 reused_mb=48\n"
            " INFO dstorage: zlib reuse requests=3072 memory=145\n")
        r = build.parse(self.log)
        self.assertEqual((r["inflateMiB"], r["arenaMiB"], r["inflateTotals"]), (192, 64, [2048, 115, 65]))
        self.assertEqual(r["buffersReused"], [865, 54])

    def test_streaming_target_uses_renderer_log(self):
        self.log.write_text(self.report(5))
        self.assertNotIn("streamTarget", build.parse(self.log))
        for mb, mode, override in [(2375, "auto for this card's memory", False), (1792, "--stream-budget", True)]:
            self.log.write_text(self.report(5) +
                f" INFO streamed memory: the native total pool stays 3977 MB; category target {mb} MB ({mode})\n")
            run = build.parse(self.log)
            self.assertEqual((run["streamTarget"], run["streamOverride"]), (mb, override))

    def test_gpu_budget_uses_paired_samples(self):
        self.log.write_text(self.report(5) +
            " INFO card memory summary card_mb=7200 budget_mb=7300\n"
            " INFO card memory summary card_mb=7150 budget_mb=6865\n"
            " INFO card memory summary card_mb=7200 budget_mb=0\n")
        self.assertEqual(build.parse(self.log)["minGpuMargin"], -285)

    def test_texture_compaction_is_cumulative_and_pressure_is_a_peak(self):
        self.log.write_text(self.report(5) +
            " INFO card memory summary kept_mb=63 moved_mb=3 no_room=1 level=1\n"
            " INFO card memory summary kept_mb=38 moved_mb=11 no_room=2 level=0\n"
            " INFO card memory summary kept_mb=72 moved_mb=12\n")
        self.assertEqual(build.parse(self.log)["compaction"], dict(kept_mb=63, moved_mb=11, no_room=2, level=1))

    def test_wait_kinds_keep_peak_per_frame_without_summing_workers(self):
        self.log.write_text(self.report(5) +
            ' INFO pipeline: stall on draw/dispatch ms=587 kind="graphics_depth" rts=6 frame=8 being_made=0\n'
            ' INFO pipeline: stall on draw/dispatch ms=552 kind="graphics_depth" rts=6 frame=9 being_made=0\n'
            ' INFO pipeline: stall on draw/dispatch ms=563 kind="quad_mask" rts=6 frame=9 being_made=0\n'
            ' INFO pipeline: stall on draw/dispatch ms=563 kind="quad_mask" rts=6 frame=9 being_made=0\n'
            "2026-12-12T08:00:10Z INFO Chaser slow frame frame=9 interval_us=1128891 draws=2151\n")
        r = build.parse(self.log)
        self.assertEqual(r["waits"], 4)
        self.assertEqual(r["waitKinds"], {"9": {"graphics_depth": 552, "quad_mask": 563}})

    def test_texture_block_and_upload_counts_follow_the_slowest_batch(self):
        self.log.write_text(self.report(5) +
            " INFO placed textures: size-segregated pools (top block 64 MiB)\n"
            " INFO Chaser mip stages frame=9 number=17 uploads=39 unique=1 resolve_us=283 record_us=46914\n"
            " INFO Chaser mip stages frame=9 number=18 uploads=887 unique=5 resolve_us=20000 record_us=10\n"
            "2026-12-12T08:00:10Z INFO Chaser slow frame frame=9 interval_us=102857 draws=13098\n")
        r = build.parse(self.log)
        self.assertEqual(r["textureBlock"], 64)
        self.assertEqual(r["mipBatches"]["9"], dict(number=17, uploads=39, unique=1))
        self.assertEqual(r["stalls"][0][4]["mip stages"]["record"], 46.91)

    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name)
        (self.root / "logs").mkdir()
        self.log = self.root / "logs/20261212-120001-999-chaser-Play.log"

    def report(self, seconds):
        return (f"2026-12-12T08:00:{seconds:02d}Z  INFO host: times between presents over 150 frames: "
                "ms median 33.3, 95th percentile 34.0, 99th 40.1, longest 72.3\n")

    def test_clock_jump_keeps_percentiles_and_discards_impossible_rate(self):
        self.log.write_text(''.join(self.report(s).replace("ms median", "shortest 32.4 ms, median")
                                    for s in (5, 9, 14, 30)))
        windows = build.parse(self.log)["windows"]
        self.assertEqual([w[-1] for w in windows], [None, None, 30, None])
        self.assertEqual(windows[1][1:6], [300, 33.3, 34, 40.1, 72.3])

    def test_memory_change_requires_disjoint_samples_and_ignores_single_spikes(self):
        rows = [(i, 16000, 6400) for i in range(0, 181, 5)]
        self.assertIsNone(build.memory_change(rows[:-1]))
        self.assertIsNone(build.memory_change(rows[-6:]))
        rows[-1] = (180, 18500, 6700)
        self.assertEqual(build.memory_change(rows), dict(start=120, end=180, private=0, gpu=0))
        rows.extend((i, 16000 if i < 630 else 16100, 6200) for i in range(600, 661, 5))
        self.assertEqual(build.memory_change(rows), dict(start=600, end=660, private=100, gpu=0))

    def test_storage_and_pressure_are_separate_from_process_writes(self):
        self.log.write_text(self.report(5) +
            " INFO Chaser decoded cache limits append_bytes=536870912 queue_bytes=33554432\n"
            " INFO dstorage store: append limit reached, keeping existing records\n")
        self.log.with_suffix(".csv").write_text(
            "seconds,freeCommitMiB,processWrittenMiB,availableMiB,processWrittenBytes\n"
            "5,13500,1,9201,1000000\n10,13504,1,8999,1250000\n15,,,0,\n")
        stats = self.log.with_name(self.log.stem + "-storage.json")
        stats.write_text(json.dumps({
            "start": {"utc": "2026-12-12T08:00:00Z", "data.bin": 7, "index.bin": 4,
                      "disk 0 C:": 123, "disk 1 D:": 999, "pagesOut": 450},
            "end": {"utc": "2026-12-12T08:00:10Z", "data.bin": 7, "index.bin": 5,
                    "disk 0 C:": 2000000, "disk 1 D:": 0, "pagesOut": 450}}))
        r = build.parse(self.log)
        self.assertEqual(r["cacheLimits"], [536870912, 33554432])
        self.assertTrue(r["cacheLimited"])
        self.assertEqual((r["ioBytes"], r["commitFree"], r["ramFree"]), (1250000, 13500, 0))
        self.assertEqual(r["storage"], {"seconds": 10, "data.bin": 0, "index.bin": 1,
                                        "disk 0 C:": 1999877, "pagesOut": 0})

    def test_exit_io_includes_shutdown_without_counting_csv_twice(self):
        self.log.write_text(self.report(5))
        self.log.with_suffix(".csv").write_text("seconds,processWrittenBytes\n5,200\n")
        for value, expected, final in [(333, 333, True), (200, 200, True), (100, 200, False),
                                        (None, 200, False), (True, 200, False)]:
            self.log.with_name(self.log.stem + "-storage.json").write_text(json.dumps({
                "start": {"utc": "2026-12-12T08:00:00Z"},
                "end": {"utc": "2026-12-12T08:00:10Z", "processWrittenBytes": value}}))
            r = build.parse(self.log)
            self.assertEqual((r["ioBytes"], r.get("ioFinal", False)), (expected, final))

    def test_drive_burst_uses_consecutive_counter_deltas(self):
        self.log.write_text(self.report(5))
        self.log.with_suffix(".csv").write_text(
            "seconds,allDriveWrittenBytes,processWrittenBytes,pagesOut\n"
            "5,75,10,6\n10,80,11,7\n15,200,13,7\n20,900,,8\n25,2000,22,10\n"
            "30,40,23,11\n35,50,24,12\n55,3000,25,14\n60,5000,0,14\n")
        self.assertEqual(build.parse(self.log)["driveBurst"],
                         dict(start=10, end=15, bytes=120, process=2, pages=0))

    def test_memory_stop_only_displays_known_reasons(self):
        self.log.write_text(self.report(5))
        for value in ("Low available RAM", "Time limit", "Close check", "<invalid>"):
            self.log.with_name(self.log.stem + "-storage.json").write_text(json.dumps({
                "start": {"utc": "2026-12-12T08:00:00Z"},
                "end": {"utc": "2026-12-12T08:00:10Z", "memoryStop": value}}))
            self.assertEqual(build.parse(self.log)["storage"].get("memoryStop"),
                             None if value == "<invalid>" else value)

    def test_guard_minimum_includes_polls_between_csv_samples(self):
        self.log.write_text(self.report(5))
        self.log.with_suffix(".csv").write_text(
            "seconds,privateMiB,workingMiB,availableMiB,freeCommitMiB\n"
            "50,17800,12800,5800,12450\n55,17900,12000,5700,12300\n")
        r = build.parse(self.log)
        self.assertEqual((r["workingPeak"], r["ram"], r["ramFree"]), (12800, 17900, 5700))
        self.log.with_name(self.log.stem + "-storage.json").write_text(json.dumps({
            "start": {"utc": "2026-12-12T08:00:00Z"},
            "end": {"utc": "2026-12-12T08:01:00Z", "memoryStop": "Low available RAM",
                    "launchRamMiB": 19321, "minRamMiB": 5092, "minCommitMiB": 12001}}))
        r = build.parse(self.log)
        self.assertEqual(r["storage"]["launchRamMiB"], 19321)
        self.assertEqual((r["ramFree"], r["commitFree"]), (5092, 12001))

    def test_old_memory_samples_and_partial_storage_files(self):
        self.log.write_text(self.report(5))
        self.log.with_suffix(".csv").write_text("seconds,processWrittenMiB\n5,2\n")
        for s in ("{", "null", '{"start": {}, "end": {}}'):
            self.log.with_name(self.log.stem + "-storage.json").write_text(s)
            r = build.parse(self.log)
            self.assertEqual(r["storage"], {})
            self.assertNotIn("ioBytes", r)
            self.assertEqual(r["writes"], 2)

    def test_bind_timings_and_entry_are_attributed_without_summing_workers(self):
        self.log.with_suffix(".json").write_text(json.dumps(dict(binary="ABCDEF012345", pieceSkip=True,
                                                               primeBinds=True, bindTiming=True)))
        self.log.write_text(self.report(5) +
            " INFO Chaser startup binds bound=30 longest_us=50 elapsed_us=700\n"
            "2026-12-12T08:00:06Z INFO DLSS: feature made render=1280x720\n"
            " INFO Chaser slow pipeline bind frame=9 us=4700 compute=true\n"
            " INFO Chaser slow pipeline bind frame=9 us=3500 compute=false\n"
            " INFO Chaser command list stages frame=9 local_translation_us=3000 worker_wait_us=90000\n"
            " INFO Chaser command list stages frame=9 local_translation_us=0 worker_wait_us=45000\n"
            "2026-12-12T08:00:06.105Z INFO Chaser slow frame frame=9 interval_us=201000 draws=8\n"
            "2026-12-12T08:00:10Z INFO Chaser slow frame frame=10 interval_us=400000 draws=8\n")
        r = build.parse(self.log)
        self.assertTrue(r["diagnostics"] and r["pieceSkip"] and r["primeBinds"])
        self.assertEqual(r["binds"]["bound"], 30)
        self.assertEqual(r["maxBind"], 4.7)
        self.assertEqual(r["entryFrame"], 201)
        self.assertEqual(r["entryWorker"], 45)
        self.assertEqual(r["stalls"][1][4]["command list stages"]["worker_wait"], 90)
        self.assertEqual(r["stalls"][1][4]["Longest pipeline bind"]["SetPipelineState"], 4.7)
        self.log.with_suffix(".json").write_text("{")
        self.log.write_text(self.report(5) +
            "2026-12-12T08:00:06Z INFO DLSS: feature made render=1280x720\n"
            "2026-12-12T08:00:10Z INFO Chaser slow frame frame=10 interval_us=400000 draws=8\n")
        r = build.parse(self.log)
        self.assertNotIn("entryFrame", r)
        self.assertNotIn("binary", r)

    def test_buffer_pass_keeps_exact_frame_and_longest_pass(self):
        self.log.with_suffix(".json").write_text(json.dumps(dict(binary="ABCDEF012345", heapIndex=True)))
        self.log.write_text(self.report(5) +
            " INFO Chaser buffer view stages frame=8 slots=92 select_us=440 visit_us=94500 publish_us=700\n"
            " INFO Chaser buffer view stages frame=9 slots=46532 overlapped=true select_us=731 visit_us=51320 publish_us=812\n"
            " INFO Chaser buffer view stages frame=9 slots=932 overlapped=false select_us=921 visit_us=8700 publish_us=655\n"
            "2026-12-12T08:00:10Z INFO Chaser slow frame frame=9 interval_us=72900 draws=8\n")
        r = build.parse(self.log)
        self.assertTrue(r["heapIndex"])
        self.assertEqual(r["bufferBatches"], {"9": dict(slots=46532, overlapped=True)})
        self.assertEqual(r["stalls"][0][4]["buffer view stages"], dict(select=0.73, visit=51.32, publish=0.81))

    def test_slow_list_operations_preserve_overlap_and_filter_unrelated_events(self):
        def event(at, name="DISPATCH", worker="larp-list-3", frame=9):
            return (f'2026-12-12T08:00:{at}Z INFO Chaser slow list operation frame={frame} '
                    f'op=23 name="{name}" us=60000 worker="{worker}"\n')
        self.log.write_text(self.report(5) + event("09.700") + event("09.960", "EXECUTE_INDIRECT")
                            + event("09.977", worker="title") + event("09.988", frame=8)
                            + event("09.990", name="<img>") + event("09.995", worker="other")
                            + event("10.160") + event("bad") +
                            "2026-12-12T08:00:10Z INFO Chaser slow frame frame=9 interval_us=115000 draws=8\n")
        r = build.parse(self.log)
        self.assertTrue(r["diagnostics"])
        self.assertEqual(r["listOps"], {"9": [[-40, 60, "EXECUTE_INDIRECT", "larp-list-3"],
                                              [-23, 60, "DISPATCH", "title"]]})

    def test_parallel_driver_calls_keep_individual_maxima(self):
        self.log.with_suffix(".json").write_text(json.dumps(dict(binary="ABCDEF012345", depthPaging="twins")))
        self.log.write_text(self.report(5) +
            " INFO Chaser slow list reset frame=5 us=110000 kind=0\n"
            " INFO Chaser slow list reset frame=5 us=100000 kind=0\n"
            " INFO Chaser depth twin frame=5 us=740 paged=true width=512 height=512 format=39\n"
            " INFO Chaser slow texture creation frame=6 us=20000\n"
            " INFO Chaser slow frame frame=5 interval_us=201000 draws=8\n")
        result = build.parse(self.log)
        self.assertTrue(result["diagnostics"])
        self.assertEqual(result["depthPaging"], "twins")
        self.assertEqual(result["driverCalls"]["Texture creation"], 20)
        self.assertEqual(result["stalls"][0][4]["Longest driver calls"],
                         {"Command list reset": 110, "Depth companion": 0.74})

    def test_render_capture_is_excluded_from_default_comparison(self):
        self.log.with_suffix(".json").write_text(json.dumps(dict(binary="ABCDEF012345", frameCapture=True)))
        self.log.write_text(self.report(5))
        self.assertTrue(build.parse(self.log)["diagnostics"])

    def test_observer_remains_diagnostic_and_keeps_unknown_leads_missing(self):
        key = '8' * 32
        self.log.write_text(self.report(5) +
            ' INFO Chaser observer warmup runs=1 demanded=2 ready=1\n'
            ' INFO Chaser observer retry recovery=3 samples=75 lost=0 extra=8 picks=1 timely=0\n'
            f' INFO Chaser observer retry-pick key={key} pick=12\n'
            ' INFO Chaser observer shadow method="markov" next_correct=1 timely_est=0\n'
            ' INFO Chaser observer shadow method="frequency" next_correct=0 miss=1\n'
            f' INFO Chaser observer timeline us key={key} available=5 demand=1005 markov=1005 frequency=-1\n'
            ' INFO Chaser observer timeline us available=1 demand=-1 markov=88 frequency=1\n'
            ' INFO Chaser observer resources frames=75 lost=0 hook_us=300\n')
        result = build.parse(self.log)
        self.assertTrue(result["diagnostics"])
        obs = result["observer"]
        self.assertEqual(obs["leadMs"], dict(available=1, markov=0))
        self.assertEqual(obs["markov"]["next_correct"], 1)
        self.assertEqual(obs["frequency"]["miss"], 1)
        self.assertEqual(obs["resources"]["hook_us"], 300)
        self.assertEqual(obs["retry"], [dict(recovery=3, samples=75, lost=0, extra=8, picks=1, timely=0)])
        self.assertNotIn(key, json.dumps(result))
        self.log.write_text(self.report(5))
        self.log.with_suffix(".json").write_text(json.dumps(dict(binary="ABCDEF012345", observer=True)))
        self.assertTrue(build.parse(self.log)["diagnostics"])

    def test_observer_correlates_slow_frame_hook_time_including_zero(self):
        body = self.report(5) + (
            " INFO Chaser observer resources frames=4 lost=0 intervals=3 over_50us=1 peak_ns=56000 peak_frame=1\n"
            " INFO Chaser slow frame frame=2 interval_us=80000 draws=8 observer_ns=0\n"
            " INFO Chaser slow frame frame=3 interval_us=90000 draws=9\n")
        self.log.write_text(body)
        obs = build.parse(self.log)["observer"]
        self.assertEqual(obs["slowPeak"], dict(frame=2, ns=0, ms=80))
        self.assertEqual(obs["resources"]["peak_ns"], 56000)
        self.log.write_text(body + " INFO Chaser slow frame frame=4 interval_us=66720 draws=12 observer_ns=45009\n")
        obs = build.parse(self.log)["observer"]
        self.assertEqual(obs["slowPeak"], dict(frame=4, ns=45009, ms=66.72))

    def test_blocking_hints_do_not_credit_warm_races_or_multiply_waiters(self):
        body = self.report(5)
        def timeline(hint, spare, wait=8, ready="false", finish=25):
            return (f" INFO Chaser observer timeline us start=15 finish={finish} demand=20 "
                    f"ready={ready} wait={wait} frame=12 markov=-1 frequency=-1 hint={hint} "
                    f"deferred=false hint_spare={spare}\n")
        self.log.write_text(body + timeline(1, "true", ready="true") + timeline(2, "true", wait=0) +
            timeline(1, "true", wait=-1) + timeline(-1, "false") + timeline(1, "false") +
            timeline(18, "true") + timeline(10, "true") + timeline(4, "true", finish=-1) +
            timeline(1, "true").replace(" hint_spare=true", ""))
        hints = build.parse(self.log)["observer"]["blocking"]
        self.assertEqual(hints, dict(absent=1, blocked=1, short=1, fit=1, unknown=2))

    def test_observer_separates_graphics_and_mask_plan_from_live_policies(self):
        self.log.write_text(self.report(5) +
            ' INFO Chaser observer plan kind="graphics" candidates=7 proposed=5 unused=4 ready=0 timely_est=1\n'
            ' INFO Chaser observer plan kind="mask" candidates=8 proposed=6 unused=6 ready=2 timely_est=0\n'
            ' INFO Chaser observer planned use kind="mask" forecast=-1 demand=774 wait=-1\n'
            ' INFO Chaser observer shadow method="markov" next_correct=5 proposed=3\n')
        obs = build.parse(self.log)["observer"]
        self.assertEqual(obs["graphics"]["timely_est"], 1)
        self.assertEqual(obs["mask"]["unused"], 6)
        self.assertNotIn("demand", obs["mask"])
        self.assertEqual(obs["markov"]["proposed"], 3)

    def test_pair_trace_reports_only_actual_use_and_relative_times(self):
        self.log.write_text(self.report(5) +
            ' INFO Chaser pair trace enabled limit=65536\n'
            ' INFO Chaser pair trace saved events=32 lost=0 bytes=200\n'
            ' INFO Chaser observer planned use kind="graphics" frame=8 finish=123 demand=250 wait=-1 ready=true\n'
            ' INFO Chaser observer planned use kind="mask" frame=8 finish=300 demand=260 wait=40 ready=false\n')
        p = build.parse(self.log)["observer"]["pairs"]
        self.assertEqual(p["events"], 32)
        self.assertEqual(p["uses"][0], dict(kind="graphics", frame=8, ready=True, leadUs=127, waitUs=0))
        self.assertIsNone(p["uses"][1]["leadUs"])
        self.assertEqual(p["uses"][1]["waitUs"], 40)

    def test_observer_preserves_recording_hints_and_pressure_checked_horizons(self):
        lines = (self.report(5) +
                 ' INFO Chaser observer warmup demanded=2 ready=2 blocked=3 busy=1 memory=2 card=0\n'
                 ' INFO Chaser observer hints matched=0 median_us=-1 fits=0 spare_fits=0 unused=4 '
                 'unseen=1 unseen_hints=0 negatives=5 deferred=4 later_used=1\n'
                 ' INFO Chaser observer horizon method="next" proposed=1 near=1 fits=0\n'
                 ' INFO Chaser observer horizon method="ahead" proposed=1 near=1 fits=1\n'
                 ' INFO Chaser observer horizon method="window" proposed=2 near=1 fits=1\n')
        self.log.write_text(lines)
        obs = build.parse(self.log)["observer"]
        self.assertNotIn("median_us", obs["hints"])
        self.assertEqual(obs["hints"]["later_used"], 1)
        self.assertEqual(obs["warmup"]["memory"], 2)
        self.assertEqual(obs["next"]["fits"], 0)
        self.assertEqual(obs["ahead"], dict(proposed=1, near=1, fits=1))
        self.assertEqual(obs["window"], dict(proposed=2, near=1, fits=1))
        self.log.write_text(lines.replace("median_us=-1", "median_us=0"))
        self.assertEqual(build.parse(self.log)["observer"]["hints"]["median_us"], 0)

    def test_observer_counts_repeat_waste_without_publishing_keys(self):
        key = "a" * 32
        trace = (self.report(5) +
                 f" INFO Chaser observer timeline us key={key} demand=-1 ready=false markov=7 frequency=9\n"
                 " INFO Chaser observer resources frames=1 lost=0\n")
        self.log.with_name("20261212-120000-999-chaser-Play.log").write_text(trace)
        self.log.write_text(trace)
        build.build(self.root)
        bundle = (self.root / "lab/runs.js").read_text(encoding="utf8")
        self.assertNotIn(key, bundle)
        runs = json.loads(bundle.removeprefix("receive(").removesuffix(");"))["runs"]
        self.assertEqual([r["observer"]["repeatUnused"] for r in runs], [1, 0])

    def test_observer_lookahead_uses_training_gaps_and_scores_held_out_costs(self):
        path = self.root / "sample.txt"
        def row(k, gap, cost):
            return f"{k:032x} {gap} -1 {cost}\n"
        train = "run\n" + row(1, 0, 0) + row(2, 1, 1) + row(3, 33332, 1)
        path.write_text(train)
        self.assertIsNone(build.observer_horizons(path))
        test = "run\n" + row(1, 0, 0) + row(2, 10, 11) + row(3, 40000, 2000)
        path.write_text(train + test)
        result = build.observer_horizons(path)
        self.assertEqual(result["next"], dict(proposed=1, near=1, fits=0))
        self.assertEqual(result["ahead"], dict(proposed=1, near=1, fits=1))
        self.assertEqual(result["window"], dict(proposed=1, near=1, fits=1))
        path.write_text(train + test + row(1, 11, 0))
        self.assertIsNone(build.observer_horizons(path))
        path.write_text(train + "run\nmalformed\n")
        self.assertIsNone(build.observer_horizons(path))

    def test_observer_window_excludes_long_gaps_and_keeps_last_unused_guess(self):
        path = self.root / "sample.txt"
        def run(items):
            return "run\n" + "".join(f"{key:032x} {gap} -1 1\n" for key, gap in items)
        train = run([(1, 0), (2, 33333), (3, 5), (4, 1000001), (5, 33333)])
        path.write_text(train + run([(2, 0), (1, 1), (3, 40000), (4, 2)]))
        scores = build.observer_horizons(path)
        self.assertEqual(scores["window"], dict(proposed=2, near=1, fits=1))
        # A long gap alone cannot justify a prediction for the short window.
        path.write_text(train + run([(3, 0), (4, 15)]))
        scores = build.observer_horizons(path)
        self.assertEqual(scores["window"], dict(proposed=1, near=0, fits=0))
        self.assertEqual(scores["ahead"], dict(proposed=1, near=1, fits=1))

    def test_observer_half_second_lead_excludes_late_and_distant_guesses(self):
        path = self.root / "sample.txt"
        def run(items):
            return "run\n" + "".join(f"{key:032x} {gap} -1 -1\n" for key, gap in items)
        train = run([(1, 0), (2, 33333), (3, 216667)])
        for lead, expected in [(499999, 0), (500000, 1), (1000000, 1), (1000001, 0)]:
            path.write_text(train + run([(1, 0), (2, 10), (3, lead - 10)]))
            scores = build.observer_horizons(path)
            self.assertEqual(scores["longLead"], dict(window=0, early=expected))
            # Unknown compile costs still allow a lead measurement, never a fit.
            self.assertEqual(scores["early"]["fits"], 0)
            self.assertEqual(scores["early"]["proposed"], 1)

    def test_priority_readiness(self):
        row = (" INFO Chaser startup priorities predictive=true important=12 ready=11 "
               "priority_ms=0 predicted=0 predicted_ready=0 limited=true\n")
        self.log.write_text(row + " INFO Chaser startup finished ms=10003\n" + self.report(5))
        result = build.parse(self.log)
        self.assertEqual(result["priority"], dict(ready=11, important=12, priority_ms=0,
                                                  predicted_ready=0, predicted=0, limited=True))
        self.assertEqual(result["warm"], 10003)
        self.log.write_text(row.replace("predictive=true", "predictive=false") + self.report(5))
        self.assertNotIn("priority", build.parse(self.log))

    def test_command_list_breakdown_stays_with_its_frame(self):
        self.log.write_text(self.report(5) +
            " INFO Chaser command list stages frame=9 incomplete=4 local_translation_us=10500 worker_wait_us=20100\n"
            " INFO Chaser command list stages frame=8 incomplete=5 local_translation_us=90000 worker_wait_us=0\n"
            " INFO Chaser slow frame frame=9 interval_us=60000 draws=8\n")
        group = build.parse(self.log)["stalls"][0][4]["command list stages"]
        self.assertEqual(group, {"local_translation": 10.5, "worker_wait": 20.1})

    def test_replay_needs_complete_windows_relative_to_first_dlss(self):
        from datetime import datetime, timedelta, timezone
        start = datetime(2026, 12, 12, 8, tzinfo=timezone.utc)
        text = self.report(5) + "2026-12-12T08:00:10Z INFO DLSS: feature made render=1280x720\n"
        for seconds in range(10, 211, 5):
            stamp = (start + timedelta(seconds=seconds)).isoformat()
            text += stamp + "  INFO " + self.report(0).split("  INFO ")[1]
            if seconds in (65, 75):
                text += f"{stamp} INFO Chaser slow frame frame={seconds} interval_us=90000\n"
            if seconds == 155:
                self.log.write_text(text)
                self.assertNotIn("replay", build.parse(self.log))
        self.log.write_text(text)
        self.assertEqual(build.parse(self.log)["replay"], dict(start=12, end=41, frames=[75]))
        self.assertNotIn("replayHitches", build.parse(self.log))
        self.log.with_suffix(".json").write_text(json.dumps(dict(binary="ABCDEF012345", hitchMs=45, keptMipsMiB=64)))
        for seconds, dt in [(65, 70), (66, 46), (155, 60), (210, 47), (211, 80)]:
            stamp = (start + timedelta(seconds=seconds)).isoformat()
            text += f"{stamp} WARN host: hitch: frame interval exceeded threshold dt_ms={dt}.0 prep_ms=10.0\n"
        self.log.write_text(text)
        run = build.parse(self.log)
        self.assertEqual(run["keptMipsMiB"], 64)
        self.assertEqual(run["replayHitches"]["count"], 3)
        self.assertEqual(run["replayHitches"]["overBudgetMs"], 53)
        self.assertEqual(run["replayHitches"]["worst"][0], [145, dict(dt=60, prep=10)])
        self.assertEqual(run["replayHitches"]["transition"], 0)
        for offset in (116.9, 117, 125.6, 128, 128.1):
            stamp = (start + timedelta(seconds=10 + offset)).isoformat()
            text += f"{stamp} WARN host: hitch: frame interval exceeded threshold dt_ms=48.0 prep_ms=7.0\n"
        self.log.write_text(text)
        self.assertEqual(build.parse(self.log)["replayHitches"]["transition"], 3)

    def test_metrics_and_stage_association(self):
        self.log.write_text(
            self.report(5) + self.report(10) +
            " INFO Chaser slow frame frame=123 interval_us=72300 draws=9 gpu_wait_us=1250\n"
            " INFO Chaser submission stages frame=123 number=2 textures_us=51000\n"
            " INFO Chaser submission stages frame=123 number=3 textures_us=8000\n"
            " INFO Chaser texture stages frame=122 mips_us=99999\n"
            " INFO Chaser DLSS-G interval rendered=60 presented=120 elapsed_us=2000000\n"
            " WARN test\n ERROR test\n INFO title: ending\n")
        self.log.with_suffix(".csv").write_text(
            "privateMiB,dedicatedGpuMiB,processWrittenMiB\n100,200,2\n120,190,4\n")
        r = build.parse(self.log)
        self.assertEqual(r["windows"][-1], [5, 300, 33.3, 34, 40.1, 72.3, 30])
        self.assertEqual(r["fg"], [60, 60, 120, 2])
        self.assertEqual(r["stalls"], [[123, 72.3, 9, {"gpu_wait": 1.25},
                                        {"submission stages": {"textures": 51}}]])
        self.assertEqual([r[k] for k in ("gpu", "ram", "writes", "warnings", "errors", "end")],
                         [200, 120, 4, 1, 1, "Ended"])
        self.assertEqual(r["gpuTrend"], [200, 190])

    def test_hitch_counters_require_matching_present(self):
        warning = ("2026-12-12T08:00:06.100Z WARN host: hitch: frame interval exceeded threshold "
                   "dt_ms=185.0 thin_wait_ms=181.3 gpu_wait_ms=0.1 draws=12\n")
        for end, draws, matched in [("101", 12, True), ("101", 13, False), ("160", 12, False)]:
            self.log.write_text(' INFO chaser build build="VODKA-BUILD-ID:chaser-b419376;"\n' +
                                self.report(5) + warning + f"2026-12-12T08:00:06.{end}Z INFO host: "
                                f"Chaser slow frame frame=191 interval_us=185100 draws={draws}\n")
            run = build.parse(self.log)
            self.assertEqual(run["revision"], "b419376")
            self.assertEqual(run["stalls"][0][4], {"upstream counters": {"thin_wait": 181.3}} if matched else {})

    def test_trace_uses_whole_overlapping_intervals(self):
        self.log.write_text(self.report(5) +
                            "2026-12-12T08:00:06.070Z INFO Chaser slow frame frame=191 interval_us=90000\n")
        trace = self.log.with_name(self.log.stem + "-trace-1.csv")
        trace.write_text("utc,elapsedMs,cpuMs,gpu3Dms,ioReadBytes,ioWriteBytes,systemPagesIn\n"
                         "2026-12-12T08:00:05.900Z,100,900,90,1024,0,9\n"
                         "2026-12-12T08:00:06.000Z,100,20,10,1024,0,1\n"
                         "2026-12-12T08:00:06.100Z,100,90,40,2048,12,0\n"
                         "2026-12-12T08:00:06.200Z,100,110,60,4096,23,2\n"
                         "incomplete\n")
        stall = build.parse(self.log)["stalls"][0]
        self.assertEqual(stall[5], [200, 110, 50, 3072, 12, 1])
        self.assertEqual([s[0] for s in stall[6]], [-70, 30])

    def test_portable_report_and_development_report_keep_distinct_log_names(self):
        self.log.write_text(self.report(5))
        for variant in ("portable", "other", "portable-debug"):
            self.log.with_name(f"20261212-120002-999-chaser-{variant}-Play.log").write_text(self.report(5))
        build.build(self.root)
        bundle = (self.root / "lab/runs.js").read_text(encoding="utf8")
        runs = json.loads(bundle.removeprefix("receive(").removesuffix(");"))["runs"]
        self.assertEqual([(r["id"], r.get("portable", False)) for r in runs],
                         [("20261212-120002-999", True), ("20261212-120001-999", False)])

    def test_publish_only_timed_chaser_sessions(self):
        self.log.write_text(self.report(5) + " INFO Chaser slow frame frame=7\n")
        for name in ("20261212-120002-999-vodka-Play.log", "unknown-chaser-Play.log"):
            self.log.with_name(name).write_text(self.report(5))
        self.log.with_name("20261212-120001-123-chaser-Play.log").write_text(" INFO startup\n")
        build.build(self.root)
        bundle = (self.root / "lab/runs.js").read_text(encoding="utf8")
        runs = json.loads(bundle.removeprefix("receive(").removesuffix(");"))["runs"]
        self.assertEqual([r["id"] for r in runs], ["20261212-120001-999"])
        self.assertIsNone(runs[0]["windows"][0][-1])
        self.assertFalse(runs[0]["stalls"])
        page = (self.root / "lab/Chaser-Lab.html").read_text(encoding="utf8")
        self.assertEqual((self.root / "lab/index.html").read_text(encoding="utf8"), page)
        for marker in ("LOGO", "COAST", "STYLE", "APP", "RUNS"):
            self.assertNotIn("{{" + marker + "}}", page)
        self.assertIn("<script>" + bundle + "</script>", page)
        self.assertNotIn('src="runs.js"', page)

    def test_lighting_slider_requires_both_local_images(self):
        pair = self.root / "captures" / "compare-rt"
        pair.mkdir(parents=True)
        for name, ready in (("on.png", False), ("off.png", True)):
            (pair / name).touch()
            build.build(self.root)
            bundle = (self.root / "lab/runs.js").read_text(encoding="utf8")
            self.assertEqual(json.loads(bundle.removeprefix("receive(").removesuffix(");"))["rtShots"], ready)

    def test_project_entry_is_not_a_template(self):
        entry = (build.HERE / "index.html").read_text(encoding="utf8")
        self.assertNotIn("{{", entry)
        self.assertIn("chaser.ps1 Lab", entry)
        self.assertIn('src="local.js"', entry)


if __name__ == "__main__":
    unittest.main()
