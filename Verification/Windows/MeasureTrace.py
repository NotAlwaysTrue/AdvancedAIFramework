"""Correlate a single -CostProfile -CostTrace run with ETW, using raw QPC ticks.
Run python MeasureTrace.py PATH/TO/perceptioncost-YYYYMMDD-HHMMSS [-r 1].
Only the Python standard library is needed. Times in the joined file are us.
"""
import argparse
import csv
import math
import re
from bisect import bisect_right
from collections import Counter
from pathlib import Path
from statistics import mean


def read(path):
    with open(path, encoding="utf-8-sig", newline="") as f:
        return list(csv.DictReader(f))


def events(path):
    # Stable sorting preserves switch-out/in pairs on the same clock tick.
    return sorted(read(path), key=lambda e: int(e["qpc"]))


def switching(rows, first, last):
    off, waiting, ready = [], [], []
    left = awake = None
    state = 0
    for r in rows:
        t, op = int(r["qpc"]), r["op"]
        if op == "out":
            if left is not None and first <= t <= last:
                raise ValueError("Unpaired switch-out")
            left, state, awake = t, int(r["state"]), None
        elif op == "ready":
            if left is not None and awake is None:
                awake = t
        elif op == "in":
            if left is None:
                if first <= t <= last:
                    raise ValueError("Unpaired switch-in")
                continue
            if t > left:
                off.append((left, t))
                if state in (1, 3):  # Ready or Standby
                    ready.append((left, t))
                elif awake is not None:
                    if state == 5:  # Waiting
                        waiting.append((left, awake))
                    ready.append((awake, t))
            left = None
    if not off or off[0][0] > first or off[-1][1] < last:
        raise ValueError("Missing scheduler coverage")
    return off, waiting, ready


def pauses(rows, first, last):
    gc = []
    gens = Counter()
    left = None
    for r in rows:
        t, op = int(r["qpc"]), r["op"]
        if op == "suspend":
            if left is not None and first <= t <= last:
                raise ValueError("Unpaired runtime suspension")
            left = t if int(r["reason"]) in (1, 6) else None
        if op == "start" and first <= t < last:
            gens[int(r["gen"])] += 1
        if op == "resumed" and left is not None:
            gc.append((left, t))
            left = None
    if left is not None and left < last:
        raise ValueError("Incomplete runtime suspension")
    print("GC starts by depth", dict(gens))
    return gc, sum(gens.values())


def intersect(a, b):
    i = 0
    for x, y in a:
        while i < len(b) and b[i][1] <= x:
            i += 1
        j = i
        while j < len(b) and b[j][0] < y:
            yield max(x, b[j][0]), min(y, b[j][1])
            j += 1


class SpanIndex:
    def __init__(self, pairs):
        self.starts, self.ends, self.sums = [], [], [0]
        for a, b in pairs:
            if b <= a:
                continue
            if self.ends and self.ends[-1] > a:
                raise ValueError("Overlapping source intervals")
            self.starts.append(a)
            self.ends.append(b)
            self.sums.append(self.sums[-1]+b-a)

    def before(self, t):
        i = bisect_right(self.ends, t)
        return self.sums[i]+(max(0, t-self.starts[i]) if i < len(self.starts) else 0)

    def length(self, a, b):
        return self.before(b)-self.before(a)


def pct(seq, p):
    return sorted(seq)[math.ceil(len(seq)*p/100)-1]


