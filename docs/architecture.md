# V0 design decisions

## Separate hierarchy, evidence, and conversations

A workspace owns exactly one parentless `ResearchNode` of kind `workspace`. Every topic has exactly one parent. Child creation accepts an existing parent and never rewires existing nodes, so ordinary operations cannot create cycles. Root identity and workspace creation are protected by the application's write gate; active jobs also have a durable filtered unique index.

A `ChatMessage` references the selected node. A message records its context node IDs and accepted source citations. It is not a research node and does not change tree structure. Research proposals created during a conversation are separately persisted; execution requires an explicit decision.

Scope resolution walks descendants, adds only ancestor titles/questions, and includes global instructions. It never gathers other nodes' conversations. The model receives bounded source records and literal IDs. Citation IDs are filtered against evidence actually included in the bounded prompt.

## Approval is an application invariant

Agents return structured proposals. They have no tool that approves or creates a child node. The application stores pending proposals and the decision endpoint, under a single write gate and atomic database save, creates the approved child and its job. Repeated approval returns the same child/job. Deferred and rejected tasks create neither.

A user can explicitly create a node and authorize its initial research job in one action. That action is distinct from an agent suggesting new work.

## Durable execution with bounded concurrency

Jobs are stored before worker execution. The worker claims queued work, reserves the root-topic model-request allowance, and marks the node researching. Each model response is validated before findings, sources, proposals, summary, and completion state commit together. The cancellation endpoint and completion path share the write gate, so cancellation wins over a late model result.

One process owns the execution and mutation gates. This is deliberate V0 scope, not a distributed lease implementation. To support multiple API instances, introduce database leases, fencing tokens, and transaction-level concurrency before increasing replica count.

## Provider integrity

Provider selection is explicit. A queued job records its provider, and changes are blocked while jobs or model calls are active. A chat waiting for a scope/execution gate rechecks the submitted provider/model before any budget reservation or saved user message. The OAuth callback only clears a pause and cannot change billing selection.

Microsoft Agent Framework consumes a small `IChatClient` implementation so both API-key and subscription inference use the same agent API while the application retains precise control over the Responses wire contract. The subscription path sends streamed, stateless requests and reads through terminal completion. Failed/incomplete/disconnected streams commit no partial research.

Token credentials live in a private Data Protection vault outside the research database. A stable host identity and issued OAuth registration are preserved. Refresh calls are serialized because refresh tokens rotate. UI endpoints expose connection status and a model list, never credentials.

## Knowledge graph projection

The SQL data model is authoritative. An optional projection periodically serializes a consistent snapshot and upserts it into the configured Omnigraph graph. Stable identifiers make repeating a load safe. Failed projections retain local state and retry without rerunning models. The Omnigraph status endpoint surfaces failures.

Research topic hierarchy and graph database revisions are separate concepts. In V0, approval controls starting a new investigation, not a separate review of the completed findings. Findings from an approved run become available when it completes. Versioned graph branches and reviewed publication of findings can be added later without changing the node hierarchy.

## Evidence quality

Source observation is checked against the Responses web-search outputs. This prevents a model-generated arbitrary URL from being promoted to retrieved evidence. It does not prove that a cited page supports every associated claim, verify experiments, or establish source independence. Claim verification and conflicting-evidence review remain future capabilities.

The UI labels demonstration content; empty-source results are not presented as verified research. Source paraphrases are marked as such. Research and external pages are treated as untrusted data, and the model has no arbitrary shell, file-write, network-fetch, or approval tools.
