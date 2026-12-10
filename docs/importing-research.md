# Import and continue a research handoff

Atlas can consume an ordinary Markdown file or pasted text from research you did elsewhere. There is no required template, front matter, or JSON schema. Choose the workspace first. Importing at its root allows organization across that workspace; importing at a topic confines associations to that topic and its descendants. Other workspaces are never candidates for attachment or analysis context.

## Workflow

1. Ask ChatGPT to export the research available in the conversation to a `.md` file. The [optional export prompt](chatgpt-research-export-prompt.md) helps preserve decisions, failures, sources, and unfinished work.
2. Select the intended scope in Atlas and choose **Import research**. Upload a Markdown/text file or paste its contents.
3. Optionally enter import instructions, then start analysis. For example: “Group by underlying concepts, retain failed approaches, and distinguish explicit questions from inferred suggestions.” Atlas saves those instructions separately from the original before analysis and shows progress. You can navigate away and return through **Imports**.
4. Review the proposed conceptual hierarchy, categories, existing-topic associations, extracted notes, source lines, and continuation brief. Rename or categorize proposed concepts, exclude branches, or attach accepted material to an existing topic in the selected scope.
5. Apply selected branches. Atlas saves evidence and continuation context. Explicit source questions and inferred research gaps appear as labelled pending proposals in the ordinary approval inbox.
6. Select an imported branch and ask what is known, what was rejected, or what remains unresolved. Approve a follow-up when you want Atlas to conduct new research.

Analysis organizes the supplied material. Applying an import does not launch web research. The original source remains available from import history and evidence links.

## Concepts first; evidence stays attached

Live analysis aims for domains → problems → method families/methods → investigations where those distinctions are useful. This is an optional conceptual hierarchy, not a required template or fixed number of levels. Imported node categories are `domain`, `problem`, `methodFamily`, `method`, and `investigation`; the existing generic `topic` category remains available elsewhere in Atlas.

A heading such as “Experiment 3,” “Benchmark,” “Paper,” or “Rejected approach” is usually evidence belonging to a concept, rather than a reason to create another organizational parent. Atlas preserves those passages as typed notes with original line references. Chronology and known dates remain part of the notes; they do not have to become the tree's organizing principle.

The review lets you correct categories and grouping before application. Existing-topic attachment preserves its established title, question, category, summary, and conversations. A separate **Organize** preview can later propose parent/category changes to accepted topics without copying their evidence; see [workspaces and organization](workspaces-and-organization.md).

## Explicit questions and inferred gaps

A **source** follow-up is explicitly present in the imported document. An **inferred** follow-up is a new analyst suggestion derived from gaps, unresolved comparisons, contradictions, or untested assumptions in that material. Inferred proposals carry a reason and source-line references supporting their premises. They are not presented as completed findings, accepted decisions, or questions the source explicitly asked.

Live analysis can consider bounded existing-scope context when suggesting useful gaps. It receives a limited sample of prioritized notes, with a warning when that sample is incomplete. It must not claim to have exhaustively assessed every prior finding. Demo keeps conservative explicit follow-up markers and does not provide semantic gap analysis.

Both proposal origins wait for approval. Applying an import, saving a proposal for later, or returning one to review starts no research job. Existing depth, node, and request limits still apply when the user eventually approves it.

## What Atlas preserves

The immutable Markdown document, its content hash, the target scope, analysis provider/model, draft plan, and application result are stored together. Extracted notes retain line ranges back into the original file. The note kinds distinguish findings, hypotheses, explicit decisions, rejected approaches, open questions, contradictions, next steps, experiments, benchmarks, papers, and a continuation brief.

Imported material is **unverified research supplied by the user**. A URL present in a ChatGPT export is a source pointer, not proof that Atlas retrieved it or verified its claims. The importer checks that returned URL references actually appear in the cited source lines. It does not independently fact-check those pages during analysis. New web research uses the separate approval workflow and its normal provider evidence validation.

When an import is attached to an existing topic, the existing summary, evidence, and conversation are retained. Imported continuation notes are appended. Conflicting notes remain visible; a repeated phrase or later paragraph does not automatically supersede an earlier decision.

Several proposed branches can attach to the same existing topic, combining their accepted notes without moving it. If accepted concepts share the same extracted evidence, Atlas can associate the original finding/source through an evidence link instead of duplicating it. The original ID, owner, and line provenance remain available. A new branch can also be nested beneath an existing topic selected during review, provided the result stays inside the selected scope and workspace limits.

Applying the same import again is idempotent. Uploading the same content with the same normalized import instructions to the same scope returns the existing import, even under a different file name. Different instructions or a different target scope form a distinct import identity, because the requested organization may differ. Similar but changed files still require review: semantic identity and agreement between research claims cannot be guaranteed by a file hash.

## Separate import instructions

Optional import instructions are limited to 8,000 characters and are never inserted into the original document. The original text and its SHA-256 hash remain immutable. The import separately records its normalized instructions, instruction hash, version, and attempt history. Workspace preferences and import preferences are distinct fields in model input; source text remains untrusted material to organize.

