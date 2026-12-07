#!/usr/bin/env python3
"""Package a complete win-x64 self-contained folder, including Web UI and native DLLs."""
from pathlib import Path
import datetime
import hashlib
import json
import shutil
import zipfile

root = Path(__file__).resolve().parent.parent
folder = root / 'artifacts/windows-portable'
required = ['SwitchGuard.exe', 'SwitchGuard.dll', 'SwitchGuard.runtimeconfig.json',
            'coreclr.dll', 'hostfxr.dll', 'hostpolicy.dll', 'switchguard_native.dll',
            'e_sqlite3.dll', 'Microsoft.AspNetCore.dll', 'wwwroot/index.html',
            'wwwroot/app.js', 'wwwroot/app.css', 'Data/oui.tsv.gz', 'Start-SwitchGuard.cmd', 'READ-ME.txt']
for name in required:
    if not (folder / name).is_file():
        raise SystemExit(f'Missing required portable file: {name}')
if b'level="asInvoker"' not in (folder / 'SwitchGuard.exe').read_bytes():
    raise SystemExit('Application manifest must use asInvoker (no elevation).')
config = json.loads((folder / 'SwitchGuard.runtimeconfig.json').read_text())['runtimeOptions']
if config.get('framework') or config.get('frameworks') or not config.get('includedFrameworks'):
    raise SystemExit('The publish output is not self-contained.')
# Retain redistribution notices beside the bundled runtime and libraries.
notices = folder / 'third-party'
notices.mkdir(exist_ok=True)
for framework in config['includedFrameworks']:
    package = framework['name'].lower() + '.runtime.win-x64'
    package_root = Path.home() / '.nuget/packages' / package / framework['version']
    for path in package_root.iterdir():
        if path.is_file() and ('license' in path.name.lower() or 'notice' in path.name.lower()):
            shutil.copyfile(path, notices / (package + '-' + path.name))
for path in (root / 'docs/third-party').glob('*.txt'):
    shutil.copyfile(path, notices / path.name)
archive = root / 'artifacts'  / ('SwitchGuard-Windows-x64-Portable-' + datetime.datetime.now().strftime('%Y%m%d-%H%M%S') + '.zip')
with zipfile.ZipFile(archive, 'w', zipfile.ZIP_DEFLATED) as z:
    for path in sorted(folder.rglob('*')):
        if path.is_file():
            if path.suffix.lower() in ('.obj', '.pdb', '.a', '.lib'):
                continue
            if path.name == 'secrets.json' or path.suffix.lower() in ('.db', '.jsonl'):
                raise SystemExit('Refusing to package local data: ' + str(path))
            z.write(path, Path('SwitchGuard') / path.relative_to(folder))
with zipfile.ZipFile(archive) as z:
    if z.testzip() is not None:
        raise SystemExit('Archive verification failed.')
digest = hashlib.sha256(archive.read_bytes()).hexdigest()
archive.with_suffix('.zip.sha256').write_text(digest + '  ' + archive.name + '\n')
print(str(archive))
print('bytes:', archive.stat().st_size)
print('sha256:', digest)
