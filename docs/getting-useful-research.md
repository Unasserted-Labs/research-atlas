# Start, discuss, and resume useful research

Use **Chat** to ask questions, direct research, and understand its results. Use **Map** to browse what Atlas has organized. You can start as many independent conversations as you need; a topic does not require its own chat, and a new chat does not launch research.

## Resume a project from accumulated notes

1. Select the project's workspace. Use **Import research** in the chat menu or **Settings → Data** if your Markdown handoff is not already there. Optional import instructions can distinguish observations, experiments, rejected ideas, and open questions. Review and apply the proposed organization. Importing does not authorize new investigations.
2. Choose **New chat** and keep **All research** for a project-wide review. Narrow its knowledge scope when your question concerns one branch. Browsing the map does not change the chat's scope.
3. Tell Atlas what you want to investigate. An explicit start can use `/research` followed by the objective, constraints, and useful outcome. For example: `/research a simple source-provenance architecture. Review accumulated experiments, compare competing approaches objectively, and propose small prototypes that resolve the remaining uncertainty.` You can paste the full methodology after that instruction; objectives accept up to 100,000 characters.
4. Atlas starts from the saved research and reports what is established, unresolved, or worth investigating. It uses your global settings without asking for a separate campaign destination or budget. When a less explicit message produces a suggested research action, inspect its objective and choose **Run** or **Dismiss**.
5. Approve a meaningful research area when its explanation, boundaries, and expected outcome make sense. Open a side discussion when you want to ask why before deciding. Routine work inside an approved area can proceed without a new approval for every lookup.
6. Follow progress in the same chat. Research updates link to new and reused evidence, map changes, decisions, and the eventual conclusion or prototype brief. **Needs review** collects pending decisions and how long they have been waiting.

If the chat already has an unfinished objective, a new research request can change its direction. Atlas offers that redirect as a reviewable action instead of silently replacing it. `/redirect <revised objective>` is an explicit instruction to change direction. Existing evidence remains saved; areas for the revised objective require approval again.

A useful investigation may finish without adding a branch. It can answer from existing evidence, reject an unsuitable approach, or identify the experiment that would settle uncertainty. The objective is a useful conclusion, not a longer source list.

## Study and follow your curiosity

Ask ordinary questions in the same chat: “What have we established?”, “Why did that fail?”, or “Explain this technique.” These answers use saved research without launching a web investigation. If the answer suggests starting research, its action card requires a decision.

Use **New chat** for another independent discussion, or open a message's menu and choose **Discuss in a side chat**. **Discuss** on a map topic also opens a scoped conversation. Side chats have their own histories and a **Back to parent chat** link. They do not inherit the entire parent transcript or run a campaign merely because a quoted message mentions research.

When a side discussion yields an explanation worth keeping in the parent conversation, choose **Send answer to parent** on that answer. Atlas saves a labelled copy with references and sharing provenance. Sharing does not verify the answer, add it as a finding, approve a direction, or restart research. Both chats must still allow the evidence the answer used.

Conversation details let you rename the chat and choose its knowledge scope. Copy an individual message, copy the whole conversation, or export Markdown or JSON from its menu. **Follow existing research** links another compatible conversation to the same objective and saved results without starting a duplicate.

## Bring a long document into a discussion

Use the paperclip to attach Markdown, text, or JSON: up to four files per message, each up to 1 MiB of UTF-8 text. The complete originals stay with the saved message, and Atlas can retrieve selected passages as needed. They do not automatically become workspace evidence or map branches.

If a paste exceeds 100,000 characters, it remains intact in the composer. Choose **Keep full text as an attachment**, then write a shorter question. Import a document when it should become part of the durable research that other chats and investigations can reuse.

Context is allocated automatically. **Context used** in an answer's message menu explains selected evidence, history, attachments, memory, and omitted material. Global context settings are under **Settings → Usage & limits**. Unsent drafts survive switching views in the current browser session; sent originals are persisted. A page reload can discard an unsent draft.

## Keep an overview as research grows

Open a topic in **Map → Summary & evidence** to read its current conclusions, alternatives, rejected approaches, open questions, and supporting evidence. Atlas maintains these briefs automatically as evidence changes. Chats can use a fresh brief for orientation and retrieve originals when they need more detail. A summary's coverage display explains when its synthesis is partial.

