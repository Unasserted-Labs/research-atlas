# Start, discuss, and resume useful research

Atlas separates three things: the knowledge you have saved, the conversations you use to understand it, and the research campaigns working toward an objective. A new chat does not mean a new research run. A map branch does not require its own chat.

## Resume a project from accumulated notes

1. Select the project's workspace. Use **Import research** to add your Markdown handoff if it is not already there. Optional import instructions can explain how to organize it and distinguish observations, experiments, rejected ideas, and unresolved questions. Review the proposed structure and apply it. Importing does not authorize new investigations.
2. Choose **New chat** and keep its knowledge scope on **All research** for a project-wide review. Narrow the scope when the question concerns only one branch. Browsing the map does not silently change this chat's scope.
3. Choose **Research** and paste the objective: the problem you want to solve, constraints, what a useful answer looks like, and any experimental methodology. Objectives accept up to 100,000 characters without silently cutting a paste. You can ask Atlas to compare alternatives and avoid treating previous decisions as final.
4. Review the scope and limits in **Start research campaign**. The first step reviews saved knowledge. There is no need to pay for a separate Ask message merely to trigger that review.
5. Read the campaign's explanation of where the objective stands. Approve an area when its question, expected outcome, boundaries, and task allowance look useful. Use **Discuss this area in Ask mode** when you want an explanation before deciding.
6. Follow the campaign card in the originating chat or open **Research progress**. It shows approved areas, current work, new and reused evidence, what changed, and the next decision. One approval can cover several routine investigations in that area.

A useful campaign may finish without adding a branch. It can answer from existing evidence, conclude that an approach is insufficient, or identify a small experiment that would settle the remaining uncertainty. A long list of sources is not the goal.

## Study without starting more work

Start another chat in **Ask** mode. Ask for an explanation, compare saved alternatives, inspect a claim, or study a topic. Ask mode cannot create proposals or research jobs. Source references and approval references open their saved records.

A conversation can use a whole workspace, one branch and its descendants, or several explicit scopes. Use **Chat about this topic** to start a scoped discussion from the map. The conversation settings let you name the chat and choose its scope. Copy an individual message or export the whole chat as Markdown or JSON.

Use **Use existing research** to connect a new conversation to an existing campaign. This keeps its objective, approval history, results, and spent allowance. Linking a campaign or asking about it does not restart it. Messages in a campaign-linked chat explain the saved campaign; explicit campaign controls change its execution.

Switching from Research to Ask changes how that conversation behaves. It does not stop an already running campaign. Use **Pause campaign** or **Cancel campaign** to stop its work.

## Bring a long document into a discussion

Use the paperclip in an Ask chat to attach Markdown, text, or JSON: up to four files per message, each up to 1 MiB of UTF-8 text. Ask what you want to understand or do with them. The complete originals stay with the saved message, and Atlas can retrieve selected passages as needed. They do not become research branches or verified evidence automatically.

If a paste exceeds the 100,000-character message limit, it remains intact in the composer. Choose **Keep full text as an attachment** and write a shorter question. Use **Import research** when the document should become part of the project's durable knowledge and be available to new research campaigns.

**Inspect context** shows the draft's estimated usage, selected history, document coverage, and omitted material. Start with Balanced; choose Extended when the complete question or objective needs more room. Increasing the allowance does not force Atlas to fill it. Unsent drafts survive switching views in the current browser session, but not a page reload; sent originals are persisted.

## Keep an overview without rereading the whole archive

Open a topic or workspace in **Knowledge** and choose **Update summary**. Read its conclusions, alternatives, rejected approaches, open questions, and linked evidence. The coverage display tells you when the synthesis is partial. A current summary guides chats; the agent can retrieve supporting originals when needed.

**Summary upkeep** can maintain these briefs automatically after research changes. It is off until enabled for that workspace. Its default limit is six calls per UTC day, adjustable to 1–50; manual refreshes and failed attempts share the allowance. A large imported tree can take several allowances to populate, so update a selected topic explicitly or increase the initial allowance deliberately. Upkeep does not start or resume research.

For a long conversation, open **Inspect context → Compact older messages**. This is a separate, explicit model call that summarizes older exchanges while keeping the newest three exchanges verbatim. The original transcript remains intact and can still be retrieved or exported. Subsequent compaction extends the previous memory rather than starting over. See [adaptive context and summaries](adaptive-context.md) for the complete workflow and limits.

## Decide what to approve

Approve the area and its bounded task allowance, not every search. The proposed area should explain which uncertainty it would reduce and how the result helps the objective. A paper, benchmark, or individual finding belongs under its relevant concept; it should not automatically become a new top-level field.

- **Approve area:** authorize routine investigation inside the stated boundaries and remaining limits.
- **Save for later:** preserve the idea without starting work.
- **Reject area:** record that you do not want to pursue that direction.
- **Discuss:** open an Ask conversation about the proposal without authorizing it.

A new field, changed direction, or larger allowance requires a new owner decision. Waiting ages reflect saved review timestamps, not when you happened to open the screen.

## When Atlas says an experiment is needed

Read the prototype brief and its success/failure criteria. A brief is a proposal to test, not evidence that the approach works. Implement the smallest experiment in your coding environment, collect actual observations and measurements, and save the outcome in Atlas.

A supported local MCP coding client can search saved knowledge, request a campaign, read its result, and submit an experiment report. The report includes the setup, procedure, expected and observed outcomes, limitations, artifact pointers, and code revision. Owner acceptance saves it as agent-supplied, unverified evidence. It does not run code, fetch artifacts, certify the result, or automatically resume a campaign.

After accepting the evidence, use **Resume campaign**. Atlas reassesses the same objective with the new evidence and remaining allowance, preserving previous results and completed tasks. Use **Redirect research** only when the objective itself changes; prior evidence and spending remain recorded, while old area approvals are superseded.

See [local coding-agent connections](local-agent-tools.md) for generated configuration and the complete tool contract.

## What the limits mean

Campaign limits bound model attempts, research-enabled attempts, task count, and active time. A research-enabled attempt can contain multiple upstream web searches. Reported token/search usage is shown when available; unknown usage is not treated as zero. Atlas reserves a final synthesis call instead of spending every available call on more searching.

Knowledge context is bounded and query-ranked. Balanced allows 32,768 estimated input tokens; Economy uses 16,384 and Extended uses 65,536. Maximum requires an explicitly configured model window. Estimates use UTF-8 bytes divided by three, not the provider's tokenizer, and the complete provider request is checked again before sending. A large draft can require a different profile or document processing even when it fits the storage limit.

Coverage notices mean some saved material may have been omitted. The agent can search for relevant concepts and inspect original findings or source ranges within the current scope. These reads do not start research; interpreting retrieved results can use up to two additional model requests within the remaining allowances. Do not assume a record was never researched just because it did not fit the initial prompt.

Demo mode exercises the workflow with illustrative data and makes no live model or web requests. Live research requires a configured provider. The app does not switch between subscription usage and API billing automatically.
