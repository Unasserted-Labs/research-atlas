# Research Atlas · persistent specialists preview

Open Atlas and ask a question. **Chat** retrieves prior expertise without changing it. Start a message with “Research” to investigate a subject or “Remember” to save an observation. **Specialists** shows the evidence, inherited knowledge and revision history. **Activity** reopens a session or stops a running investigation.

Download the [Windows or Linux desktop app](docs/desktop.md) to open Atlas in its own window. Start in [demo mode or with your configured provider](docs/specialists.md), [run a single executable](docs/standalone.md), or [connect Codex or Claude Code](docs/specialist-mcp.md). See [the storage and execution design](docs/specialist-design.md). The library is shared across projects on this installation. It has a separate backup from the existing workspace exports.

## Existing research workspaces · V0.4

Choose **Research workspaces** or visit `/research` for the workflow described below.

A personal, locally hosted research system with multiple independent workspaces, built with **.NET 10, Aspire 17, Microsoft Agent Framework, React, and TypeScript**. Talk with Atlas in **Chat**, then browse the organized knowledge in **Map**. Research grows within the areas you approve, and its findings and decisions return to the conversation that started it.

Start with [the practical research workflow](docs/getting-useful-research.md) to import accumulated notes, study without starting more work, or resume an objective after a prototype.

Ordinary questions can surface approaches to explain, compare, save, or investigate. Research records why the next step reuses evidence, investigates a new question, runs an experiment, or revises an approach. See [conversational discovery](docs/conversational-discovery.md), [adaptive research](docs/adaptive-research.md), and [usage and evidence accounting](docs/research-accounting.md).

Long messages and objectives retain up to **100,000 characters**, with visible counts and chat-only text attachments for larger material. Automatic research summaries, conversation memory, and adaptive context are enabled by default. One global **Settings** surface controls their behavior across workspaces. See [adaptive context and summaries](docs/adaptive-context.md) for defaults, usage reporting, and preservation guarantees.

## The experience

Start **New chat** to discuss, understand, or compare saved research. Tell Atlas what to investigate when you want new research; there is no Ask/Research selector or per-chat budget form. Clear commands such as `/research <objective>`, `/pause`, and `/resume` control research directly. Less explicit requests can produce a reviewable action card with **Run** and **Dismiss**. Ordinary explanations and quoted documents do not authorize research. Conversations keep their own knowledge scopes and histories; browsing the map does not change them.

- **Chat:** the primary view, with saved conversations in the collapsible sidebar. Copy messages or export the conversation as Markdown or JSON.
- **Map:** an interactive research tree, summaries, and typed evidence. Drag to pan, scroll or pinch to zoom, press **F** to fit, switch to list view, or drill into a node. Breadcrumbs return toward **All research**; Back and Forward retrace visited topics.
- **Side discussions:** open an answer or topic in its own chat to ask what it means. **Send answer to parent** brings a useful explanation back with its provenance, without starting another investigation.
- **Needs review:** pending areas and proposals show their purpose and waiting age. Open an explanation before approving, deferring, or rejecting. Research progress and its evidence appear inside the originating chat.

The chat can stay beside the map. Drag its divider to resize it or expand it to the full workspace. Collapse the sidebar when you need more space. Settings contains AI provider, research behavior, memory, usage and limits, local-agent connections, appearance, and data actions. Workspace instructions describe the project; operational preferences apply to the entire installation.

Each workspace has its own root, instructions, topics, evidence, conversations, imports, proposals, and execution history. Create, rename, archive, and restore workspaces through the switcher. Switching workspaces changes the view; already approved background research remains in its original workspace. The optional Agentic Research Systems example is explicitly illustrative.

**Saved for later**, **Approved**, and **Rejected** remain separate persistent proposal queues. Saving a proposal does not start work. Approved research reports back to the conversation that requested it, including the summary, new and reused evidence, map changes, and follow-up proposals.

Existing node-based chat histories are preserved as named conversations during the additive migration. Workspace backups preserve conversation identities, scopes, messages, and causal research references; older backup formats remain supported.

