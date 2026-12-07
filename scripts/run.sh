#!/usr/bin/env bash
set -euo pipefail
project_root="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/.." && pwd)"
if [[ -n "${SWITCHGUARD_DOTNET:-}" ]]; then
  dotnet_bin="$SWITCHGUARD_DOTNET"
elif [[ -x "$HOME/.local/share/switchguard-dotnet/dotnet" ]]; then
  dotnet_bin="$HOME/.local/share/switchguard-dotnet/dotnet"
elif command -v dotnet >/dev/null && dotnet --list-sdks | grep -q '^10\.'; then
  dotnet_bin="$(command -v dotnet)"
else
  echo 'Нужен .NET 10 SDK. На Arch: sudo pacman -S dotnet-sdk aspnet-runtime gcc' >&2
  exit 1
fi
command -v g++ >/dev/null || { echo 'Нужен g++ (пакет gcc).' >&2; exit 1; }
export DOTNET_CLI_TELEMETRY_OPTOUT=1
cd "$project_root"
exec "$dotnet_bin" run --project src/SwitchGuard --no-launch-profile "$@"
