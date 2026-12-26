"""Compare the same surge step indices across -CostCompare captures (NumPy)."""
import argparse
import re
from pathlib import Path

import numpy as np

from MeasureScheduling import Timeline, merge, save
from MeasureTrace import events, read, switching, pauses, intersect, SpanIndex


def running_irqs(activity, cpu, off, gc, first, last):
    """Union DPC and ISR on a pinned CPU while the game thread owns it outside GC."""
    timeline = Timeline(activity[(activity["cpu"] == cpu) & (activity["kind"] != 0)])
    running = []
    cursor = first
    for start, end in merge([*off, *gc]):
        if start >= last:
            break
        if start > cursor:
            running.append((cursor, start))
        cursor = max(cursor, end)
    if cursor < last:
        running.append((cursor, last))
    return list(intersect(running, list(zip(timeline.s, timeline.e))))


def phase_metrics(phases, steps, scale, off, wait, ready, gc, irqs=()):
    """Intersect individual nonoverlapping scans and callbacks with ETW before summing."""
    boundaries = {key: SpanIndex(spans) for key, spans in (
        ("off", off), ("wait", wait), ("ready", ready), ("gc", gc), ("irq", irqs),
        ("both", intersect(off, gc)), ("gc_ready", intersect(ready, gc)),
        ("gc_wait", intersect(wait, gc)))}
    n = len(steps)
    kinds = ("review", "discover", "both", "shot")
    result = {key: np.zeros(n, dtype=np.int64)
              for name in kinds for key in (name + "_calls", name + "_ticks")}
    for name in ("shot", "sight"):
        for key in ("off", "ready", "wait", "gc", "irq", "residual", "peak", "peak_residual"):
            result[name+"_"+key] = np.zeros(n, dtype=np.int64)
    last = 0
    for row in phases:
        i = int(row["step"]) - 1
        kind = row["kind"]
        a, b = int(row["start"]), int(row["end"])
        if not 0 <= i < n or kind not in kinds or a < last or b < a:
            raise ValueError("Invalid or overlapping phase timestamps")
        last = b
        r = steps[i]
        plugin = int(r["plugin_qpc"])
        through = plugin + int(r["plugin"])
        if a < int(r["qpc"]) or b > int(r["qpc"]) + int(r["duration"]):
            raise ValueError("Phase outside simulation step")
        if kind == "shot":
            if a < through and b > plugin:
                raise ValueError("Shot counted twice in plugin")
            name = "shot"
        else:
            if a < plugin or b > through:
                raise ValueError("Sight outside plugin")
            name = "sight"
        result[kind+"_calls"][i] += 1
        result[kind+"_ticks"][i] += b-a
        busy = {k: spans.length(a, b) for k, spans in boundaries.items()}
        residual = b-a-busy["gc"]-busy["off"]+busy["both"]
        result[name+"_off"][i] += busy["off"]
        result[name+"_gc"][i] += busy["gc"]
        result[name+"_irq"][i] += busy["irq"]
        for key in ("ready", "wait"):
            result[name+"_"+key][i] += busy[key]-busy["gc_"+key]
        result[name+"_residual"][i] += residual
        for key, value in (("peak", b-a), ("peak_residual", residual)):
            result[name+"_"+key][i] = max(result[name+"_"+key][i], value)
    for name, key in (("shot", "shots"), ("sight", "scans")):
        subset = ("shot",) if name == "shot" else kinds[:3]
        for field, source in (("calls", key), ("ticks", name)):
            observed = sum(result[k+"_"+field] for k in subset)
            if not np.array_equal(observed, [int(r[source]) for r in steps]):
                raise ValueError(f"Missing {name} {field}")
    return {k.removesuffix("_ticks") if k.endswith("_ticks") else k:
            v if k.endswith("_calls") else v/scale for k, v in result.items()}


