"""Regression checks for scheduler exclusions and thread attribution."""
import unittest
from pathlib import Path
from tempfile import TemporaryDirectory
import numpy as np
from CompareFramework import affinity_mask, measure, phase_metrics, running_irqs, volley_metrics, update_metrics
from MeasureAllocations import scope_at
from MeasureTrace import SpanIndex
from MeasureReview import exclusive, interval_indices
from CompareScheduling import classify


def matrix():
    return [dict(phase=i//60,interval_us=16000,build_cpu_us=0,host_cpu_us=0,
                 outside_pct=5,other_cpu_pct=5) for i in range(360)]


class ReviewTest(unittest.TestCase):
    def test_blocked_ranges_are_subtracted_in_innermost_scope(self):
        spans = [dict(start=10, end=90, part="Scan"), dict(start=20, end=40, part="Ray"),
                 dict(start=24, end=29, part="Index"), dict(start=40, end=50, part="Ray")]
        net = exclusive(spans, SpanIndex([(17, 25), (28, 44)]))
        self.assertEqual(net, {"Scan": 47, "Index": 3, "Ray": 6})
        with self.assertRaises(ValueError):
            exclusive(spans+[dict(start=45, end=51, part="Index")], SpanIndex([]))

    def test_profile_boundaries(self):
        intervals = [dict(start=3, end=7), dict(start=7, end=9)]
        at = interval_indices(intervals)
        self.assertEqual([at(t) for t in (2,3,7,9)], [None, *intervals, None])
        with self.assertRaises(ValueError):
            interval_indices(intervals[::-1])


class VolleyTest(unittest.TestCase):
    def setUp(self):
        self.v = [dict(step=1, gun=0, start=10, made=20, loaded=30, fired=55, end=60)]
        self.step = [dict(shots=1, qpc=5, plugin_qpc=65, shot=10, duration=100)]
        self.p = [dict(step=1, kind="shot", start=40, end=50)]

    def test_net_excludes_nested_callback_and_its_wait_once(self):
        r = volley_metrics(self.v, self.step, 1, [(15, 22), (38, 44)], self.p)
        self.assertEqual([r[k][0] for k in ("make_net", "load_net", "use", "use_net", "remove_net")],
                         [5, 8, 15, 13, 5])

    def test_native_keeps_entire_use(self):
        r = volley_metrics(self.v, [dict(self.step[0], shot=0, plugin_qpc=0)], 1, [], [])
        self.assertEqual(r["use_net"][0], 25)

    def test_disjoint_update_parts(self):
        s = [dict(self.step[0], plugin=5, map=10, actors=8)]
        a = dict(step=1, kind="map", start=70, end=80)
        b = dict(step=1, kind="actors", start=80, end=88)
        net = update_metrics([a, b], s, 1, [(78, 81)])
        self.assertEqual([net["map_net"][0], net["actors_net"][0]], [8, 7])
        for parts in ([a], [a, dict(b, start=79, end=87)], [dict(a, start=69, end=79), b]):
            with self.assertRaises(ValueError):
                update_metrics(parts, s, 1, [])

    def test_reject_wrong_slot_and_ranges(self):
        for bad in (dict(gun=1), dict(start=4), dict(end=66), dict(fired=47), dict(loaded=19)):
            with self.assertRaises(ValueError):
                volley_metrics([dict(self.v[0], **bad)], self.step, 1, [], self.p)
        with self.assertRaises(ValueError):
            volley_metrics(self.v, self.step, 1, [], [])


