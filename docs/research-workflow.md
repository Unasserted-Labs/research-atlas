# Research requests, approvals, and results

Atlas keeps a research request connected to the conversation that started it. The main composer supports both ordinary study and explicit research instructions; there is no required Ask/Research toggle. Send `/research <objective>` to start, then approve meaningful areas and follow progress in the same chat. Routine work inside approved areas uses global defaults. See [the practical workflow](getting-useful-research.md) and [research campaigns](research-campaigns.md).

Multiple chats can use the same knowledge scope without sharing private histories. A topic, conversation, approval, and model run remain separate records so Atlas can show what was requested, authorized, and actually found. Side discussions and shared answers do not start work. See [conversations](conversations.md).

## Compatibility: earlier one-shot research and assessments

The remainder of this guide documents the earlier proposal/job workflow and its retained APIs. Existing imports, jobs, causal receipts, and clients continue to use these records. The normal UI now directs new objectives through chat and campaigns; it does not require these older assessment or research-mode controls.

## From a question to inspectable results

1. Select a workspace and a topic, or its root conversation. Ask to research an objective.
2. The assistant can propose up to three useful topics. Proposals enter review; they create no map node or research job.
3. Review what each topic means, why it serves the objective, what the investigation should answer, and which evidence or gap motivates it. Priority 1 is highest; 5 is optional/later. A model may return no proposal when none is justified.
4. Approve a proposal. One transaction saves the decision, creates its topic, queues its research job, and records the activity. Repeating the approval returns the same topic/job.
5. The worker records running, completed, failed, or cancelled status. Completion saves the evidence and its activity receipt atomically. A cancelled or failed run cannot publish late or partial findings.
6. Inspect the run's summary and its exact new findings, sources, map nodes, and proposals. Existing evidence or pending proposals reused by a repeat run have separate IDs/counts; they are not counted as new.

The originating conversation, the research topic, and its parent conversations receive the activity receipt. If several goals reuse the same pending proposal, its later follow-ups stay linked to each goal, and all of those originating conversations continue receiving results. The original canonical origin is retained. Moving a completed topic does not sever these causal links.

These receipts are saved records. Announcing a child result makes no extra model request, performs no synthesis call, and launches no follow-up research. Parent/root conversations can use saved descendant findings on their next ordinary chat request. Context continues to follow the current selected tree, explicit evidence associations, and the related-context option; historical receipt delivery does not implicitly widen a moved topic's current evidence scope.

The conversation activity endpoint returns the **latest 200 deliveries** in chronological order. Treat it as recent activity, not the entire archive. A goal detail and a workspace backup preserve the complete causal records.

## Proposals explain concepts before experiments

A research proposal contains:

| Field | Meaning |
| --- | --- |
| `title` | A readable conceptual topic |
| `topicExplanation` | What that topic means |
| `parentRelevance` | How it helps the parent objective |
| `question` | The question assigned if approved |
| `expectedOutcome` | What the investigation should answer or produce |
| `evidenceGap` | The observed evidence gap or explicitly labelled inference |
| `rationale` | A short review summary |
| `priority` | Rank from 1 to 5 |
| `parentNodeId` | The existing scope where the proposal will be attached |

The provider is instructed to establish relevant concepts, domains, problems, or methods when that foundation is missing. Specific experiments remain useful when existing evidence explains their purpose. This does not require a generic prerequisite list or a new proposal after every completed task.

Model suggestions may nominate an existing `parentNodeId`. The application accepts it only when it is an active node inside the selected scope and workspace. An omitted parent uses the selected node. Out-of-scope IDs are discarded, and approval still enforces depth, capacity, provider, and budget limits. Root assessments can therefore propose work beneath an existing method or problem without flattening every follow-up into another root topic.

## Legacy assessment API

The retained assessment API reviews the selected scope's saved knowledge for an objective. It can run at the workspace root. With a live provider it makes one bounded, explicitly requested model call with no web-search tools. It summarizes what is known, decisions already made, unresolved uncertainty, and useful next topics. It saves a job of kind `assessment` and optional pending proposals. The current chat's **Resume** instead continues its saved campaign and does not call this legacy endpoint.

