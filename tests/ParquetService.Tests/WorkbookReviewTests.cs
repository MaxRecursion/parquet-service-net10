using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using ParquetService.Convert.Readers;

namespace ParquetService.Tests;

public sealed class WorkbookReviewTests : ConverterTests
{
    private const string Workbook = "xl/workbook.xml";
    private const string Relationships = "xl/_rels/workbook.xml.rels";
    private const string Manifest = "[Content_Types].xml";

    private string[] First(Dictionary<string, string> files)
    {
        File.WriteAllBytes(Input, Xlsx.Zip(files));
        return Assert.Single(XlsxReader.Read(Input, new Options(), Folder)).Item2;
    }

    [Theory]
    [InlineData("True")]
    [InlineData("TRUE")]
    [InlineData("False")]
    [InlineData("yes")]
    [InlineData("on")]
    public void Xlsx1Date1904UsesOpenpyxlBool(string flag)
    {
        var files = Xlsx.Parts("""<row><c s="2"><v>1.5</v></c></row>""");
        files[Workbook] = files[Workbook].Replace("workbookPr/", $"workbookPr date1904=\"{flag}\"/", StringComparison.Ordinal);
        Row(First(files), "1904-01-02T12:00:00");
    }

    [Theory]
    [InlineData(16)]
    [InlineData(24)]
    public void Xlsx2CrcAndSizeAreChecked(int field)
    {
        var bytes = Xlsx.Book(Xlsx.Row("a"));
        int central = bytes.AsSpan().IndexOf("PK\x01\x02"u8);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(central + field), 1);
        var error = Error(RunBytes(bytes, "xlsx"), "xlsx_invalid");
        Assert.Contains("(BadZipFile)", error.GetProperty("message").GetString());
    }

    [Fact]
    public void Xlsx2ShortReadOnlyRequiresCrc()
    {
        var bytes = Xlsx.Book(Xlsx.Row("a"));
        int central = bytes.AsSpan().IndexOf("PK\x01\x02"u8);
        var size = bytes.AsSpan(central + 24);
        uint actual = BinaryPrimitives.ReadUInt32LittleEndian(size);
        BinaryPrimitives.WriteUInt32LittleEndian(size, actual + 1000);
        Schema(RunBytes(bytes, "xlsx"), "a:VARCHAR");
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(22), actual + 1000);
        Schema(RunBytes(bytes, "xlsx"), "a:VARCHAR");
        bytes[6] |= 8;
        Schema(RunBytes(bytes, "xlsx"), "a:VARCHAR");
        bytes[central + 16] ^= 1;
        Error(RunBytes(bytes, "xlsx"), "xlsx_invalid");
    }

    [Theory]
    [InlineData("33")]
    [InlineData("")]
    [InlineData("-1")]
    public void Xlsx3UnknownStyleIsNumeric(string index)
    {
        var files = Xlsx.Parts($"<row><c s=\"{index}\"><v>46024</v></c></row>");
        Row(First(files), "46024");
        files.Remove("xl/styles.xml");
        Row(First(files), "46024");
    }

    [Theory]
    [InlineData("dialogsheet")]
    [InlineData("macrosheet")]
    [InlineData("xlMacrosheet")]
    public void Xlsx4NonChartSheetIsSelectable(string kind)
    {
        var files = Xlsx.Parts(Xlsx.Row("a"), true);
        files[Relationships] = files[Relationships].Replace("/worksheet\"", $"/{kind}\"", StringComparison.Ordinal);
        Schema(RunBytes(Xlsx.Zip(files), "xlsx"), "ignored:VARCHAR");
        Schema(RunBytes(Xlsx.Zip(files), "xlsx", "--sheet", "Data"), "a:VARCHAR");
    }

    [Fact]
    public void Xlsx5MissingSheetPrecedesNoWorksheets()
    {
        var files = Xlsx.Parts("");
        files[Relationships] = files[Relationships].Replace("/worksheet\"", "/chartsheet\"", StringComparison.Ordinal);
        var error = Error(RunBytes(Xlsx.Zip(files), "xlsx", "--sheet", "Nope"), "sheet_not_found");
        Assert.Equal("Sheets in this workbook: 'Data'.", error.GetProperty("hint").GetString());
    }

    [Fact]
    public void Xlsx6IgnoreUnusedXmlErrorsAndAcceptXml11()
    {
        var files = Xlsx.Parts(Xlsx.Row("a"));
        files["xl/worksheets/sheet2.xml"] = "<sheet><bad></sheet>";
        files["custom/item.xml"] = "not xml";
        files["xl/calcChain.xml"] = "<a>&nbsp;</a>";
        files["docProps/APP.XML"] = "";
        files[Xlsx.Sheet] = "<?xml version=\"1.1\"?>" + files[Xlsx.Sheet];
        Row(First(files), "a");
    }

    [Fact]
    public void Xlsx6Windows1252Xml()
    {
        var files = Xlsx.Parts(Xlsx.Row("café €"));
        files[Xlsx.Sheet] = "<?xml version=\"1.0\" encoding=\"cp1252\"?>" + files[Xlsx.Sheet];
        File.WriteAllBytes(Input, Xlsx.Zip(files, Encoding.GetEncoding(1252)));
        Row(Assert.Single(XlsxReader.Read(Input, new Options(), Folder)).Item2, "café €");
    }

    [Fact]
    public void Xlsx7MissingWorkbookTypeUsesOSError()
    {
        var files = Xlsx.Parts("");
        files[Manifest] = files[Manifest].Replace("sheet.main+xml", "word.main+xml", StringComparison.Ordinal);
        var error = Error(RunBytes(Xlsx.Zip(files), "xlsx"), "xlsx_invalid");
        Assert.Contains("(OSError)", error.GetProperty("message").GetString());
    }

    [Theory]
    [InlineData("n", "abc")]
    [InlineData("b", "x")]
    [InlineData("s", "99")]
    public void Xlsx8ValidateSkippedRows(string type, string value)
    {
        string rows = Xlsx.Row("a") + Xlsx.Row(1) + $"<row r=\"1\"><c t=\"{type}\"><v>{value}</v></c></row>";
        Error(RunBytes(Xlsx.Book(rows), "xlsx"), "xlsx_invalid");
    }

    [Fact]
    public void Xlsx9DirectChildrenAndRichText()
    {
        var files = Xlsx.Parts("""
            <row><extLst/><c t="inlineStr"><is><r><t>x</t><t>b</t></r><t>old</t><t>a</t></is></c>
            <c><ext><v>3</v></ext><v>1</v><v>2</v></c></row>
            """);
        Row(First(files), "", "ab", "1");
    }

    [Fact]
    public void Xlsx10AndF4PythonNumberTextAndCoordinates()
    {
        var files = Xlsx.Parts("""
            <row r="1_0"><c r="A٢"><v>1_000</v></c><c r=""><v>1_0.5</v></c><c><v>١٢</v></c>
            <c><v>１２</v></c><c t="s"><v>-1</v></c><c s="3"><v>-999999999.5</v></c></row>
            """);
        Row(First(files), "1000", "10.5", "12", "12", "a_x000D_bc", "#VALUE!");
        Error(RunBytes(Xlsx.Book("<row><c><v>1__0</v></c></row>"), "xlsx"), "xlsx_invalid");
        Assert.Throws<OverflowException>(() => First(Xlsx.Parts("""<row><c t="d"><v>PT24000000000H</v></c></row>""")));
    }

    [Fact]
    public void Xlsx11DuplicateEntryUsesLast()
    {
        File.WriteAllBytes(Input, Xlsx.Book(Xlsx.Row("first")));
        using (var zip = ZipFile.Open(Input, ZipArchiveMode.Update))
        using (var stream = zip.CreateEntry(Xlsx.Sheet).Open())
            stream.Write(Encoding.UTF8.GetBytes(Xlsx.Parts(Xlsx.Row("second"))[Xlsx.Sheet]));
        Schema(RunFile("xlsx"), "second:VARCHAR");
    }

    [Theory]
    [InlineData(12)]
    [InlineData(14)]
    [InlineData(93)]
    public void Xlsx11UnsupportedCompressionIsInvalid(ushort method)
    {
        var bytes = Xlsx.Book(Xlsx.Row("a"));
        int central = bytes.AsSpan().IndexOf("PK\x01\x02"u8);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(central + 10), method);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(8), method);
        Error(RunBytes(bytes, "xlsx"), "xlsx_invalid");
    }

    [Fact]
    public void Xlsx11InvalidEndRecordAndPrependedData()
    {
        byte[] bytes = Xlsx.Book(Xlsx.Row("a"));
        Error(RunBytes([.. new byte[100], .. bytes], "xlsx"), "xlsx_invalid");
        int end = bytes.AsSpan().LastIndexOf("PK\x05\x06"u8);
        foreach (int offset in new[] { 4, 10 })
        {
            bytes[end + offset]++;
            Error(RunBytes(bytes, "xlsx"), "xlsx_invalid");
            bytes[end + offset]--;
        }
    }

    [Fact]
    public void Xlsx12DefaultTypeLiteralTargetAndNoRelationshipId()
    {
        var files = Xlsx.Parts(Xlsx.Row("ok"));
        files[Manifest] = files[Manifest].Replace("Override PartName=\"/xl/workbook.xml\"", "Default Extension=\"xml\"", StringComparison.Ordinal);
        files[Workbook] = files[Workbook].Replace("<sheets>", "<sheets><sheet name=\"Skip\" sheetId=\"2\"/>", StringComparison.Ordinal);
        files[Relationships] = files[Relationships].Replace("/xl/worksheets/sheet1.xml", "worksheets//sheet%201.xml", StringComparison.Ordinal);
        files["xl/worksheets/sheet%201.xml"] = files[Xlsx.Sheet];
        files.Remove(Xlsx.Sheet);
        Row(First(files), "ok");
    }

    [Fact]
    public void OpenpyxlStylesAndCoordinates()
    {
        File.WriteAllBytes(Input, Xlsx.RealBook);
        var rows = XlsxReader.Read(Input, new Options(), Folder).ToArray();
        Assert.Equal("2026-01-02", rows[1].Item2[3]);
        Assert.Equal("2026-01-02T03:04:05", rows[1].Item2[4]);
        Assert.Equal("😀 émoji", rows[3].Item2[6]);
    }

    [Fact]
    public void Zip64UnsignedSizesCannotCancelTheLimit()
    {
        var files = Xlsx.Parts(Xlsx.Row("a"));
        files["docProps/app.xml"] = "<app/>";
        var bytes = Xlsx.Zip(files);
        int end = bytes.AsSpan().LastIndexOf("PK\x05\x06"u8);
        int central = bytes.AsSpan().LastIndexOf("PK\x01\x02"u8);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(central + 24), uint.MaxValue);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(central + 30), 12);
        var size = bytes.AsSpan(end + 12);
        BinaryPrimitives.WriteUInt32LittleEndian(size, BinaryPrimitives.ReadUInt32LittleEndian(size) + 12);
        byte[] extra = [1, 0, 8, 0, .. Enumerable.Repeat((byte)255, 8)];
        var error = Error(RunBytes([.. bytes[..end], .. extra, .. bytes[end..]], "xlsx"), "workbook_too_large");
        decimal total = (decimal)ulong.MaxValue + files.Values.SkipLast(1).Sum(Encoding.UTF8.GetByteCount);
        Assert.Contains(total.ToString("N0", System.Globalization.CultureInfo.InvariantCulture), error.GetProperty("message").GetString());
    }

    [Theory]
    [InlineData(Xlsx.Sheet, "&#32;", "")]
    [InlineData(Workbook, "", "&#xA;")]
    [InlineData(Xlsx.Sheet, "&amp;", "")]
    [InlineData(Workbook, "", "&lt;")]
    public void ReferencesOutsideRootFail(string part, string before, string after)
    {
        var files = Xlsx.Parts(Xlsx.Row("a"));
        files[part] = $"<?xml version=\"1.0\"?>\n{before}{files[part]} {after}";
        var error = Error(RunBytes(Xlsx.Zip(files), "xlsx"), "xlsx_invalid");
        Assert.Equal("The workbook could not be read (ParseError).", error.GetProperty("message").GetString());
    }

    [Fact]
    public void ImplicitColumnsContinuePastZzz()
    {
        var header = Enumerable.Range(0, 18279).Select(i => $"h{i}").ToArray();
        string data = "<row><c><v>1</v></c>" + string.Concat(Enumerable.Repeat("<c/>", 20000)) + "</row>";
        File.WriteAllBytes(Input, Xlsx.Book(Xlsx.Row(header) + data));
        var rows = XlsxReader.Read(Input, new Options(), Folder).ToArray();
        Assert.Equal(header, rows[0].Item2);
        Assert.Equal(header.Length, rows[1].Item2.Length);
        Assert.Equal("1", rows[1].Item2[0]);
        Assert.Equal("", rows[1].Item2[^1]);
    }

    [Theory]
    [InlineData("unused")]
    [InlineData("before")]
    [InlineData("after")]
    public void OutsideWhitespaceStreamsAndCellWhitespaceSurvives(string location)
    {
        var files = Xlsx.Parts(Xlsx.Row(" "));
        Row(First(files), " ");
        string pad = new(' ', 8 << 20);
        if (location == "unused") files["xl/unused.xml"] = pad + "<r/>";
        else if (location == "before") files[Xlsx.Sheet] = pad + files[Xlsx.Sheet];
        else files[Xlsx.Sheet] += pad;
        File.WriteAllBytes(Input, Xlsx.Zip(files));
        long before = GC.GetAllocatedBytesForCurrentThread();
        Row(Assert.Single(XlsxReader.Read(Input, new Options(), Folder)).Item2, " ");
        Assert.True(GC.GetAllocatedBytesForCurrentThread() - before < 2 << 20);
    }

    [Theory]
    [InlineData("docProps/core.xml")]
    [InlineData("docProps/custom.xml")]
    [InlineData("xl/worksheets/_rels/sheet1.xml.rels")]
    [InlineData("xl/worksheets/_rels/sheet2.xml.rels")]
    [InlineData("xl/worksheets/sheet2.xml")]
    public void WorkbookLoadRejectsMalformedParts(string name)
    {
        var files = Xlsx.Parts(Xlsx.Row("a"), true);
        files[name] = "<a><b></a>";
        var error = Error(RunBytes(Xlsx.Zip(files), "xlsx", "--sheet", "Data"), "xlsx_invalid");
        Assert.Contains("(ParseError)", error.GetProperty("message").GetString());
    }

    [Fact]
    public void OtherWorksheetValidatesDimension()
    {
        var files = Xlsx.Parts(Xlsx.Row("a"), true);
        files["xl/worksheets/sheet2.xml"] = files[Xlsx.Sheet].Replace("A1", "A1:B", StringComparison.Ordinal);
        Error(RunBytes(Xlsx.Zip(files), "xlsx", "--sheet", "Data"), "xlsx_invalid");
    }

    [Fact]
    public void OtherWorksheetStopsAtDimension()
    {
        var files = Xlsx.Parts(Xlsx.Row("a"), true);
        const string other = "xl/worksheets/sheet2.xml";
        files[other] = files[Xlsx.Sheet].Replace("<sheetData>", "<sheetData><broken>", StringComparison.Ordinal);
        Schema(RunBytes(Xlsx.Zip(files), "xlsx", "--sheet", "Data"), "a:VARCHAR");
    }

    [Theory]
    [InlineData("docProps/core.xml")]
    [InlineData("xl/theme/theme1.xml")]
    [InlineData("xl/worksheets/sheet2.xml")]
    public void WorkbookLoadChecksCrc(string path)
    {
        var files = Xlsx.Parts(Xlsx.Row("a"), true);
        files.TryAdd(path, "<root/>");
        var raw = Xlsx.Zip(files);
        int central = raw.AsSpan().LastIndexOf(Encoding.ASCII.GetBytes(path)) - 46;
        raw[central + 16] ^= 1;
        var error = Error(RunBytes(raw, "xlsx", "--sheet", "Data"), "xlsx_invalid");
        Assert.Contains("(BadZipFile)", error.GetProperty("message").GetString());
    }

    [Theory]
    [InlineData("<rPh><t>x</t></rPh>")]
    [InlineData("<rPh sb=\"x\" eb=\"1\"/>")]
    [InlineData("<r><rPr><u val=\"bogus\"/></rPr></r>")]
    [InlineData("<r><rPr><color rgb=\"nothex\"/></rPr></r>")]
    [InlineData("<r><rPr><sz val=\"big\"/></rPr></r>")]
    [InlineData("<r><rPr><vertAlign val=\"wrong\"/></rPr></r>")]
    [InlineData("<r><rPr><family val=\"15\"/></rPr></r>")]
    public void InvalidRunPropertiesInSharedAndInlineText(string run)
    {
        foreach (bool shared in new[] { true, false })
        {
            var files = Xlsx.Parts(Xlsx.Row("h") + Xlsx.Row("abc"));
            string path = shared ? "xl/sharedStrings.xml" : Xlsx.Sheet;
            string end = shared ? "</si>" : "</is>";
            files[path] = files[path].Replace(end, run + end, StringComparison.Ordinal);
            var error = Error(RunBytes(Xlsx.Zip(files), "xlsx"), "xlsx_invalid");
            Assert.Contains("(ValueError)", error.GetProperty("message").GetString());
        }
    }

    [Theory]
    [InlineData("xl/workbook.xml")]
    [InlineData("xl/sharedStrings.xml")]
    public void OverrideAlwaysDropsFirstCharacter(string name)
    {
        var files = Xlsx.Parts(Xlsx.Row("a"));
        files[Manifest] = files[Manifest].Replace("/" + name, name, StringComparison.Ordinal);
        var error = Error(RunBytes(Xlsx.Zip(files), "xlsx"), "xlsx_invalid");
        Assert.Contains("(KeyError)", error.GetProperty("message").GetString());
    }

    [Theory]
    [InlineData("utf-8")]
    [InlineData("utf-16")]
    [InlineData("utf-16BE")]
    public void Xml11WithBom(string encoding)
    {
        var files = Xlsx.Parts(Xlsx.Row("a"));
        files[Xlsx.Sheet] = "\ufeff<?xml version=\"1.1\"?>" + files[Xlsx.Sheet];
        Schema(RunBytes(Xlsx.Zip(files, Encoding.GetEncoding(encoding)), "xlsx"), "a:VARCHAR");
    }

    [Fact]
    public void EmptyStyleIsNotStyleZero()
    {
        var files = Xlsx.Parts("""<row><c s=""><v>46024</v></c><c><v>46024</v></c></row>""");
        files["xl/styles.xml"] = files["xl/styles.xml"].Replace("numFmtId=\"0\"", "numFmtId=\"14\"", StringComparison.Ordinal);
        Row(First(files), "46024", "2026-01-02");
    }

    [Fact]
    public void Xlsx13StreamOrderAndRelaxedRoot()
    {
        var files = Xlsx.Parts(Xlsx.Row("a"));
        files[Xlsx.Sheet] = files[Xlsx.Sheet].Replace("worksheet", "foo", StringComparison.Ordinal);
        Row(First(files), "a");
        files = Xlsx.Parts(Xlsx.Row("a", "A") + "<row></bad>");
        files[Xlsx.Sheet] = files[Xlsx.Sheet].Replace("<dimension ref=\"A1\"/>", "", StringComparison.Ordinal);
        Error(RunBytes(Xlsx.Zip(files), "xlsx"), "duplicate_column_names", 1);
    }
}
