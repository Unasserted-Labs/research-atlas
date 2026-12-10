# Model connections and global settings

Atlas is a local, single-user application with multiple independent workspaces. The provider connection is shared across them; each workspace root is independent of the model account you connect. Signing into ChatGPT authorizes inference; it does not import your ChatGPT conversations or create a multi-user Atlas login.

## Available providers

| Mode | What runs | Billing |
| --- | --- | --- |
| `demo` | A deterministic local demonstration of the tree, scoped context, research jobs, and approval workflow | No model or web-search calls |
| `chatgpt` | Microsoft Agent Framework backed by the official Sign in with ChatGPT Responses flow | The connected account's eligible ChatGPT plan allowance |
| `openai` | Microsoft Agent Framework backed by the public OpenAI Responses API with a server-side API key | That API account's separate API billing |

The application never automatically switches billing providers. A provider change is rejected while research, import analysis, or organization analysis is queued/running in any workspace, or a chat response is executing. Authentication, eligibility, quota, and temporary subscription-availability failures pause the selected live provider. Resolve the issue and explicitly save provider settings to resume. A failed or interrupted request is not automatically retried.

Live investigations ask the provider to use hosted web search and return a JSON-schema result. Ordinary chat explains already saved research without a new web search. An explicit research instruction starts a saved-knowledge planning pass; meaningful new areas require approval by the owner or an explicitly delegated full-control coding agent before their routine investigations proceed. A less explicit instruction can produce a pending action card, which Atlas's internal model cannot execute itself. Opening a side chat or sharing an answer does not authorize work. Every live invocation goes through Microsoft Agent Framework's `AsAIAgent` and an `IChatClient` implementation. The custom transport enforces the narrower ChatGPT subscription request contract.

One **Settings** surface holds the shared provider selection, research defaults, automatic summaries, conversation memory, context policy, usage disclosures, and local-agent connections. These operational preferences apply across workspaces. Summary and conversation-memory maintenance are on by default and use the explicitly selected provider; they do not change billing provider, perform web research, or approve a new area. Workspace instructions and research data remain scoped to their project.

Markdown import analysis uses the same selected connection and Agent Framework transport, with structured output and **no web-search tools**. It organizes the supplied document and references its original lines. It does not retrieve URLs copied into that document or promote them to verified sources. Each chunk/reconciliation request consumes the existing model-request allowance; applying a reviewed import creates pending follow-ups without making new research requests. Demo mode organizes actual Markdown locally and consumes no model allowance. See [the import guide](importing-research.md).

Organization previews use the same connection with structured output and no web search. They receive topic metadata, summaries, categories, and evidence-kind counts, then propose conceptual parents, moves, and category changes. A preview changes no accepted data until reviewed application. Demo organization uses explicit title patterns rather than semantic AI. See [workspaces and organization](workspaces-and-organization.md).

Workspace-scoped data endpoints use `X-Atlas-Workspace`; provider endpoints remain installation-wide and do not merge workspace data. Model requests retain the workspace associated with their original target even if the user changes the viewed workspace.

## Connect a ChatGPT subscription

1. Start the API at `http://127.0.0.1:5188` and the UI at `http://127.0.0.1:5173` using the included local/Aspire setup.
2. Open the UI using **127.0.0.1**. Open **Settings → AI provider**, select **ChatGPT subscription**, and choose **Sign in with ChatGPT**.
3. Complete OpenAI's sign-in, registration, and plan-usage consent in your browser.
4. The callback returns to `http://127.0.0.1:5188/auth/callback`, validates the identity, and redirects to the UI.
5. Choose a model returned by that account's model list and save the **ChatGPT subscription** provider.

The OAuth callback and the UI must use the same loopback host name so the short-lived browser state cookie reaches the callback. Do not mix `localhost` in the UI with `127.0.0.1` in the callback. The documented OpenAI public-client flow specifically requires `127.0.0.1` for the callback. Atlas uses a state cookie, a one-time server-side authorization attempt, PKCE S256, and an OIDC nonce.

