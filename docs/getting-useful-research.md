# Start, discuss, and resume useful research

Atlas separates three things: the knowledge you have saved, the conversations you use to understand it, and the research campaigns working toward an objective. A new chat does not mean a new research run. A map branch does not require its own chat.

## Resume a project from accumulated notes

1. Select the project's workspace. Use **Import research** to add your Markdown handoff if it is not already there. Optional import instructions can explain how to organize it and distinguish observations, experiments, rejected ideas, and unresolved questions. Review the proposed structure and apply it. Importing does not authorize new investigations.
2. Choose **New chat** and keep its knowledge scope on **All research** for a project-wide review. Narrow the scope when the question concerns only one branch. Browsing the map does not silently change this chat's scope.
3. Choose **Research** and paste the objective: the problem you want to solve, constraints, what a useful answer looks like, and any experimental methodology. You can ask Atlas to compare alternatives and avoid treating previous decisions as final.
4. Review the scope and limits in **Start research campaign**. The first step reviews saved knowledge. There is no need to pay for a separate Ask message merely to trigger that review.
5. Read the campaign's explanation of where the objective stands. Approve an area when its question, expected outcome, boundaries, and task allowance look useful. Use **Discuss this area in Ask mode** when you want an explanation before deciding.
6. Follow the campaign card in the originating chat or open **Research progress**. It shows approved areas, current work, new and reused evidence, what changed, and the next decision. One approval can cover several routine investigations in that area.

A useful campaign may finish without adding a branch. It can answer from existing evidence, conclude that an approach is insufficient, or identify a small experiment that would settle the remaining uncertainty. A long list of sources is not the goal.

## Study without starting more work

Start another chat in **Ask** mode. Ask for an explanation, compare saved alternatives, inspect a claim, or study a topic. Ask mode cannot create proposals or research jobs. Source references and approval references open their saved records.

A conversation can use a whole workspace, one branch and its descendants, or several explicit scopes. Use **Chat about this topic** to start a scoped discussion from the map. The conversation settings let you name the chat and choose its scope. Copy an individual message or export the whole chat as Markdown or JSON.

Use **Use existing research** to connect a new conversation to an existing campaign. This keeps its objective, approval history, results, and spent allowance. Linking a campaign or asking about it does not restart it. Messages in a campaign-linked chat explain the saved campaign; explicit campaign controls change its execution.

Switching from Research to Ask changes how that conversation behaves. It does not stop an already running campaign. Use **Pause campaign** or **Cancel campaign** to stop its work.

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

Knowledge context is bounded and query-ranked. Coverage notices mean some saved material may have been omitted. Search for an exact concept or narrow the scope to inspect its underlying evidence before assuming that it was never researched.

Demo mode exercises the workflow with illustrative data and makes no live model or web requests. Live research requires a configured provider. The app does not switch between subscription usage and API billing automatically.
