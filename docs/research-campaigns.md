# Objective-driven research campaigns

A campaign owns an objective independently of its conversations and the knowledge tree. Start one in a Research conversation by submitting the objective and a bounded budget. The objective is saved as a user message; starting the campaign does not also make a chat-model call.

The initial lead-researcher call reads saved knowledge without web tools. It can answer from existing evidence, identify the experiment needed next, stop when further research lacks value, or propose a small number of research areas. New areas require human approval. Creating a chat, linking it to an existing campaign, opening a discussion, and changing a chat's mode do not start research.

## Approval grants a bounded area

An area proposal explains the concept, its question, the uncertainty it addresses, expected outcome, boundaries, exclusions, and one to three initial tasks. It points to an existing topic or asks to create a genuinely new conceptual topic beneath an existing parent. Topic creation happens only when the user approves that area.

Approval grants up to three tasks by default (configurable between one and ten). Routine tasks within that approved area can then run without repeated approval, subject to campaign and original root-topic budgets. Papers, observations, experiments, and individual results are evidence attached to the concept. They do not automatically produce map branches. A worker cannot authorize a new area or schedule its own proposals.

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

## Controls and history

Pause and cancel retain completed evidence. Resume is explicit. Redirect changes the objective version, cancels outstanding work, and supersedes prior scope authorizations. It retains all prior evidence, events, and spending counters; it does not reset allowance. Completion checks the exact objective version and execution state, so a provider that returns after cancellation or redirection cannot publish stale findings.

Link an existing campaign into another conversation to discuss or follow it without making a duplicate campaign. The conversation must be in the same workspace and its selected knowledge scope must include the campaign scope. The original originating conversation remains recorded.

Opening **Discuss** on a proposed area creates or reuses an Ask conversation with a saved snapshot of the objective, area boundaries, and expected outcome. Opening the discussion makes no model call and does not approve the area. Current approval status is obtained from saved campaign records.

Workspace structure and provider changes are blocked while a campaign is queued or running. A paused campaign is bound to its original provider/model and is revalidated before resuming. An approved topic that has moved outside the campaign's scope cannot run. Scope changes do not erase the original topic's lifetime budget.

## Spending and time

The default campaign allowance is twelve model attempts, six research-enabled attempts, eight tasks, and thirty active minutes. At least two model calls are reserved conceptually for initial planning and final synthesis; the scheduler preserves the last available call for a result synthesis. It will not schedule another research task when doing so would remove that final review allowance.

Calls are reserved durably before provider invocation and failed/cancelled attempts retain their reservation. These are conservative admission counters, not a claim that every reserved attempt was billed by the provider. Existing root-topic model-call limits apply as well.

A **research call** is one model invocation with web-search capability. It is not one web search. Atlas records observed search-call IDs and actual input/output token usage when the provider returns them. Missing usage stays unknown; partial totals are labelled incomplete. The current transport does not promise an independent hard limit on every search the upstream model performs inside one invocation. It does not add unsupported billing-path options or fabricate a monetary cost.

Active time includes execution and waiting for an available local execution slot after work is claimed. Time waiting for human approval or while paused is excluded. Deadlines and per-call timeouts are enforced before committing a result. Budgets can be increased deliberately in the owner UI; increasing them does not itself resume stopped work.

## Persistence and restore

Campaigns, areas, tasks, evidence IDs, measured usage, linked conversations, and events are stored in SQL. The worker uses the existing process-wide write/execution gates and bounded concurrency. This remains one application process, not a distributed lease protocol.

Startup pauses queued/running campaigns. Interrupted calls are marked failed instead of being replayed. A user explicitly resumes after checking saved work. Existing legacy research jobs are not converted into active campaigns.

Workspace backup format **5** preserves complete campaign records and accepts older formats 1–4. Every structured reference is validated before writes, then IDs are remapped consistently. Restored active campaigns are paused; interrupted tasks are not replayed. Active elapsed time is snapshotted at export, so time spent sitting in a backup file does not consume research allowance. Credentials and remote-agent grants remain outside exports.

The detail endpoint returns the latest 200 campaign events; the backup preserves all events. Context supplied to a lead is bounded and reports omissions. A broad workspace review cannot claim to have evaluated every stored source when material was omitted.

## API

All owner requests use `X-Atlas-Workspace` selection and the existing local-origin protections.

| Endpoint | Behavior |
| --- | --- |
| `GET /api/campaigns?conversationId=…` | List originating, explicitly linked, or area-discussion campaigns. |
| `POST /api/campaigns` | Save an objective, origin conversation, scope, and budget; queue the saved-knowledge planning pass. Optional `requestId` makes delivery idempotent. |
| `GET /api/campaigns/{id}` | Current campaign, areas, tasks, recent events, and linked conversations. |
| `GET /api/campaigns/scopes/{scopeId}` | Resolve a saved chat reference to its campaign detail in the selected workspace. |
| `POST /api/campaigns/{id}/control` | `pause`, `resume`, `cancel`, or `redirect`, with the current `expectedVersion`. |
| `POST /api/campaigns/{id}/budget` | Explicitly increase allowed limits, preserving consumed allowance. |
| `POST /api/campaigns/{id}/scopes/{scopeId}/decision` | Approve, reject, or defer an area; approval can choose a smaller task allowance. |
| `POST /api/campaigns/{id}/scopes/{scopeId}/discussion` | Create/reopen an Ask conversation without authorizing work. |
| `POST /api/campaigns/{id}/conversations` | Attach an existing compatible conversation; no new model call or campaign. |

The application exposes `StageCreateUnderGateAsync` so owner review can create a new conversation, accept an external request, and stage its campaign in one transaction. That helper neither acquires another write gate nor saves independently. Agent-supplied requests do not call it until the owner has accepted the request.

Demo mode exercises the orchestration with illustrative content and no live inference or web search. Controlled integration tests verify authorization, loops, budgets, state changes, citation checks, and portable history. They do not establish the usefulness or scientific correctness of a live model's plan.