This is the official flow for open-source and locally hosted applications. Availability depends on the selected ChatGPT account, workspace policy, model, and app allowance. It is not a general SaaS entitlement. OpenAI documents a separate interest process for paid or remotely hosted applications. This V0 does not implement the remote-VM credential transfer workflow or a public hosted sign-in flow.

### Server settings

```json
{
  "Research": {
    "Provider": "demo",
    "Model": "choose-an-available-model",
    "DataPath": "/an/owner-only/path/ResearchAtlas"
  },
  "ChatGPT": {
    "CallbackUrl": "http://127.0.0.1:5188/auth/callback",
    "UiUrl": "http://127.0.0.1:5173/"
  }
}
```

`Research:DataPath` is optional. Its default is the current OS user's local application-data directory under `ResearchAtlas`. Saved non-secret provider choices override the initial `Research:Provider` and `Research:Model` values. The UI model picker reads the connected account's current catalog; saving a connected ChatGPT provider rejects a model that is not in that catalog. A configured example model is never proof of account eligibility.

Global operational preferences are written atomically to `global-settings.json` in this directory. They are separate from the provider choice, credential vault, and workspace database. Workspace restore does not import them; the running installation's maintenance policy applies to restored workspaces. Changing global defaults does not resume stopped research. Explicit resume adopts the current defaults and retains spent counters.

### Credential storage and lifecycle

- A stable, opaque `urn:uuid:` host ID is created once per installation.
- The initial registration uses `dynamic_agent_client`. Atlas stores the actual client ID returned by OpenAI, tied to the verified account subject.
- Tokens are held on the server and encrypted with ASP.NET Core Data Protection. They are not returned to the React app, saved in its browser storage, placed in the research database, or included in workspace exports.
- Credential writes are atomic. The data/key directories use owner-only permissions on Unix. Protect the OS account and backups: Data Protection keys must remain available to decrypt the credential vault and are stored under the same account. This is not protection against someone who controls that account or host.
- The access token is refreshed near expiry; refreshes are serialized to avoid races with rotating refresh tokens. The new credential set is saved atomically.
- New account registration is supported by `POST /api/provider/auth/start` with `{"newAccount":true}`. Registrations are retained separately; V0 presents one active connection at a time.
- Sign-out cancels in-flight inference on that connection, attempts renewable-session revocation, and clears the local tokens. If remote revocation cannot be confirmed, the status explicitly asks you to disconnect the app in ChatGPT Settings.
- OpenAI authorization or token-response bodies are not copied into logs or UI errors. The callback puts only a coarse result marker in the UI redirect, never a token or authorization code.

## Connect an API key

Use .NET user secrets for local development:

```bash
dotnet user-secrets set "OpenAI:ApiKey" "YOUR_API_KEY" --project src/Atlas.Api
```

Alternatively configure `OPENAI_API_KEY` in the API process environment or supply `OpenAI:ApiKey` through your normal server secret manager. Do not put the key in `appsettings.json`, frontend variables, screenshots, or committed files. Choose the **OpenAI API** provider and an appropriate model in Settings. Subscription billing is not used by this option.

## Responses request contract

The implemented transport calls `https://api.openai.com/v1/responses`. For both providers it sends an input array, `store: false`, `stream: true`, and the application-owned bounded conversation context. System instructions become the top-level `instructions` field. It does not send `previous_response_id`, `background`, `conversation`, `max_output_tokens`, `max_tool_calls`, or sampling parameters.

Research uses a JSON schema and the `web_search` tool, requesting `web_search_call.action.sources`. The adapter consumes SSE through `response.completed`. `response.failed`, `response.incomplete`, an explicit error, or a stream that ends early fails the operation. A partial answer cannot become a completed research result.

Sources in a model's JSON response are accepted only when their URLs match URLs actually returned by web-search actions or URL citation annotations in that run. Source indexes are remapped after filtering and duplicates are removed. Findings without surviving source references are labelled as low-confidence unverified inferences. A run with no matching evidence sources fails instead of saving invented references.

This proves provenance, not entailment: a returned URL does not prove that a particular claim is correct or supported by that page. The app preserves evidence for human review. Source excerpts are clearly labelled model paraphrases, not verbatim source extracts. V0 does not download and archive entire source pages, and it has no independent claim-verification agent.

