# Conversations and research knowledge

A workspace can contain multiple independent conversations. Each chooses one to eight knowledge scopes, including their active descendants. Creating or reopening a conversation does not create a topic, run a model, or restart research. The main interface uses one chat composer for questions and research instructions.

## Ask questions and direct research in the same chat

Ordinary answers explain saved research, compare alternatives, and discuss proposed directions. Hosted web lookups follow the global **Allow web lookups in conversations** setting. A model's answer cannot approve an area or execute research by itself.

Explicit commands direct work:

| Message | Effect |
| --- | --- |
| `/research <objective>` | Start a saved-knowledge planning pass using global research settings. |
| `/pause` or “pause research” | Pause the chat's associated research while retaining completed evidence. |
| `/resume` or “resume research” | Continue saved research with current global defaults and retained spending counters. |
| `/redirect <revised objective>` | Change the objective, retain evidence/history, and supersede old area permissions. |

Clear natural-language requests such as “Research whether…” are also recognized. Ambiguous intent can produce a pending action card. The card records the objective and target; **Run** applies it and **Dismiss** declines it. A new objective in a chat already following unfinished research is offered for review before changing direction. A multi-scope chat also asks for review before choosing its research target.

Direct command handling is disabled for side discussions, proposal discussions, and messages with private attachments. This prevents a quoted instruction or attached document from silently starting work. A useful action may still be offered for an explicit decision. Imported knowledge and ordinary saved text never execute chat commands.

Research progress, findings, pending approvals, and conclusions return to the originating conversation. Approve a meaningful new area and Atlas can investigate routine questions within its boundaries. New fields or changed directions require new approval. Global ceilings, provider pauses, and no-progress checks still bound execution.

## Independent scopes and side discussions

Conversation details let you rename a chat or choose its knowledge scope. Browsing the map does not change that scope. Earlier turns recorded with a broader scope are excluded from future input after narrowing, but remain in the transcript and export. Other conversations' private turns are never gathered merely because their knowledge scopes overlap.

Use **Discuss in a side chat** from a message menu to open a child conversation. Atlas preserves a parent link and, when branching from a message, a bounded labelled excerpt with its citations. The full original stays in the parent. The child does not inherit the entire parent transcript, private attachments, or permission to start new research. It has its own history and a **Back to parent chat** link.

Use **Send answer to parent** on a completed child answer to share it explicitly. Atlas checks both chats' current scopes and citations, then saves a labelled copy and a durable sharing receipt. Repeating the share reuses the existing copy. This adds a discussion answer, not an independently verified finding or an approved investigation. An answer that relied on broader knowledge cannot be shared into a narrower chat.

Proposal and area discussions are anchored to their saved proposal. Reopening **Discuss** resumes the existing active discussion without another model call. Approval, deferral, and rejection remain separate owner decisions.

## Context and memory

Normal chats use the global automatic context policy and automatic conversation memory. Fresh research summaries orient the answer; scoped tools retrieve supporting evidence, attachment ranges, and original turns as needed. Full originals remain stored even when only selected context is sent to a model.

**Context used** in an answer's message menu shows the saved selection and reported usage. Memory maintenance, context fallback, and emergency ceilings live in global Settings. See [adaptive context](adaptive-context.md).

## Progress and typed references

Conversation replies use saved server-owned attempts, with observed activity and provisional answer streaming. Leaving or reloading the browser reconnects to the same attempt. Stop, Retry, and Regenerate are explicit controls; a server restart interrupts active attempts without automatically replaying them. See [long responses and recovery](conversational-reliability.md) for duration defaults, attempt history, and execution APIs.

Requests, approvals, jobs, and result receipts retain their `originConversationId`. The legacy `originConversationNodeId` records the original knowledge scope. `ResearchActivity.conversationId` is the delivery destination. Multiple objectives can reuse saved evidence and receive results in their originating threads without broadcasting private conversation turns.

Messages carry validated `proposalIds` and `campaignScopeIds` as navigation references. Only IDs supplied in local context and still allowed by the workspace, chat association, and knowledge scope are accepted. Proposal waiting age uses `reviewRequestedAt`; decision changes use `statusChangedAt`. Unknown historical timestamps remain unknown rather than being fabricated.

