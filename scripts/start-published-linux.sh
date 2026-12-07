#!/usr/bin/env bash
set -euo pipefail
package_root="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
if [[ -n "${SWITCHGUARD_DOTNET:-}" ]]; then
  dotnet_bin="$SWITCHGUARD_DOTNET"
elif [[ -x "$HOME/.local/share/switchguard-dotnet/dotnet" ]]; then
  dotnet_bin="$HOME/.local/share/switchguard-dotnet/dotnet"
elif command -v dotnet >/dev/null; then
  dotnet_bin="$(command -v dotnet)"
else
  echo 'Нужен .NET 10 ASP.NET Core Runtime или .NET 10 SDK.' >&2
  exit 1
fi
cd "$package_root"
exec "$dotnet_bin" "$package_root/SwitchGuard.dll" "$@"
