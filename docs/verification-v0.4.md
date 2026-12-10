# V0.4 verification

## Integration baseline

The combined API implementation passed **201 tests with no failures or skipped tests**. The complete `ResearchAtlas.slnx` built with locked dependencies and **zero warnings and errors**, including the Aspire AppHost. These checks use the actual API, SQLite persistence, HTTP endpoints, and deterministic research engines or provider transports. They do not use paid inference or live web searches.

The final backend was compared against that verified integration tree before publication. Repository CI reruns the full backend suite and browser workflows for each PR head. The standalone workflow publishes and smoke-tests isolated Windows x64 and Linux x64 executables.

## Behaviors exercised

- Independent conversations, legacy history migration, Ask enforcement, explicit scope isolation, related-context handling, typed approval references, copy/export, and UTC transcript timestamps.
- Saved-knowledge planning, meaningful area approval, bounded routine follow-ups, parallel task accounting, parent synthesis, useful stop outcomes, and explicit controls.
- Budget reservations, retained spending after failure/cancellation, final synthesis allowance, measured/unknown usage, startup recovery, concurrent approvals during synthesis, and rejection of late or redirected output.
- Query-ranked retrieval, original citation identity, provenance, contradictory/rejected evidence, multiple overlapping scopes, archived and cross-workspace boundaries, and typed-ID collisions.
- Exact investigation reuse, output-change invalidation, changed-objective isolation, concurrent duplicate-call coalescing, free reuse after research allowance is spent, and clearing execution caches on restore.
- Format-5 backup validation, complete reference remapping, older-format compatibility, elapsed-time snapshots, and paused restoration without automatic paid work.
- Real MCP stdio negotiation with the official SDK client and the complete 12-tool contract; separate authenticated loopback listener, grant capabilities, scope changes, revocation, idempotency, and serialized response limits.
- Pending campaign request → atomic owner acceptance → campaign planning; structured experiment submission → owner acceptance as unverified evidence → explicit Resume → lead reassessment with the failed outcome, limitations, and artifact citation preserved.

Browser workflows cover the original setup/import/workspace/organization/layout behaviors, separate conversations, proposal inspection, campaign execution and controls, knowledge inspection without model calls, and human review of agent campaign/experiment requests. Browser assertions use the America/Phoenix timezone for the new date-sensitive workflows. Screenshots are optional diagnostics, not acceptance gates.

## Repeat the checks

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

Use the platform's standalone publish script and the packaging smoke check described in [standalone builds](standalone.md) to verify copied executables independently of the development checkout.

## Practical limits

No live ChatGPT sign-in, real research-provider account, or paid-model research quality was validated in this work. The automated provider transport checks cover failure and usage reporting; controlled research outputs prove orchestration and invariants, not the scientific correctness of a live model's conclusion.

Local persistence tests exercise SQLite. The solution includes and builds the PostgreSQL/Aspire path, but these checks do not claim a live PostgreSQL runtime migration or an external Omnigraph service test. Research scopes and budgets enforce structural boundaries; semantic compliance with plain-language instructions still depends on the selected model. The app remains a single local process with no multi-user or remote-tunnel authorization layer.
