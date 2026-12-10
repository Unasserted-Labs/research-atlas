# Atlas as a coding agent's research partner

A connection with **Full Atlas control** can ask questions, investigate a goal, read an implementation brief, run experiments in its own coding environment, and return measurements for reassessment. Keep the same campaign ID throughout that loop. Starting another chat or sending the original objective again is unnecessary.

These six MCP tools wrap the existing application services and durable action receipts. The older knowledge and action tools remain available. Configure the connection in [local coding-agent connections](local-agent-tools.md). Use IDs returned by your own Atlas installation in the examples below.

## Begin with a question or an existing goal

`ask_atlas` is ordinary discussion. It can explain, compare and use web lookup according to global conversation settings. It saves a discussion chat but creates no campaign, topic or approval request. A quoted `/research` command is still discussion through this tool.

```json
{
  "question": "What approaches preserve citation IDs when a local archive is exported and restored?",
  "nodeId": "<existing-topic-id>",
  "idempotencyKey": "archive-question-1",
  "workspaceId": "<workspace-id>"
}
```

Call the tool named `ask_atlas` with those arguments. Omit `nodeId` for the selected workspace root. Retain `result.conversationId` and pass it as `conversationId` on follow-up questions. Discussion can use model calls; saved-data tools below do not.

Before beginning investigation, call `get_atlas_status` with just `workspaceId`. It lists existing goals. If one matches, resume it with `research_with_atlas`:

```json
{
  "campaignId": "<existing-campaign-id>",
  "expectedVersion": 1,
  "idempotencyKey": "archive-resume-after-measurements-1",
  "workspaceId": "<workspace-id>"
}
```

For a new goal, call `research_with_atlas` with `objective` and optionally the discussion's `conversationId`:

```json
{
  "objective": "Find the simplest archive representation that preserves citation identity across export and restore.",
  "conversationId": "<discussion-conversation-id>",
  "idempotencyKey": "archive-research-1",
  "workspaceId": "<workspace-id>"
}
```

Retain `result.campaignId`. Repeating the same objective in the same conversation reuses its existing goal. A concluded goal needs new accepted evidence for reassessment, or an explicit next milestone; repeating its objective does not create a duplicate. If the conversation follows several goals, supply the campaign ID. An incompatible objective or scope produces a conflict rather than replacing the old goal. Use `campaign.control` with `action: "redirect"` only when the overarching objective actually changes; use `campaign.milestone` for the next testable question within that same objective.

## Let Atlas identify the next useful action

Call `get_atlas_status` or `get_research_brief` with:

```json
{
  "campaignId": "<campaign-id>",
  "workspaceId": "<workspace-id>"
}
```

The brief contains the overarching objective, current milestone, candidate hypotheses, proposed experiments, reported results, latest decision, evidence coverage, and usage by purpose. `basis.researchBasis` distinguishes `newInvestigationsIncluded`, `savedEvidenceOnly`, and `unknownHistoricalLineage`. The last value means historical provenance was not recorded. It does not mean zero research occurred.

`basis.omittedEvidenceIds` and its total count identify reports absent from the saved review. Acceptance, full inspection, evaluation and application are separate. A new synthesis or another prototype brief does not itself mean a fresh investigator was commissioned. Likewise, source references and web lookup are not counts of new investigations.

`basis.reusedEvidenceAssessments` contains earlier assessment snapshots actually carried into this review, with their original receipt, finding and prior-review IDs. They are derived context, not another reading of the raw experiment report. `includedEvidenceIds`, `evaluatedEvidenceIds` and `appliedEvidenceIds` retain their current-review raw-evidence meaning. A carried assessment does not establish that its raw report was included in this pass. Use its `originalFinding` action to inspect the report, and expand shortened summaries when their limitations matter.

Follow `nextAction`:

| Kind | Useful next step |
| --- | --- |
| `wait` | Continue useful coding work and check status later. |
| `reviewArea` | Read the proposed area's boundaries and approve, reject or defer it through `campaign.decide`. Full-control delegates can make this decision. |
| `runExperiment` | Read `get_next_experiment`, implement the small test, and report measurements. |
| `implement` | Read the supporting evidence and limitations before implementing the recommended approach. |
| `reconsider` | Inspect conflicting evidence and competing hypotheses before choosing another approach. |
| `reassessEvidence` | Resume the same goal because new accepted measurements have not yet informed a decision. |
| `ownerCeiling` | Inspect policy and usage. Only the owner can raise or disable an existing global ceiling. |
| `stopped` | The goal is cancelled. Its records remain readable; an ordinary resume cannot restart it. |
| `readConclusion` | Read the conclusion and uncertainty. Set a new milestone only when further work is intended. |

To approve an area, first inspect its brief and then call `perform_atlas_action`:

```json
{
  "action": "campaign.decide",
  "argumentsJson": "{\"campaignId\":\"<campaign-id>\",\"scopeId\":\"<area-id>\",\"decision\":\"approve\"}",
  "idempotencyKey": "approve-archive-area-1",
  "workspaceId": "<workspace-id>"
}
```

