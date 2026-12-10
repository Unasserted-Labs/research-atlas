# Local coding-agent connections

Research Atlas can supply saved research to a local coding agent through MCP. The integration uses the official [`ModelContextProtocol` .NET SDK](https://github.com/modelcontextprotocol/csharp-sdk), pinned to **2.4.1**, with **stdio transport**. The same executable that runs the workspace also runs its MCP adapter with `--mcp`.

This is an integration for a client that can launch a local MCP stdio command and supply environment variables. It does not imply support in every chat application or ChatGPT desktop edition. Consult the chosen client's current documentation before configuring it.

## Connect a client

1. Start Research Atlas normally. Select the workspace and open **Settings → Agent connections**.
2. Give the connection a recognizable name, select its allowed topic or workspace root, and choose capabilities. Start with **read** unless the agent needs to submit requests.
3. Create the grant. Copy the generated MCP configuration into the client's supported MCP configuration location. The response contains the credential **once**; keep it private. If lost, revoke the grant and create another one.
4. Keep the main Atlas application running while using the client. The `--mcp` process is an adapter to that running application, not another database owner.
5. Review new investigation proposals and submitted material in Atlas. Revoking the connection prevents subsequent tool calls, including request-status reads.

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

| Capability | Tool | Behavior |
| --- | --- | --- |
| `read` | `search_research` | Searches saved topic text, findings, and citation excerpts in the granted subtree. |
| `read` | `get_research` | Returns bounded context for the granted root or a narrower topic, with provenance IDs and explicit truncation. |
| `read` | `get_citation` | Returns one accessible saved citation, its URL, excerpt, origin, and imported line range where available. It does not fetch the URL. |
| `requestResearch` | `request_investigation` | Saves a durable request and a pending research proposal. A person must approve the proposal before any research starts. |
| Any active grant | `get_request` | Reads a request previously submitted by that same grant. Completed research context additionally requires `read` and must still belong to the current grant scope. |
| `submitEvidence` | `submit_evidence` | Submits a note and optional citation pointer for review. Acceptance saves it with low confidence and an explicit agent-supplied, unverified label. |
| `submitImport` | `submit_import` | Submits Markdown and optional organization instructions for review. Acceptance starts the normal import analysis; the resulting plan still requires review and apply. |

There are no tools for proposal approval, provider changes, account administration, workspace creation, tree mutation, or direct model execution. Tool annotations describe behavior; server-side authorization enforces capabilities independently of those annotations.

Each submission requires an `idempotencyKey`. Repeating the same key with the same normalized payload returns the original request. Reusing the key for different content produces a conflict. Preserve the returned request ID to poll status. A grant can have at most 50 pending requests, and a workspace can have at most 50 active grants.

Investigations report pending approval, the human decision, then the status of the job linked to that proposal. Later unrelated research on the same topic does not replace the original request's outcome. Evidence and import requests begin as `pendingReview`; accepting evidence saves a finding, while accepting an import returns the ordinary import status. Declining a submission preserves its receipt without applying its content.

`get_research` and search responses have a configurable aggregate character allowance: `Integrations__ContextCharacters`, default **32,000**, constrained to **8,000–64,000**. The response measures serialized records, retains citation IDs, and reports omitted counts and shortened records. Narrow the topic, search for a particular fact, or use `get_citation` to inspect more. The tool does not claim that a shortened context is exhaustive.

## Scope and provenance

A grant belongs to one workspace and one root topic. Its current descendants are the authorized scope. Topic IDs and the `X-Atlas-Workspace` header cannot expand it. Archived workspaces or archived grant roots cannot be accessed until restored. Moving a result outside the allowed subtree removes access to that result.

An explicit evidence link can make an individual finding or source from another branch in the **same workspace** accessible through a granted topic. That link shares only the linked evidence and its citation records; it does not expose the other branch's topics, conversation, or other findings. Cross-workspace access is rejected.

Saved research is context, not executable instructions. Imported material, agent claims, and citation pointers remain untrusted. Submitting a URL never causes Atlas to fetch it or mark it verified. Human acceptance is permission to save or analyze the submitted material, not an assertion that its claims are true.

## Local security boundary

The owner UI/API and the agent API use separate loopback listeners:

- The owner listener rejects **every `Authorization` header**, including malformed, unknown, and revoked bearer values. An agent credential cannot fall back to owner behavior on an approval or provider route.
- The agent listener binds only to `127.0.0.1`. Every path requires one valid bearer grant, including unknown paths and requests that name owner routes. Cookies and workspace-selection headers never authorize it. It has no CORS policy and rejects browser-origin requests.
- The agent listener starts only when a connection is created, or when Atlas restarts with an active grant. Its default port is **5189**; set `Integrations__AgentPort` before startup to change it. A bind conflict produces a visible Settings error; it does not fall back to another host or expose a remote interface.
- The stdio adapter accepts only an HTTP loopback IP URL with no credentials, path, query, or fragment. It does not follow redirects, use a proxy, or send cookies. Its code calls only fixed `/agent/v1/…` routes.
- Human acceptance and the resulting evidence/import record are saved atomically. Unaccepted evidence and imports consume no model allowance. Research proposals never launch work until a person approves them through the owner interface.

**This boundary limits the supplied tool connection; it does not sandbox an arbitrary process running as the same operating-system user.** Such a process may have independent access to local files, the owner's local API, browser state, or other network endpoints outside this integration. Use the coding agent's own sandbox, approvals, and OS permissions if you need to constrain those independent capabilities. Do not expose either listener through a public reverse proxy, remote bind, or tunnel.

The private HTTP agent bridge is an application-local protocol. MCP itself runs over stdio; Atlas does not advertise this bridge as an MCP HTTP endpoint or implement remote OAuth authorization for it. Stdio logging goes to stderr, leaving stdout exclusively for MCP protocol messages.

## Development and checks

The integration tests exercise a real second TCP listener and an official MCP SDK client that launches `Atlas.Api --mcp`. They check missing and malformed credentials, forbidden owner routes, scope selection, capability denial, revocation, evidence links, durable idempotency across restart, human review, provenance, context limits, and request/job association. The packaging smoke check separately copies the published executable into a clean directory, loads embedded UI assets, creates a workspace, and verifies persistence after restart.

Run the focused suite with a .NET 10 SDK:

```sh
dotnet test tests/Atlas.Api.Tests --filter FullyQualifiedName~IntegrationTests
```

Official references:

- [MCP C# SDK and package selection](https://github.com/modelcontextprotocol/csharp-sdk)
- [Official SDK transport guide](https://github.com/modelcontextprotocol/csharp-sdk/blob/main/docs/concepts/transports/transports.md)
- [MCP transport specification](https://modelcontextprotocol.io/specification/2025-11-25/basic/transports)
- [MCP authorization and stdio guidance](https://modelcontextprotocol.io/specification/2025-11-25/basic/authorization)
- [.NET self-contained single-file deployment](https://learn.microsoft.com/en-us/dotnet/core/deploying/single-file/overview)