The application enforces a request deadline, concurrency limits, output-size bounds, and server-side call budgets. The six-search instruction is a prompt limit; the subscription route does not accept `max_tool_calls`, so this is not a guaranteed bound on hosted internal search calls or token usage. Use ChatGPT's per-app usage controls as the external spending/allowance limit.

## Endpoint reference

All mutation requests use `Content-Type: application/json`. The API's local-origin guard applies. None of these endpoints returns access, refresh, or identity tokens.

| Endpoint | Result |
| --- | --- |
| `GET /api/provider/auth/status` | `{connected,email,planEnabled,detail}` |
| `POST /api/provider/auth/start` with `{}` or `{"newAccount":true}` | `{authorizationUrl}` and a short-lived HttpOnly state cookie |
| `GET /auth/callback` | Consumes the one-time OAuth response and redirects to the configured local UI |
| `POST /api/provider/auth/logout` with `{}` | `{connected:false,detail}` |
| `GET /api/provider/models` | `{models:[{id,label}]}` for the connected ChatGPT account |
| `POST /api/provider/config` with `{mode,model}` | The selected `ProviderInfo`; saves non-secret preferences and explicitly clears a pause |
| `GET /api/settings` | Installation-wide versioned `research`, `memory`, and `context` preferences |
| `PATCH /api/settings` | `{expectedVersion,research?,memory?,context?}`; each supplied section is complete. A stale version returns 409. |
| `GET /api/settings/usage` | Global UTC-day call reservations and recent summary runs; missing aggregate token/account usage remains unknown |

An OAuth callback cannot select a paid API provider. Successful reconnect only clears a previous ChatGPT authentication pause. Settings can always show that the current account lacks plan-use permission, even if identity sign-in succeeded.

Settings and provider HTTP endpoints are owner-only and installation-wide; they do not require a workspace header or accept an external agent's bearer grant. **Settings → Connections** manages local MCP permissions. Scoped grants cannot change settings or approve work. Enabling **Full Atlas control** delegates operational settings and provider configuration through the isolated action catalog, using the same application services and active-work checks as the owner UI. This is an installation-wide permission, including private conversations and all workspaces. Grant administration, credential access, and interactive account sign-in remain owner-only; an agent cannot upgrade its own permissions.

## Verification scope

The automated tests use a fake HTTP handler and locally generated RSA identity tokens. They exercise successful streaming, partial-stream failure, incomplete streams, source provenance filtering, OAuth state/nonce/expiry, callback replay rejection, encrypted persistence, serialized refresh, revocation, and explicit pause recovery. They do not call OpenAI or spend subscription/API allowance.

End-to-end eligibility, consent, web search, and model compatibility require signing into a real eligible account or supplying an API key on your machine. No such credentials were supplied for this build, so those external service interactions are not claimed as tested.

## Official references checked for this implementation

- [Microsoft Agent Framework chat-client agents](https://learn.microsoft.com/en-us/agent-framework/concepts/agents/)
- [Microsoft Agent Framework OpenAI provider](https://learn.microsoft.com/en-us/agent-framework/integrations/by-component/model-providers/openai)
- [ChatGPT plan usage in open-source/local apps](https://developers.openai.com/siwc/token-sharing-open-source)
- [Registration and sign-in](https://developers.openai.com/siwc/token-sharing-open-source/sign-in)
- [OIDC discovery and identity validation](https://developers.openai.com/siwc/website)
- [Models and inference](https://developers.openai.com/siwc/token-sharing-open-source/models-and-inference)
- [Preview limitations](https://developers.openai.com/siwc/token-sharing-open-source/preview-limitations)
- [Accounts, refresh, and revocation](https://developers.openai.com/siwc/token-sharing-open-source/profiles-and-sessions)
- [Error meanings](https://developers.openai.com/siwc/token-sharing-open-source/errors-and-recovery)
- [Omnigraph HTTP contract](https://www.omnigraph.dev/docs/operations/server)

The exact NuGet versions are pinned in the API project and lockfile. Omnigraph is an optional knowledge projection, separate from the canonical application tree and chat history; see the main README and graph configuration for enabling it.
