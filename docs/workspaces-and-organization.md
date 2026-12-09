# Workspaces and knowledge organization

## Keep projects independent

Use the workspace switcher to create, select, rename, archive, or restore a workspace. Each has its own root, instructions, research tree, evidence, chats, imports, proposals, and execution history. Switching projects changes the visible scope. Approved background jobs continue in their original workspace.

The model connection and light/dark/system theme are shared preferences. They do not merge research data. Provider changes wait for queued or executing work across the installation. Archiving a workspace preserves its contents for inspection and backup, and blocks new work until restoration.

This is a single-user local application. Workspace selection is data separation, not a login, permission system, or credential.

## Organize concepts, attach evidence

The tree describes what research is about. Categories are reviewable labels, not a mandatory fixed number of hierarchy levels.

| Category | Use | Example |
| --- | --- | --- |
| Domain | A broad subject | Material simulation |
| Problem | A question or difficulty | Stable fracture |
| Method family | A group of approaches | Constraint-based methods |
| Method | A specific approach | Position-based dynamics |
| Investigation | A bounded line of inquiry | Compare timestep sensitivity |
| Topic | A generic or legacy classification | Existing research notes |

Experiments, benchmarks, papers, decisions, rejected approaches, findings, hypotheses, contradictions, and next steps are evidence attached to the relevant concept. Use **Add note or experiment** without creating a branch for every artifact. A note type does not verify its claim.

Use **Rename & categorize** to edit a topic. **Move branch** changes the parent of its whole subtree. IDs, evidence, sources, and conversations remain attached. Cross-workspace moves, cycles, excessive descendant depth, and edits during active work in that workspace are rejected.

## Preview organization before applying it

1. Select a workspace root or subtree and open **Reorganize research**.
2. Supply preferences and request a preview.
3. Inspect proposed conceptual parents, moves, category changes, rationales, and warnings.
4. Select changes to accept. Keep a proposed parent selected if an accepted move depends on it.
5. Apply the reviewed selection. This starts no research job.
6. Review the result, or undo while it remains the latest unchanged structural edit.

Live organization uses saved titles, questions, summaries, categories, and evidence-kind counts. It does not reread every full source document or verify claims. It cannot merge/delete topics, rewrite evidence, replace conversations, or authorize research. It uses one bounded model request and no web search.

Demo groups recognizable explicit title patterns and method families. It exercises preview/apply/undo but cannot semantically assess arbitrary research. Its warning makes this distinction visible.

Each preview records a structure version. Another edit, applied import, archive, or approved new branch can make it stale. Generate a new preview instead of applying it to a changed tree. Active research, analysis, and conversations in the workspace also block structural application.

## Associations and chat scope

**Connect knowledge → Related topic** adds related to, supports, contradicts, uses method, depends on, alternative to, refines, or derived from. A relation keeps both topics in their current branches.

**Connect knowledge → Existing evidence** associates one original finding or source with another topic. Its ID, owner, source lines, and import provenance remain intact. Removing the association does not delete its evidence.

Chat uses the selected active subtree plus explicitly associated evidence. **Include related topics** adds directly related active topics from the same workspace. It does not recursively include the whole relationship graph or gather other topics' conversations. Disabling it excludes historical turns whose recorded node scope exceeds the current scope. Archived owners remain excluded, and all context remains bounded.

## Archive, history, and budgets

**Archive branch** preserves a topic and its descendants while removing them from the active tree/context. **Manage research → Archived branches** provides inspection and restoration. Original imports, source excerpts, evidence, and conversations remain readable. New analysis, chat, and edits require restoration.

**Manage research → Change history** records structural edits and reviewed organization batches. Only the latest unchanged edit can be undone. Existing topics recover their earlier structure. Newly created containers are archived after existing topics move back; evidence added since the edit remains saved.

Archived nodes count toward the workspace node limit. A topic's original `BudgetRootId` is immutable, so moving it cannot reset a call/run allowance. Workspaces have independent budget groups but share their provider account and execution concurrency.

## Proposals and display controls

The proposal view contains **Awaiting review**, **Saved for later**, **Approved**, and **Rejected** queues. Saving for later persists the decision. **Return to review** on a saved proposal changes its queue without launching work. Approval creates the investigation and job.

The UI supports light, dark, and system themes. The map supports dragging, pointer-centered wheel zoom, pinch zoom, explicit zoom buttons, arrow-key panning with canvas focus, and **F** to fit. Camera position is remembered per scope during the browser session. Data refresh does not automatically shrink the map to fit.

## API reference

Scoped requests send `X-Atlas-Workspace: <workspace-id>`. Missing selection is accepted only with exactly one active workspace. Use an explicit header to inspect an archived workspace. All mutations use JSON and the normal local-origin guard; send `{}` for actions without a meaningful body, including deletes.

| Operation | Request |
| --- | --- |
| List/create workspaces | `GET /api/workspaces`; `POST /api/workspaces` with `{name,instructions?,seedExample?}` |
| Rename/update instructions | `PATCH /api/workspaces/{id}` with `{name,instructions?}` |
| Archive/restore workspace | `POST /api/workspaces/{id}/archive` or `/restore` |
| Selected workspace state | `GET /api/state` |
| Edit topic | `PATCH /api/nodes/{id}` with `{title?,question?,category?,expectedVersion}` |
| Move subtree | `POST /api/nodes/{id}/move` with `{parentId,expectedVersion}` |
| Archive/restore subtree | `POST /api/nodes/{id}/archive` or `/restore` with `{expectedVersion}` |
| Append typed note | `POST /api/nodes/{id}/notes` with `{text,kind,sourceIds?}` |
| Relate topics | `POST /api/relations` with `{fromNodeId,toNodeId,kind,notes?,expectedVersion}` |
| Associate evidence | `POST /api/evidence-links` with `{nodeId,findingId?,sourceId?,notes?,expectedVersion}`; exactly one evidence ID |
| Retire association | `DELETE /api/relations/{id}?expectedVersion=N` or `/api/evidence-links/{id}?expectedVersion=N` |
| History/undo | `GET /api/history`; `POST /api/history/{id}/undo` with `{expectedVersion}` |
| Request preview | `POST /api/organization` with `{targetNodeId,instructions?}` |
| List/read previews | `GET /api/organization?nodeId=...`; `GET /api/organization/{id}` |
| Apply organization | `POST /api/organization/{id}/apply` with `{includedNewNodeKeys,includedNodeIds}` |
| Cancel/undo organization | `POST /api/organization/{id}/cancel` or `/undo` |
| Scoped chat | `POST /api/nodes/{id}/messages` with `{content,includeRelated?}` |
| Inspect context | `GET /api/nodes/{id}/scope?includeRelated=true` |
| Proposal decision | `POST /api/proposals/{id}/decision` with `decision` equal to `approve`, `reject`, `defer`, or `pending` |

`expectedVersion` is the workspace `structureVersion` from state. Structural results return `{auditId,structureVersion,createdNodeIds}`. State includes archived nodes and association tombstones for history; active views should filter inactive records. Read access to archives does not allow mutations.
