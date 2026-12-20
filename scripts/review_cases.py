"""Recreate the phase-a verifier inputs without the reviewer's scratch directory."""
import base64
import io
import json
import struct
import warnings
import zipfile

import openpyxl


def review_cases(check, chart):
    data = 'id,name\n1,Zoë\n'
    for name in ['utf-16', 'UTF16', 'utf-32', 'u32']:
        raw = data.encode('utf-16-le' if '16' in name else 'utf-32-le')
        check('bomless ' + name, raw, encoding=name)
        check('json bomless ' + name, json.dumps(dict(encoding='base64', data=base64.b64encode(raw).decode())).encode(),
              'json', encoding=name)
    check('bomless BE', data.encode('utf-16-be'), encoding='utf-16')
    for raw in ('c080', 'f4908080', 'e282', 'd800', 'dc00', '41000000'):
        check('incremental golden ' + raw, bytes.fromhex(raw), encoding='utf-32' if raw == '41000000' else 'utf-16')
    for raw in [b'\xef', b'\xef\xbb']:
        for opts in [{}, dict(encoding='utf-8-sig')]:
            check('partial signature', raw, **opts)
    check('json partial signature', b'{"data":"77s=","encoding":"base64"}', 'json')
    prefix = b'a\n"x"y'
    for suffix in [b'\xff\n', b'\x81\n', b'\n\xff\n']:
        check('long line', prefix + b'z'*20000 + suffix, **(dict(encoding='cp1252') if suffix[0] == 129 else {}))
    for enc, unit, bad in [('utf-8-sig', 1, b'\xff'), ('utf-16', 2, b'\0\xd8'), ('utf-32', 4, b'\0\0\x11\0')]:
        for offset in [8190, 8191, 8192, 8193, 8194, 8195, 8196, 8200]:
            start = 'a\n"x"y\n'
            pad = (offset - len(start.encode(enc))) // unit
            raw = (start + 'z'*(pad-1) + '\n').encode(enc) + bad + b'\n' + bytes(unit-1)
            check(f'window {enc} {offset}', raw, encoding=enc)
            if unit == 1: check('default BOM window', raw)
    check('surrogate prefix', (prefix+b'\n').ljust(8190, b'z') + b'\xed\xa0\x80\n')
    check('CR lookahead', b'a,b\n1,2,'.ljust(8191,b'q') + b'\r\xff\n')
    for token, count in [(b',', 64), (b'x,', 16)]:
        def wide(path):
            with path.open('wb') as stream:
                stream.write(b'a,b\n')
                for _ in range(count): stream.write(token * 2**20)
        check('wide ' + repr(token), wide)
    check('CR-only lines', b'a,b\r1,2,'.ljust(8191,b'z') + b'\r\xff\r')
    check('ED A0 at boundary', (prefix+b'\n').ljust(8189,b'z') + b'\n\xed\xa0A\n')
    simple = b'a\n1\n'
    for enc in ['utf.8','latin.1','utf.16','iso8859.2','Koi8-r','iso_8859.1','ansi_x3.4.1968']:
        check('lookup ' + enc, simple, encoding=enc)
    rejected = """hz
        idna iso2022_jp iso2022_jp_1 iso2022_jp_2 iso2022_jp_2004 iso2022_jp_3 iso2022_jp_ext iso2022_kr
        punycode raw-unicode-escape undefined unicode-escape utf-7"""
    for enc in rejected.split():
        check(enc, simple, encoding=enc, fix=({'punycode':2,'undefined':3}.get(enc,0), 2, 'invalid_option'))
    for typ in ['decimal(١٨,٢)','DECIMAL(１８,２)','bıgint','ınteger','timeﬆamp']:
        check('Unicode ' + typ, b'a,b\n1.5,2\n' if '(' in typ else b'a,b\n1,2\n', columns=json.dumps({'a':typ}))
        check('F2 '+typ, simple, columns=json.dumps({'a':typ}))
    for a,b in [('꟒','ꟓ'), ('\U00016ea0','\U00016ebb'), ('Ɤ','ɤ'), ('Ᲊ','ᲊ'), ('\U00010d50','\U00010d70')]:
        check('fold ' + a, f'{a},{b}\n1,2\n'.encode())
    check('fold override', '꟒\n1\n'.encode(), columns='{"ꟓ":"BIGINT"}')
    for value in ['['*100+']'*100, '{"a":'+'9'*5000+'}', *['{"a":'+'['*n+']'*n+'}' for n in (64,65,100,5000)]]:
        check('columns limits', simple, columns=value)

    book = openpyxl.Workbook()
    for title in ['-Q1 2024','-1Q']:
        ws = book.create_sheet(title)
        ws.append(['a'])
        ws.append([1])
        check('dash sheet ' + title, book.save, 'xlsx', sheet=title)
    check('dash date', b'd\n-01 02 2026\n', date_format='-%d %m %Y')
    for value in ['-1e5','-.5x','-١Q']: check('job id', simple, job_id=value)
    for value in ['-1GB', "1'GB", 'private']: check('memory', simple, memory_limit=value)
    for value in ['1_0','٢','99999999999','0']: check('threads ' + value, simple, threads=value)
    check('date cast', b'a\n2026-13-01\n', date_format='%Y-%d-%m', fix=(3,0,'DATE',['2026-01-13']))
    check('input missing', None)
    check('report missing', simple, no_report=1)
    for flag in ['-h','--help','--hel']: check(flag, simple, extra=[flag], no_report=0)
    for flag in ['--h','--he']: check(flag, simple, extra=[flag,'true'], no_report=2)
    check('stderr csv', 'é,É\n1,2\n'.encode())
    check('stderr json', '{"é":"x"}'.encode(), 'json')
    for n, escape in [(4096,rb'\n'),(4095,rb'\n\n'),(4096,rb'\u0041')]:
        check('filename offset', b'{"filename":"'+b'x'*n+escape+b'"}', 'json')
    check('key offset', b'{"'+b'k'*4096+rb'\t":"x"}', 'json')
    check('every escape', json.dumps(dict(data='k,n\n"q""\t\b\f/é 😀",1\n',encoding='text')).encode(), 'json')
    csv = 'name,value\n"a/b+c",1\nZoë 😀,2\n'.encode()*50
    check('MIME LF', json.dumps(dict(data=base64.encodebytes(csv).decode(),encoding='base64')).encode(), 'json')
    check('chart missing name', chart, 'xlsx', sheet='Nope')
    workbook_cases(check)


