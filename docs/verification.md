# V0.1 verification — 2026-12-09

The source was built and exercised against the real ASP.NET Core API and React UI. The local application workflow and a real Omnigraph server were tested. Live OpenAI account authorization and inference were not performed, because no user credentials were supplied.

## Results

| Check | Result |
| --- | --- |
| Entire .NET solution, including Aspire AppHost | Passed: zero warnings and zero errors |
| Backend, provider, and import test suite | Passed: 73 tests, zero failures, zero skipped |
| React TypeScript check and Vite production build | Passed |
| Playwright browser workflows against the real API | Passed: two end-to-end scenarios, 23.7 seconds total |
| Desktop and mobile visual inspection | Passed; mobile drawer settled at the full viewport width with no horizontal page overflow |
| Actual authenticated Omnigraph 0.18.0 integration | Passed; HTTP contract 0.14, including V0 schema upgrade and import provenance |
| Legacy SQLite upgrade | Passed: additive upgrade applied twice without resetting existing workspace data |
| Full Aspire dashboard/resource orchestration | Not verified in this environment; see below |
| PostgreSQL runtime | Not verified here; the real application tests used persistent SQLite |
| Real ChatGPT sign-in, account eligibility, and live inference | Requires the user's connected account; not exercised |
| Real API-key inference | Requires an API key; not exercised |

## Application and provider tests

Fourteen application tests exercise the actual HTTP endpoints and a temporary SQLite database. They cover workspace persistence and one-root creation, descendant scoping, sibling exclusion, root-wide context, transactional/idempotent approval, deferral/rejection, depth and shared request limits, local-origin enforcement, restart behavior, evidence persistence, provider changes during active work, pending chat races, chat-created proposals, and cancellation winning over a late provider result.

Nineteen provider test cases use deterministic HTTP handlers and locally generated identity tokens. They exercise the actual Microsoft Agent Framework invocation path and Responses adapter, terminal stream completion, interrupted/incomplete/error responses, source URL provenance filtering, source-index remapping, OAuth state expiry and nonce validation, callback replay rejection, encrypted credential persistence, serialized rotating refresh, revocation, quota pause persistence, and explicit scoped-chat proposals. These are integration tests of the local implementation against controlled transport responses; they do not establish the behavior or availability of a user's live OpenAI account.

The additional ingestion tests cover immutable CRLF source preservation, duplicate uploads/application, existing-topic attachment without reparenting, subtree isolation, partial-import exclusions and shared source ranges, malformed topology and citations, limits, cancellation/retry attempt races, budget ordering, pending follow-ups at the depth limit, and additive legacy database upgrades. Planner tests use the actual Agent Framework path through a fake streamed Responses endpoint, checking that search is disabled and budget is reserved before requests. Multi-chunk reconciliation preserves evidence, every source passage remains represented, and local demo parsing handles headingless notes, fenced code, and ambiguous heading paths. Projection tests verify applied-document provenance without raw Markdown or draft imports.

Test factories explicitly remove the automatic research/import workers before starting their host. Worker lifecycle tests create their own controlled workers; a two-case regression prevents a second hosted worker from racing with recovery tests.

A query-barrier regression also reproduces completion between workspace-state reads. The state endpoint now assembles its response under the shared write gate, ensuring that a completed job and its evidence appear together. The test verifies consistent snapshots before and after the concurrent commit without relaxing the existing evidence assertions.

## Browser workflows

The Playwright tests start the real API and Vite with a fresh temporary data directory and the explicitly labelled demo provider. The workspace scenario performs this complete flow:

1. Create the workspace, supply global instructions, and seed the optional illustrative example.
2. Create a research topic and wait for its durable job to complete.
3. Approve a proposed child and verify that exactly one child is created.
4. Drill into that child and chat with its scoped evidence, excluding parent findings.
5. Reload and verify that the conversation persists.
6. Return to the workspace root and verify that its conversation is separate.
7. Ask the root chat to research a new question; verify that this creates a pending proposal without creating a node or launching a job.
8. Inspect model settings and export the complete workspace JSON.
9. Open the mobile conversation drawer and check that it fits the viewport without horizontal page overflow.

The ingestion scenario uploads an ordinary Markdown file, waits for its draft, and confirms that analysis created no research nodes or jobs. It attaches a proposed branch to an existing topic, excludes a child, inspects the exact original source, and applies the accepted hierarchy. Assertions cover nested notes, decisions/rejected approaches, pending follow-ups, provenance, and the absence of excluded material from accepted summaries, questions, and evidence. Pasting the same content under a different file name reopens the existing import. The test then opens a scoped conversation on an imported child and checks the mobile import layout.

Both workflows had no browser JavaScript errors. Desktop and mobile screenshots were inspected during development; the repository contains the reproducible tests rather than generated screenshots or browser binaries.

The standard Playwright browser download was unavailable from this execution environment. Verification used Chromium 158 from the published `@sparticuz/chromium` package, through the test configuration's optional `ATLAS_BROWSER_LAUNCH_OPTIONS` setting. Normal installations can use `npx playwright install chromium` as documented in the README.

## Real Omnigraph verification

The graph integration was exercised using checksum-verified Omnigraph 0.18.0 CLI/server binaries, a fresh cluster, temporary actor credentials, and the actual API projection service.

The original V0 integration established bootstrap, authenticated projection of seven research nodes, idempotent merge, stored child-topic queries, and denial of cluster inventory to the application actor with HTTP 403.

The V0.1 schema, three stored queries, and seven cluster resources validate. A new real-server exercise first created V0 source/finding rows, stopped the server, and applied the updated schema to that existing storage. The old evidence survived with nullable new properties. The real Atlas API then analyzed and applied a Markdown import: drafts remained outside the graph; the applied document's hash matched the exact original; four source lineage rows and an imported decision were queryable. Repeating the projection left one import document and the same lineage rows. The import created one pending proposal and zero research jobs. Both graph-server lifecycles and the API exited cleanly with code zero.

See [Omnigraph setup](omnigraph.md) for the exact supplied configuration and reproducible commands. The binaries, temporary credentials, graph storage, and generated verification logs are not included in the source bundle.

## Aspire verification limit

The complete solution, including AppHost and ServiceDefaults, compiled using .NET SDK 10.0.405 and Aspire CLI/bundle 17.0.1. The production React build also passed.

A full `aspire run` could not complete inside the execution sandbox: Aspire's auxiliary backchannel requires Unix-domain sockets that this environment denies. A Docker runtime was also unavailable. These constraints do not establish a successful Aspire dashboard launch or PostgreSQL resource startup, so neither is claimed as tested. The same API and UI were run directly using the supplied SQLite path, and the graph server was exercised separately.

On a normal development machine, use the README's Aspire command to verify the full default PostgreSQL topology. The supplied local scripts provide a container-free way to exercise the application immediately.

## Reproduce the checks

From the source root, with the documented prerequisites installed:

```sh
dotnet restore ResearchAtlas.slnx --locked-mode
dotnet build ResearchAtlas.slnx --no-restore
dotnet test tests/Atlas.Api.Tests/Atlas.Api.Tests.csproj --no-restore
npm --prefix src/Atlas.Web ci
npm --prefix src/Atlas.Web run build
npm --prefix tests/Atlas.Browser ci
cd tests/Atlas.Browser
npx playwright install chromium
npm test
```

The browser tests use ports 5173 and 5188 and require the Debug API build produced above. They never connect a paid model provider. CI runs the backend tests, frontend production build, and both browser scenarios using standard Playwright Chromium. CI does not run live OAuth, a real Omnigraph server, or the complete Aspire topology.
