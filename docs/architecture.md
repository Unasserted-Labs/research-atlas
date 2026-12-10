# Architecture and design decisions

## Separate hierarchy, evidence, and conversations

Each workspace owns exactly one parentless `ResearchNode` of kind `workspace`. Every topic has one parent in that workspace and an immutable `WorkspaceId`. The common `TreeEditor` validates both manual edits and reviewed organization batches, including ownership, root preservation, parent references, cycles, depth, and capacity. Root identity and mutations are protected by the application write gate; active jobs also have a durable filtered unique index.

Tree nodes organize concepts: domains, problems, method families, methods, and investigations. The generic `topic` category remains compatible with older and manually created nodes. Experiments, benchmarks, papers, decisions, rejected approaches, and findings are typed evidence attached to concepts rather than mandatory new branches.

A `Conversation` belongs to one workspace and selects one to eight knowledge scopes independently of the tree. `ChatMessage.ConversationId` identifies its thread; the legacy `NodeId` retains the primary evidence scope at send time. Messages record scope, accepted citations, validated navigation references, and optional durable research actions. Normal answers use saved knowledge. Explicit owner chat commands or accepted action cards invoke campaign controls; model suggestions remain pending. Parent links and `ConversationShare` receipts support side discussions without automatically merging their private histories or granting research permission. Historical node chats migrate without changing IDs or starting jobs. Legacy mode/profile fields remain for API and backup compatibility. See [conversations](conversations.md).

Scope resolution walks active descendants, adds only ancestor titles/questions, and includes that workspace's instructions. It never gathers other nodes' conversations. The model receives bounded source records and literal IDs. Citation IDs are filtered against evidence actually included in the bounded prompt.

## Explicit workspace selection

One local installation supports multiple independent workspaces. `WorkspaceScope` resolves `X-Atlas-Workspace` for every scoped request. An omitted header falls back only when exactly one active workspace exists; ambiguous selection returns a conflict. Node, proposal, job, import, and evidence IDs cannot escape the selected workspace. Findings, sources, messages, jobs, proposals, imports, and reservations are scoped through their owning node; associations, previews, and audit records also carry their workspace directly.

Workers resolve ownership from durable target IDs, not a global UI selection. Changing the viewed workspace cannot redirect a running job's instructions or results. Provider credentials/billing selection and display preferences remain installation-wide. This is single-user data separation, not multi-tenant authentication or authorization.

## Relations and explicit evidence associations

`NodeRelation` records a typed semantic relationship without changing either topic's parent. Related-topic context is opt-in and adds directly related active nodes from the same workspace. `EvidenceLink` associates one original finding or source with an additional topic; it preserves the evidence's original ID, owner, and provenance. The context builder includes that explicitly associated evidence without copying its row.

Archived topics and archived evidence owners are omitted from active context. When related context is disabled, historical turns whose recorded scope is wider than the current context are omitted from model input. Citation filtering still admits only sources actually included in the bounded prompt.

## Versioned tree changes and undo

Manual moves, category/title/question edits, archive/restore, association changes, and organization plans share `TreeEditor`. Requests carry the workspace's `StructureVersion`; stale edits require another review. Applying a reviewed batch never merges/deletes existing topics or overwrites their evidence and conversations.

Structural edits wait for that workspace's queued/running research, import/organization analysis, and active/waiting conversations to finish. Activity in another workspace does not block an edit. `ApplyUnderGateAsync` and `UndoUnderGateAsync` stage changes without taking another gate or saving, so organization status, audit, and tree changes commit in one relational transaction.

`TreeChange` retains structural before/after snapshots, revisions, reasons, and timestamps. Only the latest unchanged structural edit can be undone. Existing topics return to their earlier parent/category/title/question state. New containers introduced by the edit are archived after existing topics are moved back, preserving observations subsequently attached to them. Unlink operations retain tombstones for graph reconciliation. There is no permanent deletion endpoint.

Every node has an immutable `BudgetRootId` assigned at creation. Descendants inherit their original root-topic budget. Moves cannot transfer previous reservations or reset exhausted request/run allowances. Archived nodes still count toward the workspace node limit.

## Approval is an application invariant

Agents return structured proposals. They have no tool that approves or creates a child node. The application stores pending proposals and the decision endpoint, under a single write gate and atomic database save, creates the approved child and its job. Repeated approval returns the same child/job. Deferred and rejected tasks create neither. Saved proposals can return to review without starting a job. Import proposals distinguish explicit source questions from inferred gaps; both require the same approval.