def report(rows):
    print("phase                     mean        p95        p99        max  (us)")
    for key in ("game", "game_off", "game_ready", "game_wait", "game_gc", "game_both",
                "game_residual", "map", "map_residual", "power", "items", "items_residual",
                "fire", "registry", "framework", "sight", "devices", "device_peak", "display_peak", "worst"):
        if key+"_us" not in rows[0]:
            continue
        seq = [r[key+"_us"] for r in rows]
        print(f"{key:21s}{mean(seq):9.1f}{pct(seq,95):11.1f}{pct(seq,99):11.1f}{max(seq):11.1f}")
    print("group       steps  >16.67    P99    map   fire    AAF     GC off-GC  (means except P99, us)")
    threshold = pct([r["game_us"] for r in rows], 99)
    for name, test in (("all", lambda r: True), ("slow", lambda r: r["game_us"] > 1e6/60),
                       ("p99+", lambda r: r["game_us"] >= threshold),
                       ("GC", lambda r: r["game_gc_us"] > 0), ("noGC", lambda r: not r["game_gc_us"])):
        group(name, [r for r in rows if test(r)])
    for shots in (False, True):
        for decisions in (False, True):
            group(f"fire{int(shots)} dec{int(decisions)}", [r for r in rows
                  if bool(r["shots"]) == shots and bool(r["decisions"]) == decisions])
    labels = ["step", "game", "map", "items", "power", "fire", "registry", "game_gc", "game_off", "game_both", "items_off"]
    print(" ".join(f"{label:>9}" for label in labels))
    for r in sorted(rows, key=lambda r: -r["game_us"])[:8]:
        print(f"{r['step']:9d}", " ".join(f"{r[label+'_us']:9.1f}" for label in labels[1:]))
    if "boxes_calls" in rows[0]:
        print("Item/box component (inclusive)      calls/step     us/step  bytes/step    B/call")
        for key in rows[0]:
            if not key.endswith("_calls"):
                continue
            name = key[:-6]
            calls, us, size = (mean(r[name+"_"+k] for r in rows) for k in ("calls", "us", "bytes"))
            print(f"{name:32s} {calls:11.2f}{us:12.2f}{size:12.1f}{size/max(1e-10,calls):10.1f}")


def group(name, rr):
    if not rr:
        return
    times = [r["game_us"] for r in rr]
    print(f"{name:11s}{len(rr):6d}{sum(t>1e6/60 for t in times):8d}{pct(times,99):7.0f}",
          " ".join(f"{mean(r[k+'_us'] for r in rr):6.0f}" for k in ("map", "fire", "framework", "game_gc", "game_outside")))


def allocs(folder, tag, rows, scale):
    path = folder/f"{tag}-types.csv"
    if not path.exists():
        return
    ticks = events(path)
    times = [int(t["qpc"]) for t in ticks]
    from bisect import bisect_left
    for phase in ("items", "power", "fire", "registry"):
        freq = Counter()
        for r in rows:
            a = r["game_qpc" if phase == "fire" else phase+"_qpc"]
            b = a+round(r[phase+"_us"]*scale)
            freq.update(t["type"] for t in ticks[bisect_left(times, a):bisect_left(times, b)])
        print(phase, sum(freq.values()), "allocation ticks", freq.most_common(6))


def delay_report(folder, tag, rows, scale, indexes):
    """Separate GC suspension from background GC. Only include delays inside updates."""
    file = folder/f"{tag}-delays.csv"
    if not file.exists():
        return
    gc = events(folder/f"{tag}-gc.csv")
    ends = {r["count"]: int(r["qpc"]) for r in gc if r["op"] == "end"}
    bg = [(int(r["qpc"]), ends.get(r["count"], 2**63-1), r["count"])
          for r in gc if r["op"] == "start" and r["type"] == "1"]
    starts = [r["game_qpc"] for r in rows]
    result = []
    for e in events(file):
        a, b = int(e["qpc"]), int(e["resume"])
        i = bisect_right(starts, a)-1
        if i < 0 or a >= starts[i]+round(rows[i]["game_us"]*scale):
            continue
        if b <= a or indexes["off"].length(a, b) != b-a:
            raise ValueError("Unmatched in-step delay")
        row = rows[i]
        phases = [k for k in ("registry", "device_peak", "display_peak", "characters", "map", "items", "power")
                  if row[k+"_qpc"] <= a < row[k+"_qpc"]+round(row[k+"_us"]*scale)]
        result.append(dict(step=i+1, qpc=a, resume=b, phases="/".join(phases),
                           bgc=next((n for x, y, n in bg if x <= a < y), ""),
                           wait_us=indexes["wait"].length(a, b)/scale, ready_us=indexes["ready"].length(a, b)/scale,
                           suspension_us=indexes["gc"].length(a, b)/scale,
                           frames=e["frames"], return_frames=e["return_frames"]))
    print("DelayExecution in updates", len(result), "during background GC", sum(bool(r["bgc"]) for r in result),
          "with return stack", sum(bool(r["return_frames"]) for r in result))
    with open(folder/f"{tag}-step-delays.csv", "w", newline="", encoding="utf-8") as f:
        writer = csv.DictWriter(f, ("step", "qpc", "resume", "phases", "bgc", "wait_us", "ready_us",
                                    "suspension_us", "frames", "return_frames"))
        writer.writeheader()
        writer.writerows(result)


