"""Compare the same surge step indices across -CostCompare captures (NumPy)."""
import argparse
import re
from pathlib import Path

import numpy as np

from MeasureScheduling import Timeline, save
from MeasureTrace import events, read, switching, pauses, intersect, SpanIndex


def measure(prefix):
    def path(end):
        return Path(str(prefix)+end)

    trace = path("-capture.log").read_text(encoding="utf-8-sig")
    if not all(re.search(r"\b"+key+r"=0\b", trace) for key in ("lost", "unknown", "discontinuities", "invalid")):
        raise ValueError(f"Incomplete capture {prefix}")
    scale = int(re.search(r"hz=(\d+)", trace)[1])/1e6
    count = int(re.search(r"\bcpu=(\d+)", trace)[1])
    rows = read(path("-compare.csv"))
    n = len(rows)

    def col(field):
        return np.array([int(r[field]) for r in rows], dtype=np.int64)

    start = col("qpc")
    end = start+col("duration")
    period = np.r_[start[1:], end[-1]]
    if not n or n % 6 or np.any(col("step") != np.arange(1, n+1)) or np.any(end > period) or \
            np.any(end <= start) or np.any(col("shots") != 8*(np.arange(n) % 4 == 0)):
        raise ValueError("Invalid step sequence")
    if int(re.search(r"BEGIN.*qpc=(\d+)", trace)[1]) > start[0] or int(re.search(r"END qpc=(\d+)", trace)[1]) < end[-1]:
        raise ValueError("Missing update coverage")
    off, wait, ready = switching(events(path("-switch.csv")), start[0], end[-1])
    gc, _ = pauses(events(path("-gc.csv")), start[0], end[-1])

    def lengths(spans):
        ix = SpanIndex(spans)
        return np.array([ix.length(a, b) for a, b in zip(start, end)])/scale

    result = dict(game=col("duration")/scale, map=col("map")/scale, actors=col("actors")/scale,
                  bytes=col("bytes"), gc=lengths(gc), off=lengths(off),
                  ready=lengths(ready)-lengths(intersect(ready, gc)),
                  wait=lengths(wait)-lengths(intersect(wait, gc)))
    result["residual"] = result["game"]-result["off"]-result["gc"]+lengths(intersect(off, gc))
    activity = np.fromfile(path("-activity.bin"),
                           dtype=[("end","<i8"), ("ticks","<i4"), ("cpu","<u2"), ("kind","<u2")])
    if len(np.unique(activity["cpu"])) != count or np.any(activity["ticks"] < 0):
        raise ValueError("Incomplete CPU activity")
    # Union nested IRQs with busy intervals per CPU. Build activity anywhere in
    # the six-step decision period invalidates that whole period in every run.
    def stream(rows):
        return np.array([(int(r["end"]), int(r["end"])-int(r["start"]), int(r["cpu"])) for r in rows],
                        dtype=[("end","<i8"), ("ticks","<i8"), ("cpu","<u2")])

    target = stream(read(path("-gamecpu.csv")))
    builds = stream(r for r in read(path("-buildcpu.csv")) if int(r["host"]) == 0)
    inside, outside, compiler = np.zeros((3, n))
    for cpu in np.unique(activity["cpu"]):
        busy = Timeline(activity[activity["cpu"] == cpu])
        game = Timeline(target[target["cpu"] == cpu])
        inside += busy.lengths(start, end)-game.lengths(start, end)
        outside += busy.lengths(start, period)-game.lengths(start, period)
        compiler += Timeline(builds[builds["cpu"] == cpu]).lengths(start, period)
    elapsed = period-start
    peak = 100/count*np.maximum(inside/(end-start), outside/elapsed)
    avg = 100/count*outside.reshape(-1, 6).sum(1)/elapsed.reshape(-1, 6).sum(1)
    clean = (avg < 25) & (peak.reshape(-1, 6).max(1) < 35) & (compiler.reshape(-1, 6).sum(1) == 0)
    result.update(outside_pct=100/count*outside/elapsed, build_us=compiler/scale, clean=np.repeat(clean, 6))
    save(path("-metrics.csv"), [dict(step=i+1, **{k:v[i] for k,v in result.items()}) for i in range(n)])
    return result


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("prefix", type=Path, nargs="+")
    args = parser.parse_args()
    runs = [measure(p) for p in args.prefix]
    common = np.logical_and.reduce([r["clean"] for r in runs])
    for title, mask in [("raw", np.ones_like(common)), ("matched", common)]:
        print(title, int(mask.sum()), "steps per run, durations in us")
        if not mask.any():
            continue
        print("run                 mean    median       p95       p99       max   >60Hz")
        for path, r in zip(args.prefix, runs):
            g = r["game"][mask]
            q = np.percentile(g, [50, 95, 99, 100], method="inverted_cdf")
            print(f"{path.name[-6:]:12s}", *(f"{v:9.1f}" for v in (g.mean(), *q)), f"{sum(g > 1e6/60):7d}")
            print(" mean", *(f"{k}={v[mask].mean():.2f}" for k,v in r.items() if k not in ("game","clean")))
            print(" p99", *(f"{k}={np.percentile(r[k][mask], 99, method='inverted_cdf'):.1f}"
                             for k in ("map", "actors", "ready", "wait", "residual")))


if __name__ == "__main__":
    main()
