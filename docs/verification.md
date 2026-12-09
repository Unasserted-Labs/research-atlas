# V0.2 verification — 2026-12-09

The source was built and exercised against the real ASP.NET Core API, React UI, persistent SQLite, and an authenticated Omnigraph server. Model-facing tests use controlled streamed HTTP responses through the actual Microsoft Agent Framework path. No live account authorization, paid inference, or web research was performed.

## Results

| Check | Result |
| --- | --- |
| Complete .NET solution, including Aspire AppHost | Passed: zero warnings and zero errors |
| API, provider, import, organization, backup, workspace, and projection suite | Passed: 129 tests; zero failures and zero skipped |
| React TypeScript check and Vite production build | Passed; Vite reports the existing large-chunk advisory |
| Browser workflows against the real API | Passed: all four workflows in standard Playwright Chromium CI |
| Desktop/mobile visual inspection | Neutral light/dark layouts, import review, evidence, and workspace controls inspected |
| Supplied real research archive and workspace export | Passed: restore, organization apply/undo, export validation, and fresh Markdown import |
| Actual authenticated Omnigraph 0.18.0 | Passed: HTTP contract 0.14, old-schema upgrade, workspace isolation, hierarchy moves, and evidence associations |
| Legacy SQLite upgrade | Passed: repeated additive upgrade preserves IDs, evidence, and conversations |
| Full Aspire dashboard/resource orchestration | Not exercised successfully in this environment; see limits below |
| PostgreSQL runtime | Not exercised here; application tests used SQLite |
| Live ChatGPT sign-in, eligibility, and inference | Not exercised |
| Live API-key inference | Not exercised |

## Backend and provider coverage

The 129-case suite retains the original research, provider, and ingestion regressions and adds coverage for:

- Independent workspaces, explicit selection, cross-workspace rejection, archive/restore, and background execution remaining in its owning workspace.
- Atomic subtree moves, category changes, descendant depth, cycle/depth/capacity validation, structural-version conflicts, history, and guarded undo.
- Immutable budget attribution after moves, active-work guards, and cancellation winning over late results.
- Typed relationships and original evidence associations, archived-owner filtering, and related-topic context included only when requested. A later narrow conversation does not reuse earlier wider related context.
- Taxonomy-first import planning, fenced and bulleted proposed hierarchies, note categories, shared evidence, cross-chunk organizational parents, bounded existing evidence excerpts, and clearly labelled source versus inferred follow-ups.
- Durable organization previews, dependency validation, cancellation, stale-plan rejection, atomic application, and undo preserving IDs, evidence, messages, proposals, imports, and budget ownership.
- Format-1/2 backup round trips, consistent ID/reference remapping, no execution on restore, long default names, archived-tree integrity, malformed references/required fields, duplicate active associations, and rejection before writes.
- Read-only import history and original-source access in archived scopes, with mutation and workspace-boundary guards retained.
- Projection ownership checks, stable parent-edge IDs, multiple workspaces, typed relationships, shared evidence, and inactive records after archival/removal.

Provider and planner tests invoke the real Agent Framework/Responses adapter through deterministic HTTP transports. They cover completion/error/interruption handling, provenance filtering, model-call reservation, OAuth state/nonce/replay protection, encrypted credential persistence, rotating refresh, quota pause behavior, and scoped research proposals. They establish local integration behavior, not live account availability or the semantic quality of a production model.

Test hosts disable automatic research/import/organization workers before starting controlled lifecycle workers. The consistent-state regression still verifies that job completion and its evidence appear in the same workspace snapshot.

## Supplied real files

The supplied original Markdown was 872 lines. Its contents exactly matched the Markdown embedded in the supplied format-1 export. That export contained 37 nodes and 15 root-level topics; the separately described 45-node reorganized JSON was not among these supplied fixtures.

The final real-API fixture exercised the new restore, organization, and import paths using temporary persistent SQLite and Demo mode:

| Fixture result | Observed |
| --- | --- |
| Original nodes | 37 |
| Nodes after organization | 40, including three new conceptual parents |
| Root-level topics | 15 → 5 |
| Findings retained | 360 |
| Sources retained | 384 |
| Proposals retained | 24 |
| Existing topic/evidence IDs during organization | Preserved |
| Finding/source/proposal contents during organization | Unchanged |
| Original embedded Markdown | Preserved exactly |
| Undo | Restored the original parent relationships |
| Format-2 export | Passed restore preflight validation |
| Fresh Markdown import | 74 conceptual nodes; applied successfully |
| Automatic research jobs | 0 |

Restoring an export creates a separate workspace and remaps its IDs consistently. The identity-preservation checks above compare that restored workspace before and after organization; they do not imply that restoration overwrites or reuses the original workspace IDs.

A separate local planner probe of the same Markdown retained 301 source notes, generated 17 pending follow-ups (16 explicit source items and one labelled inferred validation gap), and left no nonblank source lines uncovered. These are deterministic Demo results. Live semantic organization uses the configured provider and remains subject to review.