def main(prefix, repeat):
    folder, tag = prefix.parent, prefix.name
    log = (folder/f"{tag}-capture.log").read_text(encoding="utf-8-sig")
    hz, start, stop, lost = (int(re.search(exp, log)[1]) for exp in
                             (r"hz=(\d+)", r"BEGIN.*qpc=(\d+)", r"END qpc=(\d+)", r"lost=(\d+)"))
    scale = hz/1e6
    key = f"{tag}-32-{repeat}.csv"
    parts = [read(folder/key), read(folder/("detail-"+key))]
    if (folder/("items-"+key)).exists():
        parts.append(read(folder/("items-"+key)))
    if len(set(map(len, parts))) != 1:
        raise ValueError("Mismatched sample counts")
    rows = []
    for n, records in enumerate(zip(*parts), 1):
        row = dict(step=n)
        for segment in records:
            for k, v in segment.items():
                row[k] = v if k == "worst" else float(v) if "." in v else int(v)
        row["framework_us"] = round(row["registry_us"]+row["shot_us"], 2)
        rows.append(row)
    first = rows[0]["game_qpc"]
    last = rows[-1]["game_qpc"]+round(rows[-1]["game_us"]*scale)
    if lost or start > first or stop < last:
        raise ValueError("Capture missing steps or ETW reported lost events")
    off, wait, ready = switching(events(folder/f"{tag}-switch.csv"), first, last)
    gc, starts = pauses(events(folder/f"{tag}-gc.csv"), first, last)
    indexes = dict(off=SpanIndex(off), wait=SpanIndex(wait), ready=SpanIndex(ready),
                   gc=SpanIndex(gc), both=SpanIndex(intersect(off, gc)))
    prev = first
    for row in rows:
        lo = row["game_qpc"]
        hi = lo+round(row["game_us"]*scale)
        if lo < prev:
            raise ValueError("Overlapping game steps")
        prev = hi
        for phase in ("game", "map", "items", "power", "registry", "characters", "fire", "device_peak", "display_peak", "worst"):
            if phase+"_us" not in row:
                continue
            a = lo if phase == "fire" else row[phase+"_qpc"]
            if not a and not row[phase+"_us"]:
                a = lo
            b = a+round(row[phase+"_us"]*scale)
            if not lo <= a <= b <= hi:
                raise ValueError(f"Step {row['step']} invalid interval for {phase}")
            ticks = {k: idx.length(a, b) for k, idx in indexes.items()}
            ticks["outside"] = ticks["off"]-ticks["both"]
            ticks["residual"] = b-a-ticks["gc"]-ticks["outside"]
            for k, v in ticks.items():
                row[phase+"_"+k+"_us"] = round(v/scale, 3)
    print(tag, "steps", len(rows), "clock", hz, "lost", lost,
          "GC presence mismatches", sum(bool(r["pause_us"]) != bool(r["game_gc_us"]) for r in rows))
    print("runtime GC0 delta including first inter-step gap", sum(r["gc0"] for r in rows),
          "ETW starts within outer timestamps", starts)
    print("mean bytes per step", {k: round(mean(r[k] for r in rows)) for k in
                                 ("game_bytes", "map_bytes", "items_bytes", "power_bytes", "bytes", "expanded_bytes")})
    report(rows)
    allocs(folder, tag, rows, scale)
    delay_report(folder, tag, rows, scale, indexes)
    with open(folder/("joined-"+key), "w", newline="", encoding="utf-8") as f:
        out = csv.DictWriter(f, list(rows[0]))
        out.writeheader()
        out.writerows(rows)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("prefix", type=Path)
    parser.add_argument("-r", type=int, default=1)
    args = parser.parse_args()
    main(args.prefix, args.r)
