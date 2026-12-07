#!/usr/bin/env python3
"""Build the offline vendor table from the IEEE MA-L registry (hwdata oui.txt).

Usage: scripts/build-oui.py [/usr/share/hwdata/oui.txt]
Output: src/SwitchGuard/Data/oui.tsv.gz with lines "AABBCC<TAB>Vendor".
"""
from pathlib import Path
import gzip
import re
import sys

root = Path(__file__).resolve().parent.parent
source = Path(sys.argv[1] if len(sys.argv) > 1 else '/usr/share/hwdata/oui.txt')
suffix = re.compile(r'[,.]?\s+(?:Co\.?,?\s*)?(?:Ltd\.?|Inc\.?|Corp\.?|Corporation|LLC|GmbH|S\.?A\.?|AG|B\.?V\.?|Limited|Technologies|Technology)\.?$', re.I)
entries = {}
for line in source.read_text(encoding='utf-8', errors='replace').splitlines():
    match = re.match(r'^([0-9A-F]{2})-([0-9A-F]{2})-([0-9A-F]{2})\s+\(hex\)\s+(.+)$', line.strip())
    if not match:
        continue
    name = ' '.join(match.group(4).split())
    for _ in range(3):
        shorter = suffix.sub('', name).strip(' ,')
        if not shorter or shorter == name:
            break
        name = shorter
    entries[''.join(match.group(1, 2, 3))] = name[:48]
if len(entries) < 10000:
    raise SystemExit(f'Registry looks incomplete: {len(entries)} entries')
target = root / 'src/SwitchGuard/Data/oui.tsv.gz'
target.parent.mkdir(exist_ok=True)
body = ''.join(f'{k}\t{v}\n' for k, v in sorted(entries.items())).encode()
target.write_bytes(gzip.compress(body, 9, mtime=0))
print(target, len(entries), 'entries', target.stat().st_size, 'bytes')
