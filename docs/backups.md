# Workspace backup and restore

## Export one complete workspace

Select a workspace and choose **Export workspace**. `GET /api/export` returns a consistent format-6 JSON snapshot of that workspace, including archived research.

The file contains workspace instructions, nodes/categories, findings, sources, proposals/jobs, conversations and messages/citations, original Markdown and plans, separate import instructions and revision history, research goals and goal/proposal associations, activity deliveries, exact new/reused run results, request reservations, semantic relations, evidence associations, structural history, and organization previews. It also includes objective-driven campaigns, area approvals, tasks, measured usage, campaign-linked conversations, and their history. Provider tokens, API keys, sign-in registration secrets, Data Protection keys, integration grants/token hashes, and pending external-agent request payloads are excluded. An opaque external request ID may remain as historical provenance; it cannot grant access. A research backup does not back up the separate model connection.

External source records contain their stored URLs and excerpts/paraphrases, not complete web pages. Original imported Markdown is included verbatim with its hash.

Format 6 also preserves full chat attachments and hashes, message context reports, conversation context profiles and compacted memories. Maintained research-summary caches and automatic-upkeep permissions are excluded: those are derived state, not evidence or portable permission to spend model calls. Restored conversation memories remain invalid until explicitly regenerated from the remapped original transcript.

## Validate, then restore

1. Open **Restore a workspace backup** and choose an Atlas `.json` export.
2. Optionally name the new workspace. The default adds “(restored)” within the name limit.
3. Select **Validate backup** and review counts and warnings. This changes no workspace.
4. Select **Restore new workspace**. Validation runs again, followed by one atomic relational save.

Restore creates a separate workspace. It does not overwrite, merge into, or delete an existing project. Every internal record gets a new ID. Structured references are remapped together: parents, citations, original-import routes, conversation scopes, replied-to messages, goals, proposal/run origins, exact result arrays, shared-goal associations, activity groups/deliveries, budget groups, and history/preview references. Existing data remains intact.

The file limit is **64 MiB of UTF-8 JSON**. Configured workspace node/depth limits also apply, including archived topics. Deliberately adjust a limit or restore a smaller complete export when necessary; restoration does not silently truncate a tree.

## Format compatibility

| Format | Support and limits |
| --- | --- |
| Format 1 | Accepts earlier exports. Missing V0.2 ownership/category/budget fields are reconstructed from the existing tree. Original documents and provenance are preserved when present. Request reservations and structural history omitted by the old exporter cannot be reconstructed. |
| Format 2 | Also preserves categories, archives, original budget attribution, request reservations, associations, and structural/organization history. |
| Format 3 | Also preserves research goals, shared proposal/goal links, origin messages, activity deliveries, exact new/reused result IDs, and import instruction versions/history. |
| Format 4 | Also preserves independent conversations, selected knowledge scopes, proposal discussions, and typed chat references. |
| Format 5 | Also preserves objective-driven campaigns, scope approvals, tasks and exact evidence IDs, usage, events, linked conversations, and typed campaign-area chat references. |
| Format 6 | Current exports. Also preserves original chat attachments, context profiles/reports, and conversation memories. Restored memory is marked invalid; research summaries must be regenerated. Older Atlas versions reject this format instead of silently discarding the new records. |

Unsupported versions fail validation. Existing source/claim labels are preserved as supplied; restore does not retrieve URLs, verify findings, or promote imported notes to verified evidence.

Historical records without detailed workflow provenance remain unknown. Restore does not infer originating conversations or label old evidence as newly created by a run. Completed result IDs and shared-goal continuation are preserved when supplied.

Validation checks record IDs, ownership, one rooted acyclic hierarchy, depth/archive consistency, evidence/citation/import references, document hashes and line counts, source ranges, execution states, active-association duplication, every causal goal/message/proposal/run reference, exact new/reused result consistency, activity groups, instruction history/hashes, and configured limits. Invalid input is rejected before writes. Legitimate historical blank summaries, questions, optional rationales, and source descriptions remain compatible.

## Work never restarts merely because it was restored

Queued/running research or assessments, pending conversation replies, and queued/analyzing imports become failed reference records with an explanation. Start a new run or explicitly retry the preserved import when ready. Ordinary application startup may resume previously approved queued work in its existing database; backup restoration never does.

Campaigns have stricter restart behavior: queued/running campaigns pause on application startup, and restored queued/running/awaiting-approval campaigns are paused as well. Interrupted campaign tasks are marked failed; none is replayed automatically. Explicitly resume after reviewing saved work. The export snapshots consumed active time so time spent in the backup file does not use the campaign allowance. See [research campaigns](research-campaigns.md).

Organization previews that were queued, analyzing, or ready become failed. Generate a new preview against the restored tree. Completed/applied research stays available. Earlier audit records are retained for inspection but cannot undo across the restore boundary; later edits have their own current history.

Format-2/3 reservations and immutable budget membership are remapped into the new workspace. Moving restored topics cannot reset that membership. Format 1 cannot recover usage records that were never exported.

## API and updates

| Endpoint | Body/result |
| --- | --- |
| `GET /api/export` | Selected-workspace format-6 document; use `X-Atlas-Workspace` for ambiguous or archived selection |
| `POST /api/workspaces/restore/validate` | `{backup:<export object>,name?:"New name"}` → `{valid,formatVersion,workspaceName,counts,warnings}` |
| `POST /api/workspaces/restore` | Same request → `{workspace,counts,warnings,remappedIds}` |

Restore endpoints use the supplied document and allocate a new workspace, regardless of current selection. Use the returned workspace ID in later scoped requests. Normal JSON mutation and local-origin rules apply.

Additive startup upgrades retain earlier SQL data and backfill workspace/budget membership. Keep an ordinary database backup before updating. PostgreSQL and SQLite stores are independent; export/restore creates an explicit portable workspace copy between them.

The JSON file contains private research and conversations despite excluding credentials. Store and share it according to that research's sensitivity. Private input fixtures, tokens, and generated runtime data do not belong in the source repository.

Independent conversations, their knowledge scopes, proposal discussions, typed chat references, and originating thread IDs are included in format 4. Older exports reconstruct the original per-node conversation grouping without creating research campaigns. See [conversations](conversations.md).
