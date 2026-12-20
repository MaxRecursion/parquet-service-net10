using System.IO.Compression;
using System.Security;
using System.Text;
using static System.Globalization.CultureInfo;

namespace ParquetService.Tests;

internal static class Xlsx
{
    private const string Main = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    private const string Rel = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    internal static byte[] RealBook => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "openpyxl.xlsx"));
    internal const string Sheet = "xl/worksheets/sheet1.xml";

    internal static string Row(params object?[] cells) => "<row>" + string.Concat(cells.Select(Cell)) + "</row>";
    private static string Cell(object? cell) => cell switch
    {
        null => "<c/>",
        string text => $"<c t=\"inlineStr\"><is><t>{SecurityElement.Escape(text)}</t></is></c>",
        bool flag => $"<c t=\"b\"><v>{(flag ? 1 : 0)}</v></c>",
        DateOnly date => $"<c s=\"1\"><v>{date.ToDateTime(TimeOnly.MinValue).ToOADate().ToString(InvariantCulture)}</v></c>",
        DateTime time => $"<c s=\"2\"><v>{time.ToOADate().ToString("R", InvariantCulture)}</v></c>",
        _ => FormattableString.Invariant($"<c><v>{cell}</v></c>")
    };

    internal static Dictionary<string, string> Parts(string rows, bool second = false)
    {
        string extra = second ? """<sheet name="Ignored" sheetId="2" r:id="r2"/>""" : "";
        return new()
        {
            ["[Content_Types].xml"] = """
                <Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types">
                <Override PartName="/xl/workbook.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml"/>
                <Override PartName="/xl/sharedStrings.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.sharedStrings+xml"/>
                <Override PartName="/xl/worksheets/sheet1.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml"/>
                <Override PartName="/xl/styles.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.styles+xml"/>
                </Types>
                """,
            ["xl/workbook.xml"] = $"""<workbook xmlns="{Main}" xmlns:r="{Rel}"><workbookPr/><sheets>{extra}<sheet name="Data" sheetId="1" r:id="r1"/></sheets></workbook>""",
            ["xl/_rels/workbook.xml.rels"] = $"""
                <Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">
                <Relationship Type="{Rel}/worksheet" Target="/xl/worksheets/sheet1.xml" Id="r1"/>
                <Relationship Type="{Rel}/worksheet" Target="worksheets/sheet2.xml" Id="r2"/>
                </Relationships>
                """,
            ["xl/styles.xml"] = $"""
                <styleSheet xmlns="{Main}"><numFmts count="1"><numFmt numFmtId="164" formatCode="yyyy-mm-dd hh:mm"/></numFmts>
                <cellXfs count="5"><xf numFmtId="0"/><xf numFmtId="14"/><xf numFmtId="164"/><xf numFmtId="46"/><xf numFmtId="30"/></cellXfs></styleSheet>
                """,
            ["xl/sharedStrings.xml"] = $"""<sst xmlns="{Main}"><si><t>a_x005F_x000D_b</t><r><t>c</t></r><rPh sb="0" eb="1"><t>skip</t></rPh></si></sst>""",
            [Sheet] = $"""<worksheet xmlns="{Main}"><dimension ref="A1"/><sheetData>{rows}</sheetData></worksheet>""",
            ["xl/worksheets/sheet2.xml"] = $"""<worksheet xmlns="{Main}"><sheetData>{Row("ignored")}</sheetData></worksheet>"""
        };
    }

    internal static byte[] Book(string rows, bool second = false) => Zip(Parts(rows, second));
    internal static byte[] Zip(Dictionary<string, string> parts, Encoding? encoding = null)
    {
        using var bytes = new MemoryStream();
        using (var zip = new ZipArchive(bytes, ZipArchiveMode.Create, true))
            foreach (var (name, text) in parts)
            {
                using var stream = zip.CreateEntry(name).Open();
                stream.Write((encoding ?? Encoding.UTF8).GetBytes(text));
            }
        return Capture(bytes.ToArray());
    }

    // Development comparison also captures ZIPs before and after byte-level mutations.
    internal static byte[] Capture(byte[] data)
    {
        if (Environment.GetEnvironmentVariable("XLSX_FIXTURES") is string folder)
        {
            string name = TestContext.Current.TestMethod?.MethodName ?? "unknown";
            string hash = System.Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(data));
            File.WriteAllBytes(Path.Combine(folder, $"{name}-{hash}.xlsx"), data);
        }
        return data;
    }
}
