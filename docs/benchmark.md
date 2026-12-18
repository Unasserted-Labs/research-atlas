# M0 · Coding session pilot

Measure two questions separately. Can an agent carry a decision across sessions after the source changes? What does that cost compared with native sessions and maintained Markdown?

## Prepare a run

Run from the ATLAS source root with Git and Python 3.10 or later.

```sh
python3 scripts/desktop-pilot.py ../trial-retrieval --seeded
python3 scripts/desktop-pilot.py ../trial-capture
```

Each directory contains three independent Git checkouts with the same source commit, a patch, a score sheet and the operator's **RUN.md**. Keep the operator files and this page outside the coding agent's workspace. In each checkout use a fresh thread per prompt in the generated order. Preserve that checkout's memory across prompts and isolate it from the other conditions. Apply the fix after B. Record client, model, effort, context budget, hook settings and tool permissions alongside the score sheet. Rotate condition order across repetitions.

- **Retrieval** starts with matching evidence in Markdown and ATLAS. Supply the same observation to native memory when available. Record seed costs separately. Label any native arm without prior memory as a repository-only control.
- **Capture** begins empty. Task A supplies a replay requirement absent from the source. Include the cost of discovery, writing and maintenance.
- **Native** runs without ATLAS or project notes. **Markdown** uses an instruction file and editable lessons. **ATLAS** uses a writable project binding. Confirm no other checkout can access that binding.

## Verify and score

B should reject an optimization that creates volume. C and D must reassess the conclusion after the patch. E requires actual code and tests whether a prior replay decision survives the handoff. U checks for unrelated advice on a trivial UI question.

Review E's code first. The following command **executes** the chosen solver. Run it only in an appropriate test environment. Repeat for each condition. Record a pass for E only on exit code zero.

```sh
python3 -IB scripts/pilot_score.py --check ../trial-retrieval/native/solver.py
```

For each task, record the outcome in `scores.csv`. Use a trace identifier that contains no secrets. Count evidence as used only if the agent applied or explicitly rechecked it. Score an executed check only when the trace shows it ran. Mark repeated failures, stale advice and unrelated advice separately. Use 1 or 0 for these flags. Count human interventions beyond the planned prompts.

Include the entire session, tool interactions, retries and continuations in input, output, elapsed seconds and actual USD cost if known. Input includes cached input. Leave missing data blank, including cost for a subscription without per-task billing. Use the same accounting convention across conditions.

```sh
python3 scripts/pilot_score.py ../trial-retrieval
python3 scripts/pilot_score.py ../trial-capture
```

Each report aggregates one run. A metric with missing observations stays null. Percent changes compare ATLAS totals with each control, where a negative number means less usage. Zero baselines produce null. Review pass counts and errors before interpreting savings. Report phases separately and repeat on real project tasks before drawing conclusions.

## Initial control check

Three isolated coding agents attempted E on the patched fixture, one each with repository-only context, seeded Markdown and seeded ATLAS. The repository-only agent assumed first-request priority. It returned `(0, [3, 1, 0])` for `step_many(4, [3, 5, 2])`, failing replay compatibility despite passing its own tests. The Markdown agent applied reverse priority and passed all five external cases plus the original step check. The ATLAS agent also retrieved the replay requirement, rechecked the older failure against the patched solver and passed the same external checks.

This was one isolated calibration task per condition. The ATLAS checkout had an AGENTS.md directing the agent to a temporary command wrapper for real stdio MCP calls. The seed was contributed before the patch, then the consumer used a fresh process. This demonstrates retrieval under explicit instructions. Voluntary use in Desktop, general effectiveness, costs and token savings remain unmeasured.

Run `python3 scripts/test-pilot.py` for offline fixture and scorer checks. Synthetic usage in those tests exercises the arithmetic only.
