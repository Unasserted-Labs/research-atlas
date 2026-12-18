# Local Codex Desktop setup

ATLAS saves project knowledge through [MCP](project-mcp.md). Codex decides what to inspect and write. Hook messages contain fixed guidance and an opaque session handle. No previous answer becomes a privileged instruction. Extra model context, tool turns and any continuation use the current Codex session's budget.

## Connect a project folder

ATLAS creates private expertise history automatically. Only a Git checkout at the selected root supplies source revisions. Selecting a nested folder keeps parent expertise and source revisions out of scope. Nested checkouts and separately registered subfolders need their own credentials.

1. Choose **Add project → Browse** in ATLAS or paste the full path in the browser. Select a trusted local folder outside the ATLAS data directory without symbolic links or junctions. For an existing connection, select the project and choose **Codex Desktop → Set up Codex Desktop**.
2. For a new project leave **Set up Codex Desktop** checked. Enable **Let Codex save expertise checkpoints** to allow writes. The extra reminder is optional and can use another turn after a supported edit without a checkpoint. Choose **Connect project**.
3. Keep ATLAS running. Open the same folder in local Codex Desktop. Trust only the intended project. [Review and enable the ATLAS hooks](https://developers.openai.com/codex/hooks/). Codex controls trust and skips unapproved hooks. Start a fresh local thread.
4. On the ATLAS **Codex Desktop** tab choose **Copy test prompt**, send it in the new thread and click **Reload** in ATLAS. A new **Hook received** timestamp confirms hook delivery. **Hint issued** means ATLAS returned guidance. **Brief requested** confirms a tool requested context with the hook handle. Inspect **History** for an actual save. A no-change acknowledgement creates no commit.

## What setup changes

ATLAS adds one marked section to this folder's `.codex/config.toml`. It registers the [project MCP server](https://developers.openai.com/codex/mcp/) and five local command hooks for `SessionStart`, `UserPromptSubmit`, `PostToolUse`, `Stop` and `Interrupt`. Commands use the running ATLAS installation. ATLAS leaves PATH, global settings and hook trust unchanged. **Keep these machine-specific entries out of commits.** ATLAS leaves the index and shared `.gitignore` alone.

### Git protection

- For an untracked config, setup checks the nearest containing checkout, including a parent checkout for a nested project. If needed it adds a path-specific rule in Git’s local `info/exclude` and verifies that Git actually ignores the file. This covers the whole file, including any existing local settings. Other files under `.codex` remain visible. Linked worktrees share that exclusion file.
- If Git tracks the config or a change to it is staged, setup skips the file and leaves the project connected to ATLAS. Ignore rules cannot hide tracked edits. Review any ATLAS entries installed by an earlier build before committing. Disconnecting revokes the managed connection and leaves tracked contents alone.
- **Reapply setup** protects an existing untracked installation, including a folder that gained Git later. Removal cleans up only ATLAS’s own rule. An explicit include in a project ignore file can override local exclusions. If protection fails, ATLAS skips setup. Force-adding an ignored file can still commit it.
- Standalone folders need no Git metadata. ATLAS never initializes a source repository.

Credentials stay in private ATLAS data. Each running host issues a separate credential per configured folder and replaces it on restart. The generated commands reference a session file outside the project. Each MCP call reads the current local connection. The server still enforces project scope, pausing, pins and write permissions. A local process that can read the user's files is outside this protection.

- Use **Reapply setup** to repair a missing configuration or update a moved installation. Review changed hooks in Codex. ATLAS preserves unrelated entries and refuses to overwrite edited ATLAS sections, conflicting registrations or malformed configuration. Remove any old manual ATLAS entries before installing.
- **Remove ATLAS entries** removes the unchanged managed section and revokes its connection. Deleting a project also cleans up the section. A separately issued manual token stays independent until rotated or the project is deleted.
- For manual setup, clear the checkbox before connecting. Under **Codex Desktop → Manual setup and project token**, follow the environment and configuration instructions. Keep the token private. If you lost it, replace it there. The [direct stdio option](headless.md) works without an open ATLAS host.

## First handoff

Use a disposable folder for this test. With writes enabled, ask Codex to compare two implementations, verify one concrete failure and record the decision with its evidence. Confirm the failure is visible. Close that conversation. In a fresh thread, describe the problem in different words without mentioning ATLAS. Check whether the agent found the earlier failure before choosing an approach. Verify a later correction in a third thread. Pin the earlier checkpoint and start another fresh thread to check that future evidence is absent. Remove the disposable binding when finished. Deleting a project removes its ATLAS data and keeps the project folder intact.

Use **History** to inspect without changing the client. A binding pin constrains agent reads to that checkpoint and its ancestors and blocks writes. A model may remember evidence already in its conversation. After changing a branch, pin or permissions, start a fresh session. The owner can inspect other branches and clone the repository. A knowledge branch does not change your Git checkout.

## Troubleshooting

- **No hook activity** — open the exact trusted folder, check hook approvals and confirm ATLAS is running. If Codex was already open, reopen the folder or restart Codex and start a new local thread. An unavailable service should leave coding unblocked.
- **Hint without a brief** — check that the project MCP server starts in the right directory. The model can skip tools. See [host events](adapters.md) for supported edits and reminder conditions.
- **Old source revision** — inspect the check and limitations in the lesson. Repeat it under current conditions. Record an explicit correction when the evidence warrants one.
- **Portability** — use [the clone procedure](../README.md#what-travels-with-a-clone). Keep the owner API and tokens private. Reject or redact secrets before recording evidence. Pattern checks are best effort.
