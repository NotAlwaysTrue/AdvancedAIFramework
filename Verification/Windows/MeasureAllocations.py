"""Account for a separate -CostAllocationTrace run. Durations are diagnostic only."""
import argparse
from collections import Counter, defaultdict
from pathlib import Path
import re

from CompareFramework import measure
from MeasureTrace import events, pauses, read, SpanIndex


# Innermost first. A burst may flush during a read or on an earlier write.
SCOPES = ("burst", "snapshot", "display", "template", "expand", "receive", "draw")


def scope_at(scopes, simulation, tid, tick):
    # Attribute each sample to the most specific active scope on its own thread.
    for name in (*SCOPES, "plugin", "update"):
        index = scopes.get((tid, name))
        if index and index.length(tick, tick + 1):
            return name
    return "between" if tid == simulation else "other"


def analyze(prefix, log):
    def path(suffix):
        return Path(str(prefix) + suffix)

    def fields(label):
        line, = (s for s in log.splitlines() if s.startswith(label + " "))
        return {k: int(v) for k, v in re.findall(r"(\w+)=(-?\d+)\b", line)}

    if not log.startswith("RUN " + prefix.name + " ") or not all(s in log for s in (
        "RUNMODE On AAF=True", "errors=0 skipped=0", "DONE perceptioncost"
    )):
        raise ValueError("Expected a matching completed On trial without skipped decisions")
    clock, alloc, process = fields("CLOCK"), fields("ALLOC"), fields("PROCESS")
    sim, scale = clock["thread"], clock["hz"] / 1000
    first, last = alloc["start"], alloc["end"]
    capture = path("-capture.log").read_text(encoding="utf-8-sig")
    if (f" tid={sim} hz={clock['hz']} " not in capture or
            int(re.search(r"BEGIN.*qpc=(\d+)", capture)[1]) > first or
            int(re.search(r"END qpc=(\d+)", capture)[1]) < last):
        raise ValueError("Trace and allocation window do not match")
    pins = set(re.findall(r"^PIN step=-?\d+ main=(\d+) others=(\d+) ", log, re.MULTILINE))
    if len(pins) > 1:
        raise ValueError("CPU placement changed during the trial")
    cpu, workers = map(int, pins.pop()) if pins else (None, 0)
    stats = measure(prefix, strict=True, main_cpu=cpu, worker_mask=workers)
    steps = read(path("-compare.csv"))
    if (len(steps) != clock["steps"] or stats["bytes"].sum() != alloc["update"] or
            alloc["simulation"] != alloc["update"] + alloc["outside"] or
            process["bytes"] != alloc["simulation"] + alloc["otherApprox"]):
        raise ValueError("Inconsistent allocation totals")

    spans = defaultdict(list)
    for row in steps:
        for name, start, duration in (("update", "qpc", "duration"), ("plugin", "plugin_qpc", "plugin")):
            a = int(row[start])
            spans[sim, name].append((a, a + int(row[duration])))
    counts, sizes = Counter(), Counter()
    records = read(path("-allocations.csv"))
    for row in records:
        name, tid = row["name"], int(row["tid"])
        a, b, size = (int(row[key]) for key in ("start", "end", "bytes"))
        if name not in SCOPES or not first <= a <= b <= last or size < 0:
            raise ValueError("Invalid allocation record")
        spans[tid, name].append((a, b))
        counts[name] += 1
        sizes[name, tid == sim] += size
    if not counts["receive"] or counts["expand"] > counts["receive"]:
        raise ValueError("Incomplete observation delivery")
    scopes = {key: SpanIndex(sorted(pairs)) for key, pairs in spans.items()}
    updates, plugins = scopes[sim, "update"], scopes[sim, "plugin"]
    for (tid, name), pairs in spans.items():
        parent = {"expand": "receive", "template": "expand", "snapshot": "plugin"}.get(name)
        if parent is not None:
            container = scopes.get((tid, parent))
            if not container or any(container.length(a, b) != b-a for a, b in pairs):
                if name == "expand":
                    raise ValueError("Expansion outside the receiving thread's delivery")
                raise ValueError(f"{name} outside {parent}")
        if tid == sim and name == "draw" and any(updates.length(a, b) for a, b in pairs):
            raise ValueError("Overlapping simulation draw and update")

    print(prefix.name, "all steps", len(steps), "pass filter", stats["clean"].sum(),
          "external us", {key: round(float(stats[key].sum()), 2)
                          for key in ("python_us", "build_us", "host_us", "other_game_us")})
    print("Unfiltered inclusive bytes. Receive includes expand and expand includes template.")
    print("process", process["bytes"], "simulation", alloc["simulation"], "update", alloc["update"],
          "plugin", stats["plugin_bytes"].sum(), "between", alloc["outside"], "otherApprox", alloc["otherApprox"])
    for name in reversed(SCOPES):
        print(name, "calls", counts[name], "simulation", sizes[name, True], "other", sizes[name, False])
    if (sim, "snapshot") in scopes:
        # Flushing the last burst can be nested in Read. Earlier bursts can
        # instead flush during hearing or on a device write. Count each once.
        snapshot = scopes[sim, "snapshot"]
        total = sizes["snapshot", True]
        for row in records:
            if row["name"] == "burst" and int(row["tid"]) == sim:
                a, b = int(row["start"]), int(row["end"])
                overlap = snapshot.length(a, b)
                if overlap == 0:
                    total += int(row["bytes"])
                elif overlap != b-a:
                    raise ValueError("Partial burst and snapshot overlap")
        print("snapshot and burst union bytes", total)
    print("between excluding draws", alloc["outside"] - sizes["draw", True])

    origins = events(path("-origins.csv"))
    samples = defaultdict(Counter)
    suspension = {}
    for row in origins:
        tick, tid = int(row["qpc"]), int(row["tid"])
        if not first <= tick < last:
            continue
        if row["op"] == "suspend":
            suspension[tick] = tid
        elif row["op"] == "alloc":
            samples[scope_at(scopes, sim, tid, tick)][row["detail"]] += 1
    gc, _ = pauses(events(path("-gc.csv")), first, last)
    requests, game, plugin = Counter(), Counter(), Counter()
    for a, b in gc:
        if first <= a < last:
            name = scope_at(scopes, sim, suspension[a], a)
            requests[name] += 1
            game[name] += updates.length(a, b)
            plugin[name] += plugins.length(a, b)
    print("Suspension request context, overlapping ms and sampled types (counts, not bytes)")
    for name in sorted(set(samples) | set(requests)):
        print(name, "requests", requests[name], "update_ms", round(game[name]/scale, 4),
              "plugin_ms", round(plugin[name]/scale, 4), "samples", sum(samples[name].values()),
              "top", samples[name].most_common(3))


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("prefix", type=Path)
    parser.add_argument("--log", type=Path)
    options = parser.parse_args()
    source = options.log or Path(str(options.prefix) + ".log")
    analyze(options.prefix, source.read_text(encoding="utf-8-sig"))
