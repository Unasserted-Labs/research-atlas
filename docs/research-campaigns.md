# Objective-driven research campaigns

A campaign is the durable work behind a research request. In the main chat, send `/research <objective>` or a clear instruction to investigate. Atlas saves the objective and uses the global research defaults without a separate destination or budget form. Starting through an explicit command does not also spend a chat-model call. Less explicit requests can produce a reviewable action card; the model cannot execute that suggestion itself.

The initial lead-researcher call reads saved knowledge without web tools. It can answer from existing evidence, identify the experiment needed next, stop when further research lacks value, or propose a small number of research areas. New areas require approval by the owner or a coding-agent connection explicitly granted Full Atlas control. Creating a chat, following existing research, opening a side discussion, or sharing an answer does not start research.

## Approval grants a bounded area

An area proposal explains the concept, its question, the uncertainty it addresses, expected outcome, boundaries, exclusions, and one to three initial tasks. It points to an existing topic or asks to create a genuinely new conceptual topic beneath an existing parent. Topic creation happens only when the owner or authorized full-control delegate approves that area.

Approval permits routine tasks within the stated area, using the global research task allowance rather than a new per-area budget form. With the default settings, an approved area can use the run's remaining allowance of up to 48 tasks; all areas still share that run's task and call ceilings. Papers, observations, experiments, and individual results attach to their concept. They do not automatically produce map branches. A worker cannot approve a new field or bypass a rejected direction.

The lead researcher sees the latest saved evidence and the actual approval/task ledger. It may nominate additional tasks only under exact, currently approved scope IDs with remaining allowance. An unknown, rejected, deferred, old-objective, or unapproved scope ID fails validation before new work is committed. A semantically different field belongs in a new scope request. Semantic adherence to a scope still depends on the model; the server enforces identity, workspace, topic, objective version, task allowance, and spending boundaries independently of model assertions.

After a batch of approved work finishes, one lead call synthesizes the results against the objective. It can continue within approved areas, ask for a meaningful expansion, provide a conclusion, or produce a prototype brief with explicit success/failure criteria. Parent synthesis is actual reasoning, not just a completion notification. It is batched rather than repeated after every source or event.

## Stops are useful outcomes

| State | Meaning |
| --- | --- |
| `queued` / `running` | Authorized work is scheduled or executing. The phase says planning, researching, or synthesizing. |
| `awaitingApproval` | A meaningful new area requires a human decision. Other conversations can continue. |
| `paused` | No new calls will be scheduled. A running attempt is cancelled and late results cannot commit. |
| `concluded` | The lead has supplied a scoped answer and its supporting saved citation IDs. |
| `needsExperiment` | More reading cannot establish feasibility. The saved prototype brief explains what to test and how to judge it. |
| `noProgress` | Further work would be repetitive or there is no new authorized uncertainty-reducing task. |
| `budgetExhausted` | The authorized limits are reached. Saved work remains available for discussion. |
| `failed` / `cancelled` | The run stopped; it is not silently retried. |

Two successive investigations that add no new evidence force a stop if the lead tries to continue. Exact repeated questions in the same area/objective version are not scheduled twice. A review that produces no new useful task or pending area also stops. These deterministic rules complement the lead's semantic judgment; they are not claims that source counts measure scientific progress.

After a prototype is run elsewhere and its results are saved in Atlas, explicitly **Resume** a `needsExperiment` or `noProgress` campaign. It first reassesses saved evidence under the same objective and retained budget. Completed tasks are not replayed. Atlas itself does not launch a shell, build code, or certify that a reported experiment ran.

New accepted experiment evidence can also reopen a concluded objective without replacing it. A milestone changes the immediate question and acceptance criteria while preserving that overall objective and approved areas. See [adaptive research](adaptive-research.md) for hypotheses, testable specifications, result lineage, and repeat protection.

## Controls and history

Pause and cancel retain completed evidence. Resume is explicit. Redirect changes the objective version, cancels outstanding work, and supersedes prior scope authorizations. It retains all prior evidence, events, and spending counters; it does not reset allowance. Completion checks the exact objective version and execution state, so a provider that returns after cancellation or redirection cannot publish stale findings.

Link an existing campaign into another conversation to discuss or follow it without making a duplicate campaign. The conversation must be in the same workspace and its selected knowledge scope must include the campaign scope. The original originating conversation remains recorded.

Opening **Discuss** on a proposed area creates or reuses a side discussion with a saved snapshot of the objective, boundaries, and expected outcome. Opening it makes no model call and does not approve the area. Current approval status comes from saved campaign records. Progress and decision cards remain visible in the originating chat; the map is for browsing organized knowledge.

Workspace structure and provider changes are blocked while a campaign is queued or running, and provider changes wait for any cancelled response to leave its execution slot. **An existing campaign can continue with the currently selected provider and model.** Explicit Resume, Retry, a new milestone, or an area decision that continues waiting research accepts that selection without replacing the objective, approved areas, evidence, experiments, or consumed allowances. Changing provider settings alone never resumes research. A redirect also uses the current selection, but changes the objective and supersedes its old approvals as before.

An accepted execution keeps its provider/model selection while queued and running. The worker revalidates that selection before dispatch; an unexpected change pauses work with an actionable message rather than silently switching an accepted call. Campaign details show the current configured selection alongside the last accepted one. `providerSelection.canContinueWithCurrent` describes provider readiness only: status, scope and budget checks still apply to the requested operation. Each newly reserved invocation stores its own configured provider and model. Older invocations without those fields remain explicitly unknown, and later model changes never relabel them. This is the configured dispatch identity, not an independent upstream-model attestation. An approved topic that has moved outside the campaign's scope still cannot run, and scope changes do not erase the original topic's lifetime budget.

