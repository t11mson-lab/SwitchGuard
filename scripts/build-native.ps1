param([Parameter(Mandatory=$true)][string]$OutputDirectory)
$ErrorActionPreference = 'Stop'
$source = Join-Path (Split-Path -Parent $PSScriptRoot) 'native\mac.cpp'
New-Item -ItemType Directory -Force -Path $OutputDirectory | Out-Null
$output = (Resolve-Path -LiteralPath $OutputDirectory).Path
$cl = Get-Command cl.exe -ErrorAction SilentlyContinue
if ($cl) {
  & $cl.Source /nologo /LD /MT /EHsc /std:c++17 /O2 /W4 /WX $source "/Fe:$output\switchguard_native.dll" "/Fo:$output\mac.obj" /link "/IMPLIB:$output\switchguard_native.lib"
} else {
  $vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
  if (-not (Test-Path -LiteralPath $vswhere)) { throw 'Нужны Visual Studio Build Tools: компонент Desktop development with C++ и Windows SDK.' }
  $installation = & $vswhere -latest -products '*' -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
  if (-not $installation) { throw 'В Build Tools отсутствует C++ x64 toolset.' }
  $vcvars = Join-Path $installation 'VC\Auxiliary\Build\vcvars64.bat'
  $command = 'call "{0}" >nul && cl.exe /nologo /LD /MT /EHsc /std:c++17 /O2 /W4 /WX "{1}" /Fe:"{2}\switchguard_native.dll" /Fo:"{2}\mac.obj" /link /IMPLIB:"{2}\switchguard_native.lib"' -f $vcvars,$source,$output
  & $env:ComSpec /d /s /c $command
}
if ($LASTEXITCODE -ne 0) { throw 'Сборка C++ завершилась с ошибкой.' }
