"""Join an isolated -CostScheduling run. Requires Python 3 and NumPy.
Run MeasureTrace.py first, then python MeasureScheduling.py <same prefix>.
All exported durations use us. CPU percentages are across logical processors.
"""
import argparse
import csv
import re
from bisect import bisect_left, bisect_right
from collections import Counter, defaultdict
from pathlib import Path

import numpy as np

from MeasureTrace import events, read, pauses, SpanIndex, intersect, switching


def save(path, rows):
    with path.open("w", newline="", encoding="utf-8") as f:
        out = csv.DictWriter(f, list(rows[0]))
        out.writeheader()
        out.writerows(rows)


def merge(intervals):
    result = []
    for a, b in sorted(intervals):
        if b <= a:
            continue
        if not result or a > result[-1][1]:
            result.append((a, b))
        else:
            result[-1] = (result[-1][0], max(result[-1][1], b))
    return result


class Timeline:
    """Prefix sums over the union. DPC and ISR can nest and overlap busy time."""
    def __init__(self, data):
        ends = data["end"]
        starts = ends-data["ticks"]
        order = starts.argsort(kind="stable")
        starts, ends = starts[order], np.maximum.accumulate(ends[order])
        if not len(ends):
            self.s = self.e = np.zeros(0, dtype=np.int64)
        else:
            ix = np.flatnonzero(np.r_[True, starts[1:] > ends[:-1]])
            self.s, self.e = starts[ix], ends[np.r_[ix[1:]-1, len(ends)-1]]
        self.acc = np.r_[0, np.cumsum(self.e-self.s)]

    def before(self, t):
        i = np.searchsorted(self.e, t, side="right")
        return self.acc[i]+np.maximum(0, t-np.r_[self.s, 2**62][i])

    def lengths(self, a, b):
        return self.before(b)-self.before(a)


def worker_runs(jobs, scheduled):
    """Only portions of an OS time slice inside an actual AAF job count."""
    by_tid = defaultdict(list)
    for r in jobs:
        by_tid[int(r["tid"])].append((int(r["start"]), int(r["end"])))
    indexes = {tid: SpanIndex(sorted(spans)) for tid, spans in by_tid.items()}
    portions, worker_slices = [], {}
    for r in scheduled:
        tid = int(r["tid"])
        if tid not in indexes:
            continue
        a, b = int(r["start"]), int(r["end"])
        ix = indexes[tid]
        amount = ix.length(a, b)
        if not amount:
            continue
        worker_slices[(a, tid)] = []
        i = bisect_right(ix.ends, a)
        while i < len(ix.starts) and ix.starts[i] < b:
            lo, hi = max(ix.starts[i], a), min(ix.ends[i], b)
            worker_slices[a,tid].append((lo,hi))
            portions.append((lo, hi, tid, int(r["cpu"])))
            i += 1
    return portions, worker_slices


