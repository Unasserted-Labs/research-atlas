#!/usr/bin/env bash
set -euo pipefail

repo_root="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/.." && pwd)"
runtime_id="${1:-}"
if [[ -z "$runtime_id" ]]; then
  case "$(uname -s):$(uname -m)" in
    Linux:x86_64) runtime_id=linux-x64 ;;
    Linux:aarch64|Linux:arm64) runtime_id=linux-arm64 ;;
    Darwin:x86_64) runtime_id=osx-x64 ;;
    Darwin:arm64) runtime_id=osx-arm64 ;;
    *) echo 'Specify a .NET runtime identifier, for example win-x64 or linux-x64.' >&2; exit 2 ;;
  esac
fi
if [[ ! "$runtime_id" =~ ^[a-z0-9]+(-[a-z0-9]+)+$ ]]; then
  echo 'Invalid .NET runtime identifier.' >&2
  exit 2
fi
publish_dir="${2:-$repo_root/artifacts/standalone/$runtime_id}"
for required_tool in dotnet node npm; do
  command -v "$required_tool" >/dev/null || { echo "Install $required_tool before building Atlas." >&2; exit 2; }
done

npm --prefix "$repo_root/src/Atlas.Web" ci
npm --prefix "$repo_root/src/Atlas.Web" run build
dotnet publish "$repo_root/src/Atlas.Api/Atlas.Api.csproj" \
  --configuration Release --runtime "$runtime_id" --self-contained true \
  -p:AtlasStandalone=true -p:PublishSingleFile=true \
  -p:IncludeNativeLibrariesForSelfExtract=true -p:PublishTrimmed=false \
  -p:RestoreLockedMode=true -p:UseSharedCompilation=false -m:1 \
  --output "$publish_dir"

executable=Atlas
[[ "$runtime_id" == win-* ]] && executable=Atlas.exe
if [[ ! -f "$publish_dir/$executable" ]]; then
  echo "Publish did not produce $publish_dir/$executable." >&2
  exit 1
fi
echo "Standalone executable: $publish_dir/$executable"
echo 'Install Git on PATH and run the executable. Project expertise is stored in a separate Git repository under your application-data directory.'
