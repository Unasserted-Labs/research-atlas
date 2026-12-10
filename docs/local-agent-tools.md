# Local coding-agent connections

Research Atlas can supply saved research to a local coding agent, organize a research objective for owner review, and retain the agent's reported prototype results through MCP. The integration uses the official [`ModelContextProtocol` .NET SDK](https://github.com/modelcontextprotocol/csharp-sdk), pinned to **2.4.1**, with **stdio transport**. The same executable that runs the workspace also runs its MCP adapter with `--mcp`.

This is an integration for a client that can launch a local MCP stdio command and supply environment variables. It does not imply support in every chat application or ChatGPT desktop edition. Consult the chosen client's current documentation before configuring it.

## Connect a client

1. Start Research Atlas normally. Select the workspace and open **Settings → Connections**.
2. Give the connection a recognizable name, select its allowed topic or workspace root, and choose capabilities. Start with **read** unless the agent needs to submit requests.
3. Create the grant. Copy the generated MCP configuration into the client's supported MCP configuration location. The response contains the credential **once**; keep it private. If lost, revoke the grant and create another one.
4. Keep the main Atlas application running while using the client. The `--mcp` process is an adapter to that running application, not another database owner.
5. Open **Settings → Connections → Submissions** to review requested objectives, experiments, evidence, and imports. Accepted research opens an independent chat with its saved campaign. Review its proposed research areas in Atlas before routine research begins.
6. Revoke the connection in Settings when it is no longer needed. Revocation prevents subsequent tool calls, including request-status reads.

A generated configuration has this shape; use the actual path, port, and token returned by Settings:

```json
{
  "mcpServers": {
    "researchAtlas": {
      "command": "/absolute/path/to/ResearchAtlas",
      "args": ["--mcp"],
      "env": {
        "ATLAS_AGENT_URL": "http://127.0.0.1:5189",
        "ATLAS_AGENT_TOKEN": "<copy-once connection credential>"
      }
    }
  }
}
```

On Windows the command ends in `ResearchAtlas.exe`. A development build may use an apphost or `dotnet` followed by the API assembly and `--mcp`; Settings generates the appropriate command. Client configuration files often contain plaintext environment variables. Restrict access to that file and do not commit it to a repository. Atlas stores only the grant's SHA-256 hash, not the original credential.

## Capabilities and tools

The adapter exposes **22 tools**. Ten focused knowledge reads supplement the existing research, campaign and submission tools. Reads never generate summaries, start research, browse, execute code or incur Atlas model calls.

| Capability | Tool | Behavior |
| --- | --- | --- |
| `read` | `get_workspace_summary` | Returns the saved workspace brief and freshness/coverage. Requires a grant covering the entire active workspace. Missing or stale summaries return their status, without triggering AI. |
| `read` | `get_topic_summary` | Returns a fresh saved brief for a fully accessible topic subtree, including provenance references and coverage. |
| `read` | `list_subtopics` | Pages through immediate child topics inside the current grant. |
| `read` | `search_knowledge` | Searches saved records in an allowed topic with bounded results and explicit omissions. |
| `read` | `get_findings` | Pages through findings and their original IDs under an allowed topic. |
| `read` | `get_finding` | Reads a bounded range from one accessible finding, retaining its kind, confidence and source IDs. |
| `read` | `get_source` | Reads a bounded range of one accessible stored source excerpt and its provenance. It does not fetch the URL. |
| `read` | `get_import_excerpt` | Reads original imported Markdown only within an accessible source's recorded line span. It does not expose the rest of that import or neighboring topics. |
| `read` | `get_experiments` | Pages through saved experiments and benchmarks, preserving recorded outcomes and limitations. |
| `read` | `get_decisions` | Pages through decisions, rejected approaches and contradictions. |
| `read` | `search_research` | Searches saved topic text, findings, and citation excerpts in the granted subtree. |
| `read` | `get_research` | Returns bounded context for the granted root or a narrower topic, with provenance IDs and explicit truncation. |
| `read` | `get_topic` | Returns a saved topic and evidence ranked for an optional `question`; omitting `nodeId` uses the grant root. It performs no model call or web search. |
| `read` | `get_citation` | Returns one accessible saved citation, its URL, excerpt, origin, and imported line range where available. It does not fetch the URL. |
| `requestResearch` | `start_research` | Saves a complete objective as a `pendingReview` request after validating that it fits. Omitted limits snapshot current global defaults; context defaults to automatic. Owner acceptance creates its conversation and campaign together and authorizes initial planning. The tool call itself starts no research. |
| `read` | `get_research_status` | Lists saved objectives within the grant, or returns one campaign's status, tasks, scope decisions, pending approval count, budgets and reported usage. |
| `read` | `get_research_result` | Returns a saved synthesis, prototype brief, open questions and source references. `ready: false` identifies a campaign that has not reached a stopping outcome. |
| `requestResearch` | `request_investigation` | Saves a durable request and a pending research proposal. A person must approve the proposal before any research starts. |
| Any active grant | `get_request` | Reads a request previously submitted by that same grant, including its resulting `campaignId` when accepted. Research result content additionally requires `read` and must still belong to the current grant scope. |
| `submitEvidence` | `submit_evidence` | Submits a note and optional citation pointer for review. Acceptance saves it with low confidence and an explicit agent-supplied, unverified label. |
| `submitEvidence` | `submit_experiment` | Submits setup, procedure, criteria, observed outcome, limitations, code revision and optional artifact URLs. Owner acceptance saves an unverified experiment; it does not resume research. |
| `submitImport` | `submit_import` | Submits Markdown and optional organization instructions for review. Acceptance starts the normal import analysis; the resulting plan still requires review and apply. |

