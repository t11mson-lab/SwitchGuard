$ErrorActionPreference = 'Stop'
$projectRoot = Split-Path -Parent $PSScriptRoot
if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) { throw 'Установите .NET 10 SDK x64: https://dotnet.microsoft.com/download/dotnet/10.0' }
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
Push-Location $projectRoot
try { & dotnet run --project src/SwitchGuard --no-launch-profile; if ($LASTEXITCODE -ne 0) { throw 'Не удалось запустить SwitchGuard.' } }
finally { Pop-Location }
