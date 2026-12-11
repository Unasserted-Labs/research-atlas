# Atlas as a coding agent's research partner

A connection with **Full Atlas control** can ask questions, investigate a goal, read an implementation brief, run experiments in its own coding environment, and return measurements for reassessment. Keep the same campaign ID throughout that loop. Starting another chat or sending the original objective again is unnecessary.

These six MCP tools wrap the existing application services and durable action receipts. The older knowledge and action tools remain available. Configure the connection in [local coding-agent connections](local-agent-tools.md). Use IDs returned by your own Atlas installation in the examples below.

Atlas owns research methodology within the caller's authorized boundaries. The caller owns engineering decisions and execution. See [autonomous research collaboration](autonomous-research-collaboration.md) for upfront authorization, focused recovery, and the acceptance story. Discovery, comparison and evidence discussion can stay conversational; they do not require a campaign.

## Check the connection and workspace

Call `get_atlas_connection` to inspect the running instance, connection authority, legacy default workspace/topic, current provider/model, and adapter/server build versions. Existing full-control tokens continue to work after additional workspaces are created. Scoped connections retain their fixed boundary. After updating the executable, restart both the Atlas app and the coding client’s MCP subprocess if their build versions differ.

A saved `campaignId`, `conversationId`, or `nodeId` identifies its owning workspace for full-control workflow tools. You may still supply `workspaceId` explicitly; it must agree with every supplied resource. For new work without a saved scope, or a workspace-wide listing, supply `workspaceId` when several active workspaces exist. Use the `workspace.list` action to choose. The browser’s selected workspace never retargets a tool request.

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

### Authorize bounded research in the initial request

For a new goal, a full-control caller may include `authorizedScope` and `budget` in `research_with_atlas`:

```json
{
  "objective": "Compare archive representations that retain evidence identity across export and restore.",
  "authorizedScope": {
    "boundaries": "Compare data representations, identifier mapping and recovery mechanisms. Exclude model training, deployment changes and unrelated storage products.",
    "successCriteria": "Identify the leading alternatives, their supporting and conflicting evidence, and either an answer or one small experiment that distinguishes them.",
    "maxTasks": 3
  },
  "budget": { "maxModelCalls": 8, "maxResearchCalls": 4, "maxTasks": 4, "maxDurationMinutes": 20 },
  "idempotencyKey": "archive-delegation-1",
  "workspaceId": "<workspace-id>"
}
```

The approved area and stopping criteria are saved before the first review. Atlas chooses task questions and follows useful leads within that area without another approval for routine work. The model cannot approve its own newly proposed areas. Its recommendations do not adopt a production architecture.

If `authorizedScope` is present and `budget` is omitted, the finite default is 12 model calls, 6 research calls, 8 logical tasks and 30 active minutes; the area defaults to 3 logical tasks. Owner ceilings may further reduce those limits. The effective limits and policy source are visible in status. Explicit allowances remain cumulative through resume and experiment feedback. Use `campaign.budget` to deliberately revise a campaign allowance; an agent cannot raise or disable an existing global owner ceiling.

To authorize more distinct questions inside an already approved area, use `campaign.decide` with `decision: "approve"` and an explicit increased `maxTasks`, within the campaign allowance. This saves the new area cap without starting work or replaying initial questions. Resume separately when intended. Changing global settings or merely resuming does not enlarge an approved area's task count.

These two creation arguments are rejected on an existing campaign rather than silently replacing its authority. Existing goals keep their approved areas. Omit `authorizedScope` for the ordinary plan-and-review experience, or use `ask_atlas` for discovery alone.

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
| `budgetExhausted` | Read the unresolved question and policy source. A caller allowance needs an explicit budget revision; only the owner can raise or disable an existing global ceiling. |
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

## Model changes and continuation

An existing campaign can continue using the provider/model currently configured in Settings. Explicit resume, focused retry, milestone continuation, or an approval that starts new work selects that model for the next execution. No provider reconfiguration is needed merely to match the campaign’s earlier model. Active and already-queued execution keeps its accepted model; changing providers does not automatically resume work.

`providerSelection` reports the current configured selection for the next explicit continuation. `executionSelection` reports the campaign’s last accepted execution selection. Individual invocation records retain their own `provider` and `model`, including earlier attempts; absent legacy provenance remains unknown. The compact usage view includes recent invocation models, while `campaign.get` exposes the accounting history. Model changes preserve objectives, approved areas, evidence, experiment lineage, and cumulative usage. Existing caller allowances and owner ceilings continue to apply.

## Retries and spending

### Retry one failed investigation

Read `get_atlas_status` or `get_research_brief`. Their `handoff` separates approved boundaries, queued work, completed tasks with saved findings and sources, failed attempts, the latest assessment, proposed experiments and received/evaluated results. A plan, source count, research-enabled call or completed synthesis alone is not completed source research. Demo evidence remains labeled illustrative.

For a failed task in an existing approved area, call:

```json
{
  "campaignId": "<existing-campaign-id>",
  "expectedVersion": 1,
  "retryScopeId": "<approved-area-id>",
  "retryTaskId": "<failed-task-id>",
  "idempotencyKey": "retry-failed-archive-question-once",
  "workspaceId": "<workspace-id>"
}
```

`retryTaskId` can be omitted only when the area has exactly one eligible failed or interrupted task. Atlas runs that task and at most one assessment, preserving unrelated queued work, completed findings and failed-attempt diagnostics. The retry consumes cumulative call and time allowance; it does not create a new logical research question or replenish any allowance. The active selection survives restart and backup/restore. A successful retry does not authorize its own follow-up loop: additional work is returned as a proposal for the caller to consider.

The owner UI exposes **Retry this investigation** beside eligible failed tasks. The action catalog also exposes `campaign.retry` with `{ "id": "<campaign-id>", "request": { "expectedVersion": 1, "scopeId": "<area-id>", "taskId": "<task-id>" } }`.

If that bounded attempt fails and you decide to continue from existing evidence, end its inactive restriction with **End focused retry** or `campaign.retry.stop`, using `{ "id": "<campaign-id>", "request": { "expectedVersion": 1, "retryId": "<retry-history-id>" } }`. This preserves the failure and leaves the campaign paused; it starts no work. You can then deliberately resume the parent campaign or return an experiment report. An interrupted retry must not quietly turn into a general resume.

Do not use ordinary resume when the intent is to retry only one failed scope: resume can continue other already queued work. A new deliberate retry needs a new action key; repeating the same key after a timeout retrieves the original receipt and does not dispatch another attempt.

Mutation tools require a stable `idempotencyKey`. Retry an uncertain call using the exact same key, payload and workspace. The original action receipt is returned, so its embedded result is a snapshot; `get_atlas_status` gives the latest campaign/report state. Changed content under the same key conflicts instead of silently resubmitting. Interrupted operations remain inspectable through `get_atlas_action`.

Usage separates investigators, planning, synthesis, experiment evaluation, and evidence lookup. Research-enabled calls are included in total model calls. External compilation, benchmarks, game runs and coding-agent calls are outside Atlas's model counters. Missing token/search usage is unknown rather than zero. Optional global ceilings and the repeated-work detector are separate controls.

The workflow tests use deterministic providers and public synthetic archive fixtures. They exercise the HTTP action services and official MCP stdio transport, including exact retries, model-free reads, original-goal continuation, evidence application, linked results, permission rejection and owner-ceiling recovery. They validate the handoff mechanics; they do not establish live research quality.
