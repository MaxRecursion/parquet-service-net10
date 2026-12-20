#!/usr/bin/env bash
# Development only. Run after make check. Create .tools/compare with Python 3.14.11
# and install duckdb==2.0.1 openpyxl==3.1.5 defusedxml==0.7.1 pytest.
set -euo pipefail
cd "$(dirname "$0")/.."
export PYTHONDONTWRITEBYTECODE=1 DOTNET_ROOT="$PWD/.tools/dotnet"
# Optional smoke check after make build. No Python installation in the image.
if [[ ${1:-} == --container ]]; then
  image=parquet-net10:local
  docker image inspect --format '{{.Os}}/{{.Architecture}} {{.Size}} bytes {{.Config.User}} {{.Config.Entrypoint}}' "$image"
  docker run --rm --name parquet-net10-scratch --entrypoint sh "$image" -ec 'stat -c "%u:%g %a" /scratch; test -w /scratch && test "$(id -u):$(id -g)" = "10001:10001" && test "$ASPNETCORE_HTTP_PORTS" = "8000"'
  mkdir -p .work
  work=$(mktemp -d "$PWD/.work/container.XXXXXX")
  export TMPDIR="$work"
  # The app runs as 10001 on the bind mount. Restore private access afterwards.
  trap 'chmod 700 "$work"' EXIT
  chmod 777 "$work"
  HOME="$work" .tools/compare/bin/python - <<'PY'
from openpyxl import Workbook
from pathlib import Path
import os
folder=Path(os.environ['HOME'])
(folder/'input.csv').write_text('id,name,flag\n1,Zoë,true\n2,😀,false\n')
book=Workbook()
for row in [['id','name','flag'],[1,'Zoë',True],[2,'😀',False]]:
    book.active.append(row)
book.save(folder/'input.xlsx')
PY
  for fmt in csv xlsx; do
    docker run --rm --name "parquet-net10-$fmt" --network none --memory=1g \
      -v "$work:/case" "$image" convert \
      --input "/case/input.$fmt" --format "$fmt" \
      --output "/case/$fmt.parquet" --report "/case/$fmt.json" --job-id J --source-sha256 S
  done
  HOME="$work" .tools/compare/bin/python - <<'PY'
import duckdb, json, os
from pathlib import Path
db=duckdb.connect()
for fmt in ('csv','xlsx'):
    path=Path(os.environ['HOME'])/fmt
    report=json.loads(path.with_suffix('.json').read_text())
    assert report['ok'] and report['rows']==2
    f=[str(path.with_suffix('.parquet'))]
    assert db.execute('select * from read_parquet(?)',f).fetchall()==[(1,'Zoë',True),(2,'😀',False)]
    assert [t[1] for t in db.execute('describe select * from read_parquet(?)',f).fetchall()]==['BIGINT','VARCHAR','BOOLEAN']
    assert db.execute('select distinct compression from parquet_metadata(?)',f).fetchall()==[('ZSTD',)]
    assert dict(db.execute('select decode(key),decode(value) from parquet_kv_metadata(?)',f).fetchall())=={'job_id':'J','source_sha256':'S','service_version':'0.1.0'}
    print(fmt, 'schema, 2 rows, ZSTD, KV verified')