Conversation memory is maintained automatically when older history puts pressure on context. Atlas can summarize one older batch before answering, while retaining recent exchanges and the complete original transcript. An answer can still retrieve relevant original turns.

Both behaviors are enabled by default for every workspace, including restored ones. Control them in **Settings → Memory & knowledge**. Global summary allowance, context fallback, and advanced ceilings are under **Usage & limits**. A large imported tree may take several maintenance cycles to summarize. A failed automatic attempt is not repeatedly replayed against unchanged input; missing summaries do not prevent ordinary chat from using the original evidence. See [adaptive context and summaries](adaptive-context.md).

## Decide what to approve

Approve new areas and meaningful changes of direction. The proposal should explain the concept, the uncertainty it reduces, and how the result serves your objective. A paper, benchmark, or individual finding usually belongs under a concept instead of becoming a separate field.

- **Approve:** authorize routine work within the stated area and remaining global research allowance.
- **Save for later:** preserve the direction without starting it.
- **Reject:** record that you do not want to pursue that direction.
- **Discuss:** ask for an explanation without authorizing work.

Approvals establish scope. Optional owner ceilings limit calls, tasks, or active time and are configured once in Settings. New installations leave these ceilings disabled. Independent no-progress detection stops repeated work without new evidence or a meaningful decision. A campaign also stops when the question is answered or an experiment is needed.

## Pause, experiment, and continue

Send `/pause` or choose **Pause** to stop further research calls while retaining completed evidence. Ordinary questions, opening another chat, and browsing the map do not pause background work.

When Atlas produces a prototype brief, run the smallest useful experiment in your coding environment and record actual observations and measurements. The brief's success/failure criteria are a proposal to test, not proof that an approach works.

A supported local MCP coding client can search saved knowledge, request an objective, read its result, and submit an experiment report. Acceptance saves that report as agent-supplied, unverified evidence. Atlas does not run code, fetch artifacts, certify the result, or implicitly continue research when the report arrives.

To let a trusted coding agent manage the whole cycle, open **Settings → Connections → Edit permissions** and enable **Full Atlas control**. The existing token continues working. The agent can then approve research areas, accept its own measurements, and explicitly resume the same campaign through the action catalog. It can repeat research and prototypes toward the objective without requiring you to accept each step. This permission applies across every workspace and private chat; scoped connections continue to require your decisions.

After saving the results, send `/resume` or choose **Resume**. Atlas reassesses the same objective with the new evidence and current global settings. Completed work and spent counters are preserved. If the emergency ceiling has been reached, increase it in Settings and explicitly resume; saving settings alone does not restart work. See [local coding-agent connections](local-agent-tools.md) for setup and the complete tool contract.

## What usage and coverage mean

New objectives follow global preferences, with optional ceilings disabled on new installations. Existing configured ceilings are retained during migration. No-progress detection defaults to three rounds. Summary maintenance has a separate shared limit of 100 calls per UTC day. Usage is broken down by purpose; research-enabled calls are a subset of total model calls, and external experiments are separate. A research-enabled attempt can contain multiple provider searches. Reported token/search usage is shown when available; unknown usage is not treated as zero. When a finite model ceiling is enabled, Atlas preserves a final synthesis opportunity.

Each research brief also identifies the evidence it included, evaluated, applied, or omitted and whether newly completed investigations contributed to it. Accepting a report does not prove that it informed a decision. Open the report receipt to see its actual handoff state and assessment.

Context estimates use UTF-8 bytes divided by three, not a provider tokenizer. When a model's capacity is configured, automatic context uses it with output space reserved; otherwise the input fallback is 65,536 estimated tokens. That fallback is an application allowance, not proof of a provider's capacity. The full request is checked before sending, and a question that does not fit is rejected with an explanation instead of being shortened silently.

Coverage notices mean some saved material was omitted. Atlas can inspect relevant concepts and original sources inside the selected scope; interpreting retrieved records can use additional bounded model calls. Omission from the initial context is not evidence that a topic has never been researched.

Demo makes no live model or web requests and uses labelled illustrative data. Live research and automatic maintenance use the selected provider. Atlas never switches between subscription usage and API billing automatically.
