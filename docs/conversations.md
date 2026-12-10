# Conversations and research knowledge

A workspace can contain multiple independent conversations. A conversation chooses one to eight knowledge scopes; those scopes include their active descendants. Creating or reopening a conversation never creates a topic, runs a model, or restarts research.

## Ask and Research

**Ask** is for explanations, studying evidence, comparing saved findings, and discussing a proposed direction. The provider receives no web-search tools. The server discards every proposed research task from an Ask response, even if a model returns one. Questions about pending approvals can reference existing saved proposals, and opening such a reference does not change its decision.

**Research** permits the assistant to propose new work when requested. In the conversation foundation release, those proposals still require an explicit decision before a research job starts. Objective-driven campaigns are a separate extension to this conversation model; opening another chat does not create a campaign.

Scope and mode are visible conversation settings. A scope change excludes earlier turns whose recorded evidence scope is broader than the new one from future model input. Their original text remains in the transcript and export. Threads do not share private conversation turns simply because they use the same knowledge topic. A new thread can reuse saved findings without inheriting another thread's chat history.

Proposal discussions are named Ask conversations anchored to a persisted proposal. Reopening **Discuss** resumes the existing active discussion. It cannot switch to Research mode; use a separate research conversation for a new objective. Approval, deferral, and rejection remain explicit owner actions.

## Progress and navigation

Requests, approvals, jobs, and result receipts keep their independent `originConversationId`. The older `originConversationNodeId` remains the original knowledge scope for backward compatibility. `ResearchActivity.conversationId` is the delivery destination. Multiple objectives can reuse an investigation and receive its results in each originating thread without sending them to every unrelated conversation in that scope.

Messages contain validated `proposalIds` as navigation references. Only IDs from the supplied local context and the current workspace/scope are accepted; generated IDs are discarded. Proposal age uses `reviewRequestedAt`, which is reset when a saved or rejected proposal returns to review. `statusChangedAt` records decisions. Historical proposals with unknown transition times retain null timestamps and can display their original creation date with that limitation.

## Preserving existing research

The additive upgrade groups historical messages exactly as before: one preserved conversation for each topic that has messages or workflow history. It retains every message ID, timestamp, citation, goal, and receipt. Empty knowledge nodes do not require a new chat. Legacy node-message endpoints continue addressing their preserved thread and never merge independent conversations together.

New chats default to Ask. Preserved topic chats retain Research mode so an upgrade does not silently change their existing proposal behavior. Historical jobs and imported notes are never converted into active campaigns.

Workspace export is **format 4**, with a `conversations` collection and typed conversation links. Restore accepts formats 1, 2, 3, and 4, validates every reference before writing, remaps conversation/message/proposal/source IDs together, and restores pending messages as failed. Older formats reconstruct only the exact historical node grouping. Restore does not run research. Credentials remain outside workspace and chat exports.

## Chat export

Each chat can be exported as Markdown or JSON. The export includes all saved messages, their citations and proposal references, the full saved conversation activity, and the referenced local source/proposal records. It identifies proposal statuses at the export time. Chat export is a readable handoff, while workspace export is the restorable backup.

## Campaign conversations

A campaign's originating conversation, explicitly linked conversations, and research-area discussions explain saved campaign state. Their ordinary chat turns use Ask behavior on the server even when the conversation's saved mode remains Research. Starting a campaign, deciding its scope, pausing, resuming, or redirecting it requires the corresponding explicit control. Model-generated legacy proposals are discarded for these chats, including when a campaign is linked while an answer is in flight.

The model receives bounded campaign metadata: the objective, current status, progress and saved synthesis, prototype brief, open questions, and relevant research-area records with their actual status and creation timestamp. A discussion scoped to one area excludes a broader campaign's synthesis. Area references are `ChatMessage.campaignScopeIds`, an array of actual persisted `CampaignScope.id` values. They are accepted only when supplied in context and still valid for the conversation's workspace, campaign association and knowledge scope. Markdown and JSON chat exports preserve these IDs and the referenced areas; JSON adds a `campaignScopes` collection.

While an associated campaign is queued or running, changing its chat's knowledge scope or archiving that chat returns a conflict until research is paused. Switching chat mode to Ask remains available and does not pause a campaign. Changing a paused chat's knowledge scope changes retrieval only: the campaign's fixed scope and human-approved grants remain intact. An area discussion must continue to include its anchored topic.

## API

All routes require the selected workspace through the existing `X-Atlas-Workspace` rules.

| Route | Behavior |
| --- | --- |
| `GET /api/conversations?includeArchived=false` | List conversations, newest activity first |
| `POST /api/conversations` | `{title?,mode:"ask"\|"research",scopeNodeIds?,proposalId?}`; defaults to Ask at workspace root |
| `GET /api/conversations/{id}` | Read metadata |
| `PATCH /api/conversations/{id}` | Update `{title?,mode?,scopeNodeIds?,archived?}` |
| `GET /api/conversations/{id}/messages` | Read this conversation's transcript |
| `POST /api/conversations/{id}/messages` | `{content,includeRelated?,requestId?}` → `{user,assistant}` |
| `GET /api/conversations/{id}/scope?includeRelated=false` | Current evidence scope and bounded-context disclosure |
| `GET /api/conversations/{id}/activity` | Latest 200 deliveries in chronological order |
| `GET /api/conversations/{id}/export?format=md` | Download complete Markdown handoff; `format=json` gives structured records |

Request IDs are idempotent within each conversation. Reusing one with different content is a conflict; different conversations may use the same client-generated request ID without colliding. The title `New chat` is replaced with a bounded first message title without an extra model call. Up to 10,000 conversations per workspace are supported by the initial storage limit.

## Checks

Conversation tests exercise independent history and retry keys, a deliberately misbehaving Ask provider, multi-scope retrieval and narrowing, cross-workspace denial, proposal discussion reuse, validated proposal links, return-to-review timing, origin-thread result delivery, legacy migration, Markdown/JSON export, and format-4/format-3 restore behavior. These use controlled providers and synthetic notes; they do not measure the teaching or planning quality of a live model.
