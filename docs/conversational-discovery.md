# Conversational discovery

An ordinary question is a conversation. Atlas can explain unfamiliar approaches, compare them, consult scoped saved evidence, and use its selected provider's hosted web search when current or unfamiliar facts need checking. Search is optional for each answer and controlled globally by `conversation.webSearch`. Disabling it leaves saved-knowledge lookup and clearly labeled general explanations available.

The assistant can attach a small number of conceptual directions to an answer. This does not create topics, findings, proposals, jobs, or campaigns. Explain, Compare and Side discussion remain conversational actions. Only an explicit Save or Investigate action changes the research record.

## Provenance and storage

`ChatMessage.discovery` stores source references and concepts privately with the conversation. Standard `citations` continue to reference existing saved research sources. A discovery source is accepted only when its URL matches a provider-observed web result from the current request, or an already observed source supplied from that conversation's history or scoped `get_chat_discovery` lookup. Fabricated source pointers are excluded with a notice. The source title and URL come from the actual provider observation; the excerpt is labeled an assistant paraphrase.

This validates source provenance, not the truth of every explanation. Discovery classifications are `webSupported`, `savedEvidence`, and `generalExplanation`; these are orientation labels, not confidence ratings or experimental results. All promoted conversation notes have low confidence and explicit original conversation, message, and concept references.

Each concept has a stable ID and may refer to an existing topic within the selected scope. It also carries an explanation, the question a focused investigation would answer, and why that investigation might help. The model cannot supply saved-action receipts or investigation permissions; those fields are discarded before persistence.

The complete original message and metadata remain stored. Adaptive context selection accounts for discovery metadata as part of a whole history turn. Older source or concept records can be read in pages through `get_chat_discovery`. Branching and explicitly sharing answers preserve their original provenance. Markdown and JSON chat exports include these references.

## Explicit actions

Both actions use a selected concept from a completed assistant answer and revalidate the workspace, conversation, current topic scope, original answer and supporting saved-source access. They share the application's write gate. They remain idempotent when repeated from the original chat or a side discussion.

| Action | Endpoint suffix under `/api/conversations/{conversationId}/messages/{messageId}/discoveries/{conceptId}` | Result |
| --- | --- | --- |
| Save | `/save` | Saves a low-confidence `note` under an existing topic, retaining observed source records and original provenance. It never creates a research topic or starts work. |
| Investigate | `/investigate` | Authorizes this one conceptual research area and queues its first task. It reuses a matching existing topic, or creates one conceptual child if no match exists and no explicit target was supplied. It does not generate an initial batch of unrelated approval cards. |

The request body is `{ "nodeId": null }`, or an existing in-scope target node ID. A supplied `nodeId` is the destination itself, not a request to create another child beneath it. Omission prefers the matched existing topic, then the chat's first selected scope. An investigation uses global execution preferences and retains ordinary approval requirements for a substantially different area.

When the chat already follows one unfinished campaign, a selected investigation joins that campaign. Its overarching objective, version, current milestone and earlier approvals remain intact. A running synthesis retains its lease and prioritizes newly approved work before concluding. A paused campaign retains the queued task and stays paused until Resume. If several unfinished campaigns make the intent ambiguous, or the concept falls outside the existing campaign's scope, Atlas asks for a separate side discussion or an explicit redirect; it does not silently create another main-chat campaign.

The action result returns the current displayed message, updated concept, destination IDs and a `reused` flag. When the displayed answer is a branch copy, its canonical origin is updated too. Saved action receipts are not execution authorization on restore; restore remaps every referenced entity and rejects unknown references.

## Validation

Synthetic tests cover private discovery persistence without research creation, observed-source filtering, scoped topic references, global web-search settings, complete provenance through history and branches, idempotent promotion, duplicate-topic reuse, one approved area per selected investigation, paged retrieval and strict restore remapping. Provider tests use recorded SSE fixtures and no paid model calls.

For a local demo, ask: “How can we preserve citation identity when organizing a research archive?” The deterministic answer offers stable identifiers and content fingerprints as general explanations. It explicitly says no model or web lookup ran; it does not fabricate source citations.
