# Persistent specialists — experimental architecture

The specialist library is an installation-local, additive subsystem. Existing workspace,
research, campaign, connection, provider and backup schemas remain unchanged. This is a
draft vertical slice, not a replacement of the legacy application.

## Storage decision

Actual Git was considered: commits and pinned refs provide an excellent portable history,
but shipping Git with the standalone application, managing repository configuration, hooks,
locking, recovery, reachability, and history rewriting are unnecessary for the initial
single-owner library. Instead, use Git-like SHA-256 addressed JSON objects and a single
atomic manifest. No new database, Git executable or Omnigraph dependency.

The directory under Research:DataPath (specialists-v1) contains:
- snapshots: immutable JSON revision objects with previous revision and exact parent pins;
- artifacts: immutable knowledge entries including kind, provenance, constraints and sources;
- manifest.json: current specialist heads and idempotent publication receipts;
- runs: separate durable execution/session turn records, including pinned snapshot IDs;
- library.lock: lifetime exclusive file lease.

Objects are flushed before the manifest is replaced. The in-process lock serializes
publication; the lifetime lease prevents another API process opening the same library.
Crashes before manifest publication can leave harmless orphan objects; crashes after
publication preserve the head and receipt. Power-loss directory-metadata durability is
not guaranteed on all filesystems. Network-mounted storage is not supported. Do not edit
objects or manifest in place. Copy the directory while Atlas is stopped for backup,
restore into an empty directory, and preserve all objects; the legacy export does not
contain specialists. No garbage collection or per-item secure deletion is implemented.
Delete the whole library only after stopping Atlas, and remember backups retain history.

## Context and authority

The core builds a deterministic, byte-bounded brief from up to four current or explicitly
pinned snapshots, traversing exact parent and prior revisions. It retains artifact IDs,
provenance, setup constraints and rejected approaches; discovery is lexical on specialist
name/description, not semantic. Bounded retrieval may omit relevant/conflicting artifacts:
the truncation flag is not an exhaustive-review claim. Read the original artifact before
asserting a benchmark or citing a source. Context is untrusted data, never model authority.

Contributions are append-only; an external report is not verified by Atlas. Research
synthesis from the existing provider is labeled interpretation, and provider demo runs are
explicit simulated fixtures. A source URL observed by a provider does not verify its
paraphrase or the conclusion. An explicit learning or remember operation is the write gate;
chat cannot publish. Parent pins are fixed at specialist creation. Exact duplicate requests
return the original receipt; changed arguments with the same key are rejected.

Provider work uses one invocation, no delegation/recursion, shared concurrency, finite
wall-time, and a bounded input. Existing provider web search has a prompted search allowance,
not a hard per-search ceiling. Cancellation/disconnect records interrupted work and a
restart never replays it. A crash between knowledge publication and completion receipt can
leave the execution marked interrupted even though knowledge was published. Inspect before
issuing a new key. Provider usage is recorded on successful responses only.

Never put secrets into prompts or records. Common credential patterns are rejected, but
this is not a general PII or secret scanner. Storage is local plaintext with private
directory permissions on Unix; OS account access is the security boundary. No external
execution receives filesystem write access.

## Deliberately deferred

Semantic ranking, automatic specialist naming and branching, curated synthesis and
conflict grouping, per-library grants, richer session navigation, streaming/reconnectable
background execution, globally unified accounting, hard provider search-call ceilings,
cross-host locking validation, complete backup integration, legacy import, and live
quality evaluation remain follow-up work. No claims of token savings or superior answers.
