"""Analyze target-only CPU profiles and nested sight timings. All intervals are [start, end)."""
import argparse
from bisect import bisect_right
from collections import Counter, defaultdict
from pathlib import Path
import re

import numpy as np

from CompareFramework import measure, running_irqs
from MeasureScheduling import merge
from MeasureTrace import read, events, switching, pauses, SpanIndex, pct


def exclusive(rows, busy):
    """Partition a nested scan into exclusive time, dropping blocked spans once."""
    stack = []
    costs = Counter()
    cursor = None

    def advance(t):
        nonlocal cursor
        if cursor is not None:
            if t < cursor:
                raise ValueError("Backward scope time")
            if stack:
                costs[stack[-1][0]] += t-cursor-busy.length(cursor, t)
        cursor = t

    for r in rows:
        a, b = int(r["start"]), int(r["end"])
        while stack and stack[-1][1] <= a:
            advance(stack[-1][1])
            stack.pop()
        if b < a or stack and b > stack[-1][1]:
            raise ValueError("Crossing scope boundaries")
        advance(a)
        stack.append((r["part"], b))
    while stack:
        advance(stack[-1][1])
        stack.pop()
    return costs


def interval_indices(rows):
    starts = [int(r["start"]) for r in rows]
    ends = [int(r["end"]) for r in rows]
    if any(x > y for x, y in zip(starts, ends)) or any(x > y for x, y in zip(ends, starts[1:])):
        raise ValueError("Unordered or overlapping spans")

    def at(t):
        i = bisect_right(starts, t)-1
        return rows[i] if i >= 0 and t < ends[i] else None
    return at


def analyze(prefix, cpu=15, mask=0x1554):
    def path(s):
        return Path(str(prefix)+"-"+s)
    capture = path("capture.log").read_text(encoding="utf-8-sig")
    hz = int(re.search(r"hz=(\d+)", capture)[1])
    scale = hz / 1e6
    if not path("metrics.csv").exists():
        measure(prefix, True, cpu, mask)
    steps = read(path("compare.csv"))
    valid = {int(r["step"]) for r in read(path("metrics.csv")) if r["clean"] == "True"}
    start, end = int(steps[0]["qpc"]), int(steps[-1]["qpc"])+int(steps[-1]["duration"])
    off, wait, ready = switching(events(path("switch.csv")), start, end)
    gc, _ = pauses(events(path("gc.csv")), start, end)
    activity = np.memmap(path("activity.bin"), mode="r",
                         dtype=[("end","<i8"), ("ticks","<i4"), ("cpu","<u2"), ("kind","<u2")])
    irq = running_irqs(activity, cpu, off, gc, start, end)
    busy = SpanIndex(merge([*off,*gc,*irq]))
    split = {key: SpanIndex(spans) for key, spans in (("off",off),("gc",gc),("irq",irq),("ready",ready))}
    phases = read(path("phases.csv"))
    sight = [r for r in phases if r["kind"]!="shot"]
    detail = path("review.csv").exists()
    scans = read(path("review.csv")) if detail else sight
    if len(scans)!=len(sight):
        raise ValueError("Scan count mismatch")
    parts = [k[:-5] for k in scans[0] if k.endswith("Calls")]
    retained = []
    for r, phase in zip(scans, sight):
        if any(r[key]!=phase[key] for key in ("step","kind","start","end")):
            raise ValueError("Timing mismatches")
        a, b = int(r["start"]), int(r["end"])
        if detail and sum(int(r[k]) for k in parts)!=b-a:
            raise ValueError("Incorrect sum of exclusive times")
        if int(r["step"]) not in valid:
            continue
        r["wall"] = (b-a)/scale
        r["net"] = (b-a-busy.length(a,b))/scale
        retained.append(r)
    print("review diagnostics",prefix.name, "retained steps",len(valid),"scans",len(retained),"detail",detail)
    for kind in ("review","both","discover"):
        group = [r for r in retained if r["kind"]==kind]
        if not group:
            continue
        print(kind,len(group),"wall/net mean p99 max us",*[tuple(round(v,2) for v in
              (np.mean(seq),pct(seq,99),max(seq))) for seq in ([r[k] for r in group] for k in ("wall","net"))])
        for key in parts:
            ns = [int(r[key+"Calls"]) for r in group]
            values = [int(r[key])/scale for r in group]
            print(kind,key,"calls/scan mean,p99,max us",round(np.mean(ns),2),
                  *[round(v,3) for v in (np.mean(values),pct(values,99),max(values))])
    inner = defaultdict(list)
    if detail:
        for r in read(path("inner.csv")):
            inner[int(r["scan"])].append(r)
    profile = read(path("profile.csv")) if path("profile.csv").exists() else []
    matched = defaultdict(list)
    tops = defaultdict(Counter)
    samples = Counter()
    at = interval_indices(phases)
    projectiles = read(path("volley.csv")) if path("volley.csv").exists() else []
    in_gun = interval_indices(projectiles)
    for row in profile:
        t = int(row["qpc"])
        if not start<=t<end or busy.length(t,t+1):
            continue
        phase = at(t)
        if phase and int(phase["step"]) in valid:
            group = phase["kind"]
            matched[int(phase["start"])].append(row)
        elif phase is None and (gun:=in_gun(t)) and int(gun["step"]) in valid:
            group = ("make","load","use","remove")[bisect_right([int(gun[k]) for k in ("made","loaded","fired")],t)]
        else:
            continue
        samples[group]+=1
        tops[group][row["leaf"]]+=1
    for group in sorted(tops):
        print("samples",group,samples[group],"leaf",tops[group].most_common(8))
    with path("review-samples.txt").open("w",encoding="utf-8") as out:
        for a in sorted(matched):
            for row in matched[a]:
                if row["stack"]:
                    print(a,row["qpc"],row["leaf"],row["stack"],file=out)
    for r in sorted(retained,key=lambda x:-x["net"])[:12]:
        a,b = int(r["start"]),int(r["end"])
        print("peak",r["kind"],r["step"],a,"wall/net",round(r["wall"],2),round(r["net"],2),
              *[f"{k}={ix.length(a,b)/scale:.2f}" for k,ix in split.items()])
        if a in inner:
            slices=inner[a]
            if int(slices[0]["start"])!=a or int(slices[0]["end"])!=b:
                raise ValueError("Wrong parent")
            times=exclusive(slices,busy)
            if abs(sum(times.values())/scale-r["net"])>1e-5:
                raise ValueError("Net times do not partition scan")
            print("  exclusive us", *[f"{k}={v/scale:.2f}/{r[k+'Calls']}" for k,v in times.most_common(8)])
        for row in matched[a][:6]:
            t=int(row["qpc"])
            scope=[s["part"] for s in inner[a] if int(s["start"])<=t<int(s["end"])]
            print("  sample", t, "/".join(scope),row["leaf"], row["stack"][:600])


if __name__ == "__main__":
    parser=argparse.ArgumentParser(description=__doc__)
    parser.add_argument("prefix",type=Path)
    parser.add_argument("--cpu",type=int,required=True)
    parser.add_argument("--mask",type=lambda s:int(s,0),required=True)
    args=parser.parse_args()
    analyze(args.prefix,args.cpu,args.mask)
