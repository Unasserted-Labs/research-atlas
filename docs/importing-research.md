# Import a Markdown research handoff

Atlas can consume an ordinary Markdown file or pasted text from research you did elsewhere. There is no required template, front matter, or JSON schema. Importing at the workspace root allows organization across the workspace; importing at a topic confines associations to that topic and its descendants.

## Workflow

1. Ask ChatGPT to export the research available in the conversation to a `.md` file. The [optional export prompt](chatgpt-research-export-prompt.md) helps preserve decisions, failures, sources, and unfinished work.
2. Select the intended scope in Atlas and choose **Import research**. Upload a Markdown/text file or paste its contents.
3. Start analysis. Atlas saves the original before analysis and shows progress. You can navigate away and return through **Imports**.
4. Review the proposed hierarchy, existing-topic associations, extracted notes, source lines, and the handoff describing where the work stopped. You can rename proposed topics, exclude branches, or attach a proposal to an existing topic in the selected scope.
5. Apply the selected branches. Atlas saves their evidence and continuation context. Suggested investigations appear as pending proposals in the ordinary approval inbox.
6. Select an imported branch and ask what is known, what was rejected, or what remains unresolved. Approve a follow-up when you want Atlas to conduct new research.

Analysis organizes the supplied material. Applying an import does not launch web research. The original source remains available from import history and evidence links.

## What Atlas preserves

The immutable Markdown document, its content hash, the target scope, analysis provider/model, draft plan, and application result are stored together. Extracted notes retain line ranges back into the original file. The note categories distinguish findings, hypotheses, explicit decisions, rejected approaches, open questions, contradictions, next steps, and a continuation brief.

Imported material is **unverified research supplied by the user**. A URL present in a ChatGPT export is a source pointer, not proof that Atlas retrieved it or verified its claims. The importer checks that returned URL references actually appear in the cited source lines. It does not independently fact-check those pages during analysis. New web research uses the separate approval workflow and its normal provider evidence validation.

When an import is attached to an existing topic, the existing summary, evidence, and conversation are retained. Imported continuation notes are appended. Conflicting notes remain visible; a repeated phrase or later paragraph does not automatically supersede an earlier decision.

Several proposed branches can attach to the same existing topic, combining their accepted notes without moving that topic. A new branch can also be nested beneath an existing topic selected during review, provided the result stays inside the selected scope and workspace limits.

Applying the same import again is idempotent. Uploading the same content to the same scope returns the existing import, even under a different file name. A different target scope is a distinct import, because the intended organization is different. Similar but changed files still require review: semantic identity and agreement between research claims cannot be guaranteed by a file hash.

## Live analysis and Demo mode

With a connected ChatGPT or API provider, Microsoft Agent Framework organizes the source semantically using structured responses. Large documents are processed in bounded, numbered-line chunks. Later steps see the known topic structure, and a reconciliation pass can organize the resulting branches without regenerating their evidence. The application validates topology, source ranges, source URLs, and limits before accepting the plan.

Demo mode uses local Markdown structure and conservative text heuristics. It retains actual uploaded text, handles headingless notes, and labels its limits. It does not provide an AI assessment of an arbitrary research dump. Select a live provider for semantic grouping, association, and interpretation of ambiguous notes.

Analysis uses the selected provider and the existing model-request budget. Calls are reserved before execution. Failure, interruption, or cancellation preserves the original file and does not apply a partial research tree. Retry is an explicit action; it can use additional provider allowance. Provider changes are blocked while queued/running analysis or other model work is active.

Retry restarts analysis; intermediate extracted chunks are not saved as checkpoints. The overall analysis timeout is `Imports:TimeoutSeconds` (default 1,800 seconds, configurable from 60 to 7,200). Each live step also uses `Research:TimeoutSeconds` (default 180 seconds).

## Bounds

- The source limit is **1 MiB of UTF-8 text**. `.md`, `.markdown`, and `.txt` files are supported by the UI, as is pasted text.
- Individual lines are limited to 16,000 characters. Analysis accepts at most 96 chunks of up to 18,000 characters including line labels, plus one reconciliation request. Accumulated prompts are limited to 300,000 characters. Documents exceeding these bounds fail explicitly instead of treating an incomplete prefix as the whole file.
- A draft can contain up to 120 topics, 2,500 notes, and 200 follow-ups. Applying it must also fit the existing workspace limits.
- The existing workspace depth, node, and model-request limits still apply.
- Chat context remains bounded. The context builder prioritizes continuation notes and decisions, but a large workspace can exceed its context window. Narrow the selected branch when discussing detailed evidence.
- Binary documents, PDFs, directory archives, repository crawling, and automatic URL retrieval are not part of this import path.

The original document is preserved even when selected notes or branches are excluded from the accepted tree. Excluded content does not become evidence in the selected branch's chat simply because it exists in the import inbox.

For a partial application, Atlas omits generated summaries and questions from accepted context because they may describe skipped branches. New topics receive a neutral continuation question. It also omits notes and follow-ups whose cited lines overlap excluded material, and records warnings explaining these omissions. The review still displays the complete original analysis, explicitly labelled as such. You can inspect the source or import the skipped material separately later.

Open investigations remain pending even if the current tree is at its depth limit. Approving one still requires room under the normal depth/node limits; import does not bypass those limits or silently discard the proposed investigation.

## Storage and upgrade

The application upgrades a V0 database additively on startup: it adds import storage and provenance fields while retaining existing nodes, jobs, approvals, sources, and conversations. Both SQLite and PostgreSQL paths use the same application model. Keep the database and its ordinary backups when updating; no reset or re-import of existing research is required.

The JSON workspace export includes original imports and their plans, alongside the existing research and conversations. Credentials remain outside that export. Export restoration is still not implemented.

With Omnigraph configured, accepted imported evidence appears with its category, source origin, line ranges, and a link to its import document. Only applied imports enter this projection. Original Markdown remains in the application database, and the graph stores its immutable hash and source URL. Reapply the supplied graph configuration when upgrading an existing graph; see [Omnigraph setup](omnigraph.md).
