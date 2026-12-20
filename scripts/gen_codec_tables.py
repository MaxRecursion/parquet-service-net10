"""Development only. Run .tools/compare/bin/python scripts/gen_codec_tables.py."""
import codecs
import gzip
from pathlib import Path
import random
import struct
import sys
import zlib

CODECS = """big5 big5hkscs cp932 cp949 cp950 euc_jp euc_jis_2004 euc_jisx0213
euc_kr gb2312 gbk johab shift_jis shift_jis_2004 shift_jisx0213""".split()
ROOT = Path(__file__).resolve().parents[1]
TABLES = ROOT / 'src/ParquetService/Convert/CodecTables'
GOLDEN = ROOT / 'tests/ParquetService.Tests/codec-golden.tsv.gz'
INVALID = 0xffffffff
NEXT = 0xffff0000


def generate(name):
    decoder = codecs.getincrementaldecoder(name)()

    def decode(raw, final=True):
        decoder.reset()
        try:
            return decoder.decode(raw, final=final)
        except UnicodeDecodeError:
            return None

    # Each prefix has a row indexed by the next byte. Leaves pack one or two
    # UTF-16 code units. FFFF in the high half marks an error or another row.
    rows = []
    units = {}

    def new_row(default=INVALID):
        rows.append([default] * 256)
        assert len(rows) < 65536
        return NEXT | (len(rows) - 1)

    def leaf(raw, text):
        units[raw] = text
        value = int.from_bytes(text.encode('utf-16-le'), 'little')
        assert value < NEXT
        return value

    # Discover the allowed bytes at each jamo position using the spelling of 각.
    syllable = bytes.fromhex('a4d4a4a1a4bfa4a1')
    if name == 'euc_kr':
        jamo = {i: [b for b in range(256) if decode(syllable[:i] + bytes([b]) + syllable[i+1:])]
                for i in range(2, 8)}

    def hangul(prefix, fallback):
        # EUC-KR's A4 D4 filler introduces three A4-prefixed jamo, including
        # A4 D4 for an empty final consonant. Even bad bytes wait until byte 8.
        index = new_row(fallback[len(prefix)])
        row = rows[-1]
        for b in jamo[len(prefix)]:
            raw = prefix + bytes([b])
            if len(raw) == 8:
                row[b] = leaf(raw, decode(raw))
            else:
                row[b] = hangul(raw, fallback)
        return index

    def visit(prefix):
        index = new_row()
        row = rows[-1]
        for b in range(256):
            raw = prefix + bytes([b])
            text = decode(raw)
            if text is not None:
                # Never extend a complete character, even if it produces two scalars.
                row[b] = leaf(raw, text)
            elif decode(raw, final=False) == '':
                if name == 'euc_kr' and raw == b'\xa4\xd4':
                    fallback = {7: INVALID}
                    for depth in range(6, 1, -1):
                        fallback[depth] = new_row(fallback[depth + 1])
                    row[b] = hangul(raw, fallback)
                else:
                    assert len(raw) < 3
                    row[b] = visit(raw)
        return index

    visit(b'')
    # Check all pairs, including the ones pruned at a complete one-byte prefix.
    for n in range(65536):
        raw = n.to_bytes(2)
        text = decode(raw)
        if raw[:1] in units:
            tail = units.get(raw[1:])
            assert text == (units[raw[:1]] + tail if tail else None)
        else:
            assert text == units.get(raw)
    data = struct.pack('<I', len(rows)) + b''.join(struct.pack('<256I', *row) for row in rows)
    (TABLES / f'{name}.zlib').write_bytes(zlib.compress(data, 9))
    print(name, len(units), 'units,', len(data), 'bytes expanded')
    return units


def golden(name, units):
    rng = random.Random(31411)
    multi = [raw for raw in units if len(raw) > 1]
    samples = dict.fromkeys(bytes([b]) for b in range(256))
    for b in range(256):
        lead = bytes([b])
        if lead in units:
            continue
        valid = [raw for raw in multi if raw.startswith(lead)]
        if valid:
            samples[rng.choice(valid)] = None
        samples[b'A\r\n' + lead + b'\n'] = None
    for raw, text in units.items():
        if len(text) > 1 or len(raw) > 2 and rng.randrange(100) == 0:
            samples[raw] = None
            for i in range(1, len(raw)):
                samples[raw[:i]] = None
    while len(samples) < 2048:
        raw = b''.join(rng.choices(multi, k=rng.randint(1, 4)))
        raw += rng.choice([b'A', b'\r', b'\n', b'\r\n', b''])
        raw += rng.choice([rng.randbytes(rng.randint(1, 6)), rng.choice(multi)])
        samples[raw] = None
    for raw in samples:
        try:
            result = raw.decode(name).encode().hex()
        except UnicodeDecodeError as error:
            result = f'-{error.start}'
        yield f'{name}\t{raw.hex()}\t{result}\n'


if __name__ == '__main__':
    assert sys.version_info[:3] == (3, 14, 11)
    TABLES.mkdir(exist_ok=True)
    lines = ''.join(line for name in CODECS for line in golden(name, generate(name)))
    GOLDEN.write_bytes(gzip.compress(lines.encode(), compresslevel=9, mtime=0))
    print(sum(p.stat().st_size for p in TABLES.glob('*.zlib')), 'table bytes,',
          GOLDEN.stat().st_size, 'golden bytes,', lines.count('\n'), 'samples')
