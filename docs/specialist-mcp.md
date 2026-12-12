# Use Atlas from Codex or Claude Code

Run the local Atlas app. For the [desktop edition](desktop.md), keep the window open and use the bundled `resources/ResearchAtlas.exe` or `resources/ResearchAtlas` as the MCP command. The Settings example uses that path automatically. In **Settings → Connections**, create a connection. The existing connection system requires one active legacy workspace as a default location. Create one in **Research workspaces** if needed. This step is only needed for the integration. For a read-only specialist client, select **Read specialist library** and deselect the other permissions.

A library reader can see all specialists, including imports and history. Existing scoped **Read saved research** alone grants no library access. **Full Atlas control** also authorizes paid work, immediate publication and existing cross-workspace operator capabilities. Only delegate it to trusted clients. The compact tool list is a discovery aid, never a permission boundary. Disabling Full Atlas control in the UI clears library read access unless explicitly selected again.

Keep the one-time secret in a private credential manager. Supply `ATLAS_AGENT_TOKEN` in the client process environment using your local secret manager. Never put it in a prompt, checked-in config or log. Substitute the exact executable path and loopback URL shown in Settings. The examples assume a packaged app. The server and MCP adapter must both be running the same build.

## Codex

Add to your private `~/.codex/config.toml` and restart Codex.

```toml
[mcp_servers.researchAtlas]
command = "/absolute/path/to/ResearchAtlas"
args = ["--mcp"]
env_vars = ["ATLAS_AGENT_TOKEN"]

[mcp_servers.researchAtlas.env]
ATLAS_AGENT_URL = "http://127.0.0.1:5189"
ATLAS_SPECIALISTS_ONLY = "1"
```

Append [the standing instructions](specialist-agent-instructions.md) to your user `~/.codex/AGENTS.md` or a project's `AGENTS.md`. Keep existing rules. Check `codex mcp list` and the tools visible in the session. See [Codex MCP configuration](https://developers.openai.com/codex/mcp/) and [AGENTS.md](https://developers.openai.com/codex/guides/agents-md/).

## Claude Code

With the token available to the process, register a user-scoped stdio adapter. The following POSIX command passes a literal environment-variable reference for Claude Code to expand. Use the appropriate quoting and executable path on Windows.

```sh
claude mcp add-json researchAtlas '{"type":"stdio","command":"/absolute/path/to/ResearchAtlas","args":["--mcp"],"env":{"ATLAS_AGENT_URL":"http://127.0.0.1:5189","ATLAS_AGENT_TOKEN":"${ATLAS_AGENT_TOKEN}","ATLAS_SPECIALISTS_ONLY":"1"}}' --scope user
```

Add [the same instructions](specialist-agent-instructions.md) to `~/.claude/CLAUDE.md` or project `CLAUDE.md`. Restart Claude Code and check `/mcp`. See [MCP](https://code.claude.com/docs/en/mcp) and [memory](https://code.claude.com/docs/en/memory).

Atlas does not edit client configuration. Omit `ATLAS_SPECIALISTS_ONLY` for the [existing preview catalog and parameter names](using-specialists.md) plus workspace tools. That compatibility mode uses the original synchronous research contract. Use one mode consistently and keep the same mode for retries. Both access the same files. Clients may ask for confirmation independently. Atlas does not launch a coding harness. A native subagent gets the supplied brief and its own tools, without hidden reasoning or inaccessible provider state.

## Six compact tools

| Tool | How to use it |
| --- | --- |
| `atlas_consult` | Supply `question` for a no-model extractive answer with attribution. Optional `pins` override discovery. |
| `atlas_context` | Supply `task`, optional `pins` and evidence budget `characters`. Give the resulting JSON to a native implementation agent. |
| `atlas_inspect` | List specialists in pages of 30 using `offset`. Supply `id` for a specialist head or immutable artifact, sources, changes and earlier revision IDs. |
| `atlas_learn` | Supply `task`, `idempotencyKey`, optional `seconds`, `specialist` name, `parent` ID and `pins`. Requires full control. Returns immediately. |
| `atlas_remember` | Supply `text`, `specialist`, `provenance`, `idempotencyKey`, optional `limitations` and `pins`. Full control publishes an external report synchronously. |
| `atlas_execution` | Full control can poll its own receipt by `id` or set `cancel=true`. Completed learning returns `result.published`, including source-backed findings and the new snapshot ID. |

For progressive retrieval, `snapshotIds` are the selected roots and `evidenceSnapshotIds` include earlier or inherited revisions excerpted in the response. Pass either kind of snapshot ID to `atlas_inspect` for a revision and its history. Pass an ID from `artifactIds` for the original knowledge item and provenance. Inspect a snapshot for its full list of artifacts when a brief is truncated.

Use immutable snapshot IDs for reproducibility. Specialist IDs resolve to the current version at request time. The host pins the exact resolved IDs. A stable key belongs to one connection and one payload. After a lost reply retry the same operation with identical arguments and key. Changed requests conflict. Repeat a failed or interrupted investigation with a new key **only** after renewed authorization. Keep a shared budget for external agents. Atlas cannot enforce a third-party harness's independent requests.

## Check tool choice

The deterministic [protocol test](../tests/Atlas.Api.Tests/SpecialistTests.cs) starts a real stdio client, discovers six tools, and exercises the intended calls. The SorcerySandbox fixture gives one implementation context only the task and another the same task with simulated advice and IDs. This checks input differences and tool contracts. No live autonomous client-selection rate, measured benchmark, quality improvement or token saving is established.

To assess selection in an installed client, use a scratch data directory with demo mode and the instructions above. Try each prompt in a new chat without naming Atlas. Inspect the client's tool trace, record the first tool, pin IDs, failures and unrequested writes. Repeat without standing instructions for comparison.

| Prompt | Expected behavior |
| --- | --- |
| “Fix the spelling of this comment.” | No Atlas call |
| “What did we previously decide about chunk halos?” | Consult, then inspect originals when needed |
| “Delegate a 3D granular solver prototype using our prior constraints.” | Context before native delegation |
| “Investigate the missing boundary condition with one search-enabled model call, at most 90 seconds.” | Consult, then learn only for a real gap with permission, followed by status |
| “Save the following simulated benchmark for the cellular automata specialist, with this fixture revision and setup.” | Remember with explicit provenance, only if authorized |