def affinity_mask(slices, tid, main_cpu, worker_mask, start, period):
    """Reject whole decision periods if any game thread ran outside its assigned CPUs."""
    if main_cpu < 0 or worker_mask <= 0 or worker_mask & (1 << main_cpu):
        raise ValueError("Expected a main CPU and a disjoint worker mask")
    edges = np.r_[start[::6], period[-1]]
    valid = np.ones(len(edges)-1, dtype=bool)
    simulation = False
    for row in slices:
        left, right = int(row["start"]), int(row["end"])
        if right <= edges[0] or left >= edges[-1]:
            continue
        main = int(row["tid"]) == tid
        simulation |= main
        allowed = (1 << main_cpu) if main else worker_mask
        if not allowed & (1 << int(row["cpu"])):
            i = max(0, np.searchsorted(edges, left, side="right")-1)
            j = np.searchsorted(edges, right, side="left")
            valid[i:j] = False
    if not simulation:
        raise ValueError("Missing simulation thread slices")
    return np.repeat(valid, 6)


def volley_metrics(volleys, steps, scale, blocked, phases):
    """Time four disjoint ranges. Only gun.Use contains the measured AAF callback."""
    busy = SpanIndex(blocked)
    names = ("make", "load", "use", "remove")
    result = {name+suffix: np.zeros(len(steps)) for name in names for suffix in ("", "_net")}
    shots = [r for r in phases if r["kind"] == "shot"]
    n = sum(int(s["shots"]) for s in steps)
    if len(volleys) != n or len(shots) != sum(int(s["shots"]) for s in steps if int(s["shot"])):
        raise ValueError("Incomplete volley or shot trace")
    j = k = prev = 0
    for i, step in enumerate(steps):
        start = int(step["qpc"])
        through = int(step["plugin_qpc"]) or start+int(step["duration"])
        for gun in range(int(step["shots"])):
            v = volleys[j]
            j += 1
            times = [int(v[s]) for s in ("start", "made", "loaded", "fired", "end")]
            if (int(v["step"]) != i+1 or int(v["gun"]) != gun or times != sorted(times)
                    or times[0] < max(prev, start) or times[-1] > through):
                raise ValueError("Incorrect volley order or containment")
            prev = times[-1]
            for name, a, b in zip(names, times, times[1:]):
                result[name][i] += b-a
                result[name+"_net"][i] += b-a-busy.length(a, b)
            if int(step["shot"]):
                shot = shots[k]
                k += 1
                a, b = int(shot["start"]), int(shot["end"])
                if int(shot["step"]) != i+1 or not times[2] <= a <= b <= times[3]:
                    raise ValueError("Callback outside gun.Use")
                result["use"][i] -= b-a
                result["use_net"][i] -= b-a-busy.length(a, b)
    return {key: value / scale for key, value in result.items()}


def update_metrics(updates, steps, scale, blocked):
    """Check that map and character timers partition the post-plugin phase."""
    busy = SpanIndex(blocked)
    raw = {name: np.zeros(len(steps), dtype=np.int64) for name in ("actors", "map")}
    net = {name+"_net": np.zeros(len(steps)) for name in raw}
    last = 0
    for u in updates:
        i, a, b, key = int(u["step"])-1, int(u["start"]), int(u["end"]), u["kind"]
        if not 0 <= i < len(steps) or key not in raw or not last <= a <= b:
            raise ValueError("Unordered map/character intervals")
        step = steps[i]
        if not max(int(step["qpc"]), int(step["plugin_qpc"])+int(step["plugin"])) <= a <= b <= (
                int(step["qpc"])+int(step["duration"])):
            raise ValueError("Map/character interval outside update")
        last = b
        raw[key][i] += b-a
        net[key+"_net"][i] += (b-a-busy.length(a, b)) / scale
    for key in raw:
        if not np.array_equal(raw[key], [int(s[key]) for s in steps]):
            raise ValueError("Missing "+key+" intervals")
    return net


