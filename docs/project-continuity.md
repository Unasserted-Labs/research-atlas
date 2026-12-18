# Local Codex Desktop setup

ATLAS saves project knowledge through [MCP](project-mcp.md). Codex decides what to inspect and write. Hook messages contain fixed guidance and an opaque session handle. No previous answer becomes a privileged instruction. Extra model context, tool turns and any continuation use the current Codex session's budget.

## Connect a project folder

ATLAS creates private expertise history automatically. Only a Git checkout at the selected root supplies source revisions. Selecting a nested folder leaves its parent repository out of scope. Nested checkouts and separately registered subfolders need their own credentials.

1. Start ATLAS. Choose **Add project → Browse** in the desktop app, or paste a full path in the browser. Choose an existing local folder outside the ATLAS data directory without symbolic links or junctions. Confirm the suggested name. Each registered folder has its own token. Separate clones never share data by name or remote. Register [linked worktrees](worktrees.md) explicitly.
2. Choose permissions. Enable **Let Codex save expertise checkpoints** for agent writes. Enable the extra reminder only if you want a continuation after a supported edit without a checkpoint.
3. Copy the token once. Set `ATLAS_PROJECT_TOKEN` and `ATLAS_AGENT_URL` for the Codex Desktop process using this folder. Use the origin shown by ATLAS, normally `http://127.0.0.1:5189`. Keep credentials out of the project folder, tracked files, command arguments and logs. A single environment variable pair applies to that process. Isolate environments for different credentials. Replacing a token invalidates its predecessor.
4. Make the backend `Atlas` or `Atlas.exe` available on PATH, including for GUI launches. In desktop distributions it is under the application's resources. In development use the built Atlas.Api apphost and substitute its path in the command entries. Under **Codex Desktop**, copy the generated TOML and merge into the project's local `.codex/config.toml`. Review the folder path, MCP environment and commands. Preserve unrelated entries and avoid duplicate hooks. ATLAS does not silently rewrite client files.
5. Restart Codex Desktop with that environment. Trust only the intended project and [review the hooks](https://developers.openai.com/codex/hooks/). Use a fresh local thread. Check both MCP availability and hook approval. Local command hooks require local execution.
6. Use **Reload** in ATLAS. A hook timestamp shows delivery. A hint shows that guidance was returned. A brief request means a tool fetched context using the handle. A no-change acknowledgement does not advance the expertise branch. Inspect the actual commit in **History**. Timestamps are scoped to the current permission generation. None of these proves the model used the evidence correctly.

## First handoff

Use a disposable folder for this test. With writes enabled, ask Codex to compare two implementations, verify one concrete failure and record the decision with its evidence. Confirm the failure is visible. Close that conversation. In a fresh thread, describe the problem in different words without mentioning ATLAS. Check whether the agent found the earlier failure before choosing an approach. Verify a later correction in a third thread. Pin the earlier checkpoint and start another fresh thread to check that future evidence is absent. Remove the disposable binding when finished. Deleting a project removes its ATLAS data and keeps the project folder intact.

Use **History** to inspect without changing the client. A binding pin constrains agent reads to that checkpoint and its ancestors and blocks writes. A model may remember evidence already in its conversation. After changing a branch, pin or permissions, start a fresh session. The owner can inspect other branches and clone the repository. A knowledge branch does not change your Git checkout.

## Troubleshooting

- **No hook activity** — verify the trusted folder, command PATH, token, listener URL, hook approvals and local execution. An unavailable service should leave coding unblocked.
- **Hint without a brief** — check that the project MCP server starts in the right directory. The model can skip tools. See [host events](adapters.md) for supported edits and reminder conditions.
- **Old source revision** — inspect the check and limitations in the lesson. Repeat it under current conditions. Record an explicit correction when the evidence warrants one.
- **Portability** — use [the clone procedure](../README.md#what-travels-with-a-clone). Keep the owner API and tokens private. Reject or redact secrets before recording evidence. Pattern checks are best effort.
