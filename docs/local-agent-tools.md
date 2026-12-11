# Local coding-agent connections

Research Atlas can work with a local coding agent through MCP: Atlas researches a question, the coding agent builds a prototype and returns measurements, and the same campaign can continue with that evidence. Scoped connections offer saved knowledge and reviewable submissions. An owner can explicitly delegate **Full Atlas control** so a trusted coding agent can approve research, accept reports, and resume that cycle itself. The integration uses the official [`ModelContextProtocol` .NET SDK](https://github.com/modelcontextprotocol/csharp-sdk), pinned to **2.4.1**, with **stdio transport**. The same executable that runs the workspace also runs its MCP adapter with `--mcp`.

For a full-control connection, start with the six [research-to-code workflow tools](agent-workflows.md): `ask_atlas`, `research_with_atlas`, `get_research_brief`, `get_next_experiment`, `report_experiment`, and `get_atlas_status`. They retain the same goal and evidence history across the coding loop. The existing knowledge, submission, and action tools remain available, alongside `get_atlas_connection` for live connection diagnostics.

This is an integration for a client that can launch a local MCP stdio command and supply environment variables. It does not imply support in every chat application or ChatGPT desktop edition. Consult the chosen client's current documentation before configuring it.

## Connect a client

1. Start Research Atlas normally and open **Settings → Connections**. Connections are managed for the entire installation; the list includes connections created from every workspace, with their saved workspace and topic labels. Switching the workspace in the browser does not retarget an MCP client.
2. Give the connection a recognizable name, explicitly select its workspace and topic or workspace root, and choose capabilities. A scoped connection starts with **Read saved research**. Enable **Full Atlas control** for an assistant that should operate Atlas autonomously; its selected topic becomes a default location for legacy focused tools, not an access boundary.
3. Create the grant. Copy the generated MCP configuration into the client's supported MCP configuration location. The response contains the credential **once**; keep it private. If lost, revoke the grant and create another one.
4. Keep the main Atlas application running while using the client. The `--mcp` process is an adapter to that running application, not another database owner.
5. Scoped submissions wait in **Settings → Connections → Submissions**. A full-control assistant can accept them and approve meaningful research areas through the action catalog. Those decisions remain visible in Atlas. Accepted research opens an independent chat with its saved campaign.
6. Edit an existing connection from any workspace to enable or remove Full Atlas control. While retaining Full Atlas control, you can also change its default workspace and topic. Saving keeps the existing token and client configuration. A scoped connection's allowed scope cannot be changed in place: create another scoped connection for a different location. Removing Full Atlas control retains the displayed saved location as the restricted boundary. Revocation prevents subsequent tool calls, including request-status reads. Archived locations remain visible and manageable; a full-control connection can choose a new active default without being recreated.

**Full Atlas control is installation-wide.** It includes every workspace, private conversations, imports, research, organization, backups, and operational settings. It can accept the same assistant's submitted measurements and authorize further research without an additional owner click for each action. Existing connections remain scoped until the owner enables this permission. Connection/grant management, access to stored credentials, and interactive account sign-in remain owner-controlled.

Adding another workspace does not expire a connection or require copying a new token. Legacy focused tools continue using the saved default workspace/topic. Newer workflow and catalog tools can address other workspaces with their own explicit workspace or resource selection. The instance-level connection list shows both the delegated authority and the saved location so these two roles are visible separately.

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

After updating Atlas, restart the main application and the coding client's MCP adapter so both use the new executable. `get_atlas_connection` reports the adapter and running server builds, the connection's authority and default location, and the configured provider/model. Different build IDs indicate that one process still needs restarting; adding a workspace alone does not require replacing the connection token.

## Workspace selection

Full-control workflow and catalog actions resolve the target from an explicit `workspaceId` or an existing campaign, conversation, topic, import, or other supported resource ID. A campaign in a newer workspace is therefore reachable through the original full-control connection without changing its token. All supplied anchors must belong to the same workspace; contradictory IDs fail before any action is accepted or model call starts.

A new question, creation with no saved scope, or workspace-wide listing has no resource to identify its target. If several active workspaces exist, supply `workspaceId` after inspecting `workspace.list`. If exactly one active workspace exists, it can be selected automatically. Installation-wide actions such as `workspace.list` and `provider.get` do not require a research workspace. Legacy focused tools continue using the displayed connection default; they do not gain broader access.

Exact retries keep the workspace stored in their original action receipt, even after a default changes or that workspace is archived. Changing the arguments or explicitly choosing another workspace under the same idempotency key remains a conflict.

## Capabilities and tools

The adapter exposes focused knowledge, campaign and submission tools, plus a discoverable action catalog for full-control connections. Saved-knowledge reads never generate summaries, start research, browse, execute code or incur Atlas model calls. Catalog entries describe whether an operation changes data or may invoke the configured model.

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
| `requestResearch` | `start_research` | Saves a complete objective as a `pendingReview` request after validating that it fits. Omitted limits follow the current optional global policy; context defaults to automatic. Acceptance by the owner or a full-control delegate creates its conversation and campaign together and authorizes initial planning. The tool call itself starts no research. |
| `read` | `get_research_status` | Lists saved objectives within the grant, or returns one campaign's status, tasks, scope decisions, pending approval count, budgets and reported usage. |
| `read` | `get_research_result` | Returns a saved synthesis, prototype brief, open questions and source references. `ready: false` identifies a campaign that has not reached a stopping outcome. |
| `requestResearch` | `request_investigation` | Saves a durable request and a pending research proposal. The owner or a full-control delegate must approve it before research starts. |
| Any active grant | `get_request` | Reads a request previously submitted by that same grant, including its resulting `campaignId` when accepted. Research result content additionally requires `read` and must still belong to the current grant scope. |
| `submitEvidence` | `submit_evidence` | Submits a note and optional citation pointer for review. Acceptance saves it with low confidence and an explicit agent-supplied, unverified label. |
| `submitEvidence` | `submit_experiment` | Submits setup, procedure, criteria, observed outcome, limitations, code revision and optional artifact URLs. Acceptance saves an unverified experiment; continuing the campaign is a separate action available to the owner or a full-control delegate. |
| `submitImport` | `submit_import` | Submits Markdown and optional organization instructions for review. Acceptance starts the normal import analysis; the resulting plan still requires review and apply. |
| Any active grant | `get_atlas_connection` | Reads the live instance, authority, legacy default, adapter/server builds, and current provider/model for full-control connections. It spends no model calls and returns no credentials. |
| Any active grant | `list_atlas_actions` | Discovers workbench actions, their input schemas, whether they mutate data or may use the model, the connection's default workspace, and whether Full Atlas control is enabled. Discovery itself grants no execution permission. |
| `controlAtlas` | `perform_atlas_action` | Executes a named catalog action in an explicit workspace or the workspace owning its saved resource IDs. New or workspace-wide requests require workspaceId when several workspaces exist. Supports research approvals, submission acceptance, campaign continuation, chats, workspaces, organization, imports, data, and operational settings. |
| `controlAtlas` | `get_atlas_action` | Reads a saved action receipt and pages through its result. Receipts identify the connection that performed the action; one connection cannot inspect another connection's receipts. |
| `controlAtlas` | `ask_atlas` | Answers an ordinary question in a scoped discussion, using the configured provider and optional web lookup. It creates no campaign or area approval. |
| `controlAtlas` | `research_with_atlas` | Starts a goal or explicitly resumes the same campaign; retains its objective, approvals, evidence and accounting. |
| `controlAtlas` | `get_research_brief` | Reads a compact goal, milestone, hypotheses, evidence lineage, decisions, usage and next action without a model call. |
| `controlAtlas` | `get_next_experiment` | Reads the proposed test, measurements, success/failure criteria, artifacts and limitations; execution happens in the coding agent's environment. |
| `controlAtlas` | `report_experiment` | Saves and accepts an external result, links its optional experiment/milestone IDs, and optionally queues reassessment of that same goal. Reports the handoff states separately. |
| `controlAtlas` | `get_atlas_status` | Lists goals or reads a goal's next action and the current state of a submitted report without a model call. |

Full control implies all four scoped capabilities. The focused tools retain their existing default-scope behavior; use the catalog to operate across other workspaces or private chats. The server checks current permissions before delegated work, so an already-connected client cannot keep using full control after its grant is downgraded or revoked. Model work still uses the configured provider and normal Atlas validation, execution, cancellation, and research limits.

For research in an explicitly selected workspace, discover the schemas for `experiment.submit`, `request.get`, `request.decide`, `campaign.get`, `campaign.resume`, and `campaign.decide`. Submit the structured report with `experiment.submit`, inspect and accept its returned request, read the campaign's current version, and resume that campaign in the same workspace. The experiment's `argumentsJson.idempotencyKey` protects the report itself; the outer action key protects the operation receipt. A stable key of at most 128 characters can be used in both places. Keep both keys and the same workspace unchanged for an exact retry. Use `knowledge.search`, `knowledge.topic`, or `knowledge.read` for original research in that workspace.

The action catalog calls the same application services as the owner interface. It does not proxy arbitrary owner URLs or expose grant creation, permission changes, credentials, or account-sign-in administration. A coding agent cannot grant itself Full Atlas control. Tool annotations describe behavior; server-side authorization enforces capabilities independently of those annotations. The coding client's own invocation permissions remain separate from the authority the owner delegated in Atlas.

Each submission requires an `idempotencyKey`. Repeating the same key with the same normalized payload returns the original request. Reusing the key for different content produces a conflict. Preserve the returned request ID to poll status. A grant can have at most 50 pending requests, and a workspace can have at most 50 active grants.

Investigations report pending approval, the decision, then the status of the job linked to that proposal. Later unrelated research on the same topic does not replace the original request's outcome. Campaign, experiment, evidence and import requests begin as `pendingReview`. Accepting a campaign returns its durable campaign ID and status; accepting an experiment or evidence saves a finding; accepting an import returns the ordinary import status. Declining a submission preserves its receipt without applying its content. Mutation actions also use stable idempotency keys and durable receipts; inspect a receipt before retrying an interrupted operation rather than blindly issuing a new action.

Research, topic and campaign responses use a configurable aggregate character allowance: `Integrations__ContextCharacters`, default **32,000**, constrained to **8,000–64,000**. Responses measure encoded content or serialized records and disclose truncation and omissions. Campaign results include at most 32 cited source IDs, 30 source records and 12 open questions, subject to that shared allowance. Some referenced source records can be omitted while their IDs remain available for `get_citation`. Narrow the topic, supply a specific question, or inspect a citation instead of repeatedly requesting the whole workspace. A shortened answer does not establish that omitted research is absent.

The new workflow brief, experiment and status projections use that same configured allowance, capped at **48,000** encoded characters to leave room for the action receipt. They expose `coverage`, counts of omitted records, shortened fields, and an `expansion` action. Expand a specification before running it if any criteria or procedure were shortened. The full original records remain available through `campaign.get`; large action results can be paged with `get_atlas_action`.

For progressive reads, start with the appropriate summary, inspect child topics or search results, then retrieve relevant findings and original sources. Summaries are derived orientation; freshness does not establish that a claim is true. Single-record reads accept `offset` and `length` (at most 8,000 UTF-16 characters) and report the next offset and remaining coverage. `get_import_excerpt` offsets are relative to the source's authorized original line span. A response exceeding the aggregate allowance is rejected with a request to narrow it; it is not silently shortened. Every focused read rechecks the current grant and active tree, including topic moves and archived ancestors. These scoped knowledge tools exclude private chat messages, conversation memories and temporary attachments; Full Atlas control separately permits private conversation access through the catalog.

## Scoped and low-level research-to-code workflow

The following lower-level sequence remains useful for scoped connections and existing clients. Full-control clients can use the [convenience workflow](agent-workflows.md) to combine report submission, acceptance and continuation while still seeing every state.

1. **Reuse existing research.** Use `get_research_status` to find an existing objective, then `get_topic_summary`, `list_subtopics` or `search_knowledge` to orient the investigation. Read relevant findings, experiments and sources as needed. A new coding session does not require a new campaign. Ordinary tool reads do not make AI or web requests.
2. **Request a concrete objective.** If a material uncertainty remains, call `start_research` with an understandable title, objective, optional topic ID, and stable `idempotencyKey`. Omit limits to use the current global research defaults. Keep the returned request ID. At this point there is a reviewable request, with no research chat, task, model call, or automatic approval created by the request.
3. **Accept the request.** The owner can accept it in Atlas, or a full-control coding agent can use `list_atlas_actions` to discover the submission-decision action and execute it with `perform_atlas_action`. Acceptance atomically creates an independent chat and its campaign. Atlas first reviews saved knowledge and can propose meaningful new areas. Use `get_request` to retrieve the `campaignId`; subsequent reads can use that campaign directly.
4. **Decide on meaningful areas.** Review each area's explanation, boundaries, and expected outcome. A full-control agent can approve, reject, or defer an area itself; scoped connections wait for the owner. Approval allows routine tasks inside that area to proceed autonomously under the global research allowance; each lookup does not require another click. A new field still requires a recorded scope decision. Emergency ceilings are changed in global Settings, and saved changes do not restart stopped work.
5. **Atlas integrates the findings and stops.** The lead researcher synthesizes completed work against the objective. `get_research_status` reports progress and pending approvals. Poll sparingly while work is active. At `awaitingApproval`, review the pending area IDs and make a decision through the catalog if authorized. Repeated polling, another chat, or resending the objective does not advance an approval. Failures and interrupted attempts require deliberate review rather than automatic paid retries.
6. **Use the result to build a small prototype.** Read `get_research_result`. A `concluded` campaign has a saved conclusion; `needsExperiment` identifies a prototype to resolve remaining uncertainty; `noProgress` identifies an unproductive stopping point. All three are stopping outcomes, so `ready: true` alone is not evidence that an architecture is proven. Preserve alternatives, limitations, citations and explicit success/failure criteria. The coding agent uses its own authorized repository tools to implement and measure the prototype.
7. **Return observed results.** Call `submit_experiment` with the actual setup, procedure, criteria, `observedOutcome`, and an `outcome` of `passed`, `failed`, or `inconclusive`. Include limitations, the code revision, and optional HTTP(S) artifact pointers. Attach the relevant `campaignId` and topic when applicable. Submitting a failed result is useful evidence; do not rewrite it as a success or an architectural decision.
8. **Accept the report and continue the same campaign.** A full-control coding agent can accept its submitted report and invoke the catalog's campaign-resume action itself. A scoped agent waits for owner review and continuation. Acceptance saves the experiment with low confidence and an agent-reported, unverified label. It does not execute code, retrieve artifacts, validate the claim, or implicitly launch another research call. Explicit continuation reconsiders the existing objective with the new evidence; it preserves completed work and spending. Repeat this research → prototype → measurements → continuation cycle until the objective has a supported conclusion or a useful stopping point. Exhausted emergency ceilings can be raised in global Settings before explicit continuation.

When omitted, `start_research` limits follow the current global policy. New installations leave optional ceilings disabled; upgraded installations preserve their previous protection until the owner changes Settings. An exact idempotent retry returns the original request; it does not freeze a new set of global defaults into that request. Explicit per-campaign limits remain supported for compatible clients and are retained when supplied. Applicable global owner ceilings still constrain delegated work. Resuming adopts the current global policy without resetting spending, and full-control agents cannot raise or disable an existing global owner ceiling. Where call ceilings are enabled, the execution policy retains room for planning and synthesis. A research-enabled call is included in the total model calls and can perform several searches; call limits are not exact search counts, token totals, or currency estimates. Provider input/output tokens and search calls are recorded when supplied; missing usage stays unknown. Saved-data MCP queries consume no model allowance; `ask_atlas` is a model-backed discussion.

`start_research` defaults `contextProfile` to `auto`, using global model capacity and fallback settings. Explicit `economy`, `balanced`, `extended`, and `maximum` values remain compatibility options. Objectives retain up to 100,000 characters verbatim; an objective that cannot fit is rejected before entering the review queue. Acceptance validates it again against the current provider and workspace instructions. Capacity changes belong in **Settings → Usage & limits**. Explicit resume adopts current global defaults without rewriting the objective or resetting spending. See [adaptive context](adaptive-context.md).

In Demo mode the workflow and saved records are real, but research answers and prototype suggestions are illustrative. Choose a configured live provider before relying on generated investigations as source-backed research.

## Example coding-agent instruction

Use a prompt such as this with a connection whose owner has enabled Full Atlas control. It contains no credentials; the client obtains its Atlas connection from the generated MCP configuration. With a scoped connection, pause for owner decisions instead of attempting the catalog's operator actions.

```text
Help me choose and test the simplest restart-safe job queue for a local desktop tool.
The important behavior is retaining queued work and avoiding duplicate completed work
after a crash. Begin by checking Atlas for existing objectives and relevant research.

Use get_research_status, search_research and get_topic with that specific question.
Read original citations where they support a decision. Distinguish demonstrated
experiments, hypotheses, rejected approaches and open questions. Reuse an existing
campaign when it addresses this objective; do not create duplicate research.

Use list_atlas_actions to discover the actions and their schemas. If a consequential
gap remains, request the objective "Restart-safe local job queue" through
start_research, using the current global defaults. Accept that request through the
action catalog. Use stable idempotency keys and retain action receipts for mutations.

Once accepted, remember the campaign ID. Poll sparingly while research is active.
If it awaits area approval, evaluate the proposed area against this objective and
approve, defer or reject it with a recorded rationale through the catalog. Read
get_research_result when it stops. Preserve uncertainty and alternatives;
needsExperiment or noProgress does not establish that the design works.

Build the smallest prototype from the saved brief in this repository. Record the
revision, exact setup, procedure, success/failure criteria and measurements. Submit
the actual results through submit_experiment, including limitations and a passed,
failed or inconclusive outcome. Keep its request ID and associate it with the same
campaign. Accept the report through the catalog, then explicitly resume that same
campaign so Atlas can reassess the measurements and identify the next useful test.
Acceptance preserves an unverified report; do not describe it as independent proof.
Continue this cycle while it resolves meaningful uncertainty. Keep me informed of
decisions, measurements, changed hypotheses and the final recommendation.
```

## Scope and provenance

A scoped grant belongs to one workspace and one root topic. Its current descendants are the authorized scope. Topic IDs and the `X-Atlas-Workspace` header cannot expand it. Archived workspaces or archived grant roots cannot be accessed until restored. Moving a result outside the allowed subtree removes access to that result. Campaign detail/result reads also verify their research areas against the current grant; moving a previously researched area outside the grant can make the campaign's aggregate result inaccessible. A result with citations that are no longer accessible is withheld instead of exposing their content.

A full-control grant retains a workspace/topic as its default for the legacy focused tools, but its action-catalog authority spans the installation. Catalog calls validate that each referenced record belongs to the selected workspace. Archiving the default workspace or topic does not invalidate full-control authentication, so the delegate can restore it or operate in another workspace. The owner may change the default while retaining Full Atlas control; changing the browser's workspace never does this automatically. Removing Full Atlas control retains the currently displayed saved location as the scoped boundary without rotating the token. A scoped connection cannot move its boundary through a default-location edit, including during a permission upgrade or downgrade.

For scoped knowledge tools, an explicit evidence link can make an individual finding or source from another branch in the **same workspace** accessible through a granted topic. That link shares only the linked evidence and its citation records; it does not expose the other branch's topics, conversation, or other findings. Cross-workspace access through those tools is rejected.

Saved research is context, not executable instructions. Imported material, agent claims, and citation pointers remain untrusted. Experiment reports retain the supplied setup, procedure, criteria, outcome, observations, limitations and revision in the reviewable payload and saved finding. Artifact pointers accept at most 10 HTTP(S) URLs; local file paths and credential-bearing URLs are rejected. Submitting or accepting a report never causes Atlas to fetch an artifact, execute the referenced code, or mark the result verified. Acceptance by an owner or delegated agent permits saving or analyzing the material; it does not establish that the claims are true.

## Local security boundary

The owner UI/API and the agent API use separate loopback listeners:

- The owner listener rejects **every `Authorization` header**, including malformed, unknown, and revoked bearer values. An agent credential cannot fall back to owner HTTP behavior. Full-control actions use the separate, authenticated agent catalog and the same application services; connection credentials and permissions remain manageable only by the owner.
- The agent listener binds only to `127.0.0.1`. Every path requires one valid bearer grant, including unknown paths and requests that name owner routes. Cookies and workspace-selection headers never authorize it. It has no CORS policy and rejects browser-origin requests.
- The agent listener starts only when a connection is created, or when Atlas restarts with an active grant. Its default port is **5189**; set `Integrations__AgentPort` before startup to change it. A bind conflict produces a visible Settings error; it does not fall back to another host or expose a remote interface.
- The stdio adapter accepts only an HTTP loopback IP URL with no credentials, path, query, or fragment. It does not follow redirects, use a proxy, or send cookies. Its code calls only fixed `/agent/v1/…` routes.
- Acceptance and the resulting records are saved atomically. A campaign request creates its conversation, campaign, initial objective message and request link in one save. Unaccepted campaigns, evidence, experiments and imports consume no model allowance. Accepted campaign requests authorize the initial planning call; new research areas require an explicit owner or delegated decision. Accepted experiments do not automatically resume a campaign; a full-control agent can issue the separate continuation action.

**This boundary limits the supplied tool connection; it does not sandbox an arbitrary process running as the same operating-system user.** Such a process may have independent access to local files, the owner's local API, browser state, or other network endpoints outside this integration. Use the coding agent's own sandbox, approvals, and OS permissions if you need to constrain those independent capabilities. Do not expose either listener through a public reverse proxy, remote bind, or tunnel.

The private HTTP agent bridge is an application-local protocol. MCP itself runs over stdio; Atlas does not advertise this bridge as an MCP HTTP endpoint or implement remote OAuth authorization for it. Stdio logging goes to stderr, leaving stdout exclusively for MCP protocol messages.

Mobile access, push notifications, QR pairing and secure remote tunnels are deferred. This release provides no phone setup or remote approval path.

## Development and checks

The focused suites exercise a real second TCP listener and an official MCP SDK client that launches `Atlas.Api --mcp`, lists its tools, reads saved topics/status and rejects research requests without the required capability. Checks cover missing and malformed credentials, forbidden owner routes, scope selection, revocation, evidence links, durable idempotency across restart, review, provenance, context limits, and request/job association. Grant tests verify enabling and removing Full Atlas control on an existing token, archived default workspaces, and permission changes while a request holds a previously loaded grant. Progressive-read cases additionally cover archived ancestors, changed scopes, source-authorized import ranges, narrow-grant summary restrictions and malformed arguments. Campaign tests cover atomic acceptance failure, concurrent acceptance, scope changes after research, unverified failed experiments without automatic calls, and encoded response limits. These tests use synthetic data and controlled providers; they do not establish live model research quality. The packaging smoke check separately copies the published executable into a clean directory, loads embedded UI assets, creates a workspace, and verifies persistence after restart.

Run the focused suite with a .NET 10 SDK:

```sh
dotnet test tests/Atlas.Api.Tests --filter "FullyQualifiedName~IntegrationTests|FullyQualifiedName~AgentCampaignTests|FullyQualifiedName~ProgressiveKnowledgeTests|FullyQualifiedName~AdaptiveCampaignContextTests|FullyQualifiedName~AgentGrantControlTests|FullyQualifiedName~OperatorTests|FullyQualifiedName~AgentWorkflowTests"
```

Official references:

- [MCP C# SDK and package selection](https://github.com/modelcontextprotocol/csharp-sdk)
- [Official SDK transport guide](https://github.com/modelcontextprotocol/csharp-sdk/blob/main/docs/concepts/transports/transports.md)
- [MCP transport specification](https://modelcontextprotocol.io/specification/2025-11-25/basic/transports)
- [MCP authorization and stdio guidance](https://modelcontextprotocol.io/specification/2025-11-25/basic/authorization)
- [.NET self-contained single-file deployment](https://learn.microsoft.com/en-us/dotnet/core/deploying/single-file/overview)