## Spending and time

New chat-directed research uses live global execution preferences. **Model-call, research-call, task, active-time, and root-call ceilings are optional and disabled in new installations.** Their saved values are initially 96 model attempts, 64 research-enabled attempts, 48 tasks, 180 active minutes, and 10,000 root model calls if the owner enables them. Configure them in **Settings → Usage & limits**. Existing installations retain previously configured ceilings; legacy and explicit campaign policies remain identified until a deliberate resume adopts global policy. **Settings → Research** controls concurrent researchers, two by default. Shrinking concurrency lets active calls finish and delays new calls until capacity is available.

When a finite model-call ceiling applies, the scheduler preserves the last available call for synthesis instead of spending it on another investigation. Area approval controls directions. Independent no-progress detection is enabled by default with a threshold of three rounds; it does not require a spending ceiling. No investigator quota is imposed: deliberate reuse of saved evidence can be the correct next step.

Calls are reserved durably before provider invocation and failed/cancelled attempts retain their reservation. These are conservative admission counters, not a claim that every reserved attempt was billed by the provider. Existing root-topic model-call limits apply as well.

A **research call** is one model invocation with web-search capability. It is not one web search. Atlas records observed search-call IDs and actual input/output token usage when the provider returns them. Missing usage stays unknown; partial totals are labelled incomplete. The current transport does not promise an independent hard limit on every search the upstream model performs inside one invocation. It does not add unsupported billing-path options or fabricate a monetary cost.

Active time includes execution and waiting for an available local execution slot after work is claimed. Time waiting for human approval or while paused is excluded. Deadlines and per-call timeouts are enforced before committing a result. Saving global settings does not restart a stopped campaign or reset counters. An explicit **Resume** or `/resume` adopts current global ceilings and routine-area allowances while preserving spent work. Raise an exhausted ceiling in Settings before continuing. A redirect also adopts current defaults but supersedes the prior objective's area permissions.

## Persistence and restore

Campaigns, areas, tasks, evidence IDs, measured usage, linked conversations, and events are stored in SQL. The worker uses the existing process-wide write/execution gates and bounded concurrency. This remains one application process, not a distributed lease protocol.

Startup pauses queued/running campaigns. Interrupted calls are marked failed instead of being replayed. A user explicitly resumes after checking saved work. Existing legacy research jobs are not converted into active campaigns.

Workspace backup format **11** preserves campaign and chat-action records, invocation/evidence accounting, conversational discoveries, the adaptive research lifecycle, and durable conversation attempts. Formats 1–11 are accepted. Invocation provider/model fields are optional for compatibility with older exports: both are retained when recorded, or both remain unknown. Every structured reference is validated before writes, then IDs are remapped consistently. Restored active campaigns are paused and pending chat actions are dismissed; interrupted tasks are not replayed. Active elapsed time is snapshotted at export, so time spent in the backup file does not consume research allowance. Credentials, remote-agent grants, and global preferences remain outside exports. The installation's automatic summary policy still applies to restored research; maintaining summaries does not resume investigations.

The detail endpoint returns the latest 200 campaign events; the backup preserves all events. Context supplied to a lead is bounded and reports omissions. A broad workspace review cannot claim to have evaluated every stored source when material was omitted.

## API

All owner requests use `X-Atlas-Workspace` selection and the existing local-origin protections.

| Endpoint | Behavior |
| --- | --- |
| `GET /api/campaigns?conversationId=…` | List originating, explicitly linked, or area-discussion campaigns. |
| `POST /api/campaigns` | Compatibility/control API: save an objective, origin conversation, scope, and optional explicit budget; queue the saved-knowledge planning pass. Optional `requestId` makes delivery idempotent. Normal chat starts use global defaults. |
| `GET /api/campaigns/{id}` | Current campaign, areas, tasks, recent events, and linked conversations. |
| `GET /api/campaigns/scopes/{scopeId}` | Resolve a saved chat reference to its campaign detail in the selected workspace. |
| `POST /api/campaigns/{id}/control` | `pause`, `resume`, `cancel`, or `redirect`, with the current `expectedVersion`; `useGlobalSettings:true` adopts current defaults on resume/redirect. |
| `POST /api/campaigns/{id}/budget` | Compatibility API for an explicit increase, preserving consumed allowance; normal UI limits live in Settings. |
| `POST /api/campaigns/{id}/milestones` | Set the next question and acceptance criteria within the same overall objective; uses `expectedVersion`. |
| `POST /api/campaigns/{id}/scopes/{scopeId}/decision` | Approve, reject, or defer an area; optional `maxTasks` remains supported for legacy clients. |
| `POST /api/campaigns/{id}/scopes/{scopeId}/discussion` | Create/reopen a discussion without authorizing work. |
| `POST /api/campaigns/{id}/conversations` | Attach an existing compatible conversation; no new model call or campaign. |

The application exposes `StageCreateUnderGateAsync` so review can create a new conversation, accept an external request, and stage its campaign in one transaction. That helper neither acquires another write gate nor saves independently. Agent-supplied requests do not call it until the owner or an explicitly authorized full-control delegate accepts the request. Full-control agents can also accept experiment reports and explicitly resume that existing campaign; the report retains its unverified provenance and continuation preserves spent work.

Demo mode exercises the orchestration with illustrative content and no live inference or web search. Controlled integration tests verify authorization, loops, budgets, state changes, citation checks, and portable history. They do not establish the usefulness or scientific correctness of a live model's plan.
