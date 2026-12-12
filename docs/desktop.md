# Research Atlas Desktop

Atlas Desktop gives the existing Atlas UI a dedicated Windows or Linux window. Electron supplies a consistent Chromium renderer for both platforms. The same self-contained .NET 10 executable serves the UI, data, providers and MCP. This keeps one implementation of the application and avoids separate native webview dependencies for Windows and Linux. Bundling Chromium increases the download and disk footprint. The [single executable](standalone.md) is still available for lighter installs and unattended use.

## Install and launch

1. Stop any existing Atlas server using the same data folder or port. Back up your data before trying an experimental build.
2. In a successful **Standalone executable** GitHub Actions run, download the **AtlasDesktop** artifact for your system. Extract the ZIP into its own folder.
   - **Windows x64** — Run `AtlasDesktop.exe`.
   - **Linux x64** — Extract the inner archive with `tar -xzf AtlasDesktop-linux-x64.tar.gz`, then run `./AtlasDesktop-linux-x64/AtlasDesktop`. Use a graphical session with Chromium's system libraries and sandbox support.
3. Keep the full folder together, including `resources`. The package includes the runtime. No SDK, Node installation, external database or separately started service is needed.

These are unsigned, portable preview builds. There is no automatic updater. Close Atlas before replacing its application folder. Use a fresh directory for new builds. A second launch focuses the existing desktop window. Press Alt to reveal the menu, including **File → Open in browser**.

## Storage and lifetime

The desktop starts one local backend on `127.0.0.1:5188`. It waits for the child process to report that it has successfully started. An unrelated listener on that port will never be adopted. Closing the last window or quitting stops the owned service, including the MCP listener. Finish active work first. Interrupted requests can still incur provider charges. Use the [standalone service](standalone.md) for long-running background work.

Desktop uses the existing standalone data directory by default. SQLite, providers, grants and [specialist history](specialists.md#storage-privacy-and-recovery) stay there. Electron has a separate local browser profile for browser preferences and drafts. Browser-only preferences and unsent drafts do not migrate. To reuse a custom folder or port, pass the same arguments as before.

```powershell
.\AtlasDesktop.exe --data-dir "C:\AtlasData" --port 5288
```

```sh
./AtlasDesktop --data-dir "$HOME/atlas-data" --port 5288
```

## Sign-in and agents

For ChatGPT, select **Settings → AI provider → ChatGPT subscription → Continue in browser**. In the browser choose **Sign in with ChatGPT**. Return to the desktop window after signing in and choose the model. This keeps the OAuth state cookie and callback in one browser. External source links also open in your system browser.

For [Codex or Claude Code](specialist-mcp.md), keep Atlas running and use the command shown in **Settings → Connections**. It points to the bundled `resources/ResearchAtlas[.exe]` with `--mcp`. If you move the package, update the path in your client configuration. Existing grants remain in the data directory.

## Build and verify

Build on the target platform with .NET 10 and Node 22.17+ or 24. From the repository root, first run `./scripts/publish-standalone.ps1 -Runtime win-x64` on Windows or `./scripts/publish-standalone.sh linux-x64` on Linux. Then run the following commands.

```sh
npm --prefix src/Atlas.Desktop ci --ignore-scripts
npm --prefix src/Atlas.Desktop test
npm --prefix src/Atlas.Desktop run package
npm --prefix tests/Atlas.Browser ci --ignore-scripts
node --test tests/Atlas.Browser/desktop-smoke.mjs
```

Packaging downloads the pinned Electron distribution and places the app under `artifacts/desktop/AtlasDesktop-win32-x64` or `artifacts/desktop/AtlasDesktop-linux-x64`. The smoke test starts the packaged window twice with temporary data and a simulated provider. It checks research, the browser sign-in handoff, legacy navigation, persisted knowledge, context copying and shutdown. It intercepts the browser launch and makes no real login or inference request.

The renderer has context isolation and sandboxing enabled in production, with no Node integration or preload bridge. The main process restricts navigation to the local app and denies new renderer windows. It only forwards HTTP(S) links to the browser. Local account access to Atlas files and the loopback owner interface has the same trust model as the standalone build.