PY
  # Run proof 1, proof 2 and the extension/COPY probe against the published app.
  # DuckDB attempts native threads up to the OS limit for the huge --threads repro.
  docker run --rm --name parquet-net10-tests --pids-limit 256 --network none --entrypoint sh \
    -v "$PWD/tests/ParquetService.Tests/bin/Debug/net10.0:/tests:ro" "$image" -ec '
      cd /scratch
      cp /tests/*.dll /tests/*.json /tests/*.tsv /tests/*.xlsx .
      cp /app/* .
      printf "a\n1\n" > threads.csv
      ./parquet-service convert --input threads.csv --format csv --threads 99999999999 \
        --report threads.json --output threads.parquet
      test -s threads.parquet
      dotnet ParquetService.Tests.dll -noColor
    '
  exit 0
fi

mkdir -p .work
export XLSX_FIXTURES
XLSX_FIXTURES=$(mktemp -d "$PWD/.work/fixtures.XXXXXX")
trap 'rm -rf "$XLSX_FIXTURES"' EXIT
make test
export HOME="$PWD/.work/compare" TMPDIR="$PWD/.work/compare"
export PYTHONPATH="$PWD/.port/python/src:$PWD/.port/python:$PWD/.work/compare"
# The source checkout uses importlib.metadata.version, even when run from source.
mkdir -p .work/compare/parquet_service-0.1.0.dist-info
printf 'Name: parquet-service\nVersion: 0.1.0\n' >.work/compare/parquet_service-0.1.0.dist-info/METADATA
.tools/compare/bin/python -u - <<'PY'
import base64, csv, io, json, os, random, subprocess, sys, zipfile
from pathlib import Path
import duckdb, openpyxl
from tests.conftest import Result
import parquet_service
assert Path(parquet_service.__file__).resolve().is_relative_to(Path.cwd()/'.port/python/src')
assert duckdb.__version__ == '2.0.1' and openpyxl.__version__ == '3.1.5'
from tests.unit import test_fidelity as fidelity, test_formats_equal as formats
from tests.unit.test_json_reader import test_malformed_json_fails_with_a_code as malformed

root = Path.cwd()
app = root / 'src/ParquetService/bin/Debug/net10.0/parquet-service'
folder = root / '.work/compare'
db = duckdb.connect(config={'threads': 2})
db.execute("SET TimeZone = 'UTC'")
matches, differences, failures = 0, [], []
label = ''
def compare(data, fmt='csv', *, fix=None, extra=(), no_report=None, diagnostic=None, link=None, **options):
    global matches
    number = matches + len(differences) + len(failures)
    case = folder / str(number)
    case.mkdir(exist_ok=True)
    source = case / 'input'
    if callable(data):
        data(source)
    else:
        if data is None: source.unlink(missing_ok=True)
        else: source.write_bytes(data)
    reports, outputs, errors = [], [], []
    args = ['--input', str(source), '--format', fmt, '--memory-limit', '512MiB',
            '--job-id', "sample'job", '--source-sha256', '1234']
    for key, value in options.items():
        args.extend(['--' + key.replace('_', '-'), value])
    for name, prefix in [('python',[sys.executable,'-m','parquet_service.convert']), ('net',[str(app),'convert'])]:
        out, report = case/(name+'.parquet'), case/(name+'.json')
        if link:
            job = case/name/'job'
            job.mkdir(parents=True, exist_ok=True)
            outside = job.parent/'outside'
            outside.mkdir(exist_ok=True)
            out = job/'out.parquet'
            target = job/link
            target.unlink(missing_ok=True)
            target.symlink_to(outside if link == '.convert' else outside/'target.parquet')
        else:
            out.unlink(missing_ok=True)
        report.unlink(missing_ok=True)
        if no_report == 1: report = case/'missing'/report.name
        process = subprocess.run([*prefix,*args,'--output',str(out),'--report',str(report),*extra],
                                 cwd=case, capture_output=True, timeout=180)
        if link:
            assert not (outside/'target.parquet').exists()
            target.unlink(missing_ok=True)
        if no_report is not None:
            assert process.returncode == no_report and not report.exists(), (name, label, process)
            if no_report == 1: assert out.exists()
            elif no_report == 0: assert b'usage:' in process.stdout
            else: assert (diagnostic or b'ambiguous option') in process.stderr and not out.exists(), (label, name)
            continue
        assert report.exists(), (label, name, process)
        body = json.loads(report.read_bytes())
        # Also check field order, indentation, literal Unicode and float formatting.
        assert report.read_text() == json.dumps(body,ensure_ascii=False,indent=2), (label,name)
        for key in ('timings','service_version'):
            body.pop(key,None)
        if process.returncode == 3 and not fix:
            where = body['error'].pop('where')
            if name == 'net':
                assert 0 < len(where) <= 6 and all('.cs:' in frame for frame in where), where
            raw_error = process.stderr.splitlines()[-1]
            error = json.loads(raw_error)
            assert raw_error == json.dumps(error).encode()
            assert error.pop('where') == where
            errors.append(error)
        elif process.returncode == 2 and not fix:
            errors.append(process.stderr.splitlines()[-1])
        reports.append((process.returncode,body))
        outputs.append(str(out))
    if no_report is not None:
        matches += 1
        return
    code, body = reports[0]
    schema = {c['name']: c['type'] for c in body.get('schema',[])}
    rows = []
    def query(sql, path):
        return db.execute(sql,[path]).fetchall()
    if fix and fix[1] == 0:
        # §4.4. Inspect actual typed values when the reference crashes before COPY.
        assert code == 3 and body['error']['message'] == 'ConversionException inside the converter.'
        assert reports[1][0] == 0 and reports[1][1]['schema'][-1]['type'] == fix[2]
        assert [str(row[-1]) for row in query('SELECT * FROM read_parquet(?)', outputs[1])] == fix[3]
        differences.append(label)
        return
    if fix:
        ok = (code, reports[1][0], reports[1][1]['error']['code']) == fix
        if label == 'XLSX-13 stream order':
            ok &= '(ParseError)' in body['error']['message'] and body != reports[1][1]
        if ok: differences.append(label)
    else:
        ok = json.dumps(reports[0]) == json.dumps(reports[1]) and code in (0,2,3) and (not errors or errors[0] == errors[-1])
        if ok and code == 0:
            for sql in ('DESCRIBE SELECT * FROM read_parquet(?)', 'SELECT * EXCLUDE(file_name) FROM parquet_schema(?)',
                        "SELECT decode(key),decode(value) FROM parquet_kv_metadata(?) WHERE decode(key) != 'service_version' ORDER BY 1",
                        'SELECT DISTINCT compression FROM parquet_metadata(?) ORDER BY 1'):
                ok &= query(sql,outputs[0]) == query(sql,outputs[1])
            a,b = db.cursor(),db.cursor()
            for cur,path in zip((a,b),outputs):
                cur.execute('SELECT * FROM read_parquet(?)',[path])
            while True:
                batch = a.fetchmany(2048)
                ok &= batch == b.fetchmany(2048)
                if not batch: break
                if body['rows'] < 1000: rows.extend(batch)
            a.close()
            b.close()
        if ok:
            if code == 3: differences.append(label + ' (where)')
            else: matches += 1
    if not ok:
        print('mismatch',number,label, [r[0] for r in reports])
        failures.append(number)
    return Result(Path(outputs[0]),code,body,rows,schema)

# Reuse the actual fidelity fixtures and assertions. Stream the large case.
for label, fn in vars(fidelity).items():
    if not label.startswith('test_') or 'convert' not in fn.__code__.co_varnames: continue
    if '300000' in label:
        def large(path):
            with path.open('w') as f:
                f.write('id,value\n')
                for i in range(1,300001): f.write(f'{i},{i*3}\n')
                f.write('300001,N/A\n')
        assert compare(large).report['rows'] == 300001
    elif 'suggests_delimiter' in label:
        for sep,param in [(b';','delimiter=;'),(b'\t','delimiter=tab')]: fn(compare,sep,param)
    elif 'uncompressed_cap' in label:
        import pytest
        with pytest.MonkeyPatch.context() as patch: fn(compare,patch)
    else: fn(compare)
label = 'metadata'
compare(b'a\n1\n')
label = 'format equality'
formats.test_csv_xlsx_and_json_give_identical_parquet(compare)
for raw,code in malformed.pytestmark[0].args[1]:
    label = code
    compare(raw,'json')
for name in sorted({line.split('\t')[0] for path in (root/'tests/ParquetService.Tests').glob('*-byte.tsv')
                    for line in path.read_text().splitlines()}):
    label = name
    sample = next(s for s in 'é文ЯกA' if s.encode(name,errors='ignore'))
    compare(f'id,n\n1,{sample}\n'.encode(name),encoding=name)
    if name.startswith('cp125'): compare(b'id\n\x81\n',encoding=name)
from scripts.gen_codec_tables import CODECS
spellings = {row.split()[0]: row.split()[1:] for row in (root/'.port/python-text-codecs.tsv').read_text().splitlines()
             if row and not row.startswith('#')}
for name in CODECS:
    label = name + ' ASCII'
    compare(b'a\n1\n', encoding=name)
    data = '名,年\r\n中文,日\r\n'.encode(name)
    for alias in spellings[name]:
        label = name + ' via ' + alias
        result = compare(data, encoding=alias, types='text')
        assert result.rows == [('中文', '日')], label
    label = name + ' base64'
    envelope = json.dumps(dict(encoding='base64', data=base64.b64encode(data).decode())).encode()
    assert compare(envelope, 'json', encoding=name).rows == [('中文', '日')]
    lead = data[:1]
    for suffix in [lead + b'\n', lead]:
        label = name + ' invalid ' + suffix.hex()
        error = compare(data + suffix, encoding=name).error
        assert (error['code'], error['line']) == ('invalid_encoding', 3)
    unit = '文'.encode(name)
    if name in ('euc_jp', 'euc_jis_2004', 'euc_jisx0213'):
        unit = bytes.fromhex('8fa2af')
    if name == 'euc_kr':
        unit = bytes.fromhex('a4d4a4a1a4bfa4a1')
    label = name + ' split unit'
    value = b'a\n'.ljust(8191, b'x') + unit + b'\n'
    assert compare(value, encoding=name).rows == [('x'*8189 + unit.decode(name),)]
    label = name + ' incomplete prefix at window end'
    compare(b'a\n"x"y\n'.ljust(8191, b'x') + lead + b'\n', encoding=name)
label = 'big5-tw'
compare('名\n文\n'.encode('big5'), encoding='big5-tw')
for label, data, opts in [
    ('all','名,flag,n,f,day,ts,tz,empty\nZoë😀,true,-5,1e-05,2026-02-01,2026-02-01 12:30,2026-02-01T12:30Z,\n,,,,,,,\n',{}),
    ('decimal','A,b,c\n0.32,1,2\n',{'columns':'{"a":"decimal(2,2)","b":"DECIMAL(3,0)","c":"INTEGER"}'}),
    ('duplicate','Straße,STRASSE\n1,2\n',{}), ('unicode override','Straße\n001\n',{'columns':'{"STRASSE":"bigint"}'}),
    ('timestamp','day\n31/12/2026 03:04\n',{'timestamp_format':'%d/%m/%Y %H:%M'}),
    ('bad format','n\n1\n',{'date_format':'%Q'}), ('empty','\n,\n',{}), ('header','a,b\n',{}),
    ('offset','t\n2026-12-31T23:59:59-04:30\n2026-12-31T23:59:59Z\n',{}),
    ('mixed','t\n2026-12-31T23:59:59\n2026-12-31T23:59:59Z\n',{})]:
    compare(data.encode(),**opts)
    for mode in ('text','base64'):
        payload = data if mode=='text' else base64.b64encode(data.encode()).decode()
        compare(json.dumps(dict(data=payload,encoding=mode)).encode(),'json',**opts)
    book = openpyxl.Workbook()
    for row in csv.reader(io.StringIO(data)): book.active.append(row)
    compare(book.save,'xlsx',**opts)
label = 'excel numeric styles'
book = openpyxl.Workbook()
book.active.append(['id','d','dt','elapsed'])
for i in (0, .5, 59, 60, 61, 46024.0000001):
    book.active.append([1,i,i,i])
    for cell,style in zip(book.active[book.active.max_row][1:],('yyyy-mm-dd','yyyy-mm-dd hh:mm','[h]:mm:ss')):
        cell.number_format=style
compare(book.save,'xlsx',types='text')
label = 'broken csv'
for data in [b'"a"x\n', b'a,b\r\n1,"a\rb"\r2,3,4', b'a\x00,b\n', b'a\n"x', b'"h"\n"q" ', b'a\n'+b'x'*1048577,
             b'a,b\n'+b'x'*1048576+b',y', b'a\nab"c', b'a\n"q""q"\n']:
    compare(data)
rng = random.Random(42)
for i in range(24):
    compare(b'a,b\n'+bytes(rng.choices(b'abc,"\r\n',k=32)))
label = 'json boundaries'
for raw in [b'{"encoding":"base64","data":"QR=="}', b'{"encoding":"text","data":"a\\n\\ud83d\\ude00\\n"}',
            b'{"encoding":"text","data":"a\\n1\\n"}', b'\xef\xbb\xbf{}', b'{"data":"x" "encoding":"text"}',
            b'{"filename":"'+b'x'*4097+b'"}', b'{"data":"\\u0000"}', b'{"data":"\\uXYZZ"}']:
    compare(raw,'json')
label = 'bad options'
for opts in [dict(encoding='unknown'),dict(columns='{"a":"decimal(40,1)"}'),dict(columns='{}'),
             dict(columns='{"NaN":NaN}'),dict(columns='{"x":Infinity}'),dict(columns='{"x":-Infinity}'),
             dict(columns=r'{"bad\ud800":"INTEGER"}'),dict(header='TRUE'),dict(delimiter='"'),dict(types='guess'),
             dict(sheet='x'),dict(timestamp_format='abc')]:
    compare(b'a\n1\n',**opts)
label = 'not a zip'
compare(b'xlsx','xlsx')
for name in ('base64','rot13','hex','bz2','zlib','quopri','uu'):
    label = name
    compare(b'a\n1\n',encoding=name,fix=(3,2,'invalid_option'))
def modified(path):
    buf = io.BytesIO()
    book.save(buf)
    with zipfile.ZipFile(buf) as src, zipfile.ZipFile(path,'w') as dst:
        for part in src.namelist():
            raw = src.read(part)
            if label == 'broken shared string' and part=='xl/worksheets/sheet1.xml':
                raw = raw.replace(b'<sheetData>', b'<sheetData><row><c t="s"><v>999</v></c></row>')
            if label != 'broken shared string' and part=='xl/workbook.xml':
                if label=='doctype': raw = b'<!DOCTYPE workbook>'+raw
                else: raw = raw.replace(b'<sheets>',b'<sheets><!--').replace(b'</sheets>',b'--></sheets>')
            dst.writestr(part,raw)
label='doctype'
compare(modified,'xlsx',fix=(0,2,'xlsx_invalid'))
label='no worksheets'
compare(modified,'xlsx',fix=(3,2,'xlsx_invalid'))
label='broken shared string'
compare(modified,'xlsx',fix=(3,2,'xlsx_invalid'))
label='chartsheet only'
def chart(path):
    from openpyxl.chart import BarChart, Reference
    wb = openpyxl.Workbook()
    ws = wb.active
    ws.append([1])
    chart = BarChart()
    chart.add_data(Reference(ws,min_col=1,min_row=1))
    wb.create_chartsheet('Chart').add_chart(chart)
    wb.remove(ws)
    wb.save(path)
compare(chart,'xlsx',fix=(3,2,'xlsx_invalid'))
from scripts.review_cases import SHEET, WB, archive, parts, review_cases

def review(label_text, *args, **kwargs):
    global label
    label = label_text
    return compare(*args, **kwargs)

review_cases(review, chart)
from scripts.second_review import second_review, check_fixtures, check_tools
second_review(review)
for part, before, after in [(SHEET, '&#32;', ''), (WB, '', '&#xA;')]:
    files = parts()
    files[part] = before + files[part] + after
    result = review('reference outside root ' + part, archive(files), 'xlsx')
    assert result.error['message'] == 'The workbook could not be read (ParseError).'
# The usual 512 MiB DuckDB limit fails COPY before we can compare this schema.
cells = ''.join(f'<c t="inlineStr"><is><t>h{i}</t></is></c>' for i in range(18279))
wide = parts(f'<row>{cells}</row><row><c><v>1</v></c></row>')
result = review('implicit columns past ZZZ', archive(wide), 'xlsx', types='text', memory_limit='8192MiB')
assert result.exit_code == 0 and len(result.schema) == 18279 and result.report['rows'] == 1
check_tools(root, folder)
check_fixtures(Path(os.environ["XLSX_FIXTURES"]), folder)
# The default limit is normally invisible in output. Probe it under a restricted GC.
from parquet_service.convert.command import default_memory_limit
probe = folder/'memory.fsx'
probe.write_text(f"""
open System.Reflection
let asm = Assembly.LoadFrom("{app}.dll")
let cmd = asm.GetType("ParquetService.Convert.Command")
let m = cmd.GetMethod("DefaultMemoryLimit", BindingFlags.NonPublic ||| BindingFlags.Static)
printfn "%s" (m.Invoke(null, [||]) :?> string)
""")
for key, value in [('DOTNET_GCHeapHardLimit', '6000000'), ('DOTNET_GCHeapHardLimitPercent', '0x0A')]:
    result = subprocess.check_output([root/'.tools/dotnet/dotnet','fsi','--exec',probe],
                                     env=dict(os.environ, **{key:value}), text=True)
    assert result.strip().splitlines()[-1] == default_memory_limit()
    matches += 1
print(f'{matches+len(differences)+len(failures)} cases, {matches} matches, {len(differences)} planned differences {differences}, {len(failures)} mismatches')
sys.exit(bool(failures))
PY
