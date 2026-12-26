"""Recompute main-thread latency from one or more perceptioncost logs and their sibling CSVs."""
import argparse
import csv
from math import ceil
from pathlib import Path
from statistics import mean, median
import sys


def profile_rows(path, mode, steps, compare_targets=False):
    detail = path.with_name("detail-" + path.name)
    with detail.open(encoding="utf-8-sig", newline="") as stream:
        rows = [{k: float(v) for k, v in row.items()} for row in csv.DictReader(stream)]
    if len(rows) != len(steps):
        raise ValueError(f"Unmatched timing files for {path}")
    for step, row in zip(steps, rows):
        step.update(row)
        if (abs(sum(row[k] for k in ("before_power_us", "power_us", "after_power_us")) - step["map_us"]) > .05 or
                row["rays_us"] > step["sight_us"] + .05 or row["display_us"] > step["devices_us"] + .05 or
                row["fire_us"] + .05 < step["shot_us"] or
                row["fire_us"] + step["map_us"] + step["characters_us"] + step["plugin_us"] > step["game_us"] + .05):
            raise ValueError(f"Inconsistent nested timings in {detail}")
    paired = any(s.get("full_ray") for s in steps)
    if paired and (len(steps) % 48 or any(s["full_ray"] != (i // 12 % 4 in (0, 3)) for i, s in enumerate(steps))):
        raise ValueError(f"Unbalanced ray comparison in {detail}")
    if compare_targets and not paired:
        raise ValueError(f"Missing target comparison groups in {detail}")
    labels = ("per-target", "per-pass") if compare_targets else ("full", "candidate")
    for full in ([True, False] if paired else [False]):
        group = [s for s in steps if bool(s.get("full_ray")) == full]
        result = dict(file=path.name, mode=mode, rays=labels[0 if full else 1] if paired else "default",
                      steps=len(group), shots=int(sum(s["shots"] for s in group)),
                      decisions=int(sum(s["decisions"] for s in group)),
                      over_60hz=sum(s["game_us"] > 1e6 / 60 for s in group),
                      over_with_pause=sum(s["game_us"] > 1e6 / 60 and s["pause_us"] > 0 for s in group))
        for key in ("game_us", "framework_us", "map_us", "before_power_us", "power_us", "after_power_us",
                    "fire_us", "shot_us", "sight_us", "rays_us", "los", "devices_us", "display_us", "hearing_us",
                    "pause_us", "gap_pause_us", "registry_pause_us", "map_pause_us", "game_bytes", "map_bytes",
                    "framework_bytes", "expanded_bytes", "process_bytes"):
            values = sorted(s[key] for s in group)
            result[key + "_avg"] = round(mean(values), 2)
            for p in (95, 99):
                result[f"{key}_p{p}"] = values[ceil(len(values) * p / 100) - 1]
        if "items_us" in group[0]:
            for s in group:
                tail = sum(s[k] for k in ("conditions_us", "items_us", "client_us", "tail_us"))
                if (abs(tail - s["after_power_us"]) > .05 or s["items_cycles"] <= 0 or
                        s["power_cycles"] + s["items_cycles"] > s["map_cycles"] or
                        s["items_pause_us"] > s["map_pause_us"] + .05):
                    raise ValueError(f"Inconsistent map counters in {detail}")
            for key in ("conditions_us", "items_us", "client_us", "tail_us", "items_pause_us", "first_display_us",
                        "items_bytes", "power_bytes", "map_cycles", "items_cycles", "power_cycles"):
                values = sorted(s[key] for s in group)
                result[key + "_avg"] = round(mean(values), 2)
                result[key + "_p95"] = values[ceil(len(values) * .95) - 1]
                result[key + "_max"] = values[-1]
        yield result


def runs(log, profile=False):
    lines = log.read_text(encoding="utf-8-sig").splitlines()
    if "DONE perceptioncost" not in lines or any(s.startswith(("UNAVAILABLE", "ERROR")) for s in lines):
        raise ValueError(f"Missing completion or counters in {log}")
    if any(line.startswith("RAYS ") for line in lines):
        raise ValueError(f"Visibility comparison repeats each query and cannot measure performance: {log}")
    tag = next(line.split()[1] for line in lines if line.startswith("RUN perceptioncost-"))
    mode = next(line.split()[1] for line in lines if line.startswith("PROFILE "))
    loads = [dict(field.split("=", 1) for field in line.split()[1:]) for line in lines if line.startswith("STRESS ")]
    costs = [dict(field.split("=", 1) for field in line.split()[1:]) for line in lines if line.startswith("COST ")]
    if not costs:
        raise ValueError(f"No timings in {log}")
    if mode in {"barrage", "panels", "giant", "combined", "surge"} and len(loads) != len(costs):
        raise ValueError(f"Missing stress counters in {log}")
    for i, cost in enumerate(costs):
        count = int(cost["n"])
        path = log.with_name(f"{tag}-{count}-{cost['repeat']}.csv")
        with path.open(encoding="utf-8-sig", newline="") as stream:
            steps = [{k: float(v) for k, v in row.items()} for row in csv.DictReader(stream)]
        if len(steps) != int(cost["steps"]) or not all(row["game_us"] > 0 for row in steps):
            raise ValueError(f"Incomplete trial {path}")
        row = dict(file=path.name, mode=mode, members=count, repeat=cost["repeat"], steps=len(steps))
        # The test launches are in GameScreen.Update before registry work. They never nest
        # in Tick. Sum matched samples first so bursts are visible in the tail.
        for step in steps:
            step["shot_us"] = step.get("shot_us", 0.)
            step["framework_us"] = step["registry_us"] + step["shot_us"]
            step["framework_bytes"] = step["bytes"] + step.get("shot_bytes", 0.)
        row["shots"] = int(sum(step.get("shots", 0) for step in steps))
        row["firing_steps"] = sum(step.get("shots", 0) > 0 for step in steps)
        load = loads[i] if loads else {}
        for field in ("rooms", "shot_events", "operators", "full", "incomplete", "initial_gaps", "initial_lost"):
            row[field] = load.get(field, "")
        if load and (int(load["shots"]) != row["shots"] or load["repeat"] != cost["repeat"] or
                     any(step["shot_us"] <= 0 for step in steps if step["shots"])):
            raise ValueError(f"Missing or inconsistent launch timings in {path}")
        if profile:
            yield from profile_rows(path, mode, steps, "COMPARE per-target vs per-pass" in lines)
            continue
        for key in ("registry_us", "game_us", "sight_us", "capture_us", "los", "bytes",
                    "hearing_us", "devices_us", "execute_us", "dispatch_us",
                    "shot_us", "framework_us", "framework_bytes", "map_us", "characters_us", "plugin_us"):
            if key not in steps[0] or (key in ("map_us", "characters_us", "plugin_us") and mode != "surge"):
                for suffix in ("avg", "p50", "p95", "p99", "max"):
                    row[f"{key}_{suffix}"] = ""
                continue
            values = sorted(step[key] for step in steps)
            row[key+"_avg"] = round(mean(values), 2)
            row[key+"_p50"] = round(median(values), 2)
            for percentile in (95, 99):
                row[f"{key}_p{percentile}"] = values[ceil(percentile * len(values) / 100) - 1]
            row[key+"_max"] = values[-1]
        for key in ("registry_us", "game_us", "framework_us"):
            row[key+"_over_60hz"] = sum(step[key] > 1e6 / 60 for step in steps)
        row["los_per_member_step"] = round(mean(s["los"] for s in steps) / count, 3)
        decisions = int(sum(s["decisions"] for s in steps))
        row["decisions"] = decisions
        # This includes simulation work performed on a decision step.
        row["decision_step_bytes_per_capture"] = (
            round(sum(s["bytes"] for s in steps if s["decisions"]) / decisions, 1) if decisions else ""
        )
        for field in ("gc0", "applied", "received", "skipped", "faults", "timeouts", "lost"):
            row[field] = cost[field]
        yield row


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("logs", type=Path, nargs="+")
    parser.add_argument("--profile", action="store_true", help="join detailed samples and split paired runs")
    args = parser.parse_args()
    rows = [row for log in args.logs for row in runs(log, args.profile)]
    writer = csv.DictWriter(sys.stdout, fieldnames=dict.fromkeys(k for r in rows for k in r), lineterminator="\n")
    writer.writeheader()
    writer.writerows(rows)


if __name__ == "__main__":
    main()