A user can explicitly create a node and authorize its initial research job in one action. That action is distinct from an agent suggesting new work.

## Goals and durable conversation activity

`ResearchGoal` retains the objective, originating scope/user message, and optional request/import IDs. Proposals and jobs preserve their canonical origin. `GoalProposalLink` associates additional objectives with reused pending proposals; successful runs propagate those associations to their follow-ups. This preserves later causal branches without rewriting the original provenance or relying on today's tree structure. `ResearchActivity` stores a delivery to the target, its parent scopes, and every linked originating conversation. It is status/synthesis metadata, never a finding.

The job result contains exact new and reused finding/source/node/proposal IDs. New evidence records retain their originating job ID; reused rows retain their earlier provenance. Evidence, run completion, pending proposals, goal links, and completion receipts commit together. Delivery never invokes a model. Per-conversation activity reads are a recent 200-row window; goal details and exports retain the full records.

A root or topic assessment is an explicit queued job of kind `assessment`. It makes one no-search model call over bounded saved context, saves a summary and optional ranked proposals, and creates no findings or new research nodes. It does not overwrite existing summaries. Provider output can nominate an existing conceptual parent only within the active selected subtree. The context includes category/parent IDs, so useful follow-ups can remain under existing concepts. Truncation is disclosed in the saved assessment. See [research workflow](research-workflow.md).

Chat request IDs bind an intentional submission to its content and related-scope choice. Duplicate completed requests return the existing answer; pending/failed duplicates require an explicit new request ID. A failed response transaction clears staged model output and marks only the saved user request failed. Startup marks interrupted pending messages failed before accepting HTTP requests, without replaying them. Historical runs lacking causal details retain empty origins/results rather than inferred provenance.

## Durable execution with bounded concurrency

Jobs are stored before worker execution. The worker claims queued work, resolves the owning workspace, reserves the original root-topic model-request allowance, and marks the node researching. Each model response is validated before findings, sources, proposals, summary, and completion state commit together. The cancellation endpoint and completion path share the write gate, so cancellation wins over a late model result.

Workspace-state reads use that same gate while assembling nodes, evidence, proposals, and jobs. A response therefore cannot mix pre-completion evidence with a post-completion job status when a worker commits between database queries.

One process owns the execution and mutation gates. This is deliberate V0 scope, not a distributed lease implementation. To support multiple API instances, introduce database leases, fencing tokens, and transaction-level concurrency before increasing replica count.

## Provider integrity

Provider selection is explicit. A queued job records its provider and model, and changes are blocked while research, imports, organization analysis, or executing model calls are active across workspaces. A chat waiting for a scope/execution gate rechecks the submitted provider/model before any budget reservation or saved user message. The OAuth callback only clears a pause and cannot change billing selection.

Microsoft Agent Framework consumes a small `IChatClient` implementation so both API-key and subscription inference use the same agent API while the application retains precise control over the Responses wire contract. The subscription path sends streamed, stateless requests and reads through terminal completion. Failed/incomplete/disconnected streams commit no partial research.

Token credentials live in a private Data Protection vault outside the research database. A stable host identity and issued OAuth registration are preserved. Refresh calls are serialized because refresh tokens rotate. UI endpoints expose connection status and a model list, never credentials.

## Knowledge graph projection

The SQL data model is authoritative. An optional projection periodically serializes a consistent snapshot and upserts it into the configured Omnigraph graph. Stable identifiers make repeating a load safe. Failed projections retain local state and retry without rerunning models. The Omnigraph status endpoint surfaces failures.

Research topic hierarchy and graph database revisions are separate concepts. In V0, approval controls starting a new investigation, not a separate review of the completed findings. Findings from an approved run become available when it completes. Versioned graph branches and reviewed publication of findings can be added later without changing the node hierarchy.

## Importing a research handoff

An immutable `MarkdownImport` belongs to a selected topic and stores the exact original text, SHA-256 content hash, provider/model, attempt, progress, draft plan, and accepted topic IDs. User-supplied import instructions are separate trusted preferences, with their own normalized hash, version, and retry history. Deduplication uses target, original content hash, and instruction hash; original source text is never modified by revised instructions. The import worker organizes material without changing the accepted research tree. Analysis uses the same execution gate and request budget as research and chat, but supplies no web-search tools. Each request reserves its allowance before contacting the model. Cancellation, retry, and completion use status and attempt guards under the write gate so an old attempt cannot publish a late result.

