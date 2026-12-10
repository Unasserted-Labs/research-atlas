# V0.3 verification — 2026-12-09

This change is reviewed as two stacked PRs: the adjustable layout in [PR #3](https://github.com/Unasserted-Labs/research-atlas/pull/3), followed by research workflow, import instructions, local agent connections, and standalone packaging. All application tests use temporary, synthetic research data. No private research archive, live model credentials, provider tokens, generated database, or executable is committed.

The earlier release's graph-server and private development checks remain documented separately in [V0.2 verification](verification-v0.2.md). Those historical checks are not presented as new V0.3 runtime tests.

## Verification gates

The normal **Build and verify** workflow performs locked restore, backend tests, the frontend TypeScript/production build, and the complete browser suite against the real API. The **Standalone executable** workflow separately publishes Windows x64 and Linux x64 and runs the same isolated executable smoke on each platform. The PR checks provide the final published-head status and downloadable executable artifacts.

### Layout PR

- Complete .NET solution, including Aspire AppHost: zero warnings and errors.
- Existing backend suite: 129 passed.
- React TypeScript and production build: passed.
- Standard Playwright Chromium CI: all six browser workflows passed.
- New layout scenarios verify sidebar persistence, pointer and keyboard chat resizing, viewport clamping, compact details, full-screen chat, unchanged draft/history/DOM, reading-position restoration, and mobile exit controls.

The standard browser download was unavailable locally. Local browser checks used `@sparticuz/chromium` 158 through the existing optional launch configuration. Five of six full-suite scenarios passed there; the older workspace-management sequence reproduced its known fallback-renderer stall. Standard Chromium CI passed all six without a product workaround. Screenshots of the default, collapsed, and focused layout were inspected.

### Research workflow and imports

The combined Release backend suite passed **156 tests**, with zero failures, zero skipped tests, and zero build warnings/errors. This includes the **14 real-listener/MCP integration cases** and all existing provider/import/workspace/organization/backup/projection regressions.

Backend checks cover the durable chain from an originating request to proposals, approved jobs, exact new/reused evidence, child proposals, and returning conversation activity. They exercise duplicate requests, repeated approvals, cancelled/failed/interrupted work, scope isolation, and reuse of a proposal by multiple research objectives.

Saved-knowledge assessments use one explicitly requested model invocation with no web-search tools. Provider-contract tests check explanatory proposals, placement under an existing in-scope concept, citation filtering, and bounded-context disclosure. Synthetic fixtures establish wiring and persistence; they do not establish the semantic quality of a live model's proposed research plan.

Import checks cover separately stored optional instructions, unchanged original Markdown, instruction-aware duplicate detection, versioned reanalysis, and review before application. Backup and upgrade checks cover old data, format-1/2 compatibility, format-3 causal references, consistent remapping, invalid-reference rejection before writes, and no execution on restore. Integration credentials are excluded from workspace exports.

### Local agent connections

The integration suite exercises a real second TCP listener and the official MCP SDK client launching a stdio subprocess. It verifies:

- Missing/malformed credentials, workspace-header bypass attempts, owner-route denial, browser-origin rejection, and revoked grants.
- Read versus submission capabilities, current subtree boundaries, and only explicitly shared evidence from another branch.
- Copy-once credentials with only hashes stored, safe port-conflict handling, and no orphaned grant after a bind failure.
- Durable request idempotence across process restart, changed-payload conflicts, and status tied to the original proposal's job.
- Human acceptance of evidence and imports, unverified source labels, and zero model calls before acceptance.
- Aggregate context limits, omitted counts, and shortened-record disclosure.

This is a capability boundary for the supplied connection, not an OS sandbox for arbitrary code running under the same user. See [local agent tools](local-agent-tools.md).

### Standalone executable

The published single file is copied to an otherwise empty directory. The smoke check removes SDK and Node locations from `PATH`, then:

1. Starts a temporary demo installation using `--service`, an isolated port, and an explicit data directory.
2. Loads the embedded HTML and its JavaScript asset through the real server.
3. Creates a workspace and checks its state through the API.
4. Launches the same executable with `--mcp`, completes initialization, lists tools, and reads its granted scope.
5. Confirms a read-only grant cannot request research and that revocation blocks another read.
6. Restarts the app and verifies that the original workspace remains available.
7. Confirms the executable's directory did not acquire application data or loose dependencies.

Linux x64 was published and passed this full local smoke. Windows x64 cross-publishing also passed; the native Windows run is enforced by the PR packaging workflow. The scripts and CI use separate committed runtime lockfiles, so publishing does not rewrite the ordinary development/test dependency locks.

## Reproduce

With the documented .NET/Aspire/Node prerequisites:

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

Browser tests require a Debug API build and free ports 5173 and 5188. The test configuration starts isolated temporary data and the demo provider.

For the executable, from the repository root:

```sh
./scripts/publish-standalone.sh linux-x64
python scripts/smoke-standalone.py artifacts/standalone/linux-x64/ResearchAtlas
```

```powershell
./scripts/publish-standalone.ps1 -Runtime win-x64
python scripts/smoke-standalone.py artifacts/standalone/win-x64/ResearchAtlas.exe
```

## Limits of these checks

No live ChatGPT sign-in, plan eligibility, API-key inference, or external web research was exercised. Provider tests use controlled HTTP responses through the actual Microsoft Agent Framework transport. Live account behavior requires the user's eligible account and allowance.

The current environment allows TCP but blocks the Unix sockets used by parallel MSBuild workers. Local .NET commands therefore used `-m:1 -nodeReuse:false -p:UseSharedCompilation=false`. Full Aspire resource orchestration, PostgreSQL runtime, and a new authenticated Omnigraph-server run were not performed for V0.3. The existing projection tests remain in the backend suite.

Windows and Linux executable testing does not establish macOS compatibility. No universal ChatGPT desktop local-stdio support is claimed. Mobile apps, notifications, QR pairing, and remote tunnels are intentionally outside this change.
