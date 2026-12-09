#!/usr/bin/env bash
set -euo pipefail
atlas_root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
cd "$atlas_root"
command -v dotnet >/dev/null || { echo '.NET 10 SDK is required.' >&2; exit 1; }
command -v npm >/dev/null || { echo 'Node.js 22+ and npm are required.' >&2; exit 1; }
if [[ ! -d src/Atlas.Web/node_modules ]]; then npm --prefix src/Atlas.Web ci; fi
export DOTNET_CLI_TELEMETRY_OPTOUT=1
export ASPNETCORE_ENVIRONMENT=Development
atlas_api_pid=''
atlas_web_pid=''
cleanup() {
  [[ -z "$atlas_api_pid" ]] || kill "$atlas_api_pid" 2>/dev/null || true
  [[ -z "$atlas_web_pid" ]] || kill "$atlas_web_pid" 2>/dev/null || true
}
trap cleanup EXIT INT TERM

dotnet run --project src/Atlas.Api/Atlas.Api.csproj --no-launch-profile --urls http://127.0.0.1:5188 &
atlas_api_pid=$!
npm --prefix src/Atlas.Web run dev -- --host 127.0.0.1 &
atlas_web_pid=$!
echo 'Research Atlas: http://127.0.0.1:5173 (API: http://127.0.0.1:5188)'
wait -n "$atlas_api_pid" "$atlas_web_pid"
