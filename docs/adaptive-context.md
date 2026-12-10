# Long conversations, research summaries, and supporting detail

Atlas preserves original material and selects a bounded amount for each model request. Research summaries, conversation memory, and adaptive context are enabled by default and configured once in global Settings. A saved message does not imply the whole archive, transcript, and every attachment fit into the same model request.

## Paste a large research handoff

Chat messages and research objectives accept **100,000 characters**. The composer shows character and estimated-token counts. It does not use a browser `maxLength` that silently cuts a paste. If a draft is too long, the complete text stays in the composer and sending is blocked with an explanation.

Choose **Keep full text as an attachment** to convert an oversized draft into a document, then write a shorter question. The paperclip accepts `.md`, `.markdown`, `.txt`, and `.json`: at most **four files per message, 1 MiB of UTF-8 text each**. Split larger documents; Atlas does not shorten them to make an upload succeed.

| Input | What is retained | When to use it |
| --- | --- | --- |
| Chat message | Complete accepted text in that conversation. | A question, objective, or discussion instruction. |
| Chat attachment | Complete downloadable original, preserved in chat exports and workspace backups. | Discuss a draft or inspect a handoff before importing it. |
| **Import research** | Immutable original with source-line provenance, reviewed topics, and associated evidence. | Knowledge that future chats and investigations should reuse throughout the workspace. |

Attachments remain private conversation context. Import their material before asking a research campaign to use it as workspace knowledge. An attachment cannot silently become workspace instructions, a verified finding, or an executable research command. Scoped MCP knowledge tools do not read private conversations or attachments. An owner can explicitly delegate Full Atlas control, which includes private conversations across all workspaces through the action catalog.

Unsent drafts and chosen files survive view/chat/workspace switches in the current browser session. Reloading or closing the page can discard them. Sent originals are persisted by Atlas.

## Automatic context allocation

Normal chat and chat-directed research use the `auto` context policy. **Settings → Memory & knowledge → Allocate context automatically** controls adaptation; **Usage & limits → Model context configuration** contains advanced capacity and fallback values.

When the selected model has a configured context window, automatic allocation uses that window minus the output reserve, capped at **262,144 estimated input tokens**. When its capacity is unknown, the global fallback is **65,536 estimated input tokens**. Disabling adaptation uses the fallback even with a known model, while still respecting the configured capacity. An allowance is a ceiling, not a target to fill.

The estimate is **UTF-8 bytes divided by three**, rounded up. It is not a provider tokenizer. The default output reserve is **8,192 tokens**. Atlas does not infer capacity from a model name or treat a catalog entry as proof of a particular context window. A capacity entered in Settings is bound to the selected model; switching models does not transfer that declaration automatically. Server configuration can also supply `Context:ModelContextTokens:<exact-model-id>` or `Context:DefaultModelContextTokens`.

The current message is retained while Atlas selects recent/relevant history, fresh memory, research summaries, attachment passages, and evidence. Read tools can retrieve supporting originals within the allowed scope. The initial raw-knowledge selection also has a 32,000-character default ceiling. Storage size, initial retrieval selection, and the final model request are different limits.

**Context used** in an answer's message menu shows the recorded selection, omissions, and provider usage when reported. Reading these diagnostics does not call a model. The compatibility context-preview API also reads local state without inference; normal users do not need to choose a profile or prepare a compaction manually.

Before sending, Atlas checks the serialized request including system instructions, schemas, tool descriptions, and retrieved results. A valid stored message can still exceed this allowance. The error points to global context settings, imported/attached supporting material, or a more focused request. Atlas does not silently delete part of the current question or retry through another billing provider.

## Maintain research summaries

Open **Map → Summary & evidence** for a topic or **All research** for the workspace overview. A maintained brief connects established knowledge, conclusions, competing approaches, rejected ideas, open questions, dependencies, and uncertainty with its original evidence.

**Maintain research summaries automatically** is on by default in **Settings → Memory & knowledge**. It applies to every active workspace, including restored workspaces, rather than requiring a hidden workspace opt-in. The worker batches changes, gives workspaces a turn, updates deeper dirty topics, and carries useful conclusions upward. Parent summaries are withheld while their dependencies are stale. If a child's refreshed synthesis is unchanged, a parent may become current without another call.

