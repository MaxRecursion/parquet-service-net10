"""Development-only regressions from the second phase-a review."""
import base64
import json
import os
from pathlib import Path
import shutil
import struct
import subprocess
import sys
import tempfile
import xml.etree.ElementTree as ET

from scripts.review_cases import HEADER, M, MANIFEST, R, REL, SHEET, SST, STYLE, WB, archive, parts


def check_tools(root, folder):
    for path in ['scripts/__pycache__/module', 'scripts/module.pyc']:
        subprocess.run(['git', 'check-ignore', '-q', path], check=True)
    config = ET.parse(root/'nuget.config')
    sources = config.find('packageSources')
    assert [e.tag for e in sources] == ['clear', 'add']
    assert sources[1].attrib == {'key': 'nuget.org', 'value': 'https://api.nuget.org/v3/index.json'}
    mapping = config.find('packageSourceMapping')
    assert [e.tag for e in mapping] == ['clear', 'packageSource']
    assert mapping[1].get('key') == 'nuget.org' and mapping[1][0].get('pattern') == '*'
    assert '!nuget.config' in (root/'.dockerignore').read_text().splitlines()
    docker = (root/'Dockerfile').read_text().split('RUN dotnet restore')[0]
    assert any(line.startswith('COPY ') and 'nuget.config' in line for line in docker.splitlines())
    with tempfile.TemporaryDirectory(dir=folder) as tmp:
        d = Path(tmp)
        (d/'scripts').mkdir()
        (d/'.tools/dotnet').mkdir(parents=True)
        script = shutil.copy(root/'scripts/install_tools.sh', d/'scripts')
        for name, body in [('uname', 'if [ "$1" = -s ]; then echo Linux; else echo aarch64; fi'),
                           ('.tools/dotnet/dotnet', 'echo 10.0.405')]:
            (d/name).write_text('#!/bin/sh\n' + body + '\n')
            (d/name).chmod(0o755)
        p = subprocess.run(['bash', script], env=dict(os.environ, PATH=f"{tmp}:{os.environ['PATH']}"),
                           capture_output=True, text=True)
        assert p.returncode == 1 and '10.0.405' in p.stdout and 'kind, helm and kubectl' in p.stderr
    print('Python cache ignores, NuGet sources and simulated Linux arm64 installer verified')


def check_fixtures(directory, folder):
    # Test both the hand-built ZIPs and the final bytes (including deliberate corruption).
    # Skip header semantics here: some reader tests use a data row as the only row.
    negative = {
        'BrokenStructure', 'ChartsheetOnly', 'DoctypeRejectedInAnyPart', 'EntryLargerThanDeclared',
        'InvalidRunPropertiesInSharedAndInlineText', 'OtherWorksheetValidatesDimension', 'NoWorksheet', 'OverrideAlwaysDropsFirstCharacter',
        'ReferencesOutsideRootFail', 'WorkbookLoadChecksCrc', 'WorkbookLoadRejectsMalformedParts', 'XlsIsRejectedWithSaveAsHint',
        'XlsbIsRejected', 'Xlsx10AndF4PythonNumberTextAndCoordinates', 'Xlsx11UnsupportedCompressionIsInvalid',
        'Xlsx13StreamOrderAndRelaxedRoot', 'Xlsx2CrcAndSizeAreChecked', 'Xlsx2ShortReadOnlyRequiresCrc',
        'Xlsx5MissingSheetPrecedesNoWorksheets', 'Xlsx7MissingWorkbookTypeUsesOSError',
        'Xlsx8ValidateSkippedRows', 'XlsxCellsBeyondHeaderFail', 'Zip64UnsignedSizesCannotCancelTheLimit',
    }
    fixtures = sorted(directory.glob('*.xlsx'))
    assert len(list(directory.glob('CsvXlsxAndJsonGiveIdenticalParquet-*.xlsx'))) >= 3
    for source in fixtures:
        method = source.name.split('-')[0]
        out, report = folder/'fixture.parquet', folder/'fixture.json'
        report.unlink(missing_ok=True)
        flags = ['--sheet', 'Data'] if method in {'OtherWorksheetStopsAtDimension', 'WorkbookLoadChecksCrc',
                                                  'WorkbookLoadRejectsMalformedParts', 'XlsxValuesAndSheetChoice'} else []
        if method == 'ImplicitColumnsContinuePastZzz':
            flags = ['--types', 'text', '--memory-limit', '8192MiB']
        p = subprocess.run([sys.executable, '-m', 'parquet_service.convert', '--input', str(source), *flags,
                            '--format', 'xlsx', '--header', 'false', '--report', str(report), '--output', str(out)],
                           capture_output=True, timeout=90)
        error = json.loads(report.read_text()).get('error', {})
        if method == 'XlsxCellsBeyondHeaderFail':
            assert error.get('code') == 'xlsx_cells_beyond_header', (method, error)
        if p.returncode:
            assert method in negative, (method, error)
            if 'TypeError' in error['message']:
                assert method == 'InvalidRunPropertiesInSharedAndInlineText', (method, error)
    print(f'Python converter checked {len(fixtures)} XLSX test fixtures including intentional invalid inputs')


