# Research accounting and evidence receipts

Atlas records why it reserved each campaign model invocation, its provider outcome, and any usage the provider actually reports. The inline **Usage & evidence** disclosure is the primary view; the same information is available through the campaign API, delegated actions, and workspace export.

## What the counters mean

Model calls include investigation, planning, synthesis, experiment evaluation, and model continuations used to inspect saved evidence. Research-enabled calls are a **subset** of model calls: a follow-up model request during an investigation can remain search-enabled without commissioning another investigator. Local database reads do not themselves count as another model invocation. Compilation, benchmarks, game replays, and experiments performed outside Atlas do not consume Atlas campaign calls.

The durable invocation journal stores purpose, operation identity, outcome, timestamps, and nullable provider-reported input tokens, output tokens, and observed searches. A reservation can survive a crash without proving that the remote provider received it. A completed invocation can still have unknown usage. Failed or cancelled responses can have observable usage; Atlas keeps it without applying a failed research output.

Lifetime purpose totals come from the journal, not the last 200 activity events. Recent rows are only a display window. Existing campaigns retain their original aggregate counters; calls predating this journal appear as **unknown legacy purpose**. Atlas does not reconstruct an exact historical breakdown or fabricate a dollar amount from incomplete provider data. Summary maintenance remains visible in global Settings as separate maintenance activity rather than being presented as another investigation.

## Receiving a report is not the same as using it

An external experiment has distinct states:

| State | Meaning |
| --- | --- |
| Received | Atlas saved the submission and its original campaign association. |
| Rejected | A reviewer declined the submission; it is not accepted research evidence. |
| Accepted | The report became an attributed, unverified experiment finding. |
| Evaluated | A saved review explicitly assessed the complete report that was supplied or retrieved. |
| Applied | A saved review explicitly used the report to inform its next decision. |

Acceptance does not independently validate measurements. Failed results and limitations remain part of the record. Each review identifies the accepted reports included, evaluated, applied, and omitted. Truncated reports cannot be labelled evaluated until all required original text has been supplied. Research cannot conclude while accepted reports still await an explicit assessment. A new accepted report arriving during an active review queues one further assessment; a large, unread report does not cause an endless automatic retry.

When research resumes, newly accepted reports receive priority in the review context. This removes the dependency on a generic semantic search happening to retrieve the most recent experiment.

## Execution policy

Global Settings controls optional ceilings for campaign model calls, research-enabled calls, tasks, active duration, and root-topic call reservations. New installations opt in. Upgrading an existing settings file preserves its previously configured ceilings. An explicit legacy server root-call limit is also respected. Existing campaign-specific limits remain visible as an explicit or legacy policy until the campaign deliberately resumes using global settings.

Changes apply before the next dispatch. Saving settings does not resume paused work, and lowering a ceiling never resets usage. A delegated full-control agent can resume work within the allowance and tighten a limit, but only the owner can raise or disable an existing global ceiling. The separate no-progress policy can pause repeated synthesis without new evidence or a changed decision even when call ceilings are disabled. New evidence permits a necessary assessment; new investigation is not forced merely because its ratio to synthesis is low.

## Persistence and validation

Workspace format 8 adds invocation, review, evidence-receipt, and execution-policy records. Older exports remain supported. Restore validates internal ownership and references, assigns new internal IDs consistently, preserves external request identities as opaque provenance, and interrupts unfinished operations rather than replaying them. Integration grants and credentials are never exported.

Controlled regression tests cover full-history accounting, partial usage, report provenance, late report arrival, complete-range inspection, no-progress detection across resume, owner policy enforcement, and export/restore. These tests establish orchestration behavior. They do not establish the quality of live research or verify an external experiment's claims.