There are no tools for self-approval, accepting submissions, deciding campaign areas, pausing or resuming campaigns, provider changes, account administration, workspace creation, tree mutation, or direct model execution. Tool annotations describe behavior; server-side authorization enforces capabilities independently of those annotations. A client's own tool permission prompt authorizes that invocation; Atlas's separate owner review authorizes submitted research to run.

Each submission requires an `idempotencyKey`. Repeating the same key with the same normalized payload returns the original request. Reusing the key for different content produces a conflict. Preserve the returned request ID to poll status. A grant can have at most 50 pending requests, and a workspace can have at most 50 active grants.

Investigations report pending approval, the human decision, then the status of the job linked to that proposal. Later unrelated research on the same topic does not replace the original request's outcome. Campaign, experiment, evidence and import requests begin as `pendingReview`. Accepting a campaign returns its durable campaign ID and status; accepting an experiment or evidence saves a finding; accepting an import returns the ordinary import status. Declining a submission preserves its receipt without applying its content.

Research, topic and campaign responses use a configurable aggregate character allowance: `Integrations__ContextCharacters`, default **32,000**, constrained to **8,000–64,000**. Responses measure encoded content or serialized records and disclose truncation and omissions. Campaign results include at most 32 cited source IDs, 30 source records and 12 open questions, subject to that shared allowance. Some referenced source records can be omitted while their IDs remain available for `get_citation`. Narrow the topic, supply a specific question, or inspect a citation instead of repeatedly requesting the whole workspace. A shortened answer does not establish that omitted research is absent.

For progressive reads, start with the appropriate summary, inspect child topics or search results, then retrieve relevant findings and original sources. Summaries are derived orientation; freshness does not establish that a claim is true. Single-record reads accept `offset` and `length` (at most 8,000 UTF-16 characters) and report the next offset and remaining coverage. `get_import_excerpt` offsets are relative to the source's authorized original line span. A response exceeding the aggregate allowance is rejected with a request to narrow it; it is not silently shortened. Every read rechecks the current grant and active tree, including topic moves and archived ancestors. Private chat messages, conversation memories and temporary attachments are never exposed through these tools.

## Research-to-code workflow

