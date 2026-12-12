# Run Atlas as one executable

Prefer a dedicated window? The [desktop package](desktop.md) bundles this same executable with Electron. The original single-file builds below continue to run in the browser or as a background service.

The standalone build packages the .NET server, .NET runtime, React production UI, and SQLite native dependencies into `ResearchAtlas.exe` on Windows or `ResearchAtlas` on Linux. Running the packaged app does not require Node, the .NET SDK, Aspire, a separately started frontend, or PostgreSQL. Aspire remains the development environment.

## Build

Building from source requires .NET 10 and Node 22. From the repository root, use PowerShell on Windows:

```powershell
./scripts/publish-standalone.ps1
```

Or use Bash on Linux:

```bash
./scripts/publish-standalone.sh
```

The default output is `artifacts/standalone/<runtime>/ResearchAtlas[.exe]`. The scripts install the locked frontend dependencies, build the React app, and publish a self-contained, untrimmed .NET single file. Copy the executable itself to the location where you want to run Atlas. The surrounding build output, `.pdb` files, and configuration files are not required.

Pass a .NET runtime identifier to build for another platform:

```powershell
./scripts/publish-standalone.ps1 -Runtime win-x64
```

```bash
./scripts/publish-standalone.sh linux-x64
```

The **Standalone executable** GitHub Actions workflow publishes and smoke-tests Windows x64 and Linux x64, then attaches the executable artifacts to that run. It can also be started manually. Those two targets have committed, separate NuGet lockfiles for the single-file runtime dependencies; ordinary development keeps its existing lockfiles. The scripts accept other .NET runtime identifiers, but an additional target requires generating and reviewing its standalone lockfiles and is not covered by this workflow.

## Launch and data

The experimental build opens specialist chat at `/`. Choose **Research workspaces** at `/research` for the existing interface. See [specialist storage and backups](specialists.md#storage-privacy-and-recovery) before moving data. Workspace exports exclude the separate specialist library and sessions.

Start the executable to run the local application and open its UI in your default browser. The default address is `http://127.0.0.1:5188`. Closing that browser tab does not stop the server; stop the executable when you are finished.

For a server session without opening a browser:

```powershell
./ResearchAtlas.exe --service
```

Choose a different local port or an explicit data directory when needed:

```powershell
./ResearchAtlas.exe --service --port 5288 --data-dir "C:\AtlasData"
```

```bash
./ResearchAtlas --service --port 5288 --data-dir "$PWD/atlas-data"
```

`--help` lists the available launch options. The executable listens on loopback. It does not create a remote tunnel, mobile pairing, a public server, or notification delivery.

Research and provider settings remain outside the executable in the configured data directory. Back up accepted research with **Export workspace**. Updating the executable does not require replacing that directory. The .NET runtime may extract bundled native libraries into its normal per-user extraction cache; this does not require a second application installation.

To bring research from an existing development installation into the standalone app, export each workspace from the old app and restore it in the new app. Restore creates a separate workspace and does not automatically restart unfinished research. Model connections are configured separately and are never included in workspace exports.

Do not run two Atlas servers against the same database. An occupied port is reported as an error. If you intentionally run separate installations on different ports, give them separate data directories as well.

## Use the same executable for local MCP

`ResearchAtlas --mcp` runs the local stdio tool adapter. Start the Atlas application normally first, then create an agent connection in **Settings → Connections** and copy the generated configuration into an MCP client that supports launching local stdio servers. Use the installed executable's absolute path in that configuration.

The adapter connects to Atlas's separate loopback agent surface using a revocable grant. It does not turn the ordinary application API into an unauthenticated MCP server. Scoped grants restrict research access and retain owner review. An explicitly enabled Full Atlas control grant can operate across all workspaces through the action catalog, approve research, accept measurements, and resume the same campaign. Connection permissions and credentials remain owner-controlled. This connection does not sandbox an agent or process that already has arbitrary access to your OS account.

See [local coding-agent connections](local-agent-tools.md) for the exact tools, grant capabilities, request lifecycle, and review behavior.

Support for launching local stdio servers is a client requirement. This build does not establish that every ChatGPT desktop version or other desktop agent exposes that capability.

## Verify a published build

```bash
python scripts/smoke-standalone.py artifacts/standalone/linux-x64/ResearchAtlas
```

The smoke check copies only the executable into an empty directory, removes SDK and Node locations from `PATH`, starts a temporary demo installation, loads the embedded page and JavaScript, creates a workspace through the real API, and restarts the process to check persistence. It also launches the same executable as an MCP stdio server, negotiates the protocol, lists tools, reads the granted research, verifies a read-only grant cannot submit work, and verifies revocation. It uses isolated temporary data and no live model credentials.

Packaging verification does not exercise a real ChatGPT login or live inference. The API, workflow, and integration test suites cover those contracts with controlled providers; an eligible real account is needed to verify its external service behavior.
