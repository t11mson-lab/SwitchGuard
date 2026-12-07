#!/usr/bin/env bash
set -euo pipefail
project_root="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/.." && pwd)"
output="${1:?Output directory is required}"
mkdir -p "$output"
# This small C++ library uses no CRT/STL APIs and requires no Windows SDK.
# Clang emits MS x64 ABI COFF; GNU ld links a PE32+ DLL with a C export.
clang++ --target=x86_64-pc-windows-msvc -std=c++17 -O2 -Wall -Wextra -Werror \
  -ffreestanding -fno-exceptions -fno-rtti -fno-stack-protector -fno-builtin \
  -c "$project_root/native/mac.cpp" -o "$output/mac-win.obj"
# GNU PE ld expects a .def file, not clang's MSVC /EXPORT directives.
llvm-objcopy --remove-section=.drectve "$output/mac-win.obj" "$output/mac-win-clean.obj"
ld -mi386pep --dll --entry=0 --dynamicbase --nxcompat --high-entropy-va \
  --enable-reloc-section --no-insert-timestamp --major-subsystem-version=6 --minor-subsystem-version=0 \
  -o "$output/switchguard_native.dll" "$output/mac-win-clean.obj" "$project_root/native/switchguard_native.def"
