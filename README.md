# Research Atlas — V0.1

A personal, locally hosted research workspace built with **.NET 10, Aspire 17, Microsoft Agent Framework, React, and TypeScript**. Research grows as a tree you direct. Conversations are separate, persistent histories attached to a selected scope.

## The experience

- **Left:** your workspace root and nested research topics, with search and expandable branches.
- **Center:** an interactive research map, evidence, pending proposals, and job activity. Pan, zoom, fit, switch to list view, or drill into a node.
- **Right:** a conversation with the selected topic and its descendants. Select the workspace root to discuss all saved research.

Setup accepts a workspace name and research instructions inherited throughout the tree. An optional Agentic Research Systems example demonstrates a multi-level research tree. Every sample is labelled illustrative.

Ask a scoped chat to research a question to propose a new branch, or create one directly with **New research topic**. An agent-generated proposal never starts work until you approve it. Approved branches can propose further branches. Defer and reject decisions are saved.

**On first launch, the provider is Demo.** It makes no AI or web requests. It demonstrates the actual persistent application workflow with explicitly illustrative responses. Select a live provider to conduct research; later launches restore your saved provider choice.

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

SQLite data is stored in `src/Atlas.Api/data/atlas.db` by default. Restarting the application preserves the workspace. The PostgreSQL and SQLite stores are separate; switching between them does not migrate data.

## Connect an AI provider

### ChatGPT subscription

1. Open **Settings → Model connection**.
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

Provider/model changes are blocked while research or import analysis is queued/running or a model call is active. Cancel or finish that work before changing the billing provider. Pending proposals do not prevent a provider change; approval uses the provider selected at approval time.

### Model behavior

Each research job creates a fresh Microsoft Agent Framework agent and performs one bounded Responses request with hosted web search. A job returns a summary, findings, source references, and proposed follow-up questions. The worker validates the structured result before saving it atomically.

Returned source URLs must have appeared in the provider's web-search results or citation annotations. Model-invented URLs are discarded; a live research result without observed sources fails. This verifies source provenance, not that every claim is logically supported by its cited page. Excerpts are clearly labelled researcher paraphrases, and findings without supporting references are marked unverified/low confidence.

Chat uses saved scoped evidence and history. It does not perform web search. When you explicitly ask it to research something, it can add pending proposals for your review. It cannot approve proposals or launch children by itself.

## Import research from ChatGPT or personal notes

Select the workspace root or any topic, then choose **Import research**. Upload an ordinary `.md` file or paste a research dump. Atlas saves the original, analyzes it in bounded chunks, and proposes nested topics with findings, decisions, hypotheses, rejected approaches, unresolved questions, and a brief describing where you left off.

Review the proposed tree, rename or exclude branches, and associate material with existing topics before applying it. Imported evidence retains references to the original file's lines and is labelled unverified. Follow-up investigations enter the existing approval inbox; importing never launches them automatically.

The **Imports** view preserves pending drafts, progress, failures, and completed imports. Repeated application is idempotent, and analysis failures retain the original file for an explicit retry. Use a connected model provider for semantic organization; Demo mode offers clearly labelled local Markdown organization.

See [the import guide](docs/importing-research.md) and the [copyable ChatGPT export prompt](docs/chatgpt-research-export-prompt.md). No special export format is required. The current text limit is 1 MiB of UTF-8 data per import.

## Scope and conversation rules

| Selected scope | Evidence available to chat | Conversation history |
| --- | --- | --- |
| Workspace root | All research nodes and their evidence, subject to the context budget | Workspace-root conversation |
| Root research topic | That topic and every descendant | That topic's conversation |
| Nested topic | That topic and its descendants; ancestor titles/questions for orientation | That nested topic's conversation |

Sibling findings and sibling conversations do not leak into a branch chat. Global workspace instructions are included in every run and chat. Ancestor briefs do not include ancestor findings or summaries.

Context is assembled deterministically, selected node first, then descendants. It is bounded to 32,000 characters by default. The scope panel shows when evidence was omitted; narrow the selected branch to use a smaller, more relevant context. V0 does not yet use semantic retrieval, embeddings, or automatic context summarization.

