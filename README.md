# ATLAS · Version control for project expertise

ATLAS lets one coding session leave a lesson that a fresh session can find, check against today's source and improve. The working model does the reasoning. ATLAS stores evidence in a separate local Git repository and serves scoped reads and writes over MCP. Run ATLAS directly from a local MCP client or use the desktop app for Codex hooks and visual history. This is an experimental build. Usefulness across real tasks is still under evaluation.

Open an existing local folder, even an empty one. ATLAS creates its own Git history in its data directory. Desktop setup offers to add MCP and hooks to the folder’s `.codex/config.toml`. Clear **Set up Codex Desktop** to leave the folder untouched. Packaged builds include Git.

## Start with an AI client

In a private terminal in your trusted project folder, run the [standalone executable](#install) by its full path or put its directory on PATH.

```sh
Atlas init --write
```

Use the private server definition it prints in your MCP client. Keep the token outside the repository. For read-only access omit `--write`. See [direct setup and Codex configuration](docs/headless.md). The client launches ATLAS on demand. Close any UI using the same data directory first.

In a fresh session, try this prompt.

> Call atlas_context with the task you’re about to perform and a budget of 1000. Check prior findings against the code. Investigate a failing test and use atlas_contribute to save one reusable discovery with evidence and a way to verify it.

In a second session ask about that failure in different words. Check whether the agent finds the record and can explain when it applies. The [tool reference](docs/project-mcp.md) covers the five operations, keyword matching, budgets and corrections.

## Try a handoff with the desktop app

1. Launch ATLAS and choose **Add project → Browse**. Select a trusted local folder and confirm the suggested name. In the browser UI, enter the full path. Leave **Set up Codex Desktop** checked. Enable **Let Codex save expertise checkpoints** if you want Codex to add lessons.
2. Keep ATLAS open. Open that folder in Codex, trust the project and review the ATLAS hooks. In a fresh local thread, ask Codex to investigate a failing test. Inspect **Expertise** and **History** for a lesson, its conditions, and a way to check it.
3. In a fresh thread, describe the problem differently. Look for the agent to test the earlier finding before applying it. If the code changes, a new lesson can correct the old one. Search can still find the correction using the original wording.
4. In **History**, inspect an earlier revision. Pin it for a read-only Codex session or fork an independent expertise branch. The [optional source worktree](docs/worktrees.md) has separate access.

For a project you already added, choose **Codex Desktop → Set up Codex Desktop**. See [setup and verification](docs/project-continuity.md). Automatic setup keeps the config out of normal Git staging with a local exclusion and skips tracked configs.

A **specialist** is a named collection of lessons. For example, Fluids and GPU Compute can share one conservation test. Correcting that finding updates both views at the new checkpoint. The old checkpoint still shows the original. A parent organizes the tree. It never silently inserts every parent finding into a child's context.

## What travels with a clone

The managed bare Git repository contains readable `specialists/<id>.json`, `lessons/<id>.json` and `checkpoint.json` files. Each substantive checkpoint advances one branch by one commit. If the selected folder is a Git checkout root, the checkpoint can also record its source revision. An ATLAS pin refers to an **expertise commit**, which may describe a different code revision from your current checkout. Working tree cleanliness is unknown. Recheck conditions, source changes and missing evidence.

1. Copy the repository path under **Project settings**. For a full local copy with every branch, use a local Git CLI to run `git clone --bare --no-local "<repository path>" my-expertise.git`.
2. Choose **Add project** for a different project folder and supply the absolute path to your trusted copy. ATLAS copies local branches into an independent repository and issues a fresh token. A regular clone supplies its local branches only. Import requires a nonempty main branch.
3. Review the findings before reuse. The clone carries references to source files, not their contents. It does not establish a sync relationship. Use ATLAS for writes. Arbitrary edits and Git merges can invalidate lesson relationships.

Credentials, host state, grant permissions and retry receipts stay outside history. The search index rebuilds from the pinned Git tree. Review all revisions before sharing. A correction leaves earlier text in Git. Removing a project deletes its managed data. Back it up first.

## Breaking change

This preview replaces the previous tool names and agent routes. Restart MCP clients and update any custom instructions. It starts fresh under `<data parent>/expertise`. It does not open or migrate the old library, journals or credentials. Reconnect each project folder. There is no research worker, transcript store, model download or inference account in ATLAS. The host can spend tokens on tool calls, returned context and the optional follow-up.

## Install

Download a build from a successful [Standalone executable run](../../actions/workflows/standalone.yml). Choose one package for your OS. Extract the GitHub artifact first.

| Package | Launch |
| --- | --- |
| `AtlasDesktop-win-x64` | Keep the extracted folder together and run `AtlasDesktop.exe`. |
| `AtlasDesktop-linux-x64` | Run `tar -xzf AtlasDesktop-linux-x64.tar.gz` and then `./AtlasDesktop-linux-x64/AtlasDesktop`. |
| `Atlas-win-x64` or `Atlas-linux-x64` | Run `Atlas.exe` on Windows. On Linux, run `tar -xzf Atlas-linux-x64.tar.gz` then `./Atlas`. This opens the same UI in your browser at http://127.0.0.1:5188. |

The desktop package includes Electron and the self-contained .NET service. Keep the standalone executable and its `atlas-git` folder together. Both packages run without a separate Git installation, database server, Node or .NET SDK. See [desktop and build instructions](docs/desktop.md) for dependencies and configuration.

## Evaluate

See the [coding benchmark and scorer](docs/benchmark.md) for the initial handoff trial and its limits. With Python 3.10+ and Git, run these commands in separate fresh directories. Each creates isolated native, Markdown and ATLAS solver checkouts, instructions, a fix and a score sheet.

```sh
python3 scripts/desktop-pilot.py ../atlas-capture
python3 scripts/desktop-pilot.py ../atlas-retrieval --seeded
```

Start with retrieval using comparable evidence. Then measure the entire process from an empty store, including the cost of writing. Use fresh threads and isolate native memory between conditions. Score executable results, repeated failures, stale advice, elapsed time, total token use and interventions. Repeat with a second problem before generalizing. Hook fixtures and tool tests measure plumbing only.

See [MCP operations](docs/project-mcp.md), [host events](docs/adapters.md) and [building from source](docs/desktop.md). ATLAS assumes a trusted machine. Keep both listeners on loopback. Scoped grants do not isolate a process with direct access to the owner's files or local UI.