class AllocationTest(unittest.TestCase):
    def test_snapshot_scopes(self):
        windows = {(1, "plugin"): SpanIndex([(0, 40)]), (1, "snapshot"): SpanIndex([(5, 9)]),
                   (1, "burst"): SpanIndex([(6, 7), (9, 11)]), (2, "expand"): SpanIndex([(0, 25)]),
                   (2, "template"): SpanIndex([(2, 15)]), (2, "display"): SpanIndex([(3, 5)])}
        self.assertEqual([scope_at(windows, 1, 1, i) for i in (5, 6, 7, 9, 11)],
                         ["snapshot", "burst", "snapshot", "burst", "plugin"])
        self.assertEqual([scope_at(windows, 1, 2, i) for i in (1, 2, 4, 5, 15)],
                         ["expand", "template", "display", "template", "expand"])

    def test_nested_scopes(self):
        windows = {(1, "update"): SpanIndex([(1, 15)]), (1, "plugin"): SpanIndex([(3, 7)]),
                   (1, "draw"): SpanIndex([(15, 20)]), (2, "receive"): SpanIndex([(4, 11)]),
                   (2, "expand"): SpanIndex([(5, 6)])}
        for tid, expected in ((1, ["plugin", "plugin", "plugin", "update", "draw", "between"]),
                              (2, ["receive", "expand", "receive", "receive", "other", "other"])):
            actual = [scope_at(windows, 1, tid, t) for t in (4, 5, 6, 7, 15, 20)]
            self.assertEqual(actual, expected)
        self.assertEqual(scope_at(windows, 1, 3, 5), "other")


class PhaseTest(unittest.TestCase):
    steps = [dict(qpc=100, duration=100, plugin_qpc=120, plugin=70, shot=10, shots=1, sight=40, scans=2)]
    phases = [dict(step=1, kind="shot", start=105, end=115),
              dict(step=1, kind="both", start=120, end=140),
              dict(step=1, kind="review", start=150, end=170)]

    def test_interrupt_union_excludes_off_and_gc(self):
        activity = np.array([(115, 10, 15, 1), (110, 4, 15, 2), (119, 10, 14, 1),
                             (140, 20, 15, 0), (155, 30, 15, 1), (175, 12, 15, 2)],
                            dtype=[("end", "<i8"), ("ticks", "<i4"), ("cpu", "<u2"), ("kind", "<u2")])
        irqs = running_irqs(activity, 15, [(106, 111), (130, 155)], [(109, 112), (131, 137)], 100, 170)
        self.assertEqual(irqs, [(105, 106), (112, 115), (125, 130), (163, 170)])
        joined = phase_metrics(self.phases, self.steps, 2, [(106, 111), (130, 155)],
                             [], [], [(109, 112), (131, 137)], irqs)
        self.assertEqual(joined["shot_irq"][0], 2)
        self.assertEqual(joined["sight_irq"][0], 6)

    def test_gc_and_ready_intersections(self):
        result = phase_metrics(self.phases, self.steps, 2, [(106, 111), (130, 155)],
                               [(130, 133)], [(106, 111), (133, 155)], [(109, 112), (131, 137)])
        self.assertEqual(result["shot_residual"][0], 2)
        self.assertEqual(result["shot_ready"][0], 1.5)
        self.assertEqual(result["shot_gc"][0], 1.5)
        self.assertEqual(result["sight_ready"][0], 4)
        self.assertEqual(result["sight_wait"][0], .5)
        self.assertEqual(result["sight_residual"][0], 12.5)
        self.assertEqual(result["sight_peak_residual"][0], 7.5)
        self.assertEqual(result["both_calls"][0], 1)

    def test_invalid_coverage(self):
        for records in (self.phases[:-1], self.phases[::-1],
                        [dict(self.phases[0], start=116, end=126), *self.phases[1:]],
                        [*self.phases[:2], dict(self.phases[2], start=175, end=195)],
                        [*self.phases[:2], dict(self.phases[2], end=171)]):
            with self.assertRaises(ValueError):
                phase_metrics(records, self.steps, 1, [], [], [], [])

    def test_join_pinned_step_with_shots_and_scans(self):
        with TemporaryDirectory() as directory:
            p = Path(directory) / "capture"

            def write(suffix, text):
                Path(str(p)+suffix).write_text(text, encoding="utf-8")

            write("-capture.log", "BEGIN tid=7 hz=1000000 qpc=1\nSCHED cpu=2 unknown=0 discontinuities=0 "
                  "invalid=0 other_game_slices=0 python_slices=0\nEND qpc=900 lost=0\n")
            write("-switch.csv", "qpc,op,state\n5,out,1\n10,in,0\n101,out,1\n104,in,0\n"
                  "140,out,5\n145,ready,0\n150,in,0\n810,out,1\n830,in,0\n")
            write("-gc.csv", "qpc,op,reason\n143,suspend,1\n148,resumed,0\n")
            write("-gamecpu.csv", "start,end,cpu,tid\n10,101,1,7\n104,140,1,7\n150,810,1,7\n")
            for name in ("buildcpu", "othergame", "python"):
                write("-"+name+".csv", "start,end,cpu,host\n")
            np.array([(1, 1, 0, 0), (101, 91, 1, 0), (140, 36, 1, 0),
                      (810, 660, 1, 0), (155, 15, 1, 1), (154, 3, 1, 2)],
                     dtype=[("end", "<i8"), ("ticks", "<i4"), ("cpu", "<u2"),
                            ("kind", "<u2")]).tofile(str(p)+"-activity.bin")
            steps = ["step,qpc,duration,map,actors,bytes,shots,plugin,shot,sight,plugin_qpc,plugin_bytes,scans"]
            phases = ["step,kind,start,end"]
            for i in range(6):
                a = 100+100*i
                shots = 8 if i%4 == 0 else 0
                steps.append(f"{i+1},{a},90,20,5,360,{shots},50,{2*shots},30,{a+25},200,1")
                phases.extend(f"{i+1},shot,{a+2*j},{a+2*j+2}" for j in range(shots))
                phases.append(f"{i+1},review,{a+30},{a+60}")
            write("-compare.csv", "\n".join(steps))
            write("-phases.csv", "\n".join(phases))
            metrics = measure(p, strict=True, main_cpu=1, worker_mask=1)
            self.assertTrue(metrics["clean"].all())
            self.assertEqual(metrics["main"][0], 66)
            self.assertEqual(metrics["main_no_ready"][0], 61)
            self.assertEqual(metrics["main_gc"][0], 5)
            self.assertEqual(metrics["main_irq"][0], 5)
            self.assertEqual(metrics["main_net"][0], 48)
            self.assertEqual(metrics["sight_net"][0], 15)
            self.assertEqual(metrics["shot_residual"][0], 13)
            self.assertEqual(metrics["other_plugin"][0], 20)