Research nodes and chat messages are separate entities. Moving around the tree changes the chat scope, and returning to a node restores its own history. A JSON workspace export includes both research and conversations, but not credentials. Import/restore from that export is not implemented in V0.

## Omnigraph

Omnigraph is an **optional typed knowledge projection**. PostgreSQL/SQLite is authoritative for execution, approval, and conversation state; the map and chat work without a graph server. With a connection configured, Atlas reconciles topics, findings, sources, proposals/decisions, and conversations into Omnigraph using stable identities and idempotent merge loads.

This makes network outages recoverable without a dual-write transaction: saved application state remains intact, and the next successful reconciliation catches the graph up. Settings shows disabled, waiting, synced, or error status. V0 retains historical evidence and has no deletion endpoint, so reconciliation does not leave deleted application entities behind.

The logical research tree is represented by `ResearchNode` and `Contains` edges. Omnigraph revision branches are a separate version-control mechanism. V0 writes its approved application's knowledge projection to `main`; it does not create a database revision branch for each research topic.

See [Omnigraph setup and validation](docs/omnigraph.md), the supplied schema, cluster policies, and queries under `infra/omnigraph`.

## Operational bounds

Defaults in `src/Atlas.Api/appsettings.json`:

| Setting | Default |
| --- | ---: |
| Concurrent model executions | 2 |
| Research timeout | 180 seconds |
| Maximum research depth, workspace root = 0 | 8 |
| Maximum nodes per workspace | 200 |
| Research runs per root topic, including descendants | 20 |
| Model requests per root topic, including imports, chat, and descendants | 100 |
| Proposed children per run | 4 maximum; live prompt returns up to 3 |
| Research context | 32,000 characters |

A request reservation is consumed before entering a provider, including when the request fails. Limits are enforced on the server. Request counts and timeouts are not exact dollar or token caps: hosted search can perform several billable operations within one request, and provider work can continue briefly after client cancellation. V0 requests at most six searches in the prompt; the subscription API does not expose a hard `max_tool_calls` cap.

Approvals are transactional and idempotent. Double-clicking approval creates one node and job. A cancelled job cannot commit a late result. On restart, interrupted running jobs become failed with an explicit retry message. Already-approved queued jobs resume. Failed paid work is not silently retried.

## Architecture

This is a modular monolith: one API/worker process and one application database. Aspire orchestrates its dependencies and the frontend.

- `Atlas.AppHost`: Aspire resource topology and service wiring.
- `Atlas.ServiceDefaults`: OpenTelemetry, service discovery, and health endpoints.
- `Atlas.Api/Data`: persistence entities and EF Core model.
- `Atlas.Api/Research`: scope construction, application operations, budgets, and durable worker.
- `Atlas.Api/Providers`: Microsoft Agent Framework adapter, direct Responses transport, official ChatGPT OAuth, and demo provider.
- `Atlas.Api/Ingestion`: durable Markdown imports, chunked organization, provenance, reviewed application, and continuation context.
- `Atlas.Api/KnowledgeGraph`: optional Omnigraph projection.
- `Atlas.Web`: React/Vite UI.
- `tests/Atlas.Api.Tests`: actual HTTP/SQLite tests plus fake-transport provider tests.
- `tests/Atlas.Browser`: a real browser workflow against the .NET API and Vite.

`GET /api/state` provides the workspace view. The UI polls for changes every three seconds. Per-node conversation requests return once the answer has completed; token-by-token chat streaming is not exposed in V0.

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

## V0 boundaries

This is for one person, one workspace, and one API instance. The workspace root represents your account concept; there is no multi-user login or public-hosted authorization layer. The server defaults to loopback addresses and local-origin checks.

Fresh databases use EF `EnsureCreated`; an additive startup upgrade preserves existing V0 databases when adding import storage and provenance fields. A general EF migration history, multiple API workers, PDF/binary document ingestion, deletion/moving of branches, export restoration, semantic cross-topic retrieval, graph revision review/merge, and scheduled refresh are not implemented. Original imported Markdown is preserved; full web pages are not archived.

Optional next work should follow actual use of the research loop: richer ingestion, reliable synthesis over large scopes, a migration path, and retrieval over the accumulated graph.