Live analysis processes every source chunk with line labels and proposes a concept taxonomy. Experiments, benchmarks, papers, decisions, and other artifacts remain attached notes. Later chunks see known topic paths; reconciliation can merge or regroup proposed concepts while deterministic application code retains their evidence. Existing-scope notes are supplied as a bounded sample with explicit truncation information. Explicit source follow-ups and inferred research gaps carry distinct origins, rationales, and original line references. The planner validates source ranges, URLs against their actual cited lines, existing-topic scope, and output limits. Demo organization uses local headings and conservative explicit markers instead of model calls.

Applying a reviewed plan validates topology, scope, depth, and workspace capacity, then commits nodes, evidence, pending proposals, and the applied state in one database save. Reapplying is idempotent. Several proposed branches may attach to one existing topic; attachment appends notes and never reparents that topic or replaces its question, summary, or conversations. Shared evidence can be attached through `EvidenceLink`, retaining one original evidence record. Follow-ups remain pending proposals. Applying an import creates no research jobs.

A partial application also excludes descendants of skipped branches. Generated summaries and questions may span multiple branches, so partial application omits those generated fields from accepted context and uses a neutral continuation question for new topics. Notes and proposals whose source ranges overlap excluded passages are omitted conservatively, with explicit warnings. The complete original analysis remains reviewable in Imports. This prevents skipped research from reappearing through a shared summary or excerpt.

Imported findings have a note kind and document/line provenance. Imported URLs are unverified pointers, distinct from sources actually retrieved during a research run. Context selection prioritizes recent continuation briefs, decisions, and rejected approaches while retaining the selected subtree and existing context bounds. Omnigraph receives only applied import metadata and evidence relationships; original Markdown remains in SQL.

An idempotent additive startup upgrade adds import storage and nullable provenance columns to existing SQLite or PostgreSQL databases. It does not reset existing research. Execution remains single-process; the worker does not provide distributed leases or persist intermediate model chunks. An explicit retry restarts analysis of the preserved original.

## Organization previews

`OrganizationPreview` persists the target, source structure version, provider/model, preferences, plan, status, and applied history reference. Analysis changes no accepted research. A live preview uses topic titles, questions, summaries, categories, and evidence-kind counts; it does not reread every complete source document. One bounded model request may propose new conceptual parents and reparent/category changes to existing topic IDs. It has no web-search, approval, or evidence-rewriting tools.

Review selects which changes to apply. A stale structure version rejects application; a current plan commits through `TreeEditor`. Undo uses the same guarded structural history. Demo uses deterministic title patterns and recognizable method families, with explicit limitations. It performs no semantic assessment or paid model call.

## Backup compatibility and startup upgrades

Format-4 export captures one workspace, including archived research, messages/citations, original Markdown/plans and instruction versions, goals/shared-goal links, exact run results and activity deliveries, request reservations, associations, structural history, and organization previews. Credentials remain excluded. Validation accepts formats 1, 2, 3, and 4 and checks IDs, ownership, hierarchy/archive consistency, references, hashes, provenance ranges, execution states, active-association duplication, and configured limits before any writes.

Restore always creates a new workspace. IDs and structured references are remapped consistently. Existing workspaces stay intact. Unfinished jobs/imports become failed; organization drafts require regeneration. Historical audit records remain available for inspection but cannot undo across the restore boundary. Format 1 cannot reconstruct request reservations or history its exporter never included.

Fresh stores use EF `EnsureCreated`. Additive startup upgrades retain existing SQLite/PostgreSQL records and backfill workspace ownership and immutable budget membership from the original tree. The system remains single-process, and these upgrades do not constitute a general EF migration-history framework. See [backup and restore](backups.md).

## Evidence quality

Source observation is checked against the Responses web-search outputs. This prevents a model-generated arbitrary URL from being promoted to retrieved evidence. It does not prove that a cited page supports every associated claim, verify experiments, or establish source independence. Claim verification and conflicting-evidence review remain future capabilities.

The UI labels demonstration content; empty-source results are not presented as verified research. Source paraphrases are marked as such. Research and external pages are treated as untrusted data, and the model has no arbitrary shell, file-write, network-fetch, or approval tools.
