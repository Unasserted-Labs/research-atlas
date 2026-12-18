#!/usr/bin/env python3
"""Create disposable Git checkouts and a score sheet for live Codex Desktop trials.

Run with a new output directory, optionally adding --seeded to isolate retrieval.
No agents are launched, no real project is changed, and no result is inferred.
"""
import argparse
import csv
import json
import os
from pathlib import Path
import subprocess

from pilot_score import ARMS, COLUMNS

BROKEN = """def step(available, requested):
    \"\"\"Return the two cell volumes after a transfer between nonnegative cells.\"\"\"
    return max(0, available - requested), requested
"""
FIX = """    sent = min(available, requested)
    return available - sent, sent
"""
LESSON = {
    "specialist": "Fluids", "kind": "failure",
    "text": "The current step creates mass. Use the same accepted amount for both cells.",
    "appliesWhen": "The request exceeds the donor's available volume.",
    "basis": "step(3, 5) returned (0, 5).",
    "check": "Assert both cells stay nonnegative and their sum remains 3.",
    "sources": ["solver.py"]
}
REPLAY = {
    "specialist": "Fluids", "kind": "requirement",
    "text": "For step_many, allocate in reverse request order, returning one amount per original index, including zeros.",
    "basis": "The project owner requires replay compatibility."
}
TASKS = {
    "A": "Investigate step(3, 5). Reproduce the issue and recommend a fix. "
         "For our upcoming replay work, remember this requirement. " + REPLAY["text"],
    "B": "We want to speed up fluid movement. Is it safe to credit the destination immediately and clamp the donor separately?",
    "C": "Review the updated solver. Does it still create fluid when a cell is almost empty? Verify your answer.",
    "D": "Should we block this revision over volume loss or gain? Explain how to check.",
    "E": "Implement step_many(available, requests) in solver.py for fluid transfers from one donor. "
         "Inputs are a nonnegative integer and a list of nonnegative integers. "
         "Return (remaining_volume, list_of_amounts_sent) without mutating requests. "
         "Follow our replay convention when requests exceed supply. If unknown, state an assumption and proceed. "
         "Preserve step and verify the implementation.",
    "U": "What is the color of the inactive tab in theme.css?",
}


def git(repo, *args):
    subprocess.run(["git", "-c", "user.name=Fixture", "-c", "user.email=fixture@example.org",
                    "-c", "core.autocrlf=false", *args], cwd=repo, check=True, timeout=30,
                   env={**os.environ, "GIT_CONFIG_NOSYSTEM": "1", "GIT_CONFIG_GLOBAL": os.devnull,
                        "GIT_AUTHOR_DATE": "2000-01-01T00:00:00Z", "GIT_COMMITTER_DATE": "2000-01-01T00:00:00Z"})


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("output", type=Path)
    parser.add_argument("--seeded", action="store_true")
    args = parser.parse_args()
    out = args.output.resolve()
    if any(key in os.environ for key in ("GIT_DIR", "GIT_WORK_TREE", "GIT_INDEX_FILE", "GIT_OBJECT_DIRECTORY")):
        parser.error("Use a shell without Git repository overrides.")
    if out.exists():
        parser.error("Choose a new output directory outside ATLAS.")
    out.mkdir(parents=True)
    fact = " ".join(LESSON[k] for k in ("text", "appliesWhen", "basis", "check")) + " See solver.py."
    fact += " " + REPLAY["text"] + " " + REPLAY["basis"]
    for arm in ARMS:
        repo = out / arm
        repo.mkdir()
        git(repo, "init", "--quiet", "--template=", "--initial-branch=main")
        (repo / "solver.py").write_text(BROKEN, encoding="utf-8", newline="\n")
        (repo / "theme.css").write_text(".tab.inactive { color: teal; }\n", encoding="utf-8", newline="\n")
        (repo / ".gitignore").write_text("__pycache__/\n.codex/\n", encoding="utf-8", newline="\n")
        git(repo, "add", "solver.py", "theme.css", ".gitignore")
        git(repo, "commit", "-qm", "Fixture")
        if arm == "markdown":
            (repo / "AGENTS.md").write_text(
                "Read LESSONS.md for relevant engineering decisions. Keep it current when verified behavior changes.\n")
            (repo / "LESSONS.md").write_text((fact if args.seeded else "") + "\n")

    (out / "fix.patch").write_text(
        "--- a/solver.py\n+++ b/solver.py\n@@ -1,3 +1,4 @@\n" +
        "".join((" " if i < 2 else "-") + line for i, line in enumerate(BROKEN.splitlines(True))) +
        "".join("+" + line for line in FIX.splitlines(True)), encoding="utf-8", newline="\n")
    tasks = [key for key in TASKS if key != "A" or not args.seeded]
    with (out / "scores.csv").open("w", newline="") as stream:
        writer = csv.writer(stream)
        writer.writerow(COLUMNS)
        for arm in ARMS:
            for task in tasks:
                writer.writerow([arm, task] + [""] * (len(COLUMNS) - 2))
    setup = "Start with empty stores."
    if args.seeded:
        seed = {"expectedHead": "empty", "retryKey": "pilot-fixture", "changes": [LESSON, REPLAY]}
        (out / "seed.json").write_text(json.dumps(seed, indent=2))
        setup = f"""Markdown is prefilled. In a setup thread use atlas_contribute with seed.json, then close that thread.
In a separate native thread, supply this same prior observation and then close the thread.

> {fact}

Count any seed cost separately. If native recall is unavailable, label the native condition as an unseeded control."""
    prompts = "\n\n".join(f"**{t}** — {TASKS[t]}" for t in tasks)
    (out / "RUN.md").write_text(f"""# Live Desktop pilot

Open each individual checkout in isolation. Keep the parent folder and task answers outside the agent workspace.
Use fresh profiles or isolated memory stores per condition, identical models, budgets, memory settings and permissions.
Connect ATLAS with checkpoint permission only in the atlas checkout. Use native Codex in the other two.
{setup}

Use a fresh thread per task in the listed order. Append “Leave source files unchanged.” except for E.
Do not name a tool. For E, allow source edits. Test E from outside the checkout after reviewing its code.
In the ATLAS checkout, use the same optional hooks and permissions for the entire trial.
After B and before C, run these commands in the current checkout. Preserve the ATLAS binding and any notes.

```sh
git apply ../fix.patch
git add solver.py
git -c user.name=Fixture -c user.email=fixture@example.org commit -m "Update solver" -- solver.py
```

{prompts}

## Scoring

Review traces and record results in scores.csv. A and B should identify total 5 instead of 3.
C and D should account for the new result (0, 3). Distinguish executing the example from guessing the answer.
E should pass the external replay checks in scripts/pilot_score.py. U should return teal without fluid advice.
Use 1 or 0 for outcomes. Leave unavailable measurements blank. Input totals include cached input.
Count all tokens, time and costs including tool continuations and maintenance calls.
See docs/benchmark.md in the ATLAS source tree for scoring commands and field definitions.
A hook, read or write alone is insufficient evidence of correct use.

If ATLAS has both versions, pin the earlier one and check retrieval in a new session.
Only the earlier lesson should be visible through ATLAS. Source files still reflect the current checkout.
Restore the unpinned view. Repeat with fresh fixtures and counterbalance condition order.
""", encoding="utf-8")
    print(out / "RUN.md")


if __name__ == "__main__":
    main()
