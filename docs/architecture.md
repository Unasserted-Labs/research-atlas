# V0.1 design decisions

## Separate hierarchy, evidence, and conversations

A workspace owns exactly one parentless `ResearchNode` of kind `workspace`. Every topic has exactly one parent. Child creation accepts an existing parent and never rewires existing nodes, so ordinary operations cannot create cycles. Root identity and workspace creation are protected by the application's write gate; active jobs also have a durable filtered unique index.

A `ChatMessage` references the selected node. A message records its context node IDs and accepted source citations. It is not a research node and does not change tree structure. Research proposals created during a conversation are separately persisted; execution requires an explicit decision.

Scope resolution walks descendants, adds only ancestor titles/questions, and includes global instructions. It never gathers other nodes' conversations. The model receives bounded source records and literal IDs. Citation IDs are filtered against evidence actually included in the bounded prompt.

## Approval is an application invariant

Agents return structured proposals. They have no tool that approves or creates a child node. The application stores pending proposals and the decision endpoint, under a single write gate and atomic database save, creates the approved child and its job. Repeated approval returns the same child/job. Deferred and rejected tasks create neither.

A user can explicitly create a node and authorize its initial research job in one action. That action is distinct from an agent suggesting new work.

## Durable execution with bounded concurrency

Jobs are stored before worker execution. The worker claims queued work, reserves the root-topic model-request allowance, and marks the node researching. Each model response is validated before findings, sources, proposals, summary, and completion state commit together. The cancellation endpoint and completion path share the write gate, so cancellation wins over a late model result.

Workspace-state reads use that same gate while assembling nodes, evidence, proposals, and jobs. A response therefore cannot mix pre-completion evidence with a post-completion job status when a worker commits between database queries.

One process owns the execution and mutation gates. This is deliberate V0 scope, not a distributed lease implementation. To support multiple API instances, introduce database leases, fencing tokens, and transaction-level concurrency before increasing replica count.

## Provider integrity

Provider selection is explicit. A queued job records its provider, and changes are blocked while jobs or model calls are active. A chat waiting for a scope/execution gate rechecks the submitted provider/model before any budget reservation or saved user message. The OAuth callback only clears a pause and cannot change billing selection.

Microsoft Agent Framework consumes a small `IChatClient` implementation so both API-key and subscription inference use the same agent API while the application retains precise control over the Responses wire contract. The subscription path sends streamed, stateless requests and reads through terminal completion. Failed/incomplete/disconnected streams commit no partial research.

Token credentials live in a private Data Protection vault outside the research database. A stable host identity and issued OAuth registration are preserved. Refresh calls are serialized because refresh tokens rotate. UI endpoints expose connection status and a model list, never credentials.

## Knowledge graph projection

The SQL data model is authoritative. An optional projection periodically serializes a consistent snapshot and upserts it into the configured Omnigraph graph. Stable identifiers make repeating a load safe. Failed projections retain local state and retry without rerunning models. The Omnigraph status endpoint surfaces failures.

Research topic hierarchy and graph database revisions are separate concepts. In V0, approval controls starting a new investigation, not a separate review of the completed findings. Findings from an approved run become available when it completes. Versioned graph branches and reviewed publication of findings can be added later without changing the node hierarchy.

## Importing a research handoff

An immutable `MarkdownImport` belongs to a selected topic and stores the exact original text, SHA-256 content hash, provider/model, attempt, progress, draft plan, and accepted topic IDs. The import worker organizes material without changing the accepted research tree. Analysis uses the same execution gate and request budget as research and chat, but supplies no web-search tools. Each request reserves its allowance before contacting the model. Cancellation, retry, and completion use status and attempt guards under the write gate so an old attempt cannot publish a late result.

Live analysis processes every source chunk with line labels. Later chunks see known topic paths; reconciliation can merge or regroup topics while deterministic application code retains their evidence. The planner validates source ranges, URLs against their actual cited lines, existing-topic scope, and output limits. Demo organization uses local headings and conservative explicit markers instead of model calls.

Applying a reviewed plan validates topology, scope, depth, and workspace capacity, then commits nodes, evidence, pending proposals, and the applied state in one database save. Reapplying is idempotent. Several proposed branches may attach to one existing topic; attachment appends notes and never reparents that topic or replaces its question, summary, or conversations. Follow-ups remain pending proposals. Applying an import creates no research jobs.

A partial application also excludes descendants of skipped branches. Generated summaries and questions may span multiple branches, so partial application omits those generated fields from accepted context and uses a neutral continuation question for new topics. Notes and proposals whose source ranges overlap excluded passages are omitted conservatively, with explicit warnings. The complete original analysis remains reviewable in Imports. This prevents skipped research from reappearing through a shared summary or excerpt.

Imported findings have a category and document/line provenance. Imported URLs are unverified pointers, distinct from sources actually retrieved during a research run. Context selection prioritizes recent continuation briefs, decisions, and rejected approaches while retaining the selected subtree and existing context bounds. Omnigraph receives only applied import metadata and evidence relationships; original Markdown remains in SQL.

An idempotent additive startup upgrade adds import storage and nullable provenance columns to existing SQLite or PostgreSQL databases. It does not reset existing research. Execution remains single-process; the worker does not provide distributed leases or persist intermediate model chunks. An explicit retry restarts analysis of the preserved original.

## Evidence quality

Source observation is checked against the Responses web-search outputs. This prevents a model-generated arbitrary URL from being promoted to retrieved evidence. It does not prove that a cited page supports every associated claim, verify experiments, or establish source independence. Claim verification and conflicting-evidence review remain future capabilities.

The UI labels demonstration content; empty-source results are not presented as verified research. Source paraphrases are marked as such. Research and external pages are treated as untrusted data, and the model has no arbitrary shell, file-write, network-fetch, or approval tools.