See [conversations](docs/conversations.md), [long responses and recovery](docs/conversational-reliability.md), [workspace layout controls](docs/workspace-layout.md), and [research workflow](docs/research-workflow.md).

**On first launch, the provider is Demo.** It makes no AI or web requests. It demonstrates the actual persistent application workflow with explicitly illustrative responses. Select a live provider to conduct research; later launches restore your saved provider choice.

## Run the desktop app

In the **Standalone executable** GitHub Actions run, download **AtlasDesktop-win-x64** or **AtlasDesktop-linux-x64**. Extract the entire package, including the Linux tar archive if applicable. Launch `AtlasDesktop.exe` or `./AtlasDesktop`. Electron displays the existing React interface. The bundled .NET 10 executable manages your data, providers and agent connections. Closing the window shuts down that service. See [desktop setup and packaging](docs/desktop.md).

## Run a standalone executable

The standalone build includes the .NET runtime, API, React UI, and SQLite support in one executable. Start `ResearchAtlas.exe` on Windows or `ResearchAtlas` on Linux to open the local UI. The running app does not require Node, a .NET installation, containers, or the Aspire dashboard. Research and credentials stay in the configured application-data directory, outside the executable.

Build with `./scripts/publish-standalone.ps1` on Windows or `./scripts/publish-standalone.sh` on Linux. The **Standalone executable** Actions workflow produces Windows x64 and Linux x64 artifacts and tests each copied executable in isolation. See [standalone builds and launch options](docs/standalone.md), including service mode, custom data directories, and the local MCP adapter.

## Quick start with Aspire

Prerequisites:

- [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0).
- [Aspire CLI 17.0.1 or compatible 17.x](https://aspire.dev/get-started/install-cli/), available on PATH.
- Node.js 22.17+ or 24 and npm.
- A container runtime such as Docker for the default PostgreSQL resource.

From the repository root:

```sh
npm --prefix src/Atlas.Web ci
aspire run --apphost src/Atlas.AppHost/Atlas.AppHost.csproj
```

Open **http://127.0.0.1:5173**. The Aspire dashboard also links to the web and API resources. The API uses port 5188. Using `127.0.0.1` consistently is required by the local ChatGPT OAuth callback; the UI redirects `localhost` automatically.

The AppHost starts PostgreSQL with a named data volume, the ASP.NET Core API, and the Vite React UI. API logs, traces, metrics, and health checks appear in Aspire. PostgreSQL stores workspace state, evidence, conversations, approvals, and jobs.

To run the same Aspire application using SQLite instead of Docker/PostgreSQL:

```sh
aspire run --apphost src/Atlas.AppHost/Atlas.AppHost.csproj -- --Atlas:UseSqlite=true
```

You can open `ResearchAtlas.slnx` in a .NET 10-compatible Visual Studio or Rider and select `Atlas.AppHost` as the startup project. Aspire 17 requires the Aspire CLI bundle even for project builds.

## Run without a container or Aspire dashboard

The API has an intentional persistent SQLite fallback. These scripts run the same API and frontend, not a substitute backend:

```powershell
# Windows PowerShell
./scripts/run-local.ps1
```

```sh
# Bash 4.3+ / Linux
./scripts/run-local.sh
```

Or use two terminals:

```sh
# Terminal 1
 dotnet run --project src/Atlas.Api/Atlas.Api.csproj
```

```sh
# Terminal 2
npm --prefix src/Atlas.Web ci
npm --prefix src/Atlas.Web run dev
```

SQLite data is stored in `src/Atlas.Api/data/atlas.db` by default. Restarting the application preserves all workspaces. The PostgreSQL and SQLite stores are separate; switching between them does not migrate data.

## Connect an AI provider

### ChatGPT subscription

1. Open **Settings → AI provider**.
2. Select **ChatGPT subscription** and **Sign in with ChatGPT**.
3. Authorize the local app and eligible plan usage on OpenAI's sign-in page.
4. Return to Settings, choose a model from the account's catalog, and save.

This implements OpenAI's official Sign in with ChatGPT flow for local/open-source apps. Account eligibility, available models, supported tools, and plan limits are determined by OpenAI. An identity-only sign-in is not treated as permission to use a plan.

The default callback is `http://127.0.0.1:5188/auth/callback`. The UI return URL is `http://127.0.0.1:5173/`. Configurable settings are `ChatGPT:CallbackUrl` and `ChatGPT:UiUrl`. For a self-hosted VM, forward those loopback ports to your own machine as described in the [official VM documentation](https://developers.openai.com/siwc/token-sharing-open-source/self-hosted-vms).

The app uses the public Responses API with stateless, streamed requests, and waits for a terminal successful response before committing results. Tokens stay on the server, protected using ASP.NET Core Data Protection and owner-only filesystem permissions. On Unix, the protection keys are local files protected by filesystem permissions; disk encryption is a separate host concern. Tokens never enter browser localStorage, research exports, or API state.

If subscription limits or authorization errors occur, live provider calls pause and jobs fail explicitly. Reconnect or save the model settings when you are ready to resume. The app never switches to API billing on its own.

**Live sign-in and live model calls require your account and were not performed as part of the supplied offline verification.** The OAuth, refresh, revocation, streamed-response, source-provenance, and failure paths have deterministic transport tests. See [the integration notes](docs/integrations.md).

### OpenAI API key

Configure the key on the **API project**, then choose **OpenAI API** in Settings and enter an available Responses model with web search and structured-output support:

```sh
dotnet user-secrets set "OpenAI:ApiKey" "YOUR_API_KEY" --project src/Atlas.Api
```

`OPENAI_API_KEY` and `OpenAI__ApiKey` environment variables are also supported. API usage is billed through the API account, separately from ChatGPT. No key input is exposed in the browser.

The model connection is shared across workspaces. Provider/model changes are blocked while research, import analysis, or organization analysis is queued/running in any workspace, or a model call is active. Cancel or finish that work before changing the billing provider. Pending proposals do not prevent a provider change; approval uses the provider selected at approval time.

### Model behavior

A campaign alternates a lead researcher with bounded investigations. The lead first reviews saved evidence without web-search tools, then proposes meaningful areas for approval. Approved areas permit routine questions within their task and campaign allowances. After the batch finishes, the lead synthesizes the results against the objective and decides whether to conclude, propose a concrete experiment, continue within approved areas, or ask for an expansion. Investigations use Microsoft Agent Framework with a bounded Responses request and hosted web search; validated evidence is saved atomically.

Returned source URLs must have appeared in the provider's web-search results or citation annotations. Model-invented URLs are discarded; a live research result without observed sources fails. This verifies source provenance, not that every claim is logically supported by its cited page. Excerpts are clearly labelled researcher paraphrases, and findings without supporting references are marked unverified/low confidence.

Ordinary chat answers and side discussions explain saved scoped evidence and history, with optional hosted web lookup controlled globally in Settings. Suggested concepts stay private to the conversation until explicitly saved or investigated. Observed web sources, saved evidence, and general explanations are labeled separately. Explicit research commands, selected investigations, or accepted action cards authorize execution; a model suggestion alone cannot do so. Existing one-shot research jobs and proposal histories remain available for compatibility. Opening a chat does not replay them.

## Import and organize existing research

Select the intended workspace and topic, then choose **Import research**. Upload `.md`, `.markdown`, or `.txt`, or paste a research handoff. Atlas saves the exact original before analyzing it. No special export format is required; the current input limit is **1 MiB of UTF-8 text**.

Use the optional **instructions** field to explain what Atlas should do with the material—for example, preserve rejected approaches, group concepts under existing disciplines, and suggest the next practical investigations. Instructions are saved separately from the immutable source Markdown. Reanalysis records its instruction version, and duplicate detection includes the instructions so a changed direction is not mistaken for a repeated upload.

Live imports organize concepts first: domains, problems, method families, methods, and investigations form the tree. Experiments, benchmarks, papers, decisions, rejected approaches, and other evidence are attached to those concepts instead of automatically becoming separate branches. Review the proposed categories and parents, rename or exclude branches, and attach material to existing topics before applying anything.

Follow-up proposals distinguish questions explicitly present in the source from **inferred research gaps**. An inferred gap is an analyst suggestion based on supplied evidence, with a reason and source-line provenance; it is not presented as an existing conclusion or decision. Both kinds wait in the ordinary approval queue. Importing and organizing never launch follow-up research automatically.

The **Imports** view preserves original files, drafts, progress, failures, and accepted results. **Organize** reviews an existing subtree and proposes conceptual parents, moves, and category changes. Its preview shows the changes before application. Existing evidence and conversation IDs remain attached to their topics. Demo offers local, labelled title/heading heuristics; use a connected model for semantic interpretation and gap analysis.

See [importing research](docs/importing-research.md), [workspaces and organization](docs/workspaces-and-organization.md), and the [optional ChatGPT export prompt](docs/chatgpt-research-export-prompt.md).

## Start or resume directed research

Choose **New chat**, keep **All research** or select a narrower knowledge scope, and describe the objective. For an explicit start, send `/research` followed by the problem, constraints, and useful outcome. Atlas saves the objective and uses the global defaults; no destination or budget dialog is needed. The first planning pass reviews saved knowledge before proposing a new investigation. Its coverage notice reports when that review is bounded; it does not assume omitted research is missing.

Approve a meaningful area with clear boundaries and expected outcome. Routine follow-ups inside it use the global research allowance without another approval for each search or question. A substantially new field or direction requires another decision. Findings, papers, and experiments attach to their relevant concepts; only approval of an explicitly new concept adds a map branch. Open a side discussion to understand a proposal before deciding.

The originating chat shows the research summary, pending decisions, work, new and reused evidence, and final result. Research can conclude, produce a testable experiment specification, or explain why more reading would not help. Call, task, time, and root-call ceilings are optional owner settings; new installations leave them disabled. No-progress detection is independent. When a finite call ceiling is enabled, research preserves a final synthesis opportunity. Purpose accounting distinguishes investigator, planning, synthesis, experiment-evaluation, and evidence-lookup calls. Research calls are included in total model calls; missing token/search usage stays unknown.

Advance a testable milestone while preserving the overall goal and approved areas. Linked reports retain the requested experiment, observed result, revision, and limitations. Their receipts distinguish received, accepted, evaluated, and applied evidence. New accepted measurements can reopen a prior conclusion for reassessment. Finishing one prototype does not establish the broader architecture.

Send `/resume` or choose **Resume** after saving new experimental evidence. **Follow existing research** attaches another conversation to the same work without duplicating it. New chats and side discussions do not pause running research. **Pause**, **Cancel**, and **Redirect** remain explicit controls; redirecting retains evidence and spent allowance while superseding old area permissions. Saving Settings alone does not resume stopped work; an explicit resume adopts the current global defaults without resetting spent counters.

See [objective-driven campaigns](docs/research-campaigns.md) for controls, approval boundaries, useful stop states, and budget behavior.

## Connect a coding agent

Open **Settings → Connections** to create a named, revocable connection. The default capability is read-only within a workspace or narrower branch. Enable **Full Atlas control** to delegate workbench actions across every workspace, including private chats and operational settings. Existing connections can be upgraded or downgraded with **Edit permissions**, preserving their token and original default scope. Copy the generated configuration into an MCP client that can launch a local stdio server; the configuration uses the same executable with `--mcp`.

The tools can retrieve saved knowledge and maintained summaries, drill into original evidence for a specific question, request a durable research objective, inspect its progress and prototype brief, and submit observed experiment results when granted those capabilities. An accepted objective creates a Research conversation and campaign. Scoped connections retain owner review and exclude private conversations and attachments from their knowledge tools.

A trusted full-control agent can discover workbench actions through `list_atlas_actions`, execute them with `perform_atlas_action`, and inspect durable results with `get_atlas_action`. It can approve meaningful research areas, accept its own experiment report, and explicitly resume the same campaign with those measurements. This supports a continuous research → prototype → evidence → research cycle without a new owner click at each step. Accepted reports remain unverified evidence. Global settings, chats, imports, tree organization, and workspace actions use the same application services as the UI. Connection permissions, credentials, and interactive account sign-in remain owner-controlled. See the [complete research-to-code cycle and example agent prompt](docs/local-agent-tools.md#research-to-code-workflow).

The high-level MCP workflow provides `ask_atlas`, `research_with_atlas`, `get_research_brief`, `get_next_experiment`, `report_experiment`, and `get_atlas_status`. A full-control coding agent can return linked measurements and request reassessment of the same goal in one durable, retry-safe operation. Briefs explain their evidence, pending reviews, usage, and next action; they include pointers for retrieving more detail. See [the agent workflow guide](docs/agent-workflows.md) for exact arguments and a complete example.

For [autonomous research collaboration](docs/autonomous-research-collaboration.md), a caller can authorize a bounded scope and stopping criteria up front, let Atlas choose investigations within that scope, and retain a finite cumulative allowance across the research/experiment loop. A targeted retry runs one failed investigation and one assessment while retaining successful work and earlier failure diagnostics. Atlas recommends research directions and experiments; the caller records engineering decisions.

The connection uses an isolated loopback agent listener with server-enforced scope and capabilities. It does not sandbox arbitrary code already running under the same OS account. It also does not imply local stdio support in every ChatGPT desktop edition. See [local agent setup, tools, and security boundaries](docs/local-agent-tools.md).

## Manage the research tree

Use a topic's action menu to rename or categorize it, move its whole subtree, attach a note or experiment, connect knowledge, or archive it. The server rejects cycles, excessive depth, cross-workspace moves, and structural changes while that workspace has active research, import/organization analysis, or conversations. Other workspaces can continue independently.

**Manage research** contains archived branches and structural history. Archiving preserves evidence and conversations while removing the branch from active context. Restore brings it back. Undo is available for the most recent unchanged structural edit; if that edit created organizational containers, undo archives those containers after restoring existing topics to their earlier positions. It does not delete observations added in the meantime.

Moving a branch never resets its original research budget. Workspace limits include archived topics, so archive/restore cannot be used to evade node limits. Each edit uses a structure version: a stale preview or browser tab must refresh instead of overwriting newer organization.

## Scope and conversation rules

| Selected scope | Evidence available to chat | Conversation history |
| --- | --- | --- |
| Workspace root | Active research in that workspace, subject to the context budget | The current independent conversation |
| Research topic | That topic and its active descendants, plus explicitly associated evidence | The current independent conversation |
| Nested topic | The same subtree rules, with ancestor titles/questions for orientation | The current independent conversation |
| **Include related topics** enabled | Also the directly related active topics in the same workspace | Saved turns whose recorded scope remains within the current context |

A semantic relationship such as **supports**, **contradicts**, **uses method**, or **derived from** connects ideas without moving either topic. Related-topic evidence is opt-in in the chat's scope panel. An explicit **evidence link** attaches one original finding or source to an additional topic; it preserves the original identifier and provenance rather than making a copy. Removing a link leaves the original evidence intact.

Workspace instructions apply only inside their workspace. Ancestor briefs contain titles/questions, not ancestor findings or summaries. Other topics' conversations are never gathered. Archived material is available for inspection but cannot be researched or edited until restored. Disabling related context excludes prior turns that were recorded with a wider related-node scope.

Context adapts to the configured capacity of the selected model, reserving output space. When its capacity is unknown, Atlas uses a global fallback of 65,536 estimated input tokens; that allowance is not a provider-capacity guarantee. Current input is preserved while Atlas selects recent and relevant history, fresh summaries, attachment passages, and supporting evidence. The initial raw-knowledge selection also has a 32,000-character default ceiling. These limits are separate from message storage. Overlapping scopes share one evidence allowance, and read-only tools can fetch supporting detail within that scope. **Context used** in an answer's menu shows coverage and usage. **Search saved knowledge** and topic inspection make no model call. Retrieval uses lexical relevance, not embeddings or an automatic truth score.

Summary upkeep and conversation memory are automatic by default and can be disabled in **Settings → Memory & knowledge**. Research summaries share a global allowance of 100 calls per UTC day across all workspaces; manual refreshes and failed reservations count too. Summaries retain evidence references, uncertainty, alternatives, and freshness; stale text is withheld. A long chat can compact one older batch before an answer when history pressure warrants it, preserving the complete original transcript. Failed automatic attempts are not replayed against unchanged input. See [adaptive context and summaries](docs/adaptive-context.md).

Before a campaign spends another research call, exact-investigation reuse checks its objective, approved boundaries, instructions, provider, and evidence revisions. Identical running work can be shared; unchanged saved results keep their original evidence IDs. A separate lead review still evaluates the result for the objective. Changed requirements or evidence prevent automatic reuse. See [knowledge retrieval and reuse](docs/knowledge-reuse.md).

For API clients, scoped requests use **`X-Atlas-Workspace: <workspace-id>`**. Omitting it is supported only when exactly one active workspace exists. Multiple active workspaces require explicit selection. This is local data separation, not multi-user authorization. See [the workspace API reference](docs/workspaces-and-organization.md#api-reference).

## Export and restore a workspace

**Settings → Data → Export workspace** produces a format-11 JSON backup, preserving research, original documents, instructions, imports, proposals, jobs, research objectives, conversations, complete chat attachments, memories, activity, usage, associations, and structural history. It also preserves side-chat relationships, discovery and shared-answer provenance, research-action records, invocation accounting, evidence receipts, milestones, hypotheses, experiment specifications and results, decisions, and review lineage. Conversation response attempts include available drafts, failures, and usage; restored active attempts become interrupted without replay. Provider credentials, agent grants, global preferences, and derived research-summary caches are excluded. Restored pending chat actions are dismissed and active investigations stay paused or failed until an explicit continuation. The installation's current global maintenance policy applies to restored workspaces, so summaries may be regenerated automatically; this does not resume their investigations.

**Restore a workspace backup** first validates the JSON and displays counts and warnings. Restore accepts formats 1–11, always creates a **new workspace**, and remaps internal IDs and references. Existing workspaces remain intact. Older formats cannot recover metadata their exporters did not include. Historical runs without detailed origins or result IDs remain labelled as unknown; Atlas does not invent that history from the current tree.

Restored queued/running jobs and imports are marked failed with an explicit continuation message. Organization drafts must be regenerated against the restored tree. Restore never restarts investigations automatically. The file limit is **64 MiB**; depth and node limits also apply. Larger backups are rejected explicitly, without truncating saved originals. See [backup and restore](docs/backups.md) for format compatibility, validation, and maintenance behavior.

## Omnigraph

Omnigraph is an **optional typed knowledge projection**. PostgreSQL/SQLite is authoritative for execution, approval, and conversation state; the map and chat work without a graph server. With a connection configured, Atlas reconciles workspace membership, topic categories and hierarchy, evidence, imports, semantic relationships, evidence associations, proposals, and conversations into Omnigraph using stable identities and idempotent merge loads.

This makes network outages recoverable without a dual-write transaction: saved application state remains intact, and the next successful reconciliation catches the graph up. Settings shows disabled, waiting, synced, or error status. Archive and unlink operations retain tombstones so the projection can distinguish active and retired knowledge. SQL remains authoritative during projection outages.

The logical research tree is represented by `ResearchNode` and `Contains` edges. Omnigraph revision branches are a separate version-control mechanism. Atlas writes its approved application's knowledge projection to the Omnigraph `main` branch; it does not create a database revision branch for each research topic.

See [Omnigraph setup and validation](docs/omnigraph.md), the supplied schema, cluster policies, and queries under `infra/omnigraph`.

## Operational bounds

Operational preferences are saved globally under the application's data directory. Server configuration supplies initial defaults and structural limits; the Settings UI exposes routine controls and advanced emergency ceilings.

| Setting | Default |
| --- | ---: |
| Concurrent model executions | 2 |
| Optional response deadline (`Research:TimeoutSeconds`) | None; an explicit positive configuration value remains enforced |
| Maximum research depth, workspace root = 0 | 8 |
| Maximum nodes per workspace | 200 |
| Legacy one-shot research and assessment runs charged to each original root-topic budget | 20 |
| Optional root model-call ceiling, including assessments, imports, organization, and chat | Disabled for new installations; configured value 10,000 when enabled |
| Optional new research objective ceilings | Disabled for new installations; configured values 96 model attempts, 64 research attempts, 48 tasks, 180 active minutes when enabled |
| Stop repeated work without new evidence or a meaningful decision | Enabled; 3 rounds |
| Proposed children per run | 4 maximum; live prompt returns up to 3 |
| Initial research-evidence selection | 32,000 characters, within the selected adaptive context profile |
| Chat message or campaign objective | 100,000 characters |
| Chat text attachments | Four per message, 1 MiB each |
| Automatic context | Configured model window minus output reserve; 65,536 estimated input-token fallback when unknown |
| Research-summary upkeep | Automatic; 100 reservations across all workspaces per UTC day |
| Conversation memory | Automatic when older history puts pressure on context; original transcript retained |

A request reservation is consumed before entering a provider, including when the request fails. Limits are enforced on the server. Budget-root membership is immutable when topics move. Request counts and timeouts are not exact dollar or token caps: hosted search can perform several billable operations within one request, and provider work can continue briefly after client cancellation. V0 requests at most six searches in the prompt; the subscription API does not expose a hard `max_tool_calls` cap.

Approvals are transactional and idempotent. Double-clicking approval creates one node and job. A cancelled job cannot commit a late result. On restart, interrupted running jobs become failed with an explicit retry message. Already-approved queued jobs resume. Failed paid work is not silently retried.

## Architecture

This is a modular monolith: one API/worker process and one application database. Aspire orchestrates its dependencies and the frontend.

- `Atlas.AppHost`: Aspire resource topology and service wiring.
- `Atlas.ServiceDefaults`: OpenTelemetry, service discovery, and health endpoints.
- `Atlas.Api/Data`: persistence entities and EF Core model.
- `Atlas.Api/Research`: scope construction, objectives and activity, saved-knowledge assessments, application operations, budgets, and durable worker.
- `Atlas.Api/Context`: input preservation, context profiles, chat attachments, and incremental conversation memory.
- `Atlas.Api/Knowledge`: query-ranked retrieval, scoped read tools, and exact investigation reuse.
- `Atlas.Api/KnowledgeSummaries`: revision-checked derived research briefs, global maintenance policy, and bounded upkeep jobs.
- `Atlas.Api/Settings`: durable installation-wide preferences, usage disclosures, and live operational settings.
- `Atlas.Api/Providers`: Microsoft Agent Framework adapter, direct Responses transport, official ChatGPT OAuth, and demo provider.
- `Atlas.Api/Ingestion`: durable Markdown imports, concept taxonomy, gap proposals, provenance, and reviewed application.
- `Atlas.Api/Workspaces`: explicit workspace selection, tree edits, archive, evidence associations, and audit/undo.
- `Atlas.Api/Organization`: durable previews for reorganizing existing knowledge without duplicating its evidence.
- `Atlas.Api/Backups`: format-1–11 validation, complete exports, and isolated restoration with remapped IDs.
- `Atlas.Api/Integrations`: revocable scoped or full-control grants, the isolated local agent API, delegated workbench actions, and reviewable submissions.
- `Atlas.Api/Mcp`: official SDK stdio tools that call only the isolated agent API.
- `Atlas.Api/Hosting`: single-executable startup, data paths, and embedded frontend serving.
- `Atlas.Api/KnowledgeGraph`: optional Omnigraph projection.
- `Atlas.Web`: React/Vite UI.
- `tests/Atlas.Api.Tests`: actual HTTP/SQLite tests plus fake-transport provider tests.
- `tests/Atlas.Browser`: a real browser workflow against the .NET API and Vite.

`GET /api/state` provides the workspace view. The UI polls that view every three seconds. Conversations use saved server-owned response attempts with streamed activity and provisional answer text; reopening a chat reattaches to its current attempt. Legacy blocking message routes remain available. See [conversation execution and recovery](docs/conversational-reliability.md) for API contracts, explicit Stop/Retry controls, and restart behavior.

## Build and test

```sh
dotnet restore ResearchAtlas.slnx --locked-mode
dotnet build ResearchAtlas.slnx --no-restore
dotnet test tests/Atlas.Api.Tests/Atlas.Api.Tests.csproj --no-restore
npm --prefix src/Atlas.Web ci
npm --prefix src/Atlas.Web run build
```

Browser workflow:

```sh
npm --prefix tests/Atlas.Browser ci
cd tests/Atlas.Browser
npx playwright install chromium
npm test
```

The browser test starts isolated temporary demo data, the real .NET API, and Vite. Ports 5173 and 5188 must be free. It requires a Debug API build (`dotnet build src/Atlas.Api`) because it starts the server with `--no-build`.

See [verification results](docs/verification.md) for what was actually exercised, including external-service limits.

The [research evaluation harness](docs/research-evaluation.md) scores recorded evidence handoffs, useful decision artifacts, repeated work, omitted accepted reports, and model-call purpose. Its bundled three-condition comparison is an explicitly scripted offline replay, not a live product benchmark. The same document defines a controlled live comparison; no token savings or research-quality improvement is inferred from fixture data.

## Current boundaries

This is for one person, multiple workspaces, and one API instance. There is no multi-user login or public-hosted authorization layer. The server defaults to loopback addresses and local-origin checks. A workspace-selection header is not an access-control credential.

Fresh databases use EF `EnsureCreated`; additive startup upgrades preserve existing V0/V0.1/V0.2/V0.3 data while adding import provenance, workspace membership, categories, archives, immutable budget roots, associations, structural history, research workflow records, instruction versions, and local integration records. Upgrades do not reset the database or fabricate historical provenance. Keep ordinary database backups when updating. PostgreSQL and SQLite remain separate stores; an explicit JSON export/restore creates a portable workspace copy.

Distributed API workers, permanent deletion, PDF/binary ingestion, embedding-based semantic retrieval, graph revision review/merge, scheduled web-research refresh, and independent claim verification remain outside this release. Mobile apps, PWA notifications, QR pairing, and remote tunnels are deferred. Original Markdown is preserved; full external web pages are not archived.

### Review target

The V0.4 stack builds on the existing layout and workflow PRs. Review independent conversations first, then objective-driven campaigns, knowledge retrieval/reuse, and local-agent campaign/experiment integration. Each feature PR targets the preceding branch, preserving separate review scopes. The stack is intentionally left open for review.

The adaptive-context PR adds long-input preservation, conversation memory, maintained research summaries, and progressive evidence retrieval. The simplified-experience PR stacks on it, bringing Chat and Map navigation, side discussions, direct chat research controls, and one global Settings surface with automatic memory defaults.

See [V0.4 verification](docs/verification-v0.4.md) for automated checks and their practical limits. Earlier [verification results](docs/verification.md) retain the V0.3 baseline. Live-provider research quality is not implied by Demo or controlled test workflows.


## Experimental persistent specialists

The stacked specialist preview adds an independent, local expertise library without changing existing workspace data. Open the Specialists preview link (or `/?specialists=1`). See [usage and agent integration](docs/using-specialists.md) and [architecture and limitations](docs/persistent-specialists.md). This is an experimental draft, not a replacement for legacy research.
