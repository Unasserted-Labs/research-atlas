# Use the specialist library

Open Atlas at **http://127.0.0.1:5188/** in a [standalone build](standalone.md) or at **http://127.0.0.1:5173/** in development. No workspace setup is needed for Chat. The existing map, campaigns, approvals, imports and backups are under **Research workspaces** at `/research`.

## Try a conversation

Demo mode uses **simulated** research and shows sample context. Choose a [live provider](integrations.md) in Settings for generated answers and actual research. A live question can consume model allowance even when it does no web search.

1. Ask “Explain cellular automata.” Atlas discovers prior knowledge, answers and keeps a private session. No revision is created.
2. In a new chat, send “Research computational matter simulation.” Then “Research granular matter.” Then “Research cellular automata.” Each explicit investigation can build a new specialist on the previous revision.
3. Send “Investigate GPU-based implementations more deeply.” This continues the focused specialist. See the saved revision link below the answer.
4. Select **Specialists**, choose an older revision and **Chat with v1**. Ask “Which approaches did we reject and why?” This independent chat defaults to **Ask only** and retains its original pin. **Prepare context** builds a copyable JSON brief for a task without spending model allowance.
5. To add a measurement, send “Remember these benchmark results” with the actual setup, revision, observations and limitations in the same message. On a pinned chat choose **Remember** explicitly. The report is attributed and unverified. Corrections append to the current version and keep the older basis visible.

**Automatic** recognizes leading Research, Investigate and Remember commands. It falls back to discussion for questions and some ambiguous language. This is an English heuristic. Choose **Ask only** for quoted commands or pasted material. **Research & save** explicitly authorizes an investigation even for question-shaped prompts. Enter an existing specialist name to target it or a distinct name to specialize from the current focus. Start a new chat for unrelated material. Independent sessions can run from the same snapshot. Use **Activity** to reopen, inspect usage, or stop work after disconnecting. A stop cannot retract provider charges. An interrupted operation remains interrupted.

## Bring existing simulation research

Use **Specialists → Import a topic**. Select the workspace and topic, then import once. For a workspace backup, restore it in **Research workspaces** first. This is an explicit copy into the installation-wide library. Review the material for secrets and sharing permissions. Identical imports reuse their revision. A matching normalized title across projects appends to the same history. One import includes the topic question, stored topic summary, local findings, local sources, original IDs and reported campaign experiment outcomes. It does not copy the subtree, generated summary cache, private discussions, workspace instructions, original attached documents, jobs or approval history. Consult the workspace for cross-topic links and the full record. No past specialist session is manufactured.

Try “Using our SorcerySandbox granular matter and cellular automata research, compare the chunk boundaries we considered for a sparse 3D solver. Which approaches did we reject, what evidence supports that, and what still needs a benchmark?” Pin the relevant revision for exact historical answers.

## Storage, privacy and recovery

- One local `specialists-v1` directory lives in the standalone data directory (development uses `Research:DataPath`). A lock prevents simultaneous servers using that library. Atomic manifest updates and hash-checked JSON files preserve earlier versions and separate them from turn records. The app uses no Git history for these records.
- Stop Atlas before copying or replacing the complete `specialists-v1` directory, including its manifest, snapshots, runs and artifacts. Preserve the whole data directory privately for disaster recovery, including any SQLite journal files. Keep provider credentials and protection keys private. The existing workspace backup format is unchanged and excludes the specialist library. **Settings → Data → Download knowledge as JSON** exports all knowledge revisions, including evidence and provenance. It excludes transcripts and is for inspection and external use. Restore the original directory for a working library. JSON reimport is deferred.
- Sessions, execution receipts and revisions persist until the library is removed. There is no automatic expiration or per-record erasure in this version. Deleting a workspace or correcting a claim does not erase previously copied material. To discard the entire library, stop Atlas and remove only the `specialists-v1` directory. This also discards retry protection. Account separately for backups, exports, external agents and provider retention. Deleting a file does not guarantee physical erasure.
- Do not submit secrets. Credential-shaped input, outputs and signed URLs are screened before persistence. Pattern checks cannot recognize every secret. Storage is local plaintext and depends on OS account and disk security. Configured providers receive the selected excerpts, current prompt and recent turns. A local client with the same OS permissions can access local files. Atlas supplies no repository handle, shell or filesystem tool to provider calls.

## Limits of the experiment

One model request per authorized chat or investigation, no recursive delegation, up to 32 pending/running operations, the existing shared concurrency gate and a 1–300 second execution window (180 default, subject to shorter configured limits). Hosted web search can include multiple provider-side actions. The model is instructed to use at most six searches. There is no hard provider-side search or cost guarantee. Usage is shown per completed turn. Legacy campaign counters do not include specialist work.

Local lexical lookup scans personal library records. It may miss synonyms or match the wrong name. Context walks up to 64 revisions and selects up to 12 excerpts from at most four roots. The evidence budget is 512–12,000 characters, separate from task and metadata. Chat uses up to 8,000 evidence characters and four recent completed turns. Provider input limits are checked separately. Use exact pins or inspect originals for older details. Large imports above 512,000 serialized contribution characters are refused. Demo material is clearly labeled and can be retrieved alongside live knowledge. Use a separate data directory for sample runs.

See the [architecture](specialist-design.md) and [Codex and Claude Code setup](specialist-mcp.md).
