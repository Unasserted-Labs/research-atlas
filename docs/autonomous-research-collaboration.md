# Autonomous research collaboration

## Product story

As a human, coding agent or orchestrating agent, I can delegate a research question to Atlas with the relevant constraints, authorized boundaries, stopping criteria and allowance. Atlas decides how to investigate it and returns a concise, evidence-backed assessment that can change my next action.

Atlas may discover alternatives, question an unsupported premise, follow promising leads within scope, compare conflicting evidence and explain why a candidate is worth testing or rejecting. The caller owns implementation and architecture decisions. Atlas retains the sources, unsuccessful approaches, experiment reports and remaining questions so later work can build on the evidence.

## Interaction depth

An ordinary question or discovery request can remain in a conversation through `ask_atlas`. It can explain concepts, compare options and surface a shortlist without creating a campaign. A substantial delegated investigation uses `research_with_atlas`. A caller may approve boundaries at creation or review Atlas's proposed areas afterward. Neither path requires approval for every individual search inside an approved investigation.

The interface uses the existing workflow tools and records. The example below is one useful interaction, not a mandatory sequence for every request.

## Example experience

1. An implementer explains the desired behavior, observed failure, constraints and current approach. It asks Atlas to compare materially different methods that could address the uncertainty. The caller can start with discovery only or authorize bounded research immediately.
2. Atlas inspects relevant saved evidence and chooses questions that can change the engineering decision. It may conclude that the requested framework replacement is unsupported and that a representation or coordination assumption merits investigation instead. It must explain that inference within the authorized objective.
3. Within an approved area, Atlas chooses searches and routine follow-ups. A materially different area remains a proposal. Existing call and time allowances remain cumulative; resume never silently enlarges an explicit allowance.
4. The assessment leads with the answer or unresolved question, ranks the promising alternatives with reasons, retains supporting and contrary evidence, and states what the sources cannot establish. Detailed findings and source records remain accessible through expansion pointers.
5. When reading cannot distinguish the alternatives, Atlas proposes a small experiment. The specification states the uncertain claim, comparable conditions, useful controls, measured variables, rejection conditions, reproducibility artifacts and limitations. The caller runs it in its own environment.
6. The caller returns measurements with the code revision and limitations. Atlas evaluates the report against the saved experiment. Failed controls make the comparison inconclusive. Ambiguous results should motivate one discriminating next test; failures across candidates should prompt examination of shared assumptions rather than an unsupported declaration of the cause.
7. The caller decides what to build and records its rationale, supporting evidence and rejected alternatives. Atlas's research recommendation is not that architecture decision. A successful investigation can still leave a question unresolved or the broader engineering objective unfinished.

## Concrete handoff

`get_atlas_status` and `get_research_brief` expose a compact `handoff`:

| Record | What it establishes |
| --- | --- |
| Authorized area | The persisted boundaries within which Atlas may select work. |
| Queued or running task | Work was scheduled or attempted. |
| Completed task with saved findings and sources | An investigation produced records; their correctness and applicability still need assessment. |
| Review and research basis | Whether the assessment used completed investigations, saved evidence, or unknown historical provenance. |
| Proposed experiment | Work to perform, with criteria; no measured outcome is implied. |
| Received / accepted report | Externally supplied observations entered the record. |
| Evaluated / applied report | A recorded assessment inspected the report or used it in its reasoning. This does not establish independent verification. |
| Research recommendation | Atlas's proposed next action. Engineering adoption belongs to the caller. |
| Retry history | The earlier failure, selected logical task, paid attempt, assessment and any unexecuted follow-up proposal. |

The caller should inspect `coverage` before relying on a compact view. A shortened experiment specification must be expanded before execution. Missing historical provenance stays unknown; a newly completed synthesis is not itself fresh source research.

## Recovery and stopping

`research_with_atlas` can target one failed area/task using `retryScopeId`, `retryTaskId` and `expectedVersion`. It preserves the original task identity and earlier failure snapshot, attempts that question once, and performs at most one assessment. Successful sibling work is retained and unrelated queued tasks stay untouched. The owner UI offers the same targeted operation.

The scheduler persists the selection so a process restart cannot turn a focused retry into a whole-campaign replay. Resume of an interrupted paid attempt is not permission to replay it automatically. Remaining call/time allowance and current approval are checked before a deliberate new attempt.

If the caller decides to use existing evidence after a failed attempt, `campaign.retry.stop` ends the inactive selection and leaves the campaign paused without dispatching anything. The failed attempt stays in history. A subsequent explicit continuation can evaluate new evidence without being trapped in the failed retry.

Research stops when the scoped evidence is sufficient, an experiment is needed, progress stalls, execution fails, or the authorized allowance is exhausted. The assessment should leave the uncertainty and most useful next action visible. Finishing a provider call, completing an investigation, resolving a research question, satisfying a milestone and completing the caller's product are distinct outcomes.

## Acceptance and practical limits

Behavioral tests cover upfront authorization without a second area approval, finite allowances surviving continuation, new areas remaining pending, truthful saved-result counts, idempotent calls, failed-task isolation, retained failure history and restart/restore safety. The existing provider-path tests require observed source evidence before accepting a live investigation and retain failures by stage.

These tests establish workflow and persistence behavior using controlled providers. They do not prove that a live model will choose the best research, that its citations support every interpretation, or that externally reported experiments are correct. The next live use should be a useful outstanding research question, not an invented diagnostic research topic.

See [agent-workflows.md](agent-workflows.md) for exact MCP arguments and [local-agent-tools.md](local-agent-tools.md) for connection authority.
