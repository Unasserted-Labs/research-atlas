# Evaluating whether Atlas helps

The purpose of this harness is to make research outcomes measurable. A large research tree or a low call count alone does not demonstrate useful research. We want an agent to reuse established evidence, identify what remains uncertain, commission new investigation when the question changes, and produce a test or decision that advances the objective.

The bundled comparison is an **offline, explicitly scripted replay**. It validates accounting and decision requirements with a generic citation-archive scenario. It does not call a model, search the web or run an experiment. Its three traces are declared controls, not measurements of the actual performance of Atlas versions or a coding agent. Do not use this fixture to claim token savings, superior research quality or faster implementation.

## Run the controlled replay

Run from the repository root with Python 3.10 or later; there are no external packages:

```sh
python scripts/evaluate-campaign-replay.py tests/fixtures/replay/citation-archive.json --output artifacts/replay-results.json
python -m unittest discover -s tests/replay -p 'test_*.py' -v
```

The complete JSON result includes a `providerCallsExecuted: 0` marker and the replay limitation. Without `--output`, the evaluator prints JSON to stdout. Output paths are caller-selected; no provider or Atlas installation configuration is changed.

The generic scenario first tests citation identity across reorganization. A later scoped-export trial preserves identities but leaks an unrelated source. A useful later artifact must account for both observations: identity preservation alone cannot establish export isolation. The failure is useful experimental evidence even though the prototype has not met its full objective.

The three scripted controls are:

| Control | What its trace demonstrates |
| --- | --- |
| No Atlas | A coding agent keeps research in its working context; its model calls remain external coding-agent calls. The scripted control deliberately loses track of the latest boundary report. |
| Baseline orchestration | A saved-evidence loop produces briefs, but one brief does not inspect the relevant accepted boundary report and requests an already completed trial. |
| Adaptive orchestration | A synthesis inspects the accepted reports and deliberately commissions a fresh investigation when the milestone changes. |

For this fixture, the evaluator reports:

| Recorded replay measure | No Atlas | Baseline | Adaptive |
| --- | ---: | ---: | ---: |
| Atlas model dispatches | 0 | 7 | 7 |
| External coding-agent model dispatches | 2 | 0 | 0 |
| Investigator dispatches, included in Atlas total | 0 | 1 | 2 |
| External experiments completed | 3 | 3 | 3 |
| Useful decision artifacts by the declared rubric | 1 | 1 | 2 |
| Avoidable duplicate experiment requests | 1 | 1 | 0 |
| Required accepted reports omitted from artifacts | 1 | 1 | 0 |
| Recorded human interventions | 2 | 2 | 1 |

These numbers come from the fixture's event sequences. In particular, the adaptive control uses the same number of recorded Atlas calls as the baseline while allocating an additional call to investigation. This is an accounting and rubric check, not evidence that a real model will make that allocation or achieve those outcomes.

## What counts as useful

Each decision requirement is declared before a trace is scored. It lists the reports that must be inspected, the criteria that must be evaluated, and the next actions that would address that decision. A useful artifact has all of that evidence, assesses the criteria as pass, fail or inconclusive, states a conclusion, and proposes an appropriate next action. A negative result or a well-supported inconclusive result can be useful.

Receiving a report, accepting it, and evaluating it are different events. An artifact that uses an unaccepted report as settled evidence does not pass this controlled rubric. A required report that was already accepted but not inspected is counted explicitly. Reports that were merely received remain distinguishable from accepted evidence.

Repeated prose does not create extra useful artifacts. An artifact with the same requirement, inspected evidence, criterion results and next action is classified as repeated work even if it has a new revision ID or rephrased conclusion. This is a deliberately conservative structural signal; a human reviewer still has to assess whether a more subtle conceptual insight is genuinely new.

A requested experiment is an avoidable duplicate when its stable experiment key matches an already accepted report and the trace gives no reason to repeat it. A declared independent replay or a changed validation requirement is counted separately as a justified repeat. This avoids treating necessary reproducibility work as waste. The evaluator does not judge whether a supplied repeat rationale is convincing; that belongs in human review.