M = 'http://schemas.openxmlformats.org/spreadsheetml/2006/main'
R = 'http://schemas.openxmlformats.org/officeDocument/2006/relationships'
CT = 'application/vnd.openxmlformats-officedocument.spreadsheetml.'
SHEET = 'xl/worksheets/sheet1.xml'
REL = 'xl/_rels/workbook.xml.rels'
WB = 'xl/workbook.xml'
SST = 'xl/sharedStrings.xml'
STYLE = 'xl/styles.xml'
MANIFEST = '[Content_Types].xml'
HEADER = '<row r="1"><c t="inlineStr"><is><t>h</t></is></c></row>'


def parts(rows=HEADER+'<row><c><v>1</v></c></row>', strings=''):
    return {
        MANIFEST: f'<Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types">'
                  f'<Override PartName="/{WB}" ContentType="{CT}sheet.main+xml"/>'
                  f'<Override PartName="/{SST}" ContentType="{CT}sharedStrings+xml"/></Types>',
        WB: f'<workbook xmlns="{M}" xmlns:r="{R}"><workbookPr/><sheets>'
            '<sheet name="Data" sheetId="1" r:id="r1"/></sheets></workbook>',
        REL: f'<Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">'
             f'<Relationship Id="r1" Type="{R}/worksheet" Target="worksheets/sheet1.xml"/></Relationships>',
        SST: f'<sst xmlns="{M}">{strings}</sst>',
        STYLE: f'<styleSheet xmlns="{M}"><cellXfs count="3"><xf numFmtId="0"/><xf numFmtId="22"/>'
               '<xf numFmtId="46"/></cellXfs></styleSheet>',
        SHEET: f'<worksheet xmlns="{M}"><sheetData>{rows}</sheetData></worksheet>',
    }


def archive(files, compression=zipfile.ZIP_DEFLATED, duplicate=None):
    buffer = io.BytesIO()
    with zipfile.ZipFile(buffer,'w',compression) as z, warnings.catch_warnings():
        warnings.simplefilter('ignore', UserWarning)
        for key, data in files.items(): z.writestr(key, data)
        if duplicate: z.writestr(SHEET, duplicate)
    return buffer.getvalue()


