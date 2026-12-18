# Running and building ATLAS

Follow the [installation table](../README.md#install) for packaged builds. Windows and Linux x64 artifacts are unsigned development builds retained by Actions for 14 days. Linux desktop needs a graphical session and the system libraries required by Chromium. Run as an ordinary user. Use the standalone browser build on hosts without Electron support.

ATLAS Desktop starts its own packaged `Atlas` service, waits for readiness over a private pipe and stops it on exit. The renderer uses a sandbox, context isolation and no Node integration. If you previously ran a standalone copy, close that process before launching the desktop app with the same data or port.

## Local configuration

- Both builds accept `--port 5188` and `--data-dir <parent>`. The service uses `<parent>/expertise`. Choose a private local directory. The owner interface binds to loopback.
- Run `Atlas --service` for browser-free operation. The MCP adapter uses `Atlas --project-mcp` with the running service. The separate loopback agent port defaults to 5189. To change it, set `Integrations__AgentPort` before launch and update the agent URL.
- Keep the packaged service and its bundled `atlas-git` directory together. The desktop folder picker uses the operating system dialog. The browser UI accepts a typed or pasted path. Use an absolute data parent outside source checkouts.

## Develop from source

Install the .NET 10 SDK, Node 22 with npm and Git 2.31 or later on PATH for local development and tests. From the repository root, start the API and UI in separate terminals.

```sh
dotnet restore Atlas.slnx --locked-mode
dotnet run --project src/Atlas.Api --no-launch-profile --urls http://127.0.0.1:5188
```

```sh
npm --prefix src/Atlas.Web ci
npm --prefix src/Atlas.Web run dev
```

Open http://127.0.0.1:5173. To isolate development data set `Atlas__DataPath` to a new private folder before starting the API. This development override specifies the parent of the expertise directory. For packaged apps use `--data-dir`.

## Verify and package

Stop development servers before the browser tests. Install Python 3.12 for the standalone checks.

```sh
dotnet test tests/Atlas.Api.Tests --configuration Release
dotnet build src/Atlas.Api
npm --prefix src/Atlas.Web run build
cd tests/Atlas.Browser
npm ci
npx playwright install --with-deps chromium
npm test
cd ../..
```

Packaging uses tar and downloads a pinned [Dugite native Git build](https://github.com/desktop/dugite-native/releases/tag/v2.56.1-1). The publish script verifies the archive checksum before extracting it. See `atlas-git/SOURCES.txt` in the package for source links.

Run `./scripts/publish-standalone.sh linux-x64` on Linux or `./scripts/publish-standalone.ps1 -Runtime win-x64` in PowerShell on Windows. For Windows substitute `artifacts/standalone/win-x64/Atlas.exe` in the verification commands.

```sh
python3 scripts/smoke-standalone.py artifacts/standalone/linux-x64/Atlas
npm --prefix src/Atlas.Desktop ci --ignore-scripts
npm --prefix src/Atlas.Desktop test
npm --prefix src/Atlas.Desktop run package
node --test tests/Atlas.Browser/desktop-smoke.mjs
```

The desktop package appears under `artifacts/desktop/`. CI verifies standalone restart, embedded assets, legacy file preservation, real MCP stdio, desktop startup, isolation and shutdown on both platforms. Run the [Desktop pilot](../README.md#evaluate) separately to evaluate agent behavior.