Research actions are stored in `ChatMessage.researchAction` with kind, target, optional objective, status, and campaign/version references. Applying an already-applied action returns its saved result. A stale action cannot redirect a different or revised campaign, and an action outside the chat's current scope is rejected. A model suggestion is always pending until an owner action accepts it.

## Following the same research

**Follow existing research** links another compatible conversation to a saved campaign without duplicating or restarting it. A linked chat can discuss the objective, progress, prototype brief, open questions, and pending decisions. Its selected knowledge scope must include the campaign scope; a narrow area discussion cannot inherit broader synthesis automatically.

Changing an associated chat's knowledge scope or archiving it is blocked while its campaign is queued/running. Pause first. A later change affects retrieval, not the campaign's existing approved boundaries. Asking an ordinary question, starting a side chat, or sharing an answer does not pause or resume background work.

## Preservation and exports

Historical node chats migrate into named conversations with their message IDs, timestamps, citations, goals, and receipts intact. Empty topics do not require chats. Legacy node-message endpoints keep addressing their preserved thread instead of merging independent histories.

Chat JSON exports use **format 3**. Markdown and JSON exports include saved messages, citations, proposals/area references, activity, complete attachments, conversation memory, parent links, shared-answer provenance, and research-action state. A chat export is a handoff; use a workspace export for a restorable backup.

Workspace backups use **format 11**, accepting formats 1–11. Conversation execution history and provisional drafts are included; restored active attempts become interrupted historical records. Restore remaps parent/child, message, share, evidence, proposal, and campaign references together. Pending actions are dismissed, pending replies become failed historical records, and active investigations are paused or failed. Restore does not execute them. Derived memories require regeneration against restored IDs, and the installation's global automatic maintenance policy applies to the restored workspace. Credentials and global preferences remain outside these exports.

## API

Conversation routes use the existing `X-Atlas-Workspace` selection rules.

| Route | Behavior |
| --- | --- |
| `GET /api/conversations?includeArchived=false` | List conversations, newest activity first. |
| `POST /api/conversations` | `{title?,scopeNodeIds?,proposalId?}`; defaults to the workspace root. |
| `GET /api/conversations/{id}` | Read metadata, including optional parent references. |
| `PATCH /api/conversations/{id}` | Update title, selected scopes, or archive state. |
| `GET /api/conversations/{id}/messages` | Read the transcript. |
| `POST /api/conversations/{id}/messages` | `{content,includeRelated?,requestId?,attachments?}` → `{user,assistant}`; explicit commands and ordinary chat share this route. |
| `POST /api/conversations/{id}/messages/{messageId}/research-action` | `{dismiss?:false}`; apply or dismiss the saved action. |
| `POST /api/conversations/{id}/branches` | `{title?,scopeNodeIds?,messageId?,openingQuestion?}`; create a side discussion without a model call. |
| `POST /api/conversations/{id}/share-to-parent` | `{messageId,requestId?}`; share a completed answer with scope checks and provenance. |
| `GET /api/conversations/{id}/scope?includeRelated=false` | Read scope and coverage. |
| `GET /api/conversations/{id}/activity` | Latest 200 deliveries in chronological order. |
| `GET /api/conversations/{id}/export?format=md` | Complete Markdown handoff; `format=json` returns format-3 records. |

Request IDs are idempotent within a conversation. Reusing one with different content is a conflict; different conversations may use the same client-generated ID. A completed retry returns its original answer without another automatic compaction or model call. Repeated accepted request IDs observe the same saved attempt, including pending or failed attempts. Use the execution retry endpoint with a new intentional request ID to retry the original question without duplicating it. The title `New chat` is replaced by a bounded first-message title without an extra model call.

### Compatibility fields

Persisted `mode` (`ask` or `research`) and `contextProfile` remain readable for old clients and exports. They are not required UI controls. Older node-based chat/proposal and explicit campaign APIs remain supported; the normal composer uses explicit research intent and global settings. A legacy mode value does not let a model bypass area approval or a pending action's owner decision.

Controlled tests cover history isolation, branching/sharing scope and provenance, duplicate delivery, command/action authorization, exports/restoration, and global memory behavior. They exercise application behavior without measuring a live model's research quality.