def workbook_cases(check):
    def run(name, files, **kwargs):
        kwargs.setdefault('types','text')
        check(name, archive(files) if isinstance(files,dict) else files, 'xlsx', **kwargs)
    invalid = (0, 2, 'xlsx_invalid')
    broken = (3, 2, 'xlsx_invalid')
    for value in ['True','TRUE','on','yes','False','false','f','0','']:
        files = parts(HEADER+'<row><c s="1"><v>1.5</v></c></row>')
        files[WB] = files[WB].replace('workbookPr/',f'workbookPr date1904="{value}"/')
        run('XLSX-1 '+value,files)
    for count in [1, 200000]:
        raw = archive(parts(HEADER+'<row><c><v>1234</v></c></row>'*count), zipfile.ZIP_STORED)
        where = raw.rindex(b'1234')
        run('XLSX-2 stored',raw[:where]+b'9'+raw[where+1:])
    for key in [SHEET,STYLE,'_rels/.rels']:
        files = parts()
        files.setdefault(key,'<Relationships/>')
        raw = archive(files)
        central = raw.rindex(key.encode()) - 46
        for offset, value in [(16,12345),(24,1),(24,len(files[key].encode())+1000)]:
            buf = bytearray(raw)
            struct.pack_into('<I',buf,central+offset,value)
            run(f'XLSX-2/6/11 {key} {value}',buf)
    for value in ['5','','-1','33','missing','noXfs']:
        style = value if value not in ('missing','noXfs') else '1'
        files = parts(HEADER+f'<row><c s="{style}"><v>46024</v></c></row>')
        if value == 'missing': del files[STYLE]
        if value == 'noXfs': files[STYLE] = f'<styleSheet xmlns="{M}"/>'
        run('XLSX-3 '+value,files)
    for kind in ['dialogsheet','macrosheet','xlMacrosheet']:
        files = parts()
        files[WB] = files[WB].replace('<sheets>','<sheets><sheet name="Mac" sheetId="2" r:id="r2"/>')
        files[REL] = files[REL].replace('</Relationships>',f'<Relationship Id="r2" Type="{R}/{kind}" Target="macrosheets/s.xml"/></Relationships>')
        files['xl/macrosheets/s.xml'] = files[SHEET].replace('>1<','>99<')
        run('XLSX-4 '+kind,files)
        run('XLSX-4 named '+kind,files,sheet='Mac')
    files = parts()
    files[WB] = files[WB].replace('<sheet name="Data" sheetId="1" r:id="r1"/>','')
    run('XLSX-5',files,sheet='X')
    for key, value in [('docProps/app.xml','<Properties><unclosed></Properties>'), ('customXml/item1.xml','not xml'),
                       ('xl/calcChain.xml','<x>&nbsp;</x>'), ('xl/printerSettings/x.xml',''), ('docProps/APP.XML','<')]:
        run('XLSX-6 '+key,{**parts(), key:value})
    for key in [SHEET,SST]:
        files = parts('<row><c t="s"><v>0</v></c></row>', '<si><t>café €</t></si>') if key == SST else parts(HEADER.replace('>h<','>café €<'))
        for codec in ['windows-1252','cp1252']:
            xml = f'<?xml version="1.0" encoding="{codec}"?>'+files[key]
            run('XLSX-6 '+codec,{**files,key:xml.encode(codec)})
    run('XLSX-6 XML 1.1',{**parts(),SHEET:'<?xml version="1.1"?>'+parts()[SHEET]})
    for key in [WB,STYLE,SST,SHEET,REL,MANIFEST]:
        run('XLSX-7 '+key,{**parts(),key:'<!DOCTYPE x [<!ENTITY e "v">]>'+parts()[key]})
    for decl in ['<!ENTITY e SYSTEM "file:///nonexistent">','<!ENTITY e "a"><!ENTITY f "&e;&e;">']:
        run('XLSX-7 entity',{**parts(),SHEET:'<!DOCTYPE x ['+decl+']>'+parts()[SHEET]})
    for kind,val in [('n','abc'),('b','x'),('s','99')]:
        row = '3' if kind=='s' else '2'
        run('XLSX-8 '+kind,parts(HEADER+f'<row r="{row}"><c><v>1</v></c></row><row r="2"><c t="{kind}"><v>{val}</v></c></row>'),
            fix=broken if kind=='s' else None)
    for text in ['<r><t>b</t></r><t>a</t>', '<t>one</t><t>two</t>', '<r><t>r1</t><t>r2</t></r>']:
        run('XLSX-9 shared',parts('<row><c t="s"><v>0</v></c></row>',f'<si>{text}</si>'),header='false')
        run('XLSX-9 inline',parts(f'<row><c t="inlineStr"><is>{text}</is></c></row>'),header='false')
    run('XLSX-9 first',parts('<row><c><v>1</v><v>2</v></c></row>'),header='false')
    for cell in ['<extLst/>','<c xmlns="urn:other"/>','<extLst><c><v>1</v></c></extLst>']:
        run('XLSX-9 child',parts(HEADER+f'<row>{cell}<c><v>1</v></c></row>'))
    pair = HEADER.replace('</row>', '<c t="inlineStr"><is><t>b</t></is></c></row>')
    run('XLSX-9 beyond C',parts(pair+'<row><extLst/><c><v>1</v></c><c><v>2</v></c></row>'))
    run('XLSX-10 coordinate',parts(pair+'<row><c r="B٢"><v>1</v></c></row>'))
    for number in ['1_000','1_0.5','٣','١٢','１２']:
        for types in ['infer','text']: run('XLSX-10 F4 '+number,parts(HEADER+f'<row><c><v>{number}</v></c></row>'),types=types)
    for row in ['<row r="1_0"><c><v>1</v></c></row>','<row r="٣"><c><v>1</v></c></row>',
                '<row><c r="B٢"><v>1</v></c></row>', '<row><c/><c r=""><v>2</v></c></row>',
                '<row><c s="2"><v>-999999999.5</v></c></row>', '<row><c t="d"><v>PT24000000000H</v></c></row>',
                '<row><c t="s"><v>-1</v></c></row>']:
        run('XLSX-10 '+row,parts(HEADER+row,'<si><t>last</t></si>'))
    run('XLSX-11 duplicate',archive(parts(),duplicate=parts(HEADER.replace('>h<','>second<'))[SHEET]))
    raw = archive(parts())
    run('XLSX-11 prefix',b'x'*100+raw,fix=invalid)
    for method in [zipfile.ZIP_BZIP2,zipfile.ZIP_LZMA,zipfile.ZIP_ZSTANDARD]:
        run('XLSX-11 compression '+str(method),archive(parts(),method),fix=invalid)
    for offset,value in [(10,0),(10,11),(4,1),(12,0),(12,0x7fffffff)]:
        buf = bytearray(raw)
        struct.pack_into('<I' if offset==12 else '<H',buf,buf.rindex(b'PK\x05\x06')+offset,value)
        run(f'XLSX-11 EOCD {offset} {value}',buf,fix=None if offset==12 else invalid)
    manifest = parts()[MANIFEST]
    for replace in ['application/xml','application/vnd.openxmlformats-officedocument.wordprocessingml.document.main+xml']:
        run('XLSX-7/12 '+replace,{**parts(),MANIFEST:manifest.replace(CT+'sheet.main+xml',replace)})
    run('XLSX-12 Default',{**parts(),MANIFEST:manifest.replace('Override PartName="/xl/workbook.xml"','Default Extension="xml"')})
    files = parts('<row><c t="s"><v>0</v></c></row>','<si><t>first</t></si>')
    files['xl/sst2.xml'] = files[SST].replace('first','second')
    files[MANIFEST] = manifest.replace('</Types>',f'<Override PartName="/xl/sst2.xml" ContentType="{CT}sharedStrings+xml"/></Types>')
    run('XLSX-12 first',files)
    run('XLSX-12 slashes',{**files,MANIFEST:manifest.replace('/xl/sharedStrings','//xl/sharedStrings')})
    files = parts()
    files[WB] = files[WB].replace('<sheets>','<sheets><sheet name="Skip" sheetId="2"/>')
    run('XLSX-12 no id',files)
    for target,entry,missing in [('sheet%201.xml','sheet%201.xml',False),('b.xml','b.xml',False),('/b.xml','b.xml',False),
        ('sheet%201.xml','sheet 1.xml',True),('b.xml#frag','b.xml',True),('b.xml?q','b.xml',True),('%C3%A9.xml','é.xml',True),
        ('B.XML','b.xml',True), ('external','b.xml',True), (r'\b.xml',r'\b.xml',False), (r'\b.xml','/b.xml',True)]:
        files = parts()
        sep = '' if target.startswith('\\') else '/'
        link = 'worksheets'+sep+target if target!='external' else 'worksheets/b.xml" TargetMode="External'
        files[REL] = files[REL].replace('worksheets/sheet1.xml',link)
        files['xl/worksheets'+sep+entry] = files.pop(SHEET)
        run('XLSX-12 '+target,files,fix=broken if missing else None)
    for root in [parts()[SHEET].replace(M,'urn:other'),parts()[SHEET].replace('worksheet','foo')]:
        run('XLSX-13 root',{**parts(),SHEET:root})
    dup = HEADER.replace('</row>','<c t="inlineStr"><is><t>H</t></is></c></row>')
    for rows, code in [(dup,'duplicate_column_names'), (HEADER+'<row><c/><c><v>1</v></c></row>','xlsx_cells_beyond_header'),
                       (HEADER+'<row><c t="b"><v>x</v></c></row>','xlsx_invalid'),(dup+'<row/>'*3000,'duplicate_column_names')]:
        run('XLSX-13 stream order',parts(rows+'<row><c><v>1</c></row>'),fix=(2,2,code))
