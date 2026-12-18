param(
    [ValidatePattern('^[a-z0-9]+(-[a-z0-9]+)+$')]
    [string] $Runtime = 'win-x64',
    [string] $OutputDirectory = ''
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$repoRoot = Split-Path -Parent $PSScriptRoot
if (-not $OutputDirectory) {
    $OutputDirectory = Join-Path $repoRoot "artifacts/standalone/$Runtime"
}
foreach ($requiredTool in @('dotnet', 'node', 'npm')) {
    if (-not (Get-Command $requiredTool -ErrorAction SilentlyContinue)) {
        throw "Install $requiredTool before building Atlas."
    }
}

& npm --prefix (Join-Path $repoRoot 'src/Atlas.Web') ci
if ($LASTEXITCODE -ne 0) { throw 'Frontend dependency installation failed.' }
& npm --prefix (Join-Path $repoRoot 'src/Atlas.Web') run build
if ($LASTEXITCODE -ne 0) { throw 'Frontend build failed.' }
& dotnet publish (Join-Path $repoRoot 'src/Atlas.Api/Atlas.Api.csproj') `
    --configuration Release --runtime $Runtime --self-contained true `
    -p:AtlasStandalone=true -p:PublishSingleFile=true `
    -p:IncludeNativeLibrariesForSelfExtract=true -p:PublishTrimmed=false `
    -p:RestoreLockedMode=true -p:UseSharedCompilation=false -m:1 `
    --output $OutputDirectory
if ($LASTEXITCODE -ne 0) { throw 'Standalone publish failed.' }

$executable = if ($Runtime.StartsWith('win-')) { 'Atlas.exe' } else { 'Atlas' }
$publishedExecutable = Join-Path $OutputDirectory $executable
if (-not (Test-Path -LiteralPath $publishedExecutable -PathType Leaf)) {
    throw "Publish did not produce $publishedExecutable."
}
& node (Join-Path $repoRoot 'scripts/package-git.mjs') $Runtime $OutputDirectory
if ($LASTEXITCODE -ne 0) { throw 'Bundling Git failed.' }
Write-Host "ATLAS package: $OutputDirectory. Keep the executable and atlas-git together."
