"""Development only. Run .tools/compare/bin/python scripts/generate_tables.py."""
import codecs
import encodings.aliases
import hashlib
import io
from pathlib import Path
import sys
import unicodedata

from gen_codec_tables import CODECS

assert sys.version_info[:3] == (3, 14, 11) and unicodedata.unidata_version == '16.0.0'
root = Path(__file__).resolve().parents[1]
src = root / 'src/ParquetService/Convert'
test = root / 'tests/ParquetService.Tests'

# Only store non-identity mappings. Test digests cover every scalar, including identities.
scalars = ''.join(chr(i) for i in range(0x110000) if not 0xd800 <= i <= 0xdfff)
with (src / 'unicode.tsv').open('w', encoding='utf8') as table:
    for c in scalars:
        digit = str(unicodedata.decimal(c, c))
        if c != c.casefold() or c != c.upper() or digit != c:
            print(c, c.casefold(), c.upper(), digit, sep='\t', file=table)
with (test / 'unicode-golden.tsv').open('w') as golden:
    for key, value in [('fold', scalars.casefold()), ('upper', scalars.upper()),
                       ('decimal', ''.join(str(unicodedata.decimal(c, c)) for c in scalars))]:
        print(key, hashlib.sha256(value.encode()).hexdigest(), sep='\t', file=golden)

single = """ascii charmap cp037 cp1006 cp1026 cp1125 cp1140 cp1250 cp1251 cp1252 cp1253
cp1254 cp1255 cp1256 cp1257 cp1258 cp273 cp424 cp437 cp500 cp720 cp737 cp775 cp850
cp852 cp855 cp856 cp857 cp858 cp860 cp861 cp862 cp863 cp864 cp865 cp866 cp869 cp874
cp875 hp-roman8 iso8859-1 iso8859-2 iso8859-3 iso8859-4 iso8859-5 iso8859-6 iso8859-7
iso8859-8 iso8859-9 iso8859-10 iso8859-11 iso8859-13 iso8859-14 iso8859-15 iso8859-16
koi8-r koi8-t koi8-u kz1048 mac-arabic mac-croatian mac-cyrillic mac-farsi mac-greek
mac-iceland mac-latin2 mac-roman mac-romanian mac-turkish palmos ptcp154 tis-620""".split()
multi = test / 'multi-byte.tsv'
samples = dict.fromkeys(tuple(line.split('\t')[:2]) for line in multi.read_text().splitlines())
samples.update(dict.fromkeys([('utf-16','4100'), ('utf-32','41000000'),
                              ('utf-8-sig','ef'), ('utf-8-sig','efbb')]))
with multi.open('w') as golden:
    for name, raw in samples:
        try:
            value = io.TextIOWrapper(io.BytesIO(bytes.fromhex(raw)), encoding=name, newline='').read().encode().hex()
        except UnicodeError:
            value = '-'
        print(name, raw, value, sep='\t', file=golden)

with (src / 'codecs.tsv').open('w') as table, (test / 'single-byte.tsv').open('w') as golden:
    for name in sorted(set(single) | set(CODECS) | {n for n, _ in samples}):
        modules = {m for m in [name.replace('-', '_'), 'latin_1'] if codecs.lookup(m).name == name}
        aliases = sorted(k for k, v in encodings.aliases.aliases.items() if k == k.lower() and v in modules)
        mapping = []
        if name in single:
            for i in range(256):
                try:
                    mapping.append(f'{ord(bytes([i]).decode(name)):04X}')
                except UnicodeError:
                    mapping.append('-')
            print(name, ' '.join(mapping), sep='\t', file=golden)
        print(name, ' '.join(sorted(modules)), ' '.join(aliases),
              'multi' if name in CODECS else ''.join('FFFF' if c == '-' else c for c in mapping), sep='\t', file=table)
