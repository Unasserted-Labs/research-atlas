# Long conversations, research summaries, and supporting detail

Atlas keeps the original material and selects a bounded amount for each model request. A message being saved successfully does not mean the whole research archive, transcript, and every attachment fit in the same request.

## Paste a large research handoff

Chat messages and campaign objectives accept **100,000 characters**. The composer shows the character count and an estimated token count. It does not use a browser `maxLength` that silently cuts a paste. If a draft is too long, the complete text stays in the composer and sending is blocked with an explanation.

In Ask mode, choose **Keep full text as an attachment** to convert an oversized draft into a document, then write a short question describing what to do with it. The paperclip also accepts `.md`, `.markdown`, `.txt`, and `.json` files: at most **four attachments per message, 1 MiB of UTF-8 text each**. Larger documents must be split or imported separately; Atlas does not shorten them to make an upload succeed.

| Use | What happens to the original | When to choose it |
| --- | --- | --- |
| Chat message | The complete accepted text is retained in that conversation. | A question, objective, or instructions for this discussion. |
| Chat attachment | The complete document is saved with its message, downloadable, and preserved in chat exports and workspace backups. It does not become research evidence or map branches. | Discuss a draft, compare a document, or inspect a handoff before importing it. |
| **Import research** | The original is preserved with source-line provenance; review and apply the proposed topics and evidence. | Knowledge that future research campaigns should reuse throughout the workspace. |

Attachments are conversation context, even after they have been saved. To base a new research campaign on their material, import the documents into the research tree first. An attached document cannot silently become workspace instructions or verified evidence. External MCP grants cannot read private conversations or their attachments.

Unsent drafts and chosen attachments survive switching between chats and workspaces in the current browser session. They are held in browser memory; a page reload or closed tab can discard an unsent draft. Sent messages and their originals are persisted by Atlas.

## Choose a context allowance

Use the **Context** selector beside an Ask composer. A campaign also records the context profile chosen when its objective is submitted.

| Profile | Estimated input allowance |
| --- | ---: |
| Economy | 16,384 tokens |
| Balanced, the default | 32,768 tokens |
| Extended | 65,536 tokens |
| Maximum | Configured model window minus output reserve, capped at 262,144 estimated input tokens |

These are ceilings, not targets to fill. A configured model window can reduce a profile's allowance. Maximum is unavailable until the server has an explicit context-window configuration for the selected model. Atlas does not infer a model's capacity from its name or treat a model catalog entry as a verified context-window guarantee.

The current estimate is **UTF-8 bytes divided by three**, rounded up. It is not the provider's tokenizer. The default output reserve is 8,192 tokens. Operators can configure `Context:ModelContextTokens:<exact-model-id>` or `Context:DefaultModelContextTokens`, and `Context:OutputReserveTokens`; use a capacity appropriate for the actual provider/model rather than copying an arbitrary large number.

Choose **Inspect context** to preview the current message, workspace instructions, research selection, recent/relevant history, conversation memory, attachment passages, and retrieval allowance. Preview reads local state without calling the model. For a new draft, it may create an empty saved chat so the preview has a definite scope. **Context used** beneath a reply shows the recorded context selection and provider-reported usage when available.

The final serialized provider request includes instructions, schemas, tool descriptions, and retrieved results. Atlas checks that request again before sending it. A preview can underestimate these overheads; the full request may still be rejected. The error asks for a larger profile, document processing, or a narrower question. Atlas does not silently remove the current message to make it fit, and it does not retry through another billing provider.

## Maintain research summaries

Open a topic in **Knowledge** to see its **Research summary**, or inspect the workspace root for the overall summary. A brief brings together established knowledge, current conclusions, competing approaches, rejected approaches, open questions, dependencies, and uncertainty. Its evidence buttons open the original findings, sources, and relevant topics.

Choose **Update summary** for a bounded synthesis of that topic and its descendants. A current summary is reused without another model call. Reading a summary or asking for it through MCP never starts an update.

For ongoing maintenance, open **Summary upkeep**, enable **Keep research summaries updated automatically**, choose the daily allowance, and save. This is opt-in for each workspace. The default allowance is **six summary calls per UTC day**, adjustable from **one to fifty**. Manual updates use the same allowance. Queued reservations and failed attempts count; recent runs show their status and actual input/output tokens when the provider reports them.

The summary allowance is separate from a campaign's model-call allowance. Summary work also respects the existing root-topic model-call ceiling. It never searches the web, starts investigations, creates branches, approves work, or resumes a campaign. Automatic upkeep remains pinned to the provider and model selected when it was enabled. A provider change does not silently transfer that spending permission.

Atlas batches changes, updates deeper dirty topics, and carries useful child conclusions upward. Parent summaries are withheld while their dependencies are stale. If a refreshed child's synthesis is unchanged, the parent can become current again without another call. Changes to trust/provenance or conceptual relationships are also checked, so reuse cannot hide those changes.

A large imported tree may require several daily allowances to populate every level. Update a selected topic or the workspace explicitly when you need a bounded overview sooner, or deliberately increase the allowance for the initial work. Ask remains available when summaries are missing; it can use saved evidence directly.

**Current** means the brief matches its tracked dependencies, not that every claim is independently verified or the entire archive was read. Coverage shows what was included. Imported claims, agent reports, hypotheses, failed trials, and contradictions retain their status. Stale summary text is excluded from model context. An interrupted or failed update is not silently replayed; explicitly request another update when ready. Restoring a workspace retains original research while leaving derived research caches and automatic upkeep permission behind.

## Compact a long conversation

Research summaries describe knowledge. **Conversation memory** describes the objective, constraints, decisions, and unresolved questions in one chat.

In **Inspect context**, choose **Compact older messages** when a conversation has enough older history. This explicitly reserves one model call. Atlas reuses a valid existing memory and summarizes an additional bounded batch of older turns; the latest three exchanges remain verbatim. Another explicit compaction can cover more older history. If the next exchange cannot fit the selected allowance, Atlas explains the problem instead of cutting it apart.

Compaction does not edit or delete original messages. Full messages remain in the transcript, export, and backup. The agent can retrieve relevant original turns when memory lacks detail. Scope, original-message revisions, and workspace instructions are checked before memory is reused; stale or wider-scope memory is withheld. Compaction does not start research and is not performed automatically for every message.

## Retrieve supporting detail as needed

Ask and research agents can start from compact summaries, list subtopics, search saved knowledge, and read exact findings, decisions, experiments, and source excerpts. For imported sources, they can recover the original recorded line span without exposing unrelated parts of the document. Ask can also retrieve ranges from its own attachments and original conversation turns.

Each lookup checks the current workspace and authorized topic scope. A shared finding or source does not grant access to all sibling research. A summary is orientation; a source must actually be supplied before its ID becomes an allowed citation. Reads never approve work or authorize a new research area.

Internal progressive retrieval uses a small bounded number of reads and at most **two additional model requests** for an answer or campaign step, subject to remaining allowances. Reading a local record is free of model work; asking the model to interpret returned records is another model request and is reserved accordingly. Research-enabled continuations also consume the campaign's research-call allowance. Context and activity reports expose these requests and coverage limits.

Actual provider usage is shown only when reported. Estimates, call reservations, and unknown usage are not exact dollar charges. Demo mode exercises storage, retrieval, and maintenance with clearly labelled local responses; it does not establish live model quality or call a provider.