An assessment does not create findings or sources, overwrite a topic's research summary, change its tree, or start another research job. Approval remains a separate step. Existing pending proposals can be linked to the new objective instead of duplicated. The same call/run limits, provider binding, cancellation, and restart rules apply.

Context is bounded. Topic IDs, categories, parents, recent completed-work receipts, pending work, selected evidence, and imported continuation notes help orient the assessment. If saved material was omitted or shortened, the completed assessment explicitly reports incomplete coverage. A large root assessment must not be presented as an exhaustive review of every stored claim. Select a narrower scope for detailed review.

Demo assessment performs no model call or web search. It reports local context counts and offers an illustrative conceptual review topic; it cannot judge whether the scientific gap is real. Demo research evidence and suggestions remain labelled illustrative.

## Causal records and retries

`ResearchGoal` records an objective and its origin conversation, optional originating user message, request ID, and import. `Proposal` and `ResearchJob` retain those IDs. A finding/source created by a research run retains its `researchJobId`; reused evidence keeps its original ID and provenance. `GoalProposalLink` lets multiple goals share pending work and inherit its future follow-ups without replacing the canonical origin. `ResearchActivity` stores a delivery to a conversation; deliveries of one event share an event group.

Optional `requestId` values support idempotent chat, manual research, and assessment submissions. Use a new UUID for a new intentional action. Repeat the same ID only when retrying delivery of the same HTTP request:

- A completed chat request returns its original user/assistant pair without another model call. Different content or related-scope selection with the same ID returns 409.
- A saved chat with no completed reply returns 409 on duplicate submission. A new request ID is an explicit new attempt and can use more provider allowance.
- A duplicate research/assessment request returns the original job, including terminal failures. It does not silently enqueue a retry. A conflicting origin/objective returns 409.
- A timeout, invalid model result, or aborted final save marks the saved user message failed and cannot persist partial proposals. Startup marks interrupted pending messages failed before HTTP traffic is accepted.

A provider/model is pinned when work is submitted. Switching billing selection is blocked while queued/running work or active calls exist. A failed request does not change provider or retry automatically. Application restart fails an interrupted running job; approved queued work can continue in the same database. Restoring a backup never starts unfinished work.

Older records remain usable. If an earlier run lacks an origin or exact result IDs, those fields stay unknown. Atlas does not guess which historical message requested it, infer new/reused evidence from timestamps, or reconstruct an origin from today's tree. An explicit assessment is the way to review the current saved state.

## API

All these requests use the selected workspace through `X-Atlas-Workspace`. The single-active-workspace fallback remains available. Origin IDs and read requests cannot cross workspace boundaries.

| Endpoint | Request or response |
| --- | --- |
| `POST /api/nodes/{id}/messages` | `{content,includeRelated?:false,requestId?:string}` → `{user,assistant}`. Replies include `replyToMessageId`; research requests may include `goalId`. |
| `GET /api/nodes/{id}/activity` | Latest 200 `ResearchActivity` records, chronological |
| `GET /api/goals/{id}` | `{goal,proposals,jobs,activity}`, including reused investigations and their later follow-ups |
| `POST /api/nodes/{id}/research` | Optional `{originConversationNodeId?,originMessageId?,requestId?}` → queued job. The origin must be the target or an ancestor, and an origin message must be a user message in that conversation. |
| `POST /api/nodes/{id}/assess` | `{objective?,requestId?}` → queued assessment; root supported |
| `POST /api/proposals/{id}/decision` | `{decision:"approve"|"reject"|"defer"|"pending"}` |
| `POST /api/jobs/{id}/cancel` | `{}` → current job; repeated cancellation is idempotent |

Completed jobs expose `summary`, `contextTruncated`, `newFindingIds`, `newSourceIds`, `newNodeIds`, `proposalIds`, and corresponding `reusedFindingIds`, `reusedSourceIds`, `reusedNodeIds`, and `reusedProposalIds`. These arrays contain IDs of actual persisted records. Proposal IDs identify reviewable work, not permission to execute it.

Current format-7 [backups](backups.md) retain these earlier goals, links, activity deliveries, exact run results, and versioned [import instructions](importing-research.md), alongside later chat/campaign records. Structured references are validated and remapped on restore; credentials and integration grant secrets are excluded.
