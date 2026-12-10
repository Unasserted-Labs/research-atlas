# Finding and reusing saved knowledge

Atlas reviews the selected knowledge before it proposes research. The same retrieval path is used by conversations, campaign planning, individual investigations, and local-agent search. It is deterministic and does not make a model call of its own.

Fresh research summaries provide orientation before retrieving supporting originals. Atlas maintains them automatically across active workspaces by default. Control maintenance and adaptive context in global **Settings → Memory & knowledge**; no topic requires its own opt-in. Reading a summary or searching saved knowledge never schedules model work by itself. See [automatic summaries and context](adaptive-context.md) for freshness, global allowances, and restore behavior.

## Query-aware context

A question ranks topic titles, questions, summaries, typed findings, and source excerpts inside the selected scope. Rare matching terms carry more weight than common terms. Decisions, recorded experiments, rejected approaches, and contradictions break ties so consequential evidence is less likely to be hidden by newer generic notes. Relevance is never a confidence or truth score.

Multiple conversation scopes are combined before ranking and budgeting. Overlapping descendants, evidence, and citations appear once. The context includes compact topic metadata, selected findings with their available citation records, derived topic summaries, and outstanding proposals. Sources are only permitted as model citations when their records were actually included. Imported, agent-supplied, and uncited claims retain their provenance; the model must not interpret human acceptance as verification.

The character allowance is shared across the complete context. Coverage and shortening notices explain that omitted material may already exist; omission is not evidence of a research gap. A summary is guidance over saved records, not an additional independently verified finding. Search and topic inspection can reveal the underlying evidence without spending model allowance.

This first implementation uses lexical matching, not embeddings. It handles exact terminology well, but synonyms and distant conceptual relationships may require another query or a broader scope. Related branches are opt-in; explicit evidence links share individual evidence and their citations without exposing the rest of the source branch. Other workspaces remain inaccessible.

## Reusing an investigation

Before a paid task reservation, Atlas looks for an identical authorized investigation performed within the previous 24 hours. Automatic reuse requires the same:

- Selected topic, exact question (normalized case and whitespace), objective, provider, and model.
- Workspace instructions and the approved area's question, expected outcome, and boundaries.
- Relevant topic metadata and saved evidence revisions, including explicit evidence links.
- Original output records, unchanged since the investigation completed.

An identical investigation already running is shared instead of launching a second call. Once the first result is saved, the waiting campaign references its original findings and sources. It still runs its own lead review to assess those results against the objective. A reuse receipt records zero additional task calls; it does not pretend that the lead's reassessment was free.

A changed result, changed requirement, different objective, archived evidence, missing citation, or expired execution prevents automatic reuse. Atlas can still read that evidence and reason about its relevance. Similar phrasing alone never authorizes reuse or expands an approved scope. A reused task is not another canonical execution, so reuse does not form chains of copied summaries.

The execution fingerprints are disposable cache metadata. They are cleared when restoring a backup because restored IDs and execution ownership differ. Findings, sources, task summaries, and reuse receipts remain preserved. No evidence is deleted to create a cache hit.

## API

- `GET /api/knowledge/search?query=...&nodeId=...&limit=12` searches saved knowledge within an owner-selected workspace. `nodeId` defaults to its root. Results include type, node, provenance references, relevance reason, and truncation.
- `GET /api/knowledge/topics/{id}?question=...` returns the saved topic and bounded evidence context. The optional question ranks evidence for a particular investigation.

The focused local-agent equivalents enforce the grant's current subtree and response-size allowance. Full-control delegates can inspect another workspace through the action catalog. Neither inspection endpoint starts research.