Every recorded Atlas dispatch has one purpose: investigator, planning, synthesis, experiment evaluation, evidence lookup or other. The application's `investigation` purpose maps to the replay's `investigator` label. Investigator calls are a subset of the Atlas total. The separate `researchEnabled` capability flag can also apply to an investigator's evidence-lookup continuation; it is reported separately and stays unknown when absent. External coding-agent calls and experiments are separate counts. Failed, cancelled, and interrupted dispatches remain counted. Unreported token usage and monetary cost remain null; known usage subtotals are exposed without pretending that partial data is a total. Each trace also reports whether its event coverage is complete. A bounded event window cannot establish lifetime counts.

## Replaying real sessions

The version 1 input format is illustrated in `tests/fixtures/replay/citation-archive.json`. A real trace uses `traceKind: "recordedReplay"` and records its actual coverage. Supply observed terminal model dispatches, report receipts/acceptance, completed experiments, explicit human interventions and versioned decision artifacts. Repeated delivery of an identical event or invocation is idempotent; reuse of the same ID for conflicting content fails validation.

Use server evaluation receipts and complete-read records to populate `inspectedReportIds`. A model's claim that it read a report is insufficient. Before scoring, a reviewer must associate actual experiment reports with stable experiment keys and declare the artifact requirements. Keep those annotations and their rationale with the replay. The script intentionally does not infer scientific support from prose or accept the model's own quality rating.

The evaluator is not an automatic exporter or a replacement for the application ledger. The bundled input format can hold trace excerpts from a real campaign, but producing comparable traces requires selecting the same observation window and normalizing the events. Unknown or missing events must stay unknown. Source content and personal project details should be removed from public fixtures; stable pseudonymous report IDs and short generic descriptions are sufficient for the structural checks.

## Protocol for a live comparison

After the replay checks pass, use a separate live study to test whether Atlas improves research outcomes. Predeclare the task set, stopping rules and scoring rubric before collecting results.

1. **Choose several small engineering tasks.** Each should contain an initial question, competing approaches, at least one completed experiment, a negative or contradictory result, and a later change of milestone. Include tasks whose best next step is a fresh investigation, an experiment, reuse of existing knowledge, or stopping. Keep some tasks and reports unseen until the evaluation run.
2. **Hold the inputs constant.** Use the same objective, original evidence, coding checkout, model versions and available tools across no-Atlas, pinned baseline Atlas and the candidate Atlas build. Give each run a fresh isolated workspace. Keep imported findings identical; do not seed the candidate with better summaries or extra sources. Record all deviations.
3. **Counterbalance the order.** Randomize task/configuration order and run several independent repetitions. Avoid letting an operator's learning from the first condition improve only a later one. Pin fixture and software revisions and retain the random seeds or scheduling assignment.
4. **Record actual resource use.** Collect durable dispatch records, token usage when supplied, lookup coverage, source observations, experiment execution time, failed attempts, human interventions and wall time. Count coding-agent work in every condition. Comparing only Atlas calls would make the no-Atlas condition look free despite its external reasoning cost.
5. **Evaluate outcomes blind to condition.** Reviewers should see the artifacts and underlying reports, not the product version or model-call counts. Score evidence fidelity, whether contradictions were acknowledged, whether an architectural decision is justified, whether the next prototype discriminates between candidates, and whether a competent engineer could act on the brief. Require specific references for a favorable score.
6. **Measure correction burden.** Record time spent explaining counters, repeating an objective, pointing to already accepted evidence, repairing scope mistakes, rejecting duplicate work and recovering from interruptions. Separate normal decisions about research direction from avoidable recovery work.
7. **Apply the same stopping criteria.** Stop when the declared decision is supported, when a predeclared resource ceiling is reached, or when a reviewer judges that no useful next step is available. Do not grant one condition extra continuation merely because its output looks promising. Retain incomplete and failed runs.
8. **Report quality and cost together.** Publish distributions and per-task paired results, with sample sizes and uncertainty. Useful artifacts per measured model call can be informative alongside raw quality, total calls, elapsed time and intervention burden. Do not combine incomparable token counts across models or estimate unknown costs as zero. An improved workflow may use more investigation calls while producing a substantially better experiment.

The live acceptance threshold should be agreed before running the study. A reasonable initial target is that the candidate consistently uses the latest accepted contradictory evidence, proposes fewer avoidable repeats, and produces actionable next experiments without increasing owner correction burden. The controlled replay alone cannot establish that target.
