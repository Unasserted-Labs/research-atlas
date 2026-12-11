# Long conversations, progress, and recovery

Atlas saves a response attempt on the server as soon as a question is accepted. The browser observes that attempt. Leaving the chat, switching workspaces, reloading the page, or losing the browser connection does not cancel it. Reopening the conversation loads the saved messages and reconnects to its current response.

An ordinary exploratory question remains a conversation. It does not need an MCP client, a research campaign, or an approval step. Conversation web lookups follow the existing global **Allow web lookups in conversations** setting. Explicit research commands and saved investigation actions retain their existing approval rules.

## What appears in the chat

The response shows its elapsed time and activity actually reported by the application or provider, such as waiting for a model, reading saved knowledge, performing a web lookup, or writing an answer. Atlas does not invent progress percentages or expose private reasoning. A long period without a new activity update produces a waiting notice; silence alone does not terminate the response.

Readable answer text can appear before the provider finishes. This text is labelled **Draft**. Source references, discovery suggestions, and other structured results are accepted only after the final response passes validation. A draft that ends in a failure stays available under the attempt's details as incomplete and unverified; it is not presented as a completed answer or saved evidence.

The controls are explicit:

- **Stop response** cancels the current attempt and keeps its saved question, history, and available draft. A response already committed before Stop reaches the server remains completed.
- **Retry response** starts another attempt for the same saved question. It does not add a duplicate user message. Earlier failures and reported usage remain in the attempt history.
- **Regenerate response**, in a completed answer's message menu, requests another answer to its original question. Earlier completed answers remain in the conversation.
- **Response details** shows attempt status, timestamps, any safe failure details, reported token usage, and provider response reference when available. Missing provider usage remains unknown.

One conversation has at most one queued or running response. Other conversations can run concurrently within the installation's configured execution limit. A retry requires the original question's conversation scope and mode; change them back or send a new question if the current scope differs. Research action receipts use their own controls and cannot be regenerated as though they were ordinary model answers.

## Duration and application lifetime

There is no default wall-clock deadline for a response. The bundled `Research:TimeoutSeconds = 180` setting has been removed. An existing explicit positive value still applies as an owner-selected response ceiling; remove it or set it to `0` for no response deadline. For environment-variable configuration, the equivalent key is `Research__TimeoutSeconds`. Restart the API after changing this startup configuration.

This setting is separate from campaign budgets. Existing enabled campaign duration, model-call, research-call, task, and root-call limits remain enforced. Authentication and connection timeouts, provider failures, provider quotas, context limits, and explicit Stop still have their own meanings. Removing the default response deadline does not remove those controls or make a provider unlimited.

**The Atlas application must remain running.** Closing a browser tab is safe; closing the API process or standalone executable stops local execution. On application startup, previously queued or running conversation attempts become **Interrupted**. Their questions, partial output, and accounting remain saved, but Atlas does not automatically replay a potentially paid model request. Choose Retry after the application is available again. This is recovery of saved local state, not a claim that an interrupted provider stream can resume where it stopped.

## Storage and upgrades

The additive database upgrade creates the conversation execution records and indexes for existing SQLite and PostgreSQL installations. It preserves existing conversations and messages. Old pending messages are marked failed on startup rather than silently sent to a model. Retrying a historical question records its earlier completed or interrupted attempt before starting the new one.

Workspace backup **format 11** includes conversation attempts, partial drafts, failure information, invocation accounting, and their message references. Restore accepts formats **1 through 11**. It remaps execution and conversation references with the rest of the workspace and turns restored active conversation attempts into interrupted historical records. Importing a backup never starts them. Provider credentials and installation-wide preferences remain outside workspace backups.

## API contract

The routes use the existing workspace selection and local access rules. Supply `X-Atlas-Workspace` where required. The header selects the workspace; it is not a public-hosting authorization credential.

| Route | Result |
| --- | --- |
| `POST /api/conversations/{id}/executions` | Accept a question and return HTTP 202 with `{execution, user, assistant?}`. |
| `GET /api/conversations/{id}/executions` | Read the latest 100 execution records, newest first. |
| `GET /api/conversations/{id}/executions/{executionId}` | Read `{execution, user, assistant?}` for one attempt. |
| `GET /api/conversations/{id}/executions/{executionId}/events` | Observe SSE `snapshot` events containing that same envelope. |
| `POST /api/conversations/{id}/executions/{executionId}/stop` | Stop an active attempt and return the execution's actual status. |
| `POST /api/conversations/{id}/messages/{userMessageId}/retry` | Accept `{requestId}` and return a new attempt for the original question, or the existing receipt for an exact repeated request ID. |

A start request contains `content`, `requestId`, and optional `includeRelated`, `contextProfile`, `attachments`, and `unified`. The first-party chat sends `unified: true`, preserving its existing explicit research-command handling. A clear research command can return an already-completed execution containing its immediate action receipt.

Execution records contain their conversation and user-message identities; optional assistant-message identity; attempt number; status; timestamps; observed activity; provisional `partialContent`; safe failure details; and available provider identity and usage. Status is one of `queued`, `running`, `completed`, `failed`, `stopped`, `interrupted`, or `expired`. `expired` identifies an explicitly configured owner duration limit.

SSE sends a full snapshot immediately and when its saved version changes, with connection heartbeats while waiting. Reconnect to receive the current snapshot; clients do not need to concatenate previously delivered draft deltas or replay old events. A disconnected observation request never initiates a model retry. Use authenticated fetch streaming when workspace headers are needed, or poll the snapshot endpoint.

Request IDs provide idempotency within a conversation. Repeating an accepted start with the same payload and ID returns its original receipt; changing the payload under that ID is a conflict. A new intentional retry gets a new request ID. Repeating that retry ID returns the same attempt. A different request cannot start while the conversation already has an active response.

The existing blocking `POST /api/conversations/{id}/messages` and legacy node-message paths remain compatible. They wait for the same server-owned execution and return the final answer or its failure. Disconnecting a compatibility client ends its wait; it does not cancel the saved attempt. Existing MCP callers continue to use the shared application services.

## Verification and remaining live check

Controlled backend and browser tests cover execution ownership, cancellation, idempotency, reconnection, partial output, final validation, recovery, and backup behavior. Synthetic provider responses demonstrate software behavior; they do not establish live research quality or model latency. Local frontend builds and type checking do not substitute for the browser CI gate.

The incident's live-provider smoke test remains a separate check on the installation connected to the user's account. That provider session is not accessible from the implementation environment, so no successful live call is claimed here. Run the following question in a new empty workspace using the same provider and model:

> What approaches exist for simulating destructible solid matter in a real-time 3D game, where structures maintain their integrity under normal conditions but can progressively fracture into smaller pieces under sufficient force?
>
> I'm particularly interested in structural integrity, bond failure, hierarchical fracture, force propagation, and computational performance. Physical believability is more important than physical accuracy.
>
> Explore the different algorithms and techniques without assuming a particular implementation or physics engine.

Confirm that a response can continue beyond three minutes, that any reported activity and draft are visible, and that reloading or leaving and reopening the chat reattaches to the same attempt. Review the finished answer and its source references, then ask a conversational follow-up. Separately stop an active response, retry its saved question once, and confirm there is still only one user message for that question. A failed live attempt should leave its failure details and available draft available after reload.