def measure(prefix, strict=False, main_cpu=None, worker_mask=0):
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
    activity = np.fromfile(path("-activity.bin"),
                           dtype=[("end","<i8"), ("ticks","<i4"), ("cpu","<u2"), ("kind","<u2")])
    if len(np.unique(activity["cpu"])) != count or np.any(activity["ticks"] < 0):
        raise ValueError("Incomplete CPU activity")
    irqs = [] if main_cpu is None else running_irqs(activity, main_cpu, off, gc, start[0], end[-1])

    def lengths(spans, left=start, right=end):
        ix = SpanIndex(spans)
        return np.array([ix.length(a, b) for a, b in zip(left, right)])/scale

    result = dict(game=col("duration")/scale, map=col("map")/scale, actors=col("actors")/scale,
                  bytes=col("bytes"), gc=lengths(gc), off=lengths(off),
                  ready=lengths(ready)-lengths(intersect(ready, gc)),
                  wait=lengths(wait)-lengths(intersect(wait, gc)))
    if main_cpu is not None:
        result["game_irq"] = lengths(irqs)
    if "sight" in rows[0]:
        result.update(sight=col("sight")/scale, main=(col("plugin")+col("shot"))/scale)
    phases = []
    if "plugin_qpc" in rows[0]:
        left = col("plugin_qpc")
        right = left+col("plugin")
        if np.any((left != 0) & ((left < start) | (right > end))) or np.any((left == 0) != (col("plugin") == 0)):
            raise ValueError("Plugin update outside the game step")
        result.update(plugin=col("plugin")/scale, plugin_bytes=col("plugin_bytes"),
                      plugin_gc=lengths(gc, left, right), plugin_off=lengths(off, left, right),
                      plugin_ready=lengths(ready, left, right)-lengths(intersect(ready, gc), left, right),
                      plugin_wait=lengths(wait, left, right)-lengths(intersect(wait, gc), left, right))
        result["plugin_residual"] = result["plugin"]-result["plugin_gc"]-result["plugin_off"]+lengths(intersect(off, gc), left, right)
        if main_cpu is not None:
            result["plugin_irq"] = lengths(irqs, left, right)
        if path("-phases.csv").exists():
            phases = read(path("-phases.csv"))
            result.update(phase_metrics(phases, rows, scale, off, wait, ready, gc, irqs))
            result["main_ready"] = result["plugin_ready"]+result["shot_ready"]
            result["main_gc"] = result["plugin_gc"]+result["shot_gc"]
            result["main_no_ready"] = result["main"]-result["main_ready"]
            result["main_residual"] = result["plugin_residual"]+result["shot_residual"]
            result["other_plugin"] = result["plugin_residual"]-result["sight_residual"]
            if np.any(result["other_plugin"] < -1e-6):
                raise ValueError("Sight exceeds the containing plugin interval")
            if main_cpu is None:
                del result["sight_irq"], result["shot_irq"]
            else:
                result["main_irq"] = result["plugin_irq"]+result["shot_irq"]
                result["main_net"] = result["main_residual"]-result["main_irq"]
                result["sight_net"] = result["sight_residual"]-result["sight_irq"]
    result["residual"] = result["game"]-result["off"]-result["gc"]+lengths(intersect(off, gc))
    if path("-volley.csv").exists():
        blocked = merge([*off, *gc, *irqs])
        volleys = read(path("-volley.csv"))
        result.update(volley_metrics(volleys, rows, scale, blocked, phases))
        result["volley_net"] = sum(result[key+"_net"] for key in ("make", "load", "use", "remove"))
        if main_cpu is not None:
            result["rest_net"] = result["residual"]-result["game_irq"]-result.get("main_net", 0)-result["volley_net"]
            if np.any(result["rest_net"] < -1e-6):
                raise ValueError("Double-counted shot or update")
            if path("-updates.csv").exists():
                updates = read(path("-updates.csv"))
                result.update(update_metrics(updates, rows, scale, blocked))
                ends = {v["step"]:int(v["end"]) for v in volleys}
                if any(ends.get(u["step"], 0) > int(u["start"]) for u in updates):
                    raise ValueError("Volley overlaps map or actor updates")
                result["misc_net"] = result["rest_net"]-result["map_net"]-result["actors_net"]
                if np.any(result["misc_net"] < -1e-6):
                    raise ValueError("Double-counted map or character update")
    # Union nested IRQs with busy intervals per CPU. Build activity anywhere in
    # the six-step decision period invalidates that whole period in every run.
    def stream(rows):
        return np.array([(int(r["end"]), int(r["end"])-int(r["start"]), int(r["cpu"])) for r in rows],
                        dtype=[("end","<i8"), ("ticks","<i8"), ("cpu","<u2")])

    slices = read(path("-gamecpu.csv"))
    target = stream(slices)
    tools = read(path("-buildcpu.csv"))
    builds = stream(r for r in tools if int(r["host"]) == 0)
    hosts = stream(r for r in tools if int(r["host"]) == 1)
    if strict and (not path("-othergame.csv").exists() or "other_game_slices=" not in trace or
                   not path("-python.csv").exists() or "python_slices=" not in trace):
        raise ValueError("Strict matching requires a trace with external game and Python intervals")
    games = stream(read(path("-othergame.csv")) if path("-othergame.csv").exists() else [])
    python = stream(read(path("-python.csv")) if path("-python.csv").exists() else [])
    inside, outside, compiler, host, other_game, python_time = np.zeros((6, n))
    for cpu in np.unique(activity["cpu"]):
        busy = Timeline(activity[activity["cpu"] == cpu])
        game = Timeline(target[target["cpu"] == cpu])
        inside += busy.lengths(start, end)-game.lengths(start, end)
        outside += busy.lengths(start, period)-game.lengths(start, period)
        compiler += Timeline(builds[builds["cpu"] == cpu]).lengths(start, period)
        host += Timeline(hosts[hosts["cpu"] == cpu]).lengths(start, period)
        python_time += Timeline(python[python["cpu"] == cpu]).lengths(start, period)
        other_game += Timeline(games[games["cpu"] == cpu]).lengths(start, period)
    elapsed = period-start
    peak = 100/count*np.maximum(inside/(end-start), outside/elapsed)
    avg = 100/count*outside.reshape(-1, 6).sum(1)/elapsed.reshape(-1, 6).sum(1)
    clean = (avg < 25) & (peak.reshape(-1, 6).max(1) < 35) & (compiler.reshape(-1, 6).sum(1) == 0)
    if strict:
        clean &= ((host+other_game+python_time).reshape(-1, 6).sum(1) == 0)
    if main_cpu is not None:
        tid = int(re.search(r"\btid=(\d+)", trace)[1])
        pinned = affinity_mask(slices, tid, main_cpu, worker_mask, start, period)
        clean &= pinned[::6]
        result["pinned"] = pinned
        print(path("-gamecpu.csv").name, "affinity matched", int(pinned.sum()), "of", n)
    result.update(outside_pct=100/count*outside/elapsed, build_us=compiler/scale,
                  host_us=host/scale, python_us=python_time/scale, other_game_us=other_game/scale, clean=np.repeat(clean, 6))
    save(path("-metrics.csv"), [dict(step=i+1, **{k:v[i] for k,v in result.items()}) for i in range(n)])
    return result


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("prefix", type=Path, nargs="+")
    parser.add_argument("--main-cpu", type=int)
    parser.add_argument("--worker-mask", type=lambda s: int(s, 0), default=0)
    parser.add_argument("--strict", action="store_true",
                        help="Also reject waves with Python, other games or unclassified dotnet hosts on any CPU")
    args = parser.parse_args()
    if (args.main_cpu is None) != (args.worker_mask == 0):
        parser.error("Specify --main-cpu and --worker-mask together")
    runs = [measure(p, args.strict, args.main_cpu, args.worker_mask) for p in args.prefix]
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
                             for k in ("map", "actors", "ready", "wait", "residual", "sight", "main") if k in r))


if __name__ == "__main__":
    main()
