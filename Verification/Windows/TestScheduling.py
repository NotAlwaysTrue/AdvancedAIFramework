"""Regression checks for the scheduler crossover exclusion rules."""
import unittest
from CompareScheduling import classify


def matrix():
    return [dict(phase=i//60,interval_us=16000,build_cpu_us=0,host_cpu_us=0,
                 outside_pct=5,other_cpu_pct=5) for i in range(360)]


class FilterTest(unittest.TestCase):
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