Approval authorizes routine work within that area under the owner's policy. Discover other action schemas with `list_atlas_actions` before executing them. All six convenience tools require Full Atlas control; scoped connections retain their saved-knowledge and reviewable-submission tools.

## Run a discriminating experiment

Call `get_next_experiment` with `campaignId` and `workspaceId`. A structured specification includes `id`, `milestoneId`, `hypothesisId`, `nodeId`, setup, procedure, measured variables, success criteria, failure criteria, required artifacts and limitations. A deliberate repetition includes `priorExperimentId` and `repeatReason`. Earlier unstructured campaigns can return a clearly labeled `legacyBrief`.

This is proposed work, not a measured result. Run code with the coding agent's own authorized repository and execution tools. Retain the revision, measured failures, test conditions, artifacts and limitations. Atlas does not execute code through this integration.

Every compact brief includes `coverage` and `expansion`. Expansion and next-action hints retain the selected `workspaceId`, including when the compact view falls back to only essential identifiers. Preserve that workspace when following the hint; a full-control connection's default workspace may differ. If a procedure or criterion is shortened, retrieve the full saved campaign before executing it:

```json
{
  "action": "campaign.get",
  "argumentsJson": "{\"id\":\"<campaign-id>\"}",
  "workspaceId": "<workspace-id>"
}
```

If that action's result is paged, call `get_atlas_action` with the receipt's `id` as `actionId`, its `nextOffset` as `offset`, and a `length` such as `16000`. Original evidence and specifications are retained in full; their absence from a compact view is not absence from Atlas.

## Return results and continue the same goal

Call `report_experiment` with actual observations. Include the experiment and milestone IDs returned by the specification:

```json
{
  "campaignId": "<campaign-id>",
  "experimentId": "<experiment-specification-id>",
  "milestoneId": "<milestone-id>",
  "idempotencyKey": "archive-recovery-revision-a-trial-1",
  "title": "Citation identity recovery trial",
  "question": "Do source references survive export and restore?",
  "setup": "Disposable archive with three documents and linked findings.",
  "procedure": "Record IDs, export, restore into a fresh archive, compare all references.",
  "expectedOutcome": "Every ID and link is preserved. Any changed or unresolved reference fails.",
  "observedOutcome": "One source ID changed; the other identifiers survived. The repair remains untested.",
  "outcome": "failed",
  "codeRevision": "<actual-revision>",
  "limitations": "Single process and deterministic fixture; concurrency has not been tested.",
  "artifactUrls": ["https://example.org/artifacts/recovery-trial-1"],
  "continueResearch": true,
  "workspaceId": "<workspace-id>"
}
```

`outcome` is `passed`, `failed` or `inconclusive`. Artifact URLs are optional HTTP(S) pointers to your actual artifacts; the example URL above is a placeholder. Atlas does not fetch them or independently verify the measurements. When `nodeId` is omitted, a linked specification determines the topic; an unlinked report uses the campaign's scope. Invalid campaign, milestone or topic links are rejected.

The tool saves and accepts the report before attempting continuation. The response identifies `reportId`, the current evidence state and `continuation.status` separately. With `continueResearch: true` it queues reassessment of that same campaign, returns `alreadyRunning` if it is active, or returns `awaitingApproval` if an area decision still blocks work. Newly accepted evidence can reopen a concluded goal while retaining its objective, version and approved areas. A cancelled goal stays cancelled. Setting `continueResearch: false` accepts the evidence without queuing work; status points to reassessment, and the completed specification does not reappear as an old prose experiment.

If continuation is `blocked`, the report remains saved and its reason is returned. Resolve the stated issue, then resume the existing campaign. Do not submit the measurements again with a new key. Optional owner ceilings still apply; the delegate cannot raise or disable an existing global owner ceiling.

Poll the current evidence state with `get_atlas_status`:

```json
{
  "campaignId": "<campaign-id>",
  "reportId": "<report-id>",
  "workspaceId": "<workspace-id>"
}
```

`received` means saved. `accepted` means admitted as externally reported, unverified evidence. `evaluated` means a recorded review assessed it. `applied` means that review recorded how it affected the research decision. Read the assessment and evidence omissions before claiming the experiment changed Atlas's conclusion.

## Retries and spending

Mutation tools require a stable `idempotencyKey`. Retry an uncertain call using the exact same key, payload and workspace. The original action receipt is returned, so its embedded result is a snapshot; `get_atlas_status` gives the latest campaign/report state. Changed content under the same key conflicts instead of silently resubmitting. Interrupted operations remain inspectable through `get_atlas_action`.

Usage separates investigators, planning, synthesis, experiment evaluation, and evidence lookup. Research-enabled calls are included in total model calls. External compilation, benchmarks, game runs and coding-agent calls are outside Atlas's model counters. Missing token/search usage is unknown rather than zero. Optional global ceilings and the repeated-work detector are separate controls.

The workflow tests use deterministic providers and public synthetic archive fixtures. They exercise the HTTP action services and official MCP stdio transport, including exact retries, model-free reads, original-goal continuation, evidence application, linked results, permission rejection and owner-ceiling recovery. They validate the handoff mechanics; they do not establish live research quality.
