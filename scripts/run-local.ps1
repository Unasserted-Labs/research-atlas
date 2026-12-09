$ErrorActionPreference = 'Stop'
$atlasRoot = Split-Path -Parent $PSScriptRoot
Set-Location $atlasRoot
if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) { throw '.NET 10 SDK is required.' }
if (-not (Get-Command npm -ErrorAction SilentlyContinue)) { throw 'Node.js 22+ and npm are required.' }
if (-not (Test-Path 'src/Atlas.Web/node_modules')) {
    npm --prefix src/Atlas.Web ci
    if ($LASTEXITCODE -ne 0) { throw 'npm ci failed.' }
}
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:ASPNETCORE_ENVIRONMENT = 'Development'
$atlasApi = Start-Process dotnet -ArgumentList @('run', '--project', 'src/Atlas.Api/Atlas.Api.csproj', '--no-launch-profile', '--urls', 'http://127.0.0.1:5188') -WorkingDirectory $atlasRoot -PassThru -NoNewWindow
Write-Host 'Research Atlas: http://127.0.0.1:5173 (API: http://127.0.0.1:5188)'
try { npm --prefix src/Atlas.Web run dev -- --host 127.0.0.1 }
finally { if (-not $atlasApi.HasExited) { Stop-Process -Id $atlasApi.Id -ErrorAction SilentlyContinue } }