class FilterTest(unittest.TestCase):
    def test_affinity_windows(self):
        starts=np.arange(18)*10
        def mask(*extra):
            records=[dict(start=0,end=1,tid=10,cpu=4),dict(start=2,end=5,tid=21,cpu=2),*extra]
            return affinity_mask(records,10,4,0b110,starts,starts+10)
        self.assertTrue(mask(dict(start=-18,end=0,tid=10,cpu=2)).all())
        self.assertEqual(mask(dict(start=60,end=120,tid=10,cpu=1)).tolist(),
                         [True]*6+[False]*6+[True]*6)
        self.assertEqual(mask(dict(start=59,end=62,tid=21,cpu=4)).tolist(),
                         [False]*12+[True]*6)
        with self.assertRaises(ValueError):
            affinity_mask([],10,4,0b10000,starts,starts+10)

    def test_mirrored_exclusions(self):
        rows=matrix()
        rows[72]["build_cpu_us"]=0.1
        rows[355]["host_cpu_us"]=5
        rows[30]["other_cpu_pct"]=35
        for r in rows[42:48]:
            r["outside_pct"]=25
        stats=classify(rows)
        self.assertEqual((stats["build"],stats["hosts"],stats["burst"]),(1,1,2))
        self.assertEqual(stats["matched"],36)
        self.assertEqual(stats["low_host"],42)
        self.assertEqual(stats["controlled"],42)
        for i,r in enumerate(rows):
            self.assertEqual(r["matched"],(i%60)//6 not in (2,5,7,9))
            self.assertEqual(r["low_host"],(i%60)//6 not in (2,5,7))

    def test_continuous_host(self):
        rows=matrix()
        for row in rows:
            row["host_cpu_us"]=2000
        stats=classify(rows)
        self.assertEqual((stats["matched"],stats["low_host"]),(0,0))
        self.assertEqual(stats["controlled"],60)

    def test_bad_cycle(self):
        rows=matrix()
        with self.assertRaises(ValueError):
            classify(rows[:-6])
        rows[0]["phase"]=1
        with self.assertRaises(ValueError):
            classify(rows)


if __name__=="__main__":
    unittest.main()
