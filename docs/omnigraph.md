# Optional Omnigraph projection

Atlas runs without Omnigraph. The SQL database owns workspaces, research nodes, messages, jobs, and approval decisions. When configured, the background projection copies the saved knowledge from every workspace into a real Omnigraph graph. The UI remains available if that server is stopped or unavailable.

This adapter and the supplied configuration were verified with **Omnigraph 0.18.0**, storage format 20, and **HTTP contract 0.14**. Keep CLI and server versions aligned. Package versions and the HTTP contract are different identifiers.

## What is projected

| SQL record | Omnigraph node | Relationships |
| --- | --- | --- |
| Workspace | `Workspace` | `OwnsRoot` |
| Workspace root and research topic | `ResearchNode` | `Contains` |
| Source | `Source` | `HasSource`, `Supports` |
| Finding | `Finding` | `HasFinding` |
| Research suggestion and decision | `ResearchProposal` | `ProposedUnder`, `BecameTopic` |
| Chat message | `ConversationMessage` | `ConversationIn` |
| Applied Markdown import | `ImportDocument` | `ImportedInto`; evidence sources point back through `ImportedFrom` |
| Typed topic relationship | Existing `ResearchNode` pair | `Related`, retaining its relationship kind and notes |
| Shared evidence association | Existing `Finding` or `Source` | Additional `HasFinding` or `HasSource`, referencing the original record |

The root node also carries workspace instructions. Stable record and edge IDs let the adapter reconcile the complete state with a `merge` load without multiplying rows. It runs when data changes, checks again every 15 seconds, and supports an explicit sync request. Archived records remain projected. Hierarchy and evidence/relationship edges expose an `active` flag, so active queries can exclude archived scopes and removed associations without deleting the research.

The supplied queries are `child_topics`, `evidence_for_topic`, `imported_sources_for_topic`, `related_topics`, and `workspace_roots`. The first four filter active associations. Workspace roots include the workspace archive flag. Topic IDs are globally distinct; projection validates that parents, citations, proposal results, imports, and associations stay within their owning workspace.

Omnigraph revision branches are separate from the research hierarchy. Research children are connected by `Contains` edges on the `main` revision branch. Approving a topic remains an Atlas operation; editing the graph cannot approve or launch an Atlas job. SQL stays authoritative, and later projection overwrites projected fields with the saved SQL values.

## 1. Install and validate

