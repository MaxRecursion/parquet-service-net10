using System.Buffers.Binary;
using ParquetService.Convert.Readers;

namespace ParquetService.Tests;

public sealed class XlsxReaderTests : ConverterTests
{
    [Theory]
    [InlineData("[Content_Types].xml")]
    [InlineData("xl/workbook.xml")]
    [InlineData("xl/_rels/workbook.xml.rels")]
    [InlineData("xl/styles.xml")]
    [InlineData("xl/sharedStrings.xml")]
    [InlineData(Xlsx.Sheet)]
    [InlineData("xl/worksheets/sheet2.xml")]
    public void DoctypeRejectedInAnyPart(string part)
    {
        var parts = Xlsx.Parts(Xlsx.Row("a"));
        parts[part] = "<!DOCTYPE root>" + parts[part];
        Error(RunBytes(Xlsx.Zip(parts), "xlsx"), "xlsx_invalid");
        parts[part] = "<!DOCTYPE root [<!ENTITY x 'x'>]>" + Xlsx.Parts(Xlsx.Row("a"))[part];
        var error = Error(RunBytes(Xlsx.Zip(parts), "xlsx"), "xlsx_invalid");
        Assert.Contains("(ValueError)", error.GetProperty("message").GetString());
    }

    [Fact]
    public void ChartsheetOnly()
    {
        var parts = Xlsx.Parts(Xlsx.Row("a"));
        const string rels = "xl/_rels/workbook.xml.rels";
        parts[rels] = parts[rels].Replace("/worksheet\"", "/chartsheet\"", StringComparison.Ordinal);
        parts[Xlsx.Sheet] = """<chartsheet xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main"/>""";
        Error(RunBytes(Xlsx.Zip(parts), "xlsx"), "xlsx_invalid");
    }

    [Fact]
    public void NoWorksheet()
    {
        var parts = Xlsx.Parts("");
        parts.Remove(Xlsx.Sheet);
        Error(RunBytes(Xlsx.Zip(parts), "xlsx"), "xlsx_invalid");
    }

    [Theory]
    [InlineData("""<row><c t="s"><v>9</v></c></row>""")]
    [InlineData("""<row><c r="AB1X"><v>1</v></c></row>""")]
    [InlineData("""<row><c r="AB"><v>1</v></c></row>""")]
    [InlineData("<row>")]
    public void BrokenStructure(string xml) => Error(RunBytes(Xlsx.Book(xml), "xlsx"), "xlsx_invalid");

    [Fact]
    public void EntryLargerThanDeclared()
    {
        byte[] bytes = Xlsx.Book(Xlsx.Row("a"));
        int central = bytes.AsSpan().IndexOf("PK\x01\x02"u8);
        Assert.True(central >= 0);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(central + 24), 1);
        Error(RunBytes(bytes, "xlsx"), "xlsx_invalid");
    }

    [Fact]
    public void SerialDatesAndDurations()
    {
        var parts = Xlsx.Parts("""
            <row><c s="1"><v>59</v></c><c s="1"><v>60</v></c><c s="1"><v>61</v></c><c s="1"><v>-1</v></c>
            <c s="1"><v>0.5</v></c><c s="2"><v>46024.0000001</v></c><c s="3"><v>1.0861111</v></c><c s="4"><v>46024</v></c>
            <c t="d"><v>2026-01-02T03:04:05.123Z</v></c><c t="d"><v>PT2H3M4.5S</v></c></row>
            """);
        File.WriteAllBytes(Input, Xlsx.Zip(parts));
        Row(Assert.Single(XlsxReader.Read(Input, new Options(), Folder)).Item2, "1900-02-28", "1900-02-28", "1900-03-01",
            "1899-12-29", "12:00:00", "2026-01-02T00:00:00.009000", "1 day, 2:03:59.999000", "46024",
            "2026-01-02T03:04:05.123000", "2:03:04.500000");
        parts = Xlsx.Parts("""<row><c s="1"><v>0</v></c><c s="1"><v>1</v></c></row>""");
        parts["xl/workbook.xml"] = parts["xl/workbook.xml"].Replace("<workbookPr/>", "<workbookPr date1904=\"true\"/>", StringComparison.Ordinal);
        File.WriteAllBytes(Input, Xlsx.Zip(parts));
        Row(Assert.Single(XlsxReader.Read(Input, new Options(), Folder)).Item2, "00:00:00", "1904-01-02");
    }

    [Fact]
    public void SharedAndInlineTextCoordinatesAndCachedFormulas()
    {
        File.WriteAllBytes(Input, Xlsx.Book("""
            <row r="3.0"><c t="s"><v>0</v></c><c t="inlineStr"><is><t>a_x005F_</t><r><t> b</t></r></is></c>
            <c><f>1</f><v>1E3</v></c><c><f>2</f></c><c t="e"><v>#DIV/0!</v></c></row>
            <row r="2"><c><v>2</v></c></row>
            <row r="4"><c r="C4"><v>1</v></c><c r="A4"><v>2</v></c></row>
            <row><c r="B5"><v>3</v></c></row>
            """));
        var rows = XlsxReader.Read(Input, new Options(), Folder).ToArray();
        Assert.Equal(new long[] { 3, 4, 5 }, rows.Select(r => r.Item1));
        Row(rows[0].Item2, "a_x000D_bc", "a_x005F_ b", "1000.0", "", "#DIV/0!");
        Row(rows[1].Item2, "2", "", "", "", "");
        Row(rows[2].Item2, "", "3", "", "", "");
    }
}