1. **Reuse existing research.** Use `get_research_status` to find an existing objective, then `get_topic_summary`, `list_subtopics` or `search_knowledge` to orient the investigation. Read relevant findings, experiments and sources as needed. A new coding session does not require a new campaign. Ordinary tool reads do not make AI or web requests.
2. **Request a concrete objective.** If a material uncertainty remains, call `start_research` with an understandable title, objective, optional topic ID, and stable `idempotencyKey`. Omit limits to use the current global research defaults. Keep the returned request ID. At this point there is a reviewable request, with no research chat, task, model call, or automatic approval created by the request.
3. **The owner accepts the request in Atlas.** Acceptance atomically creates an independent chat and its campaign. Atlas first reviews saved knowledge and can propose meaningful new areas. Use `get_request` to retrieve the `campaignId`; subsequent reads can use that campaign directly.
4. **The owner approves an area.** Review its explanation, boundaries, and expected outcome in the research chat. A side discussion can explain the decision without granting permission. Approval allows routine tasks inside that area to proceed autonomously under the global research allowance; each lookup does not require another click. A new field needs approval. Emergency ceilings are changed in global Settings, and saved changes do not restart stopped work.
5. **Atlas integrates the findings and stops.** The lead researcher synthesizes completed work against the objective. `get_research_status` reports progress and pending approvals. Poll sparingly while work is active; when it reports `awaitingApproval`, surface the pending area IDs and wait for owner review. Repeated polling, another chat, or resending the objective does not advance an approval. Failures and interrupted attempts require deliberate review rather than automatic paid retries.
6. **Use the result to build a small prototype.** Read `get_research_result`. A `concluded` campaign has a saved conclusion; `needsExperiment` identifies a prototype to resolve remaining uncertainty; `noProgress` identifies an unproductive stopping point. All three are stopping outcomes, so `ready: true` alone is not evidence that an architecture is proven. Preserve alternatives, limitations, citations and explicit success/failure criteria. The coding agent uses its own authorized repository tools to implement and measure the prototype.
7. **Return observed results.** Call `submit_experiment` with the actual setup, procedure, criteria, `observedOutcome`, and an `outcome` of `passed`, `failed`, or `inconclusive`. Include limitations, the code revision, and optional HTTP(S) artifact pointers. Attach the relevant `campaignId` and topic when applicable. Submitting a failed result is useful evidence; do not rewrite it as a success or an architectural decision.
8. **The owner reviews the report and explicitly resumes research.** Acceptance saves the experiment with low confidence and an agent-reported, unverified label. It does not execute code, retrieve artifacts, validate the claim, or launch another research call. The owner can resume or redirect from the research chat to reconsider its evidence and remaining uncertainty. Existing usage is retained; exhausted emergency ceilings can be raised in global Settings before explicit continuation.

When omitted, `start_research` limits snapshot the global defaults, initially **96 model calls, 64 research calls, 48 tasks, and 180 active minutes**. Exact idempotent retries retain the original saved snapshot even if Settings changes later. Optional explicit limits remain supported for compatible clients. At least two model calls remain outside the research allowance for planning and synthesis. A research call can perform several searches; call limits are not exact search counts, token totals, or currency estimates. Provider input/output tokens and search calls are recorded when supplied; missing usage stays unknown. Read-only MCP queries consume no model allowance.

`start_research` defaults `contextProfile` to `auto`, using global model capacity and fallback settings. Explicit `economy`, `balanced`, `extended`, and `maximum` values remain compatibility options. Objectives retain up to 100,000 characters verbatim; an objective that cannot fit is rejected before entering the review queue. Acceptance validates it again against the current provider and workspace instructions. Capacity changes belong in **Settings → Usage & limits**. Explicit resume adopts current global defaults without rewriting the objective or resetting spending. See [adaptive context](adaptive-context.md).

In Demo mode the workflow and saved records are real, but research answers and prototype suggestions are illustrative. Choose a configured live provider before relying on generated investigations as source-backed research.

## Example coding-agent instruction

Use a prompt such as this in the connected coding client. It contains no credentials; the client obtains its Atlas connection from the generated MCP configuration.

```text
Help me choose and test the simplest restart-safe job queue for a local desktop tool.
The important behavior is retaining queued work and avoiding duplicate completed work
after a crash. Begin by checking Atlas for existing objectives and relevant research.

Use get_research_status, search_research and get_topic with that specific question.
Read original citations where they support a decision. Distinguish demonstrated
experiments, hypotheses, rejected approaches and open questions. Reuse an existing
campaign when it addresses this objective; do not create duplicate research.

If a consequential gap remains, request one bounded objective through start_research:
title "Restart-safe local job queue", maxModelCalls 6, maxResearchCalls 3,
maxTasks 4, maxDurationMinutes 10. Use a stable idempotency key for retries of the
same request. Show me its request ID so I can review it in Atlas. Do not approve
work yourself or treat approval in the coding client's tool dialog as Atlas approval.

Once accepted, remember the campaign ID. Poll sparingly while research is active.
If it awaits area approval, explain the area and wait for my decision in Atlas.
Read get_research_result when it stops. Preserve uncertainty and alternatives;
needsExperiment or noProgress does not establish that the design works.

When I authorize implementation in this repository, build the smallest prototype
from the saved brief. Record the revision, exact setup, procedure, success/failure
criteria and measurements. Submit the actual results through submit_experiment,
including limitations and a passed, failed or inconclusive outcome. Keep its request
ID and associate it with the same campaign. Acceptance stores the report as
unverified evidence; wait for me to review it and explicitly resume Atlas research.
```

## Scope and provenance

A grant belongs to one workspace and one root topic. Its current descendants are the authorized scope. Topic IDs and the `X-Atlas-Workspace` header cannot expand it. Archived workspaces or archived grant roots cannot be accessed until restored. Moving a result outside the allowed subtree removes access to that result. Campaign detail/result reads also verify their research areas against the current grant; moving a previously researched area outside the grant can make the campaign's aggregate result inaccessible. A result with citations that are no longer accessible is withheld instead of exposing their content.