Install matching `omnigraph` and `omnigraph-server` binaries using the [official installation instructions](https://www.omnigraph.dev/docs/getting-started/install) and verify their release checksums. The source bundle does not include those binaries.

From the repository root:

```bash
omnigraph version
omnigraph lint --schema infra/omnigraph/research.pg --query infra/omnigraph/queries.gq
omnigraph cluster validate --config infra/omnigraph
```

Expected validation: three read queries, no lint errors, and seven valid cluster resources. The default-deny notice for external Blob references is expected; this schema stores text and links, not external Blob cells.

The source files are:

- `infra/omnigraph/cluster.yaml`: graph, stored-query, and policy bindings.
- `infra/omnigraph/research.pg`: typed graph schema.
- `infra/omnigraph/queries.gq`: immediate child topics, source-backed evidence, and imported-source provenance queries.
- `infra/omnigraph/research.policy.yaml`: graph permissions.
- `infra/omnigraph/cluster.policy.yaml`: separate operator permissions.

## 2. Bootstrap a fresh local cluster

The following shell commands use a separate ignored data directory. The source configuration never selects or silently creates the storage destination; `--target` does.

```bash
atlas_graph_data="$(pwd)/data/omnigraph"
mkdir -p "$atlas_graph_data"
omnigraph cluster plan --target "$atlas_graph_data" --config infra/omnigraph --json
omnigraph cluster apply --target "$atlas_graph_data" --config infra/omnigraph --as atlas-operator --json
omnigraph cluster status --target "$atlas_graph_data" --json
```

Use a fresh directory for initial setup. Review the plan before applying changes to an existing cluster. A completed, converged local apply releases its admission lock; verify `lock_id` is `null` before starting the server. Do not initialize a second server over storage that is already served.

The initial apply installs two separate identities:

| Actor | Access |
| --- | --- |
| `atlas-app` | Read, project changes, and invoke stored queries in the `research` graph. No cluster configuration or graph inventory access. |
| `atlas-operator` | Inspect/export/maintain the graph, deploy its schema, claim a stopped graph branch, and manage cluster configuration/inventory. |

Direct initial bootstrap uses storage-owner authority with the declared operator actor. Subsequent served requests authenticate through a bearer token; the token selects the actor. Client headers cannot impersonate another actor.

## 3. Create local credentials and start the server

Create a private token mapping outside source control. This Python snippet refuses to overwrite an existing token file and does not print its values:

```bash
python3 - <<'PY'
import json
import os
import secrets
from pathlib import Path

folder = Path("data/omnigraph-secrets")
folder.mkdir(parents=True, exist_ok=True)
if os.name != "nt":
    folder.chmod(0o700)
path = folder / "tokens.json"
with path.open("x") as stream:
    if os.name != "nt":
        path.chmod(0o600)
    json.dump({
        "atlas-app": secrets.token_urlsafe(32),
        "atlas-operator": secrets.token_urlsafe(32),
    }, stream)
print("Created the local actor credential file.")
PY
```

Start the authenticated server in its own terminal:

```bash
export OMNIGRAPH_SERVER_BEARER_TOKENS_FILE="$(pwd)/data/omnigraph-secrets/tokens.json"
omnigraph-server --cluster "file://$(pwd)/data/omnigraph" --bind 127.0.0.1:7777 --require-all-graphs
```

On Windows, use the corresponding absolute `file:///C:/.../data/omnigraph` URI and set the environment variable in PowerShell. The [official server guide](https://www.omnigraph.dev/docs/operations/server) describes both configuration and startup.

This configuration uses applied Cedar policy and static actor tokens. It does not use `--unauthenticated`, managed/cloud login, or permission bypass flags. The optional `TOKIO_WORKER_THREADS`, `LANCE_CPU_THREADS`, and `RAYON_NUM_THREADS` environment variables can bound thread-pool sizes on a large development machine.

## 4. Connect Atlas

Set these server-side options for `Atlas.Api`:

| Setting | Local example |
| --- | --- |
| `Omnigraph:Url` | `http://127.0.0.1:7777` |
| `Omnigraph:Graph` | `research` |
| `Omnigraph:Token` | The value belonging to `atlas-app` in the private token file |

For development, the following script sends the values to .NET user-secrets through standard input. It does not print the token or place it in the command arguments:

```bash
python3 - <<'PY'
import json
import subprocess
from pathlib import Path

tokens = json.loads(Path("data/omnigraph-secrets/tokens.json").read_text())
settings = {
    "Omnigraph:Url": "http://127.0.0.1:7777",
    "Omnigraph:Graph": "research",
    "Omnigraph:Token": tokens["atlas-app"],
}
subprocess.run(
    ["dotnet", "user-secrets", "set", "--project", "src/Atlas.Api"],
    input=json.dumps(settings), text=True, check=True,
)
PY
```

Restart Atlas through its normal Aspire or local startup command. The API reads its user-secrets in the Development environment. Environment variable equivalents are `Omnigraph__Url`, `Omnigraph__Graph`, and `Omnigraph__Token` when launching the API process directly.

Only loopback HTTP or trusted HTTPS endpoints are accepted. The URL is the service root; the adapter selects `/graphs/research/load` itself. The bearer token remains server-side.

Check `GET /api/graph/status`. It reports `disabled`, `waiting`, `synced`, or `error`, with the last successful sync time. `POST /api/graph/sync` with an empty JSON object requests another projection. A successful state looks like:

```json
{
  "enabled": true,
  "status": "synced",
  "graph": "research",
  "nodeCount": 7,
  "detail": "Workspaces, current hierarchy, conceptual relationships, evidence associations, imports, and conversations are projected to Omnigraph."
}
```

The live response also includes `lastSyncedAt`. Omnigraph errors do not remove saved research or silently turn off approval requirements.

## Operation and limits

### Upgrade an existing V0 or V0.1 graph

V0.1 adds an `ImportDocument` type, provenance edges, and nullable provenance/category properties on `Source` and `Finding`. The nullable properties allow existing rows to remain valid. The next Atlas projection fills their values from the application database. Pending or failed imports are not projected.

V0.2 adds workspace records, conceptual categories, archived-state fields, typed relationships, and shared evidence associations. New fields on existing node and edge types are nullable so the schema can be applied to existing storage before the next projection fills them.

Parent edges now use `ContainsChild:{childId}` as their stable ID. Moving a subtree updates that edge's endpoint; undo updates the same edge again. After a successful full merge, Atlas performs an idempotent mutation removing only legacy `Contains` edges whose IDs begin with `Contains:`. Otherwise the old parent-based IDs would leave stale parent links after moves. Other custom edges and saved evidence are preserved. The application actor's existing graph-change permission is sufficient; cluster administration is not granted.

Original Markdown remains in Atlas's database. The graph stores its content hash, file name, line count, source URL, and topic associations. Source records retain their original/imported origin and line ranges; a pointer copied from a research dump is not relabelled as independently retrieved evidence.

Deploy the updated configuration with your normal operator process. For the local setup above, stop the graph server cleanly, then preview and apply against its existing storage root:

```bash
omnigraph cluster plan --target "$atlas_graph_data" --config infra/omnigraph --as atlas-operator --json
omnigraph cluster apply --target "$atlas_graph_data" --config infra/omnigraph --as atlas-operator --json
omnigraph cluster status --target "$atlas_graph_data" --json
```

Restart the graph server after the apply converges and releases its lock, then request a new Atlas sync. A server-managed deployment can use the official registered-server `cluster plan/apply` workflow instead. Schema evolution and nullable properties are described in the [official schema reference](https://www.omnigraph.dev/docs/schema#schema-changes).

### Storage behavior

Stop the server cleanly before direct storage maintenance. A clean local shutdown releases its cluster lock. If a process exits uncertainly, inspect `cluster status`; establish that the recorded owner has stopped and all its I/O is settled before following the official exact-ID recovery procedure. Do not delete lock files or force-unlock a still-running writer. See the [cluster operations reference](https://github.com/ModernRelay/omnigraph/blob/v0.18.0/docs/user/clusters/index.md).

V0.2 uses a bounded full-state projection across all workspaces. At larger history sizes, Omnigraph's per-type merge and request-size limits require a batched incremental projection. A failed or oversized projection leaves SQL intact and reports an error; it does not become partial authoritative research storage. Current application limits alone do not guarantee an arbitrarily large message history fits into one graph load.

Atlas does not ingest graph edits back into SQL, run agents on database revision branches, or use Omnigraph as the job queue. The graph is useful for inspection, evidence relationships, and later retrieval work while the application keeps its approval and execution transactions in SQL. Links to imported originals use Atlas's HTTP routes and require the owning `X-Atlas-Workspace` header when multiple workspaces exist; the UI supplies it through the original-source viewer.

## Verified behavior

The original V0 integration run on 2026-12-09 used the checksum-verified 0.18.0 binaries, a fresh cluster, temporary credentials, and the real .NET API adapter. It verified:

- The original schema and its two stored queries validated.
- Cluster plan/apply converged and released the initial lock.
- The authenticated server admitted `atlas-app` graph access and denied its cluster inventory request with HTTP 403.
- Atlas projected seven research nodes and their saved evidence, proposals, and conversations.
- The stored `child_topics` query returned the correct child under the workspace root.
- Repeating the complete projection preserved seven research nodes and six `Contains` edges.
- Both server and API drained cleanly and exited with code 0.

The automated .NET suite separately covers the application workflow and provider transport; the real-server run above verifies the Omnigraph projection.

The V0.1 import verification additionally validated its three queries and seven cluster resources, seeded evidence using the old V0 schema, and upgraded that existing graph without losing its source/finding rows. An actual API import remained absent from the projection while in draft, then appeared after application with an exact content hash and source provenance.

The V0.2 runtime gate validated the current five queries and nine cluster resources. It upgraded a V0 graph, preserved legacy evidence and an unrelated custom edge, retired the old Atlas parent-edge IDs, projected two workspaces, moved and undid a subtree with exactly one current parent, and exercised typed relationships and shared evidence through archive/restore and explicit removal. All seven findings and seven sources in that fixture remained intact. Draft imports stayed outside the graph, the applied import's hash matched, repeat merges were idempotent, and no research jobs started. Cluster inventory remained denied to the application token. Both graph-server lifecycles and the API exited with code zero. See [verification details](verification.md).