def declared(files, size):
    # The last entry has no existing extra fields. Insert its ZIP64 length before EOCD.
    raw = bytearray(archive({**files, 'docProps/app.xml': '<app/>'}))
    central = raw.rindex(b'PK\x01\x02')
    end = raw.rindex(b'PK\x05\x06')
    struct.pack_into('<I', raw, central + 24, 0xffffffff)
    struct.pack_into('<H', raw, central + 30, 12)
    struct.pack_into('<I', raw, end + 12, struct.unpack_from('<I', raw, end + 12)[0] + 12)
    raw[end:end] = struct.pack('<HHQ', 1, 8, size)
    return raw


def second_review(check):
    simple = b'a\n1\n'
    for flag, token in [('--sheet', '-h'), ('--sheet', '--help'), ('--sheet', '--hel'),
                        ('--job-id', '--hel'), ('--job-id', '-h 1'), ('--job-id', '--sheet=a b'),
                        ('--job-id', '-h'), ('--date-format', '--hel'), ('--date-format', '--help')]:
        sheet = flag == '--sheet'
        check('missing value ' + token, archive(parts()) if sheet else simple, 'xlsx' if sheet else 'csv',
              extra=[flag, token], no_report=2, diagnostic=b'expected one argument')
    for token in ['--help=x', '--hel=x', '-h=x']:
        check(token, simple, extra=[token], no_report=2, diagnostic=b'ignored explicit argument')
    check('help after error', simple, extra=['--threads', 'abc', '--help'], no_report=2, diagnostic=b'invalid int')
    check('short help', simple, extra=['-hx'], no_report=0)
    check('end options', simple, extra=['--', '--help'], no_report=2, diagnostic=b'unrecognized arguments')
    for path in ['out.parquet', '.convert']:
        result = check('permission ' + path, simple, link=path)
        assert result.error['message'] == 'PermissionException inside the converter.'
    for opts in [{}, dict(columns='{"b":"DATE"}')]:
        check('custom date', b'a,b\n1,2024-31-01\n2,2024-12-01\n', date_format='%Y-%d-%m',
              fix=(3, 0, 'DATE', ['2024-01-31', '2024-12-01']), **opts)
    check('custom timestamp', b'a,b\n1,2024-31-01 10:00\n', timestamp_format='%Y-%d-%m %H:%M',
          fix=(3, 0, 'TIMESTAMP', ['2024-01-31 10:00:00']))
    check('invalid custom date', b'a,b\n1,2024-32-01\n', date_format='%Y-%d-%m', columns='{"b":"DATE"}')
    for tail in ['80', 'ff', '8030', 'ff3081', '800a']:
        suffix = bytes.fromhex(tail)
        raw = b'a,b\n1,2,3\n'.ljust(8192-len(suffix), b'q') + suffix + b'\n'
        check('GB18030 ' + tail, raw, encoding='gb18030')
        check('GB18030 JSON ' + tail, json.dumps(dict(data=base64.b64encode(raw).decode(), encoding='base64')).encode(),
              'json', encoding='gb18030')
    check('GB18030 field count control', b'a,b\n1,2,3\n'.ljust(8190, b'q') + b'\x80\n', encoding='gb18030')
    check('GB18030 malformed', b'a,b\n"x"y\n'.ljust(8191, b'q') + b'\xff\n', encoding='gb18030')
    for prefix in [b'a\n"x"y\n', b'a\n1,2\n']:
        for lead in ['c3', 'e1', 'e180', 'f0', 'f09f', '']:
            suffix = b'\n' + bytes.fromhex(lead) + b'\xed\xa0'
            check('ED A0 after ' + lead, prefix.ljust(8192-len(suffix), b'z') + suffix + b'\n')
    for end in [b'\r', b'\n', b'\r\n']:
        check('quoted cell limit', b'a\n"' + b'x' * 1048576 + end + b'y' * 20000 + b'\xff\n')
    for cell in [b',b', b',']:
        check('wide first header', b'a' + cell * 1048576 + b'\n1' + b',' * 1048576 + b'\n')
    check('wide first data', b'a' + b',b' * 1048576 + b'\n', header='false')

    def large(path):
        with path.open('wb') as f:
            f.write(b'a,b\n')
            for i in range(200):
                f.write(b'%d,' % i + b'y' * 250000 + b'\n')
    check('50 MB long cells', large)
    def first(path):
        with path.open('wb') as f:
            for i in range(128):
                f.write((b',' if i else b'') + b'x' * 1000000)
            f.write(b'\n1' + b','*127 + b'\n')
    check('128 MB first data record', first, header='false')

    def header(path):
        with path.open('wb') as f:
            for i in range(16):
                if i: f.write(b',')
                f.write(f'h{i}'.encode().ljust(1000000, b'x'))
            f.write(b'\n' + b',' * 15 + b'1\n')
    check('16 MB header', header)

    def book(name, files, **kwargs):
        check(name, archive(files) if isinstance(files, dict) else files, 'xlsx', **kwargs)
    for size in [2**62, 2**63-1, 2**63, 2**64-1]:
        book('ZIP64 ' + str(size), declared(parts(), size))
    os.environ['XLSX_MAX_UNCOMPRESSED_BYTES'] = '1000000'
    try:
        book('ZIP64 bypass', declared(parts(HEADER+'<row><c><v>1</v></c></row>'*40000), 2**63))
    finally:
        del os.environ['XLSX_MAX_UNCOMPRESSED_BYTES']
    for key in [WB, SST]:
        files = parts()
        files[MANIFEST] = files[MANIFEST].replace('/'+key, key)
        book('missing slash ' + key, files)
    for encoding in ['utf-8-sig', 'utf-16']:
        files = parts()
        files[SHEET] = ('<?xml version="1.1"?>' + files[SHEET]).encode(encoding)
        book('XML 1.1 ' + encoding, files)
    for descriptor in [True, False]:
        raw = bytearray(archive(parts()))
        central = raw.rindex(SHEET.encode()) - 46
        local = raw.index(SHEET.encode()) - 30
        size = struct.unpack_from('<I', raw, central + 24)[0]
        struct.pack_into('<I', raw, central + 24, size+1000)
        if descriptor:
            raw[local+6] |= 8
        else:
            struct.pack_into('<I', raw, local+22, size+1000)
        book('overstated size', raw)
    files = parts(HEADER + '<row><c s=""><v>46024</v></c></row>')
    files[STYLE] = files[STYLE].replace('numFmtId="0"', 'numFmtId="14"')
    book('empty style', files)
    for key in ['docProps/core.xml', 'docProps/custom.xml', 'xl/worksheets/_rels/sheet1.xml.rels']:
        book('load ' + key, {**parts(), key: '<a><b></a>'})
    book('non-XML core', {**parts(), 'docProps/core.xml': 'not xml'})
    book('invalid core date', {**parts(), 'docProps/core.xml': '<coreProperties><created>bad</created></coreProperties>'})
    other = 'xl/worksheets/sheet2.xml'
    files = parts()
    files[WB] = files[WB].replace('</sheets>', '<sheet name="Two" sheetId="2" r:id="r2"/></sheets>')
    files[REL] = files[REL].replace('</Relationships>', f'<Relationship Id="r2" Type="{R}/worksheet" Target="worksheets/sheet2.xml"/></Relationships>')
    files[other] = files[SHEET]
    for key in ['docProps/core.xml', 'xl/theme/theme1.xml', other, 'docProps/app.xml']:
        raw = bytearray(archive({key: '<a/>', **files}))
        struct.pack_into('<I', raw, raw.rindex(key.encode())-46+16, 12345)
        book('CRC ' + key, raw)
    book('malformed dimension', {**files, other: files[other].replace('<sheetData>', '<dimension ref="A1:B"/><sheetData>')})
    for dim in ['', '<dimension ref="A1"/>']:
        bad = f'<worksheet xmlns="{M}">{dim}<sheetData><row><c></row></sheetData></worksheet>'
        book('other sheet', {**files, other: bad})
        book('first sheet', {**files, SHEET: bad}, sheet='Two')
    for mode in ['inline', 'shared']:
        for prop, broken in [('<u val="bogus"/>', False), ('<color rgb="nothex"/>', False),
                             ('<sz val="big"/>', True), ('<rPh><t>x</t></rPh>', True),
                             ('<rPh sb="0" eb="1"><t>x</t></rPh>', False)]:
            text = '<t>abc</t>'+prop if prop.startswith('<rPh') else f'<r><rPr>{prop}</rPr><t>abc</t></r>'
            files = (parts(HEADER+f'<row><c t="inlineStr"><is>{text}</is></c></row>') if mode == 'inline'
                     else parts(HEADER+'<row><c t="s"><v>0</v></c></row>', f'<si>{text}</si>'))
            book('rich ' + mode + ' ' + prop, files, fix=(3, 2, 'xlsx_invalid') if broken else None)
    for location in ['unused', 'before', 'after']:
        files = parts()
        pad = ' ' * (8 << 20)
        if location == 'unused':
            files['xl/unused.xml'] = pad + '<a/>'
        else:
            files[SHEET] = pad + files[SHEET] if location == 'before' else files[SHEET] + pad
        book('whitespace ' + location, files)
