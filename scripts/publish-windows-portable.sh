#!/usr/bin/env bash
set -euo pipefail
project_root="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/.." && pwd)"
if [[ -n "${SWITCHGUARD_DOTNET:-}" ]]; then
  dotnet_bin="$SWITCHGUARD_DOTNET"
elif [[ -x "$HOME/.local/share/switchguard-dotnet/dotnet" ]]; then
  dotnet_bin="$HOME/.local/share/switchguard-dotnet/dotnet"
else
  dotnet_bin="$(command -v dotnet)"
fi
cd "$project_root"
"$dotnet_bin" publish src/SwitchGuard -c Release -r win-x64 --self-contained true \
  -p:CrossCompileWindows=true -p:PublishSingleFile=false -p:DebugType=None -p:DebugSymbols=false \
  -o artifacts/windows-portable
cp scripts/Start-SwitchGuard.cmd artifacts/windows-portable/Start-SwitchGuard.cmd
cp docs/WINDOWS-PORTABLE.txt artifacts/windows-portable/READ-ME.txt
cp docs/HARDWARE-VALIDATION.md artifacts/windows-portable/HARDWARE-VALIDATION.md
python3 scripts/package-windows-portable.py
