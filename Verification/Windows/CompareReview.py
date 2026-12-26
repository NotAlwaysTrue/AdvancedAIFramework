"""Compare the two dense-review thresholds in a single -CostCompareReview capture."""
import argparse
import re
from pathlib import Path

import numpy as np

from CompareFramework import measure


def blocks(clean):
    if len(clean) == 0 or len(clean) % 48:
        raise ValueError("Expected full 48-step sequences")
    # Keep a whole ABBA sequence or neither arm. Each block includes two
    # decisions, three volleys and four dense visual reviews.
    ix = np.arange(len(clean)).reshape(-1, 48)[clean.reshape(-1, 48).all(axis=1)]
    if not len(ix):
        raise ValueError("No clean ABBA sequences")
    return np.hstack((ix[:, :12], ix[:, 36:])), ix[:, 12:36]


def compare(result):
    late, early = blocks(result["clean"])
    print(f"retained {len(late)} of {len(result['clean'])//48} cycles, {late.size} steps per arm")
    print("values in us, differences are early minus delayed")
    rng = np.random.default_rng(726)
    draws = rng.integers(len(late), size=(2000, len(late)))
    for phase, stride in (("all", 1), ("dense", 3)):
        for field in ("sight", "main", "plugin_residual", "game", "map", "gc", "ready"):
            a, b = (result[field][ix[:, ::stride]] for ix in (late, early))
            diff = b.mean(axis=1) - a.mean(axis=1)
            lo, hi = np.percentile(diff[draws].mean(axis=1), [2.5, 97.5])
            p, q = (np.percentile(v, 99, method="inverted_cdf") for v in (a, b))
            print(f"{phase:5} {field:15} mean {a.mean():.2f} {b.mean():.2f} "
                  f"diff {diff.mean():+.2f} [{lo:+.2f},{hi:+.2f}] p99 {p:.2f} {q:.2f} "
                  f"faster cycles {(diff < 0).sum()}/{len(late)}")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("prefix", type=Path)
    parser.add_argument("--log", type=Path)
    args = parser.parse_args()
    log = (args.log or Path(str(args.prefix)+".log")).read_text(encoding="utf-8-sig")
    if not log.startswith("RUN "+args.prefix.name+" ") or not all(s in log for s in (
        "RUNMODE On AAF=True", "traceSight=False", "errors=0 skipped=0", "DONE perceptioncost"
    )):
        raise ValueError("Expected a matching completed On run without lost decisions or per-ray hooks")
    match = re.search(r"REVIEW ABBA block=12 delayed=([1-9]\d*) early=([1-9]\d*)", log)
    if not match:
        raise ValueError("Both review thresholds must run")
    print(match[0])
    compare(measure(args.prefix, strict=True))


if __name__ == "__main__":
    main()
