# Direct stdio setup

Use this mode for an MCP client that can start a local process. Packaged builds include Git. For source builds, put Git on PATH. The client launches ATLAS itself, with no desktop, HTTP listener or model provider. Use the [hosted setup](project-continuity.md) instead when you want Codex hooks or a live UI alongside MCP.

## Register a project folder

Close any ATLAS host using the same data directory. In a **private terminal** in the trusted local project folder, run the packaged executable, or the full path to the built Atlas.Api apphost.

```sh
Atlas init --write
```

Omit `--write` for read-only access. Add `--from /absolute/path/to/expertise.git` to initialize from a trusted local ATLAS clone. Use `--data-dir /absolute/private/path` for separate test storage outside the project folder. The default location is shared with the UI. ATLAS saves local grants under the data directory, separate from the Git expertise history. It does not edit client or project files.

The command prints a single **private** JSON server definition. It includes the command, argument list, working directory and a one-time token under `env.ATLAS_PROJECT_TOKEN`. Keep this out of version control, logs and AI conversations. Add it to your client's private MCP configuration, using the client's secret storage or environment injection where available. Configure this server only for the intended folder. A hard-coded working directory in global settings can give unrelated sessions access to that folder's expertise.

For Codex, set `ATLAS_PROJECT_TOKEN` in a dedicated client environment. Merge the following into your trusted project's local configuration using the actual command, args and cwd from the output. This sample assumes the packaged executable.

```toml
[mcp_servers.atlas_project]
command = "/absolute/path/to/Atlas"
args = ["--local-mcp", "--data-dir", "/absolute/private/path"]
cwd = "/absolute/path/to/project"
env_vars = ["ATLAS_PROJECT_TOKEN"]
```

Start a fresh thread and ask the agent to call `atlas_context` with a task. Check the returned head and write access. On a writable project, have it save a verified observation with `atlas_contribute`. Open a second thread and check that it can find and inspect the observation using [the project tools](project-mcp.md).

## Access and concurrency

- Repeating `init` fails for an already registered folder. To replace a lost token, run `Atlas rotate` from the same folder, passing the original `--data-dir` if customized. Update the client with the new private configuration. This invalidates the old token and preserves permissions, pauses and pins.
- Multiple stdio sessions can remain open. Each tool call briefly claims the data directory, validates the grant and working directory, then releases the lease. A running UI or service holds that lease continuously. Close it before direct use or use its hosted MCP connection instead.
- To change permissions or review history, open the UI against the same directory between sessions. A read-only or pinned binding blocks agent writes. Keep the local account, folder and client trusted. MCP controls access through these tools and cannot sandbox another process running with your user account.