An explicit evidence link can make an individual finding or source from another branch in the **same workspace** accessible through a granted topic. That link shares only the linked evidence and its citation records; it does not expose the other branch's topics, conversation, or other findings. Cross-workspace access is rejected.

Saved research is context, not executable instructions. Imported material, agent claims, and citation pointers remain untrusted. Experiment reports retain the supplied setup, procedure, criteria, outcome, observations, limitations and revision in the reviewable payload and saved finding. Artifact pointers accept at most 10 HTTP(S) URLs; local file paths and credential-bearing URLs are rejected. Submitting or accepting a report never causes Atlas to fetch an artifact, execute the referenced code, or mark the result verified. Human acceptance is permission to save or analyze the submitted material, not an assertion that its claims are true.

## Local security boundary

The owner UI/API and the agent API use separate loopback listeners:

- The owner listener rejects **every `Authorization` header**, including malformed, unknown, and revoked bearer values. An agent credential cannot fall back to owner behavior on an approval or provider route.
- The agent listener binds only to `127.0.0.1`. Every path requires one valid bearer grant, including unknown paths and requests that name owner routes. Cookies and workspace-selection headers never authorize it. It has no CORS policy and rejects browser-origin requests.
- The agent listener starts only when a connection is created, or when Atlas restarts with an active grant. Its default port is **5189**; set `Integrations__AgentPort` before startup to change it. A bind conflict produces a visible Settings error; it does not fall back to another host or expose a remote interface.
- The stdio adapter accepts only an HTTP loopback IP URL with no credentials, path, query, or fragment. It does not follow redirects, use a proxy, or send cookies. Its code calls only fixed `/agent/v1/…` routes.
- Human acceptance and the resulting records are saved atomically. A campaign request creates its conversation, campaign, initial objective message and request link in one save. Unaccepted campaigns, evidence, experiments and imports consume no model allowance. Accepted campaign requests authorize the initial planning call; new research areas still require explicit approval. Accepted experiments do not automatically resume a campaign.

**This boundary limits the supplied tool connection; it does not sandbox an arbitrary process running as the same operating-system user.** Such a process may have independent access to local files, the owner's local API, browser state, or other network endpoints outside this integration. Use the coding agent's own sandbox, approvals, and OS permissions if you need to constrain those independent capabilities. Do not expose either listener through a public reverse proxy, remote bind, or tunnel.

The private HTTP agent bridge is an application-local protocol. MCP itself runs over stdio; Atlas does not advertise this bridge as an MCP HTTP endpoint or implement remote OAuth authorization for it. Stdio logging goes to stderr, leaving stdout exclusively for MCP protocol messages.

Mobile access, push notifications, QR pairing and secure remote tunnels are deferred. This release provides no phone setup or remote approval path.

## Development and checks

The focused suites exercise a real second TCP listener and an official MCP SDK client that launches `Atlas.Api --mcp`, lists all 22 tools, reads saved topics/status and rejects research requests without the required capability. Checks cover missing and malformed credentials, forbidden owner routes, scope selection, revocation, evidence links, durable idempotency across restart, human review, provenance, context limits, and request/job association. Progressive-read cases additionally cover archived ancestors, changed scopes, source-authorized import ranges, narrow-grant summary restrictions and malformed arguments. Campaign tests cover atomic acceptance failure, concurrent acceptance, scope changes after research, unverified failed experiments without automatic calls, and encoded response limits. These tests use synthetic data and controlled providers; they do not establish live model research quality. The packaging smoke check separately copies the published executable into a clean directory, loads embedded UI assets, creates a workspace, and verifies persistence after restart.

Run the focused suite with a .NET 10 SDK:

```sh
dotnet test tests/Atlas.Api.Tests --filter "FullyQualifiedName~IntegrationTests|FullyQualifiedName~AgentCampaignTests|FullyQualifiedName~ProgressiveKnowledgeTests|FullyQualifiedName~AdaptiveCampaignContextTests"
```

Official references:

- [MCP C# SDK and package selection](https://github.com/modelcontextprotocol/csharp-sdk)
- [Official SDK transport guide](https://github.com/modelcontextprotocol/csharp-sdk/blob/main/docs/concepts/transports/transports.md)
- [MCP transport specification](https://modelcontextprotocol.io/specification/2025-11-25/basic/transports)
- [MCP authorization and stdio guidance](https://modelcontextprotocol.io/specification/2025-11-25/basic/authorization)
- [.NET self-contained single-file deployment](https://learn.microsoft.com/en-us/dotnet/core/deploying/single-file/overview)