def main(prefix):
    folder, tag = prefix.parent, prefix.name
    path = lambda suffix: folder/(tag+suffix)
    log = path("-capture.log").read_text(encoding="utf-8-sig")
    def number(key):
        return int(re.search(r"\b"+key+r"=(\d+)", log)[1])
    scale = number("hz")/1e6
    pid, tid, cpus = number("pid"), number("tid"), number("cpu")
    if number("lost") or number("invalid") or number("discontinuities"):
        raise ValueError("Incomplete kernel capture")
    rows = read(folder/("joined-"+tag+"-32-1.csv"))
    starts = np.array([int(r["game_qpc"]) for r in rows])
    ends = starts+np.rint([float(r["game_us"])*scale for r in rows]).astype(np.int64)
    first, last = int(starts[0]), int(ends[-1])
    sw = events(path("-switch.csv"))
    off, wait, ready = switching(sw, first, last)
    gc, _ = pauses(events(path("-gc.csv")), first, last)
    gc_ix, ready_ix = SpanIndex(gc), SpanIndex(ready)
    ready_gc = SpanIndex(intersect(ready, gc))
    jobs = read(folder/("workers-"+tag+".csv"))
    jobs = [r for r in jobs if 1 <= int(r["step"]) <= len(rows)]
    game = read(path("-gamecpu.csv"))
    portions, worker_slices = worker_runs(jobs, game)
    worker_ix = SpanIndex(merge((a,b) for a,b,_,_ in portions))
    worker_ready = SpanIndex(intersect(ready, list(zip(worker_ix.starts, worker_ix.ends))))
    matrix = any(int(j.get("mode", 0))>=10 for j in jobs)
    paired = any(int(j.get("mode", 0)) for j in jobs)
    if matrix:
        if len(rows)%2160 or not path("-buildcpu.csv").is_file():
            raise ValueError("Incomplete scheduling matrix")
        first_mode = {int(j["mode"]) for j in jobs if int(j["step"])==1}
        if first_mode not in ({10},{12}):
            raise ValueError("Unknown matrix order")
        reverse = first_mode=={12}
    varying_work = any(int(j['iterations']) for j in jobs)
    real_steps = defaultdict(list)
    for j in jobs:
        real_steps[int(j["step"])].append(j)
    if not portions or any(sum(int(j["members"]) for j in real_steps[i]) != int(r["decisions"])
                           for i,r in enumerate(rows,1)):
        raise ValueError("Job/member counts do not match captures")
    peer = {}
    for p in events(path("-peers.csv")):
        out = int(p["out_tid"]) == tid
        key = (int(p["qpc"]), "out" if out else "in", int(p["cpu"]))
        peer[key] = p
    gaps = []
    left = None
    for e in sw:
        t = int(e["qpc"])
        if e["op"]=="out":
            left = e
        if e["op"]!="in" or left is None:
            continue
        a, b = int(left["qpc"]), t
        i = bisect_right(starts, a)-1
        if i >= 0 and a < ends[i] and b > a:
            origin, dest = int(left["cpu"]), int(e["cpu"])
            p = peer[a,"out",origin]
            q = peer[b,"in",dest]
            next_tid, next_pid = int(p["in_tid"]), int(p["in_pid"])
            runs_job = (a, next_tid) in worker_slices
            coincident = sum(ready_ix.length(x,min(y,b))-ready_gc.length(x,min(y,b))
                             for x,y in worker_slices.get((a,next_tid),[]) if x<b)
            who = ("worker" if runs_job else "game" if next_pid==pid else "idle" if next_pid==0
                   else "system" if next_pid==4 else "unknown" if next_pid<0
                   else "trace" if p["in_name"].lower().split(".")[0]=="simtrace" else "external")
            gaps.append(dict(step=i+1,start=a,end=b,src=origin,dst=dest,main_pid=pid,main_tid=tid,
                             main_priority=int(p["out_priority"]),
                             next_tid=next_tid,next_pid=next_pid,next_name=p["in_name"],next_priority=int(p["in_priority"]),
                             previous_tid=q["out_tid"],previous_pid=q["out_pid"],previous_name=q["out_name"],
                             previous_priority=q["out_priority"],resume_priority=q["in_priority"],
                             state=left["state"],reason=left["reason"],peer=who,
                             direct_job_ready_us=coincident/scale,off_us=(b-a)/scale,ready_us=ready_ix.length(a,b)/scale,
                             ready_non_gc_us=(ready_ix.length(a,b)-ready_gc.length(a,b))/scale,
                             gc_us=gc_ix.length(a,b)/scale,worker_overlap_us=worker_ix.length(a,b)/scale,
                             worker_ready_us=worker_ready.length(a,b)/scale))
        left = None
    print("job count",len(jobs),"tids",len(set(j["tid"] for j in jobs)),
          "scheduled worker slices",len(portions),"game peers",Counter(g["peer"] for g in gaps))
    activity = np.fromfile(path("-activity.bin"),
                           dtype=[("end","<i8"),("ticks","<i4"),("cpu","<u2"),("kind","<u2")])
    print("intervals by type",np.bincount(activity["kind"]))
    if len(np.unique(activity["kind"]))<3 or np.any(activity["ticks"]<0):
        raise ValueError("Missing IRQs or invalid intervals")
    gaps_start = np.array([g["start"] for g in gaps])
    gaps_end = np.array([g["end"] for g in gaps])
    origins = np.array([g["src"] for g in gaps])
    dests = np.array([g["dst"] for g in gaps])
    load = np.zeros(len(starts))
    irq = np.zeros(len(starts))
    gap_load = np.zeros(len(gaps))
    per_cpu = []
    # Use the actual time on each logical processor, including migrations.
    main = [r for r in game if int(r["tid"])==tid]
    run_cpu, run_a, run_b = [np.array([int(r[k]) for r in main]) for k in ("cpu","start","end")]
    main_irq = np.zeros(len(starts))
    # Subtract scheduled game intervals to see bursts of load outside the
    # target. Interrupts while idle still count. Missing owners remain outside.
    target = np.array([(int(r["end"]), int(r["end"])-int(r["start"]), int(r["cpu"]))
                       for r in game], dtype=[("end","<i8"),("ticks","<i8"),("cpu","<u2")])
    game_load = np.zeros(len(starts))
    # Cover the gap between updates too, including jobs running after GameScreen.Update.
    period_end = np.r_[starts[1:],ends[-1]]
    other = np.zeros(len(starts))
    build = np.zeros(len(starts))
    host = np.zeros(len(starts))
    if path("-buildcpu.csv").is_file():
        for r in read(path("-buildcpu.csv")):
            stream=host if int(r.get("host",0)) else build
            a,b=int(r["start"]),int(r["end"])
            if b<a:
                raise ValueError("Negative build CPU interval")
            i=max(0,bisect_right(starts,a)-1)
            while i<len(starts) and starts[i]<b:
                stream[i]+=max(0,min(b,period_end[i])-max(a,starts[i]))
                i+=1
    for cpu in sorted(np.unique(activity["cpu"])):
        local = activity[activity["cpu"]==cpu]
        busy = Timeline(local)
        load += busy.lengths(starts,ends)
        target_cpu = Timeline(target[target["cpu"]==cpu])
        game_load += target_cpu.lengths(starts,ends)
        other += busy.lengths(starts,period_end)-target_cpu.lengths(starts,period_end)
        gap_load += busy.lengths(gaps_start,gaps_end)
        interrupts = Timeline(local[local["kind"]>0])
        irq += interrupts.lengths(starts,ends)
        sel = run_cpu==cpu
        overlap = SpanIndex(intersect(sorted(zip(run_a[sel],run_b[sel])), list(zip(interrupts.s,interrupts.e))))
        main_irq += np.array([overlap.length(a,b) for a,b in zip(starts,ends)])
        for label, mask in [("src",origins==cpu),("dst",dests==cpu)]:
            for ix, ticks in zip(np.flatnonzero(mask),interrupts.lengths(gaps_start[mask],gaps_end[mask])):
                gaps[ix][label+"_irq_us"]=round(float(ticks)/scale,3)
        dpc = Timeline(local[local["kind"]==1])
        isr = Timeline(local[local["kind"]==2])
        def pct(t):
            return round(float(t.lengths(first,last))*100/(last-first),4)
        per_cpu.append(dict(cpu=cpu,utilization=pct(busy),dpc=pct(dpc),isr=pct(isr),
                            combined=pct(interrupts),dpc_max_us=max(dpc.e-dpc.s,default=0)/scale,
                            isr_max_us=max(isr.e-isr.s,default=0)/scale))
    if np.any(period_end<ends) or np.any(other<0) or np.any(other>cpus*(period_end-starts)):
        raise ValueError("Invalid inter-update coverage")
    if np.any(game_load>load) or np.any(load>cpus*(ends-starts)):
        raise ValueError("Invalid processor occupancy")
    if len(per_cpu)!=cpus:
        raise ValueError("Missing CPU intervals")
    by_step=defaultdict(list)
    for j,g in enumerate(gaps):
        g["load_pct"]=round(float(gap_load[j])*100/(cpus*(g["end"]-g["start"])),2)
        by_step[g["step"]].append(g)
    result=[]
    total_work=sum(b-a for a,b,*_ in portions)
    print("worker CPU ms",round(total_work/scale/1000,2),
          "max CPU",max(p["utilization"] for p in per_cpu),"CPU avg",
          round(sum(p["utilization"] for p in per_cpu)/cpus,3))
    for n,(row,a,b) in enumerate(zip(rows,starts,ends),1):
        batch=real_steps[n]
        detail=by_step[n]
        phase = "heavy" if ((n-1)//60)%4 in (1,2) else "light"
        if matrix:
            block=((n-1)//60)%36
            if reverse:
                block=35-block
            ix=([0,1,5,2,4,3][block%6]+block//6)%6
            phase=("N" if ix<3 else "B")+str(12>>(ix%3))
            if len(batch)!=(12 if n%6==1 else 0) or any(
                    int(j["mode"])!=10+ix or int(j["iterations"])<=0 or
                    int(j["priority"])!=(2 if ix<3 else 1) for j in batch):
                raise ValueError(f"Wrong matrix mode, priority or job count at step {n}: {batch[:1]}")
        elif paired:
            mode = 2 if phase=="heavy" else 1
            phase = "limited" if mode==2 else "full"
            if any(int(j["mode"])!=mode or int(j["iterations"])<=0 for j in batch):
                raise ValueError(f"Unexpected crossover at step {n}")
        elif varying_work and any((int(j["iterations"])>0) != (phase=="heavy") for j in batch):
            raise ValueError(f"Unexpected worker load at step {n}")
        sample=dict(step=n,phase=phase if varying_work else "constant",
                    jobs=len(batch),members=sum(int(j["members"]) for j in batch),
                    max_job_us=max(((int(j["end"])-int(j["start"]))/scale for j in batch),default=0),
                    last_job_us=(max(int(j["end"]) for j in batch)-a)/scale if batch else 0,
                    cpu_pct=100*load[n-1]/(cpus*(b-a)),irq_pct=100*irq[n-1]/(cpus*(b-a)),
                    other_cpu_pct=100*(load[n-1]-game_load[n-1])/(cpus*(b-a)),
                    interval_us=(period_end[n-1]-a)/scale,build_cpu_us=build[n-1]/scale,host_cpu_us=host[n-1]/scale,
                    outside_pct=100*other[n-1]/(cpus*(period_end[n-1]-a)),
                    main_irq_us=main_irq[n-1]/scale,worker_us=worker_ix.length(a,b)/scale,
                    worker_ready_us=worker_ready.length(a,b)/scale,ready_non_gc_us=(ready_ix.length(a,b)-ready_gc.length(a,b))/scale,
                    switches=len(detail),to_worker=sum(g["peer"]=="worker" for g in detail),
                    direct_ready_us=sum(g["direct_job_ready_us"] for g in detail),
                    **{k:float(row[k]) for k in ("game_us","game_off_us","game_ready_us","game_wait_us","game_gc_us",
                                                 "game_outside_us","game_residual_us","map_us","items_us","registry_us",
                                                 "framework_us","dispatch_us","bytes","shots")})
        if abs(sum(g["off_us"] for g in detail)-sample["game_off_us"])>.01:
            raise ValueError(f"Main-thread switch mismatch at step {n}")
        result.append({k:round(v,4) if isinstance(v,float) else v for k,v in sample.items()})
    save(path("-cpu.csv"),per_cpu)
    save(path("-gaps.csv"),gaps)
    save(path("-schedule.csv"),result)
    save(path("-workcpu.csv"),[dict(start=a,end=b,tid=t,cpu=c) for a,b,t,c in portions])
    groups = sorted({r["phase"] for r in result})
    for group in groups:
        rr=[r for r in result if r["phase"]==group]
        print(group, "steps",len(rr),"over",sum(r["game_us"]>1e6/60 for r in rr))
        for k in ("game_us","game_ready_us","ready_non_gc_us","worker_ready_us","direct_ready_us","main_irq_us",
                  "cpu_pct","registry_us","dispatch_us","last_job_us"):
            values=np.array([r[k] for r in rr if k!="last_job_us" or r["jobs"]])
            print(k, "mean/P99/max",np.round([values.mean(),np.percentile(values,99,method="inverted_cdf"),values.max()],3))


if __name__=="__main__":
    parser=argparse.ArgumentParser(description=__doc__)
    parser.add_argument("prefix",type=Path)
    main(parser.parse_args().prefix)
