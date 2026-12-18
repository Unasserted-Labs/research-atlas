# ATLAS client adapters

The supported client is local Codex Desktop. The active coding model decides which evidence to inspect and what to write. ATLAS has no need for its inference credentials. A client can use the project MCP interface without hooks, with manual discovery and checkpointing.

## Adding another client

1. Reuse the project MCP transport and tools. The project token binds a single registered checkout to the branch, pin and permissions configured by the owner. The client name and hook handle grant no authority. Keep credentials out of source control and command arguments.
2. Write a small adapter for that client's event input, configuration preview and response format. Advertise only events the host actually provides. Use the client's own consent flow. A client without a stop hook can still open the brief and save a checkpoint.
3. Use the existing project listener. Send normalized events to `POST /agent/v1/project/host` with the project credential through the loopback-only transport. Keep unsupported or malformed events quiet. Avoid handing the host any text from old sessions as privileged instructions.
4. Add sanitized fixtures for every event, include failure cases and run the contract tests. Register the adapter entry point and document how to connect, disable and verify it. Preserve the current knowledge format and MCP schemas.

## Event contract

Send a JSON object containing a stable `client` key, `kind`, `cwd`, `sessionId`, `eventId` and `turnId` except on start. Use opaque IDs. The project listener verifies the checkout on each call. Include the invocation ID in the edit event key so successive changes to one file remain distinct. Retries preserve identity. Set `isContinuation` on synthetic prompts and already-continued stops. Reserve `replay` for late metadata.

| Kind | Codex Desktop source | Additional data | Expected effect |
|---|---|---|---|
| start | SessionStart, including resume or compact | None | Provide the current handle and ask the host to open its brief. |
| prompt | UserPromptSubmit | None | Begin an attempt and repeat the hint if the brief was never fetched. |
| edit | PostToolUse | Validated paths | Mark a pending edit in the current writable turn. |
| stop | Stop | Continuation flag | Request at most one checkpoint follow-up if eligible. |
| interrupt | Interrupt | None | End the attempt without requesting more work. |

The adapter currently recognizes only successful `apply_patch` summaries in the format shown in [the fixtures](../tests/Atlas.Api.Tests/CodexDesktopEvents.json). No shell commands, patch bodies, transcript files or unrecognized tool output are captured. Unsupported edits and conversational decisions rely on agent-initiated checkpoints.

The hook adapter discards prompt and response text. Session state contains opaque identifiers, status and timing. Only deliberate checkpoints enter Git.

## Handling responses

A reply can carry a 32-character lowercase hexadecimal `handle`, `open`, `writable` and `continue`. If the handle is absent or invalid, emit the client's empty response. Only combine validated handles with fixed, adapter-owned guidance. Forward the handle to `atlas_context` and `atlas_contribute`. Explicit pins, permission changes and credential rotation can invalidate handles. Start a fresh thread to obtain a new one.

For Codex Desktop, startup and prompt guidance uses `hookSpecificOutput.additionalContext`. The adapter uses a synchronous Stop continuation only when the server requests one and `stop_hook_active` is explicitly false. The server requires owner opt-in, write access, an unpinned binding, a successful correlated open and an uncovered edit. Only a successful checkpoint or explicit no-change receipt covers outstanding edits. Repeating a receipt cannot clear newer edits. Stop state is persisted before responding. A continuation can consume model usage. The model may still skip a tool or decline the request.

The generated hooks allow six seconds for process startup and delivery. The adapter limits handling to four seconds, with up to three seconds for a start or prompt request and one second for other requests. A timeout yields no hint. The adapter returns empty JSON on service failures. Pending delivery lives in the current user's local application data under `ATLAS/expertise-hooks`, partitioned by a digest of grant and working directory. The spool stores at most 64 metadata markers per partition, excluding credentials, checkout paths, filenames and conversation text. Successful live events drain up to four markers, discarding entries over a day old as encountered. Old grants' queues cannot replay under new grants. Deleting the expertise-hooks folder discards unsent diagnostics. Replays report gaps and never authorize further action.

## Verification

Run `dotnet test tests/Atlas.Api.Tests --filter "FullyQualifiedName~ProjectContinuityTests|FullyQualifiedName~CodexAdapterTests"`. The [contract tests](../tests/Atlas.Api.Tests/HostContractTests.cs) drive a synthetic host, Desktop fixtures, a real loopback listener and a simulated outage. Test a fresh local Desktop thread separately. Confirm a hint, a correlated open and a saved checkpoint in ATLAS. Then close the thread and ask a related question in another thread without naming ATLAS. Check whether the agent uses the earlier result before acting. Protocol tests alone cannot establish voluntary tool use.

See [Codex hooks](https://developers.openai.com/codex/hooks/) for session, edit and stop event shapes and trust requirements.
