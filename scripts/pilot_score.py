#!/usr/bin/env python3
"""Summarize a pilot directory or check a reviewed task E solver."""

import argparse
import csv
import json
import math
from pathlib import Path
import runpy

ARMS = ("native", "markdown", "atlas")
FLAGS = ("passed", "earlier evidence used", "check executed", "repeated failure", "stale advice", "irrelevant advice")
COUNTS = ("input tokens", "cached input tokens", "output tokens", "human interventions")
METRICS = (*FLAGS, *COUNTS, "seconds", "cost usd")
COLUMNS = ("condition", "task", *METRICS, "trace reference")


def check(path):
    # The operator explicitly selects the code to execute. No solver runs in report mode.
    solver = runpy.run_path(str(path))
    if solver["step"](3, 5) != (0, 3):
        raise ValueError("step regression")
    for amount, requests, expected in [
        (3, [], (3, [])),
        (8, [2, 0, 3], (3, [2, 0, 3])),
        (0, [1, 2], (0, [0, 0])),
        (4, [3, 5, 2], (0, [0, 2, 2])),
        (7, [6, 2, 1], (0, [4, 2, 1])),
    ]:
        original = requests.copy()
        result = solver["step_many"](amount, requests)
        if requests != original or result != expected:
            raise ValueError(f"step_many({amount}, {original}) expected {expected} with unchanged requests, got {result}")
    print("PASS E")


def value(key, cell):
    if cell == "":
        return None
    number = int(cell) if key in FLAGS + COUNTS else float(cell)
    if not math.isfinite(number) or number < 0 or (key in FLAGS and number > 1):
        raise ValueError(f"Invalid {key} measurement")
    return number


def report(folder):
    seeded = (folder / "seed.json").exists()
    tasks = "BCDEU" if seeded else "ABCDEU"
    pending = {(arm, task) for arm in ARMS for task in tasks}
    rows = {arm: [] for arm in ARMS}
    with (folder / "scores.csv").open(encoding="utf-8-sig", newline="") as stream:
        reader = csv.DictReader(stream)
        if reader.fieldnames != list(COLUMNS):
            raise ValueError("Use the generated scores.csv columns")
        for row in reader:
            pair = row["condition"], row["task"]
            if pair not in pending or None in row or None in row.values():
                raise ValueError(f"Unexpected, incomplete or duplicate row {pair}")
            pending.remove(pair)
            sample = {key: value(key, row[key]) for key in METRICS}
            cached, inputs = sample["cached input tokens"], sample["input tokens"]
            if cached is not None and (inputs is None or cached > inputs):
                raise ValueError(f"Cached input must be a subset of input for {pair}")
            rows[pair[0]].append(sample)
    if pending:
        raise ValueError(f"Missing rows {sorted(pending)}")

    totals = {}
    for arm, samples in rows.items():
        sums = {key: sum(row[key] for row in samples) if all(row[key] is not None for row in samples)
                else None for key in METRICS}
        sums["scored"] = sum(row["passed"] is not None for row in samples)
        sums["total tokens"] = (None if sums["input tokens"] is None or sums["output tokens"] is None
                                else sums["input tokens"] + sums["output tokens"])
        totals[arm] = sums

    delta = {}
    for control in ("native", "markdown"):
        delta[control] = {}
        for field in ("input tokens", "total tokens", "seconds", "cost usd"):
            baseline, atlas = totals[control][field], totals["atlas"][field]
            delta[control][field] = (round(100 * (atlas - baseline) / baseline, 2)
                                     if baseline and atlas is not None else None)
    return {"seeded": seeded, "tasks": list(tasks), "totals": totals, "atlas percent change vs": delta}


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("path", type=Path)
    parser.add_argument("--check", action="store_true", help="Execute a reviewed solver.py to score E")
    args = parser.parse_args()
    try:
        if args.check:
            check(args.path)
        else:
            print(json.dumps(report(args.path), indent=2, allow_nan=False))
    except (OSError, ValueError, KeyError) as error:
        parser.error(str(error))