Failed or cancelled imports can be retried with revised instructions. Omit the retry instruction field to preserve the prior preferences; use an empty string to clear them. A change increments the instruction version. Each explicit retry records the selected version and attempt, and may consume more provider allowance. To revise a ready draft, cancel it first, then retry; an applied import cannot be rewritten through retry. If another import already has that target, source hash, and instruction hash, Atlas returns a conflict so the existing analysis can be reviewed instead.

`POST /api/imports` accepts `{targetNodeId,fileName,markdown,instructions?}`. `POST /api/imports/{id}/retry` accepts optional `{instructions?}`. Import detail includes `instructions`, `instructionsVersion`, and `instructionsHistory` entries containing the version, attempt, text, hash, and recorded date.

Demo saves and displays these preferences but cannot interpret arbitrary semantic instructions. Its plan includes that limitation when instructions were supplied. A live provider receives them separately for both extraction and reconciliation, within the import's no-search and evidence-preservation constraints.

## Live analysis and Demo mode

With a connected ChatGPT or API provider, Microsoft Agent Framework organizes the source semantically using structured responses. Large documents are processed in bounded, numbered-line chunks. Later steps see the known topic structure, and a reconciliation pass can organize the resulting branches without regenerating their evidence. The application validates topology, source ranges, source URLs, and limits before accepting the plan.

Demo mode uses local Markdown structure, recognizable concept/title patterns, and conservative evidence markers. It retains actual uploaded text, handles headingless notes, and labels its limits. It does not provide an AI assessment of an arbitrary research dump. Select a live provider for semantic grouping, association, interpretation of ambiguous notes, and inferred gaps. A live provider still requires human review; grouping is a model proposal, not a validated taxonomy.

Analysis uses the selected provider and the existing model-request budget. Calls are reserved before execution. Failure, interruption, or cancellation preserves the original file and does not apply a partial research tree. Retry is an explicit action; it can use additional provider allowance. Provider changes are blocked while queued/running analysis or other model work is active across any workspace. Changing the viewed workspace does not change the provider, target, or instructions of a saved import.

Retry restarts analysis; intermediate extracted chunks are not saved as checkpoints. The overall analysis timeout is `Imports:TimeoutSeconds` (default 1,800 seconds, configurable from 60 to 7,200). Each live step also uses `Research:TimeoutSeconds` (default 180 seconds).

## Bounds

- The source limit is **1 MiB of UTF-8 text**. `.md`, `.markdown`, and `.txt` files are supported by the UI, as is pasted text.
- Individual lines are limited to 16,000 characters. Analysis accepts at most 96 chunks of up to 18,000 characters including line labels, plus one reconciliation request. Accumulated prompts are limited to 300,000 characters. Documents exceeding these bounds fail explicitly instead of treating an incomplete prefix as the whole file.
- A draft can contain up to 120 topics, 2,500 notes, and 200 follow-ups. Applying it must also fit the existing workspace limits.
- Workspace depth, node, and model-request limits still apply. Archived topics count toward capacity. Moving a topic later preserves its original budget group.
- Chat context remains bounded. The context builder prioritizes continuation notes and decisions, but a large workspace can exceed its context window. Narrow the selected branch when discussing detailed evidence.
- Binary documents, PDFs, directory archives, repository crawling, and automatic URL retrieval are not part of this import path.

The original document is preserved even when selected notes or branches are excluded from the accepted tree. Excluded content does not become evidence in the selected branch's chat simply because it exists in the import inbox.

For a partial application, Atlas omits generated summaries and questions from accepted context because they may describe skipped branches. New topics receive a neutral continuation question. It also omits notes and follow-ups whose cited lines overlap excluded material, and records warnings explaining these omissions. The review still displays the complete original analysis, explicitly labelled as such. You can inspect the source or import the skipped material separately later.

Open investigations remain pending even if the current tree is at its depth limit. Approving one still requires room under the normal depth/node limits; import does not bypass those limits or silently discard the proposed investigation.

## Storage and upgrade

The application upgrades a V0 database additively on startup: it adds import storage and provenance fields while retaining existing nodes, jobs, approvals, sources, and conversations. Both SQLite and PostgreSQL paths use the same application model. Keep the database and its ordinary backups when updating; no reset or re-import of existing research is required.

Format-3 workspace exports include original imports, their plans, separate instruction versions/history, and linked research objectives, alongside research, conversations, associations, and request/history records. Format-1, format-2, and format-3 backups can be validated and restored into a new workspace with consistently remapped IDs. Unfinished restored analyses require explicit retry and never resume automatically. Credentials remain excluded; see [backup and restore](backups.md).

Archiving a topic or workspace keeps import history, plans, complete original text, and line slices readable. All analysis/application/cancellation/retry mutations still require an active workspace and target. Restoring the branch is the way to continue working with it.

With Omnigraph configured, accepted imported evidence appears with its category, source origin, line ranges, and a link to its import document. Only applied imports enter this projection. Original Markdown remains in the application database, and the graph stores its immutable hash and source URL. Reapply the supplied graph configuration when upgrading an existing graph; see [Omnigraph setup](omnigraph.md).
