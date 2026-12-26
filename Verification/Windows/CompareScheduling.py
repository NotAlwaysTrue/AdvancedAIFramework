"""Compare balanced 3/6/12 inference priority trials after MeasureScheduling.py.
Each prefix must be from a separate completed -CostPriorityMatrix run.
Time statistics are microseconds. Files contain no unrelated process identities.
"""
import argparse
from collections import Counter, defaultdict
from pathlib import Path
from statistics import mean

import numpy as np

from MeasureScheduling import read, save


def label_order(s):
    return s[0], -int(s[1:])


def classify(rows):
    """Drop all six counterparts at the same decision offset on contamination."""
    if len(rows)%360:
        raise ValueError("Partial crossover cycle")
    flags=Counter()
    for base in range(0,len(rows),360):
        for k in range(0,60,6):
            waves=[rows[i:i+6] for i in range(base+k,base+360,60)]
            if len({w[0]["phase"] for w in waves})!=6:
                raise ValueError("Unbalanced matrix")
            for wave in waves:
                elapsed=sum(r["interval_us"] for r in wave)
                external=sum(r["outside_pct"]*r["interval_us"] for r in wave)/elapsed
                peak=max(max(r["outside_pct"],r["other_cpu_pct"]) for r in wave)
                build=sum(r["build_cpu_us"] for r in wave)
                host=sum(r.get("host_cpu_us",0) for r in wave)
                flags["hosts"]+=int(host>0)
                flags["waves"]+=1
                flags["build"]+=int(build>0)
                flags["burst"]+=int(peak>=35 or external>=25)
                for r in wave:
                    r["quiet"]=not build and not host and peak<35 and external<25
                    r["controlled"]=not build and peak<35 and external<25
                    r["low_host"]=r["controlled"] and host<0.1*elapsed
                    r["no_build"]=not build
            matched=all(w[0]["quiet"] for w in waves)
            low_host=all(w[0]["low_host"] for w in waves)
            controlled=all(w[0]["controlled"] for w in waves)
            flags["controlled"]+=6*int(controlled)
            flags["matched"]+=6*int(matched)
            flags["low_host"]+=6*int(low_host)
            for wave in waves:
                for r in wave:
                    r["matched"]=matched
                    r["low_host"]=low_host
                    r["controlled"]=controlled
    return flags


def trial(prefix):
    def path(suffix):
        return prefix.parent/(prefix.name+suffix)
    if not path("-buildcpu.csv").exists():
        raise ValueError("Missing scheduler build tracking")
    rows=read(path("-schedule.csv"))
    if not rows or len(rows)%2160 or {r["phase"] for r in rows}!={"N3","N6","N12","B3","B6","B12"}:
        raise ValueError("Expected a complete six-condition priority matrix")
    for i,r in enumerate(rows):
        if int(r["step"])!=i+1 or int(r["jobs"])!=(0 if i%6 else 12):
            raise ValueError(f"Wrong step or batch count at step {i+1}")
        for key in r.keys()-{"phase"}:
            r[key]=float(r[key])
        r.update(preempt_us=0.0,preempt_count=0,above=0,external_us=0.0)
    for gap in read(path("-gaps.csv")):
        r=rows[int(gap["step"])-1]
        if gap["state"] in ("1","3"):
            direct=float(gap["direct_job_ready_us"])
            if direct>0:
                r["preempt_us"]+=direct
                r["preempt_count"]+=1
                r["above"]+=int(int(gap["next_priority"])>int(gap["main_priority"]))
            if gap["peer"]=="external":
                r["external_us"]+=float(gap["ready_non_gc_us"])
    # Check wall-clock overlap, including descheduled workers, against cap.
    spans=defaultdict(list)
    expected=set()
    for j in read(prefix.parent/("workers-"+prefix.name+".csv")):
        step=int(j["step"])
        if not 1<=step<=len(rows):
            continue
        expected.add(int(j["iterations"]))
        spans[step].extend([(int(j["start"]),1),(int(j["end"]),-1)])
    if len(spans)!=len(rows)//6 or len(expected)!=1 or not min(expected):
        raise ValueError("Expected constant, positive work")
    for step,events in spans.items():
        cur=peak=0
        if len(events)!=24:
            raise ValueError(f"Missing worker event at step {step}")
        for _,delta in sorted(events):
            cur+=delta
            peak=max(peak,cur)
        r=rows[step-1]
        r["peak"]=peak
        if peak>int(r["phase"][1:]):
            raise ValueError(f"Concurrency exceeded at {step}")
    flags=classify(rows)
    print(prefix.name,dict(flags),"build_cpu_us",round(sum(r["build_cpu_us"] for r in rows),1))
    return rows,expected.pop()


def summarize(label,sieve,rows):
    groups=defaultdict(list)
    for r in rows:
        if sieve=="raw" or r[sieve]:
            groups[r["phase"]].append(r)
    for key in sorted(groups,key=label_order):
        g=groups[key]
        jobs=[r for r in g if r["jobs"]]
        def avg(k,src=g):
            return round(mean(r[k] for r in src),4)
        def p(k,src=g):
            return round(float(np.percentile([r[k] for r in src],99,method="inverted_cdf")),4)
        yield dict(trial=label,subset=sieve,phase=key,n=len(g),decisions=len(jobs),
                   peak=max(r["peak"] for r in jobs),ready=avg("ready_non_gc_us"),
                   ready99=p("ready_non_gc_us"),raw_ready99=p("game_ready_us"),
                   game=avg("game_us"),game99=p("game_us"),game_max=max(r["game_us"] for r in g),
                   over=sum(r["game_us"]>1e6/60 for r in g),
                   result=avg("last_job_us",jobs),result99=p("last_job_us",jobs),
                   direct=avg("direct_ready_us"),direct_max=max(r["direct_ready_us"] for r in g),
                   preempt=sum(r["preempt_count"] for r in g),higher=sum(r["above"] for r in g),
                   job_game99=p("game_us",jobs),job_ready99=p("ready_non_gc_us",jobs),
                   registry99=p("registry_us"),dispatch99=p("dispatch_us",jobs),
                   gc=avg("game_gc_us"),irq99=p("main_irq_us"),external=avg("other_cpu_pct"),
                   external_gap=avg("external_us"),map99=p("map_us"),items99=p("items_us"))


def main(prefixes,out):
    if len({p.resolve() for p in prefixes})!=len(prefixes):
        raise ValueError("A trial may only be included once")
    results=[]
    pooled=[]
    work=set()
    for prefix in prefixes:
        rows,iterations=trial(prefix)
        work.add(iterations)
        pooled.extend(rows)
        for sieve in ("raw","no_build","quiet","matched","low_host","controlled"):
            results.extend(summarize(prefix.name,sieve,rows))
    if len(work)!=1:
        raise ValueError("Do not pool different work sizes")
    for sieve in ("raw","no_build","quiet","matched","low_host","controlled"):
        results.extend(summarize("all",sieve,pooled))
    save(out,results)
    for r in results:
        if r["trial"]=="all" and r["subset"] in ("raw","matched","low_host","controlled"):
            print(*(r[k] for k in ("subset","phase","n","ready","ready99","game99",
                                    "over","direct","preempt","result99","external")))


if __name__=="__main__":
    parser=argparse.ArgumentParser(description=__doc__)
    parser.add_argument("prefix",type=Path,nargs="+")
    parser.add_argument("--out",type=Path,required=True)
    args=parser.parse_args()
    main(args.prefix,args.out)
