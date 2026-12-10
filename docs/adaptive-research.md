# Research that follows evidence

The overall objective stays attached to the original conversation. A milestone describes the next question and its acceptance criteria within that objective. Changing a milestone does not replace the objective, increment its version, discard findings, or erase approved research areas.

For example, a research archive might first need to preserve citation identity after a restart, then preserve isolation during concurrent exports. Success on the first milestone does not answer the second. Atlas must explain whether the saved evidence transfers, a new external question needs investigation, or an experiment would settle the uncertainty more directly.

## The next useful action

Each assessment records one next action and its rationale:

| Action | Meaning |
| --- | --- |
| `reuse` | Saved evidence is sufficient for the present question. Explain why it transfers. |
| `investigate` | A specific unanswered question can change the decision. Queue routine work within approved areas, or request approval for a new area. |
| `experiment` | Reading alone cannot settle feasibility. Produce a reproducible specification with measurable success and failure criteria. |
| `implement` | Evidence supports a bounded implementation step. State its limits and the measurements still required. |
| `reconsider` | An approach failed or the criteria changed. Preserve the failure, alternatives, and discriminating next question. |
| `conclude` | The scoped objective is sufficiently answered, with supporting evidence and limitations. |
| `blocked` | Explain what prevents a useful next step. |

A synthesis does not perform a new web investigation. Review provenance identifies the completed investigation tasks included in its context and those performed since the preceding review. Missing historical instrumentation stays unknown. The interface shows this distinction with the brief, alongside evidence coverage and call-purpose accounting.

An active milestone may be assessed as active, completed, or blocked. Completing one milestone does not by itself establish the broader architecture. An explicit milestone change made during a running review causes that review's stale proposed action to be discarded and a fresh assessment to be queued. The consumed model call remains in accounting.

## Hypotheses, specifications, and results

Competing hypotheses have persistent IDs, a statement, limitations, and a revisable status: proposed, uncertain, supported, or contradicted. Changing a hypothesis to supported or contradicted requires explicit evidence assessment. These statuses describe Atlas's interpretation of reported evidence; they do not certify independent replication.

An experiment specification belongs to an existing research topic and can refer to a milestone and hypothesis. It contains:

- The question, smallest setup, and procedure.
- Measured variables and explicit success **and** failure criteria.
- Limitations and required reproducibility artifacts.
- The previous experiment and a concrete reason when this is an intentional repeat.

Specifications and results are records under their conceptual topics. They do not automatically become sibling topics on the research map.

The experiment report API accepts optional `experimentId` and `milestoneId` alongside the original `campaignId`. Atlas validates that the campaign, topic, milestone, and specification agree before saving anything. Exact retries preserve one receipt and one linked result. Reports without the new IDs remain supported, including the previous serialized idempotency identity.

Receiving a linked report does not complete the experiment. Acceptance marks the specification as reported; explicit assessment marks it evaluated. The receipt separately records whether its evidence actually informed a decision. The original observation, claimed outcome, revision, limitations, and artifact URLs remain available. Atlas does not fetch or run artifact pointers.

## Reviewing evidence in batches

Atlas prioritizes accepted reports that have not yet been assessed. When the complete reports do not fit one provider request, a productive assessment can queue another batch before staging work based on a partial view. Oversized or unread reports remain explicitly pending.

Later batches can reuse bounded snapshots of earlier assessments, including their original finding, review, evaluation time, limitations, and summary. The saved brief distinguishes this derived reuse from reading the original report in the current review. Only assessments actually supplied to the model can support a new decision or hypothesis; a historically evaluated receipt alone is insufficient. Original reports remain available for closer inspection, and neither acceptance nor model assessment establishes independent verification.

## Avoiding repeated work

The complete specification ledger checks a normalized combination of topic, question, setup, procedure, measurements, and success/failure criteria. An awaiting specification is reused. Repeating a reported specification requires its prior ID and a concrete explanation of the additional value, such as changed conditions or an independent replay.

This is deterministic exact-specification protection, not a guarantee of semantic duplicate detection. Rephrased investigations and old unlinked reports still require the researcher to inspect prior evidence. The independent no-progress policy in global Settings catches repeated assessment without new evidence or a meaningful decision. New saved evidence can reopen that assessment without replacing the objective; a bare Resume does not erase the no-progress history.

There is no forced quota of web investigations. Reusing evidence can be the right action. The point is to record that choice and make it inspectable.

## API and recovery

`POST /api/campaigns/{id}/milestones` accepts `expectedVersion`, `title`, `question`, and `successCriteria`. A full-control delegate can invoke the same operation through the `campaign.milestone` action. Owner-controlled execution ceilings still apply.

Workspace backup format 10 preserves milestones, hypotheses, specifications, linked results, decisions, and review lineage in addition to prior research data. Restore validates typed references and ownership, remaps IDs, and retains duplicate-specification protection after remapping. Older formats remain supported; unavailable historical provenance is not invented. Restoring an archive does not restart research or restore connection credentials.

## Validation limits

Controlled tests exercise milestone changes during an in-flight review, reuse versus new investigation, failed and repeated experiments, result correlation, evidence coverage, backup integrity, and the coding-agent handoff. These tests establish the software's behavior. Live research quality and whether it reduces total engineering effort require the separate evaluation protocol; scripted provider responses cannot establish those outcomes.