Summary work shares a global default of **100 calls per UTC day**, adjustable to **1–5,000** under **Usage & limits**. Manual refreshes, queued reservations, and failed attempts share that allowance across all workspaces. Summary activity records actual tokens only when supplied by the provider. Summary calls also respect the original research-root ceiling, whose default is 10,000 model requests.

Summary maintenance is separate from an objective's research allowance. It uses the selected provider without web search, new investigations, map creation, or campaign resume. Queued work is pinned to its provider/model and is not silently transferred after a connection change. Turning off automatic summaries cancels in-flight automatic updates and pauses queued automatic work. Reading summaries in the UI, through the owner API, or through MCP never triggers an update by itself.

A large imported tree can take several maintenance cycles and daily allowances to populate. Chat can still use original evidence while summaries are missing. A current brief matches its tracked dependencies; it is not proof that every source was read or independently verified. Coverage remains visible, and imported claims, agent reports, hypotheses, failures, and contradictions retain their provenance.

Relevant edits make summaries stale, and stale text is withheld from model context. Failed or interrupted automatic work is not replayed repeatedly for the same evidence revision. A changed revision can be maintained again; an explicit compatibility refresh remains available when a deliberate retry is needed. Restored caches are not trusted: summaries are rebuilt from restored originals under the installation's current global policy.

## Automatic conversation memory

Research summaries describe saved knowledge. Conversation memory describes one chat's objective, constraints, decisions, and unresolved questions.

**Maintain conversation memory automatically** is on by default in global Settings. Before an ordinary answer, Atlas can make **one** compaction call when enough uncovered history puts pressure on the context allowance. The default configured pressure threshold is 24,000 estimated tokens; the effective trigger can be lower to fit the history share of the active context. At least eight uncovered messages are required, and the newest three exchanges remain verbatim.

Compaction extends an existing valid memory with a bounded batch of older turns. It never edits or deletes the original transcript. All messages remain available for retrieval, export, and backup. Original revisions, workspace instructions, and scope are checked before memory is used; stale or wider-scope memory is withheld.

Each automatic attempt is reserved before entering the provider. A five-minute conversation cooldown prevents rapid repeated attempts, and an unchanged failed input is not retried automatically even after that cooldown. Changed source history or another relevant input revision may allow a new attempt. A completed message retry does not spend another automatic maintenance call. Turning the global option off cancels an in-flight automatic compaction and prevents new ones.

If automatic memory cannot complete, its notice is retained and ordinary chat can continue using available originals if its context fits. Request cancellation still cancels the operation. Compaction does not start or resume research and does not run on every message.

## Retrieve supporting detail as needed

Chat and research agents can begin with compact summaries, list subtopics, search saved knowledge, and inspect findings, decisions, experiments, and source excerpts. Imported sources can expose the recorded line range without exposing unrelated parts of the original document. Chat can also retrieve its own attachment ranges and original turns.

Every lookup checks workspace and topic scope. An evidence link does not grant access to its whole original sibling branch. Summary text is orientation; a source record must actually be supplied before its ID becomes an allowed citation. Reads never approve an area or authorize more research.

Progressive retrieval has a bounded number of reads and at most **two additional model requests** per answer or campaign step, within remaining allowances. Reading a local record makes no model call; interpreting it can require one. Research-enabled continuations also consume the campaign's research allowance.

Actual provider usage is shown only when reported. Global usage counts are UTC-day call reservations, including failed or interrupted attempts, and are not complete token totals, provider invoices, or dollar estimates. Demo uses labelled local responses and performs no live inference.

## Compatibility APIs and persisted preferences

The global owner endpoints are `GET /api/settings`, `PATCH /api/settings`, and `GET /api/settings/usage`. PATCH includes `expectedVersion` plus each complete section being changed: `research`, `memory`, or `context`. A stale version returns a conflict. Preferences are saved atomically in `global-settings.json` under the configured application data directory, separately from research backups and provider credentials. These owner HTTP endpoints reject external agent credentials. A connection explicitly granted Full Atlas control can administer the same operational preferences through the isolated action catalog and shared application services; scoped grants cannot.

Older explicit `economy`, `balanced`, `extended`, and `maximum` profile values remain accepted by compatibility APIs and preserved in historical records. Manual compaction and summary-refresh APIs remain available for deliberate maintenance or retry. The former workspace summary-settings endpoint reads and changes the installation-wide summary policy when global settings are enabled. These compatibility fields do not reintroduce per-chat or per-topic operational configuration into the main UI.