The supplied research files and generated fixture databases/logs are private development inputs, not committed repository fixtures. Committed tests use synthetic research material.

## Browser coverage

Playwright starts the real API and Vite with a fresh temporary data directory and the labelled Demo provider. Four scenarios cover:

1. Workspace setup, one approved research run, proposal save/return/approval, child-scoped conversation, reload persistence, separate root chat, chat-created proposals without execution, model settings, export, and mobile chat.
2. Markdown upload, draft review, association with an existing topic, excluded branches, exact original-source inspection, partial application, deduplicated reimport, scoped continuation, readable import text, and mobile import layout.
3. Persistent Light/Dark/System themes, system-theme changes, multiple-workspace creation and switching, typed manual notes, subtree moves and undo, original evidence associations, archive/restore, cursor-centered wheel zoom, camera stability across polling, remembered selected scope, and workspace rename/archive/restore.
4. Organization preview without mutation, reviewed apply, evidence preservation, undo, JSON upload/preflight/restore into a new workspace, independent restored IDs, no restored jobs, and dark/mobile workspace controls.

The repository keeps reproducible assertions rather than generated screenshots or browser binaries. Screenshots of light/dark desktop research, import review, mobile chat/imports, and workspace management were inspected during development. The standard browser download was unavailable in this execution environment, so local runs used Chromium 158 from `@sparticuz/chromium` through the optional `ATLAS_BROWSER_LAUNCH_OPTIONS` configuration. CI uses standard Playwright Chromium. Three complete workflows passed locally. In the longer fourth local sequence, the fallback renderer stopped answering input and evaluation requests after the API had successfully restored the workspace. Narrow restore checks passed both before and after zoom. All four complete workflows passed in standard Chromium CI, with no product-code workaround. The optional extra local capture after zoom was removed; wheel, camera stability, workspace persistence, and restore assertions remain intact.

## Real Omnigraph verification

The gate used checksum-verified Omnigraph 0.18.0 CLI/server binaries, temporary actor credentials, and the actual API projection service. The current schema, five stored queries, and nine cluster resources validate.

The exercise seeded evidence and old hierarchy edges using the V0 schema, stopped the server cleanly, and upgraded its existing storage. It verified that:

- Legacy evidence survived additive schema changes.
- The first full projection retired only Atlas parent-edge IDs beginning with `Contains:` through the mutation API; an unrelated custom edge remained.
- Moving and undoing a subtree each produced exactly one current parent edge using the stable child-based ID.
- Both workspaces remained projected while editing either; archived workspace records remained available with inactive hierarchy edges.
- Typed relationships retained their kind and notes. Explicit removal left inactive records.
- Shared evidence pointed to original finding/source records. Archiving and restoring an owner disabled and re-enabled the association; explicit unlinking retained inactive records.
- All seven findings and seven sources in the fixture remained intact, including the legacy evidence.
- One applied import had the correct original hash; a draft stayed outside the accepted graph. Repeat merges remained idempotent, and no research jobs started.
- The application actor remained unable to access cluster administration.

Both graph-server lifecycles and the API drained with exit code zero. [Omnigraph setup](omnigraph.md) documents the deployment configuration and old-edge migration.

## CI evidence

The implementation commit `ef017f8d95dc8b84e53bb5329f80c2994c8cdc18` passed both the [push workflow](https://github.com/Unasserted-Labs/research-atlas/actions/runs/48421227243) and the [stacked pull-request workflow](https://github.com/Unasserted-Labs/research-atlas/actions/runs/48421418506). The push run reported 129 backend cases and four browser scenarios passing; the browser suite completed in 46.4 seconds. Subsequent verification-note changes do not alter application or test code.

## Environment limits

The complete solution compiled with .NET SDK 10.0.405 and Aspire CLI/bundle 17.0.1. A full Aspire launch could not complete in this sandbox because its auxiliary backchannel requires unavailable Unix-domain sockets; a Docker runtime was also unavailable. Successful compilation does not establish successful Aspire dashboard or PostgreSQL resource startup.

The API/UI were exercised directly with SQLite, and Omnigraph ran separately. Use the documented Aspire command on a normal development machine to verify the default PostgreSQL topology. Live model credentials were not provided, so account authorization and real model output remain unverified.

## Reproduce

From the repository root with the documented prerequisites installed:

```sh
dotnet restore ResearchAtlas.slnx --locked-mode
dotnet build ResearchAtlas.slnx --no-restore
dotnet test tests/Atlas.Api.Tests/Atlas.Api.Tests.csproj --no-restore --configuration Release
npm --prefix src/Atlas.Web ci
npm --prefix src/Atlas.Web run build
npm --prefix tests/Atlas.Browser ci
cd tests/Atlas.Browser
npx playwright install chromium
npm test
```

Browser tests use ports 5173 and 5188 and require the Debug API build. CI runs all 129 backend cases, the frontend production build, and all four browser scenarios. It does not run live OAuth/inference, a real Omnigraph server, or the complete Aspire topology.
