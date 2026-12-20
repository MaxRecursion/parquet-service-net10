using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using static System.Buffers.Binary.BinaryPrimitives;
using static System.Globalization.CultureInfo;
using static ParquetService.Convert.PyCompat;

namespace ParquetService.Convert.Readers;

internal static class XlsxReader
{
    private const string SaveAs = "Open it in Excel and use File > Save As > Excel Workbook (.xlsx).";
    private const string Main = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    private const string Rel = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    private const string Workbook = "xl/workbook.xml";
    private static readonly XmlReaderSettings Settings = new()
    {
        DtdProcessing = DtdProcessing.Prohibit,
        XmlResolver = null,
        IgnoreComments = true,
        IgnoreProcessingInstructions = true,
        MaxCharactersFromEntities = 1024,
        CloseInput = true
    };

    internal static IEnumerable<(long, string[])> Read(string path, Options opts, string scratch)
    {
        using var input = File.OpenRead(path);
        using var zip = CheckContainer(input);
        using var rows = SheetRows(zip, opts.Sheet).GetEnumerator();
        while (true)
        {
            try
            {
                if (!rows.MoveNext()) break;
            }
            catch (Exception ex) when (ex is XmlException or InvalidDataException or IOException or FormatException
                or ArgumentException or KeyNotFoundException or NotSupportedException)
            {
                string reason = ex switch
                {
                    XmlException xml when IsDtd(xml) => "ValueError",
                    XmlException => "ParseError",
                    IOException => "OSError",
                    KeyNotFoundException => "KeyError",
                    InvalidDataException => "BadZipFile",
                    _ => "ValueError"
                };
                throw new ConversionError("xlsx_invalid", $"The workbook could not be read ({reason}).",
                    "Open and re-save it in Excel, or send the sheet as CSV.");
            }
            yield return rows.Current;
        }
    }

    private static ZipArchive CheckContainer(FileStream file)
    {
        Span<byte> head = stackalloc byte[8];
        if (file.ReadAtLeast(head, 8, false) == 8 && head.SequenceEqual(new byte[] { 0xd0, 0xcf, 0x11, 0xe0, 0xa1, 0xb1, 0x1a, 0xe1 }))
            throw new ConversionError("unsupported_excel_format", "This is an old .xls workbook, not .xlsx.", SaveAs);
        file.Position = 0;
        ZipArchive? zip = null;
        try
        {
            CheckDirectory(file);
            zip = new ZipArchive(file, ZipArchiveMode.Read, true);
            if (zip.GetEntry("xl/workbook.bin") != null)
                throw new ConversionError("unsupported_excel_format", "This is a binary .xlsb workbook, not .xlsx.", SaveAs);
            if (zip.GetEntry(Workbook) == null)
                throw new ConversionError("xlsx_invalid", "The zip archive is not an Excel workbook.", SaveAs);
            long limit = long.Parse(Environment.GetEnvironmentVariable("XLSX_MAX_UNCOMPRESSED_BYTES") ?? "3221225472", InvariantCulture);
            // ZIP64 lengths are unsigned even though ZipArchive exposes them as long.
            System.Numerics.BigInteger total = 0;
            foreach (var entry in zip.Entries) total += unchecked((ulong)entry.Length);
            if (total > limit)
                throw new ConversionError("workbook_too_large",
                    $"The workbook expands to {total.ToString("N0", InvariantCulture)} bytes, over the limit of {Thousands(limit)}.",
                    "Split the workbook, or send the sheet as CSV.");
            return zip;
        }
        catch (Exception e)
        {
            zip?.Dispose();
            if (e is InvalidDataException or OverflowException)
                throw new ConversionError("xlsx_invalid", "The file is not an .xlsx workbook (not a zip archive).", SaveAs);
            throw;
        }
    }

    // ZipArchive ignores the central-directory size. The EOCD can be followed
    // by a comment of up to 65535 bytes. Leave ZIP64 metadata to ZipArchive.
    private static void CheckDirectory(FileStream file)
    {
        if (file.Length < 22) throw new InvalidDataException();
        Span<byte> tail = stackalloc byte[22];
        file.Position = file.Length - 22;
        file.ReadExactly(tail);
        if (!tail.StartsWith("PK\x05\x06"u8))
        {
            tail = new byte[Math.Min(file.Length, 65535 + 22)];
            file.Position = file.Length - tail.Length;
            file.ReadExactly(tail);
        }
        int index = tail.LastIndexOf("PK\x05\x06"u8);
        if (index < 0 || index + 22 > tail.Length) throw new InvalidDataException();
        uint size = ReadUInt32LittleEndian(tail[(index + 12)..]);
        long offset = ReadUInt32LittleEndian(tail[(index + 16)..]);
        if (size == 0) throw new ConversionError("xlsx_invalid", "The zip archive is not an Excel workbook.", SaveAs);
        if (size != uint.MaxValue && offset != uint.MaxValue && offset + size > file.Length - tail.Length + index)
            throw new InvalidDataException();
    }

    private static readonly uint[] CrcTable = Enumerable.Range(0, 256).Select(value =>
    {
        uint crc = (uint)value;
        for (int bit = 0; bit < 8; bit++) crc = (crc >> 1) ^ ((crc & 1) * 0xedb88320u);
        return crc;
    }).ToArray();

    private static bool IsDtd(XmlException error) => error.Message.StartsWith("DTD is prohibited", StringComparison.Ordinal);

    private sealed class PartStream(ZipArchiveEntry entry, bool checkCrc = true) : Stream
    {
        private readonly Stream source = entry.Open();
        private bool finished;
        private uint crc = uint.MaxValue;
        private long remaining = entry.Length;
        public override int Read(byte[] buffer, int offset, int count)
        {
            if (count == 0 || finished) return 0;
            bool first = Position == 0;
            int n = source.ReadAtLeast(buffer.AsSpan(offset, count), count, false);
            var bytes = buffer.AsSpan(offset, n);
            if (checkCrc)
                foreach (byte b in bytes) crc = CrcTable[(byte)(crc ^ b)] ^ (crc >> 8);
            remaining -= n;
            if (n < count || remaining <= 0)
            {
                // zipfile accepts overstated sizes when the actual bytes pass CRC.
                if (remaining < 0 || (checkCrc && ~crc != entry.Crc32)) throw new InvalidDataException();
                finished = true;
            }
            if (first) XmlVersion(bytes);
            return n;
        }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => entry.Length;
        public override long Position { get => Length - remaining; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        protected override void Dispose(bool disposing)
        {
            if (disposing) source.Dispose();
            base.Dispose(disposing);
        }
    }

    // Expat accepts XML 1.1. Change only the parser's copy, after CRC.
    private static void XmlVersion(Span<byte> bytes)
    {
        if (bytes.StartsWith(Encoding.UTF8.Preamble)) bytes = bytes[3..];
        if (bytes.StartsWith(Encoding.BigEndianUnicode.Preamble) || bytes.StartsWith(Encoding.Unicode.Preamble))
            bytes = bytes[2..];
        if (bytes.StartsWith("<?xml"u8))
        {
            int end = bytes.IndexOf("?>"u8);
            int version = end < 0 ? -1 : bytes[..end].IndexOf("1.1"u8);
            if (version >= 0) bytes[version + 2] = (byte)'0';
        }
        else if (bytes.StartsWith("<\0?\0"u8) || bytes.StartsWith("\0<\0?"u8))
        {
            var encoding = bytes[0] == 0 ? Encoding.BigEndianUnicode : Encoding.Unicode;
            int end = bytes.IndexOf(encoding.GetBytes("?>"));
            int version = end < 0 ? -1 : bytes[..end].IndexOf(encoding.GetBytes("1.1"));
            if (version >= 0) encoding.GetBytes("1.0", bytes[version..]);
        }
    }

    // Document mode rejects references outside the root. Skip outer whitespace
    // without materialising it, but preserve whitespace-only cell values.
    private static IEnumerable<XmlReader> Elements(ZipArchiveEntry entry, bool checkCrc = true)
    {
        using var stream = new PartStream(entry, checkCrc);
        using var document = new XmlTextReader(stream)
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            EntityHandling = EntityHandling.ExpandEntities,
            Normalization = true,
            WhitespaceHandling = WhitespaceHandling.None
        };
        using var xml = XmlReader.Create(document, Settings);
        while (xml.Read())
        {
            if (xml.NodeType == XmlNodeType.Element)
            {
                if (xml.Depth == 0 && !xml.IsEmptyElement) document.WhitespaceHandling = WhitespaceHandling.All;
                yield return xml;
            }
            if (xml.Depth == 0 && xml.NodeType == XmlNodeType.EndElement) document.WhitespaceHandling = WhitespaceHandling.None;
        }
    }

    private static string Required(XmlReader xml, string key) => xml.GetAttribute(key) ?? throw new KeyNotFoundException();
    private static bool Element(XmlReader xml, string name) =>
        xml.NodeType == XmlNodeType.Element && xml.NamespaceURI == Main && xml.LocalName == name;

    private static IEnumerable<(long, string[])> SheetRows(ZipArchive zip, string? requested)
    {
        Dictionary<string, ZipArchiveEntry> entries = [];
        foreach (var entry in zip.Entries) entries[entry.FullName] = entry;
        HashSet<string> read = [];
        IEnumerable<XmlReader> Part(string path)
        {
            read.Add(path);
            return Elements(entries[path]);
        }

        Dictionary<string, string> overrides = [];
        HashSet<string> defaults = [];
        foreach (var xml in Part("[Content_Types].xml"))
        {
            if (xml.LocalName == "Default") defaults.Add(Required(xml, "ContentType"));
            if (xml.LocalName != "Override") continue;
            string part = Required(xml, "PartName");
            overrides.TryAdd(Required(xml, "ContentType"), part.Length == 0 ? "" : part[1..]);
        }
        const string spreadsheet = "application/vnd.openxmlformats-officedocument.spreadsheetml.";
        const string excel = "application/vnd.ms-excel.";
        string[] types = [excel + "template.macroEnabled.main+xml", spreadsheet + "template.main+xml",
            excel + "sheet.macroEnabled.main+xml", spreadsheet + "sheet.main+xml"];
        string? strings = overrides.GetValueOrDefault(spreadsheet + "sharedStrings+xml");
        string workbook = types.Select(overrides.GetValueOrDefault).FirstOrDefault(x => x != null)
            ?? (types.Any(defaults.Contains) ? Workbook : throw new IOException());
        List<string> shared = [];
        if (strings != null)
            foreach (var xml in Part(strings))
                if (Element(xml, "si")) shared.Add(Text(xml).Replace("x005F_", "", StringComparison.Ordinal));
        int slash = workbook.LastIndexOf('/') + 1;
        string folder = workbook[..slash];
        Dictionary<string, (string Path, bool Worksheet)> targets = [];
        foreach (var xml in Part(folder + "_rels/" + workbook[slash..] + ".rels"))
            if (xml.LocalName == "Relationship")
            {
                string target = Required(xml, "Target");
                if (xml.GetAttribute("TargetMode") != "External")
                    target = target.StartsWith('/') ? target[1..] : NormalPath(folder + target);
                targets[Required(xml, "Id")] = (target, !Required(xml, "Type").Contains("chartsheet", StringComparison.Ordinal));
            }

        bool mac = false;
        List<(string Name, string Path, bool Worksheet)> sheets = [];
        foreach (var xml in Part(workbook))
        {
            if (Element(xml, "workbookPr")) mac = xml.GetAttribute("date1904") is not (null or "false" or "f" or "0" or "");
            if (!Element(xml, "sheet") || xml.GetAttribute("id", Rel) is not { Length: > 0 } id) continue;
            var target = targets[id];
            if (entries.ContainsKey(target.Path)) sheets.Add((Required(xml, "name"), target.Path, target.Worksheet));
        }

        foreach (string path in new[] { "docProps/core.xml", "docProps/custom.xml" })
            if (entries.ContainsKey(path))
                foreach (var xml in Part(path))
                    if (path == "docProps/core.xml" && xml.Depth == 1 && xml.LocalName is "created" or "modified" or "lastPrinted")
                    {
                        string date = xml.ReadString();
                        if (date.Length != 0) Iso(date, default);
                    }
        if (entries.TryGetValue("xl/theme/theme1.xml", out var theme))
        {
            using var stream = new PartStream(theme);
            stream.CopyTo(Stream.Null);
        }
        List<Style> styles = [];
        if (entries.ContainsKey("xl/styles.xml"))
            styles = Styles(Part("xl/styles.xml"));

        var sheet = sheets.Find(s => requested == null ? s.Worksheet : s.Name == requested);
        foreach (var other in sheets)
        {
            int start = other.Path.LastIndexOf('/') + 1;
            string rels = other.Path[..start] + "_rels/" + other.Path[start..] + ".rels";
            if (entries.ContainsKey(rels))
                foreach (var _ in Part(rels)) { }
            if (other.Path == sheet.Path && sheet.Worksheet) continue;
            // ReadOnlyWorksheet stops its preliminary pass after a complete dimension.
            // Without one it must continue through the sheet data and verify the CRC.
            foreach (var xml in Part(other.Path))
                if (other.Worksheet && Element(xml, "dimension"))
                {
                    CheckDimension(xml);
                    using var dimension = xml.ReadSubtree();
                    while (dimension.Read()) { }
                    break;
                }
        }
        if (sheet.Name == null && requested != null)
            throw new ConversionError("sheet_not_found", $"The workbook has no sheet named {Repr(requested)}.",
                $"Sheets in this workbook: {Names(sheets.Select(s => s.Name))}.");
        if (!sheet.Worksheet) throw new FormatException();

        // Prohibit DTDs in unused XML parts too, including the raw theme.
        var selected = Part(sheet.Path);
        foreach (var entry in entries.Values)
        {
            if (read.Contains(entry.FullName) || !(entry.FullName.EndsWith(".xml", StringComparison.OrdinalIgnoreCase)
                || entry.FullName.EndsWith(".rels", StringComparison.OrdinalIgnoreCase))) continue;
            // A DTD can only occur before the root. Stop there, even on a huge sheet.
            try
            {
                foreach (var _ in Elements(entry, checkCrc: false)) break;
            }
            catch (XmlException e) when (!IsDtd(e)) { }
            catch (Exception e) when (e is InvalidDataException or IOException or NotSupportedException or ArgumentException) { }
        }

        long previous = 0, emitted = 0;
        int width = 0;
        foreach (var worksheet in selected)
        {
            if (Element(worksheet, "dimension")) CheckDimension(worksheet);
            if (!Element(worksheet, "row")) continue;
            string? r = worksheet.GetAttribute("r");
            previous = r == null ? previous + 1 : RowNumber(r);
            using var row = worksheet.ReadSubtree();
            List<string> values = [];
            int column = 0;
            bool unnamedExcess = false;
            while (row.Read())
            {
                if (row.NodeType != XmlNodeType.Element || row.Depth != 1) continue;
                if (row.GetAttribute("r") is { Length: > 0 } reference)
                {
                    column = Column(reference);
                    unnamedExcess = false;
                }
                else column++;
                string value = Cell(row, shared, styles, mac);
                if (previous <= emitted || (value.Length == 0 && column > values.Count)) continue;
                // Implicit columns can pass ZZZ. Beyond both ZZZ and the header,
                // only remember a stray value until the next explicit coordinate.
                if (width != 0 && column > width && column > 18278)
                {
                    unnamedExcess = true;
                    continue;
                }
                while (values.Count < column) values.Add("");
                values[column - 1] = value;
            }
            if (previous <= emitted) continue;
            emitted = previous;
            // openpyxl's get_column_letter fails when formatting this error.
            if (unnamedExcess) throw new FormatException();
            // openpyxl uses the last coordinate, even for out-of-order cells.
            column = Math.Min(column, values.Count);
            while (column > 0 && values[column - 1].Length == 0) column--;
            if (column == 0) continue;
            values.RemoveRange(column, values.Count - column);
            if (width == 0) width = column;
            if (column > width)
                throw new ConversionError("xlsx_cells_beyond_header",
                    $"Row {previous} has a value in column {Letter(column)}, beyond the {width} columns of the first row.",
                    "Delete the stray cells, or give that column a header.", previous);
            while (values.Count < width) values.Add("");
            yield return (previous, values.ToArray());
        }
    }

    // openpyxl checks the range syntax, then resets the bounds before reading rows.
    private static void CheckDimension(XmlReader xml)
    {
        string reference = xml.GetAttribute("ref") ?? throw new FormatException();
        const string cell = @"\$?([A-Za-z]{1,3})?\$?(\d+)?";
        var match = Regex.Match(reference, "^" + cell + "(?::" + cell + ")?$");
        var groups = match.Groups;
        if (!match.Success || (reference.Contains(':') &&
            ((!groups[1].Success && !groups[2].Success) || groups[1].Success != groups[3].Success ||
             groups[2].Success != groups[4].Success))) throw new FormatException();
    }

    private static string NormalPath(string path)
    {
        List<string> parts = [];
        foreach (string part in path.Split('/'))
        {
            if (part is "" or ".") continue;
            if (part == ".." && parts.Count > 0 && parts[^1] != "..") parts.RemoveAt(parts.Count - 1);
            else parts.Add(part);
        }
        return string.Join('/', parts);
    }

    private static long RowNumber(string text)
    {
        string number = Number(text);
        if (long.TryParse(number, NumberStyles.AllowLeadingSign, InvariantCulture, out long result)) return result;
        double value = double.Parse(number, NumberStyles.Float, InvariantCulture);
        if (!double.IsInteger(value)) throw new FormatException();
        return checked((long)value);
    }

    private static int Column(string reference)
    {
        int n = 0, i = 0;
        while (i < reference.Length && char.IsAsciiLetter(reference[i]))
        {
            if (i == 3) throw new FormatException();
            n = n * 26 + char.ToUpperInvariant(reference[i++]) - 'A' + 1;
        }
        string suffix = Digits(reference[i..]);
        if (n == 0 || suffix.Length == 0 || !char.IsAsciiDigit(suffix[0])) throw new FormatException();
        Integer(suffix);
        return n;
    }

    private static string Letter(int n) => n == 0 ? "" : Letter((n - 1) / 26) + (char)('A' + (n - 1) % 26);

    private static void RunProperties(XmlReader parent)
    {
        using var xml = parent.ReadSubtree();
        while (xml.Read())
        {
            if (xml.NodeType != XmlNodeType.Element || xml.Depth != 1) continue;
            string? value = xml.GetAttribute("val");
            switch (xml.LocalName)
            {
                case "u" when value is not (null or "none" or "single" or "double" or "singleAccounting" or "doubleAccounting"):
                case "vertAlign" when value is not (null or "none" or "baseline" or "superscript" or "subscript"):
                case "scheme" when value is not (null or "none" or "major" or "minor"):
                    throw new FormatException();
                case "charset" when value != null:
                    Integer(value);
                    break;
                case "sz" or "family" when value != null:
                    double size = double.Parse(Number(value), NumberStyles.Float, InvariantCulture);
                    if (xml.LocalName == "family" && size is < 0 or > 14) throw new FormatException();
                    break;
                case "color":
                    if ((xml.GetAttribute("index") ?? xml.GetAttribute("indexed") ?? xml.GetAttribute("theme")) is string id)
                        Integer(id);
                    else if (xml.GetAttribute("auto") == null && xml.GetAttribute("rgb") is string rgb &&
                        !Regex.IsMatch(rgb, "^(?:[a-fA-F0-9]{6}|[a-fA-F0-9]{8})$")) throw new FormatException();
                    if (xml.GetAttribute("tint") is string tint &&
                        double.Parse(Number(tint), NumberStyles.Float, InvariantCulture) is < -1 or > 1) throw new FormatException();
                    break;
            }
        }
    }

    private static string Text(XmlReader parent)
    {
        using var xml = parent.ReadSubtree();
        string plain = "";
        var runs = new StringBuilder();
        while (xml.Read())
        {
            if (xml.Depth != 1) continue;
            if (Element(xml, "t")) plain = xml.ReadString();
            if (Element(xml, "rPh"))
            {
                Integer(xml.GetAttribute("sb") ?? "");
                Integer(xml.GetAttribute("eb") ?? "");
            }
            if (Element(xml, "phoneticPr"))
            {
                Integer(xml.GetAttribute("fontId") ?? "");
                if (xml.GetAttribute("type") is not (null or "none" or "halfwidthKatakana" or "fullwidthKatakana" or "Hiragana" or "noConversion")
                    || xml.GetAttribute("alignment") is not (null or "none" or "noControl" or "left" or "center" or "distributed"))
                    throw new FormatException();
            }
            if (!Element(xml, "r")) continue;
            using var run = xml.ReadSubtree();
            string value = "";
            while (run.Read())
            {
                if (run.Depth != 1) continue;
                if (Element(run, "rPr")) RunProperties(run);
                if (Element(run, "t")) value = run.ReadString();
            }
            runs.Append(value);
        }
        return plain + runs;
    }

    private static string Cell(XmlReader parent, List<string> shared, List<Style> styles, bool mac)
    {
        string type = parent.GetAttribute("t") ?? "n";
        string? index = parent.GetAttribute("s");
        var id = index == null ? 0 : index.Length == 0 ? -1 : Integer(index);
        var style = id >= 0 && id < styles.Count ? styles[(int)id] : default;
        using var xml = parent.ReadSubtree();
        string value = "";
        while (xml.Read())
        {
            if (xml.Depth != 1) continue;
            if (type == "inlineStr" && Element(xml, "is")) return Text(xml);
            if (Element(xml, "v") && type != "inlineStr") { value = xml.ReadString(); break; }
        }
        if (value.Length == 0) return "";
        switch (type)
        {
            case "s":
                var offset = Integer(value);
                if (offset < 0) offset += shared.Count;
                if (offset < 0 || offset >= shared.Count) throw new FormatException();
                return shared[(int)offset];
            case "b": return Integer(value).IsZero ? "false" : "true";
            case "d": return Iso(value, style);
            case "n":
                value = Number(value);
                bool real = value.AsSpan().ContainsAny('.', 'E', 'e');
                string text = real ? FloatRepr(double.Parse(value, NumberStyles.Float, InvariantCulture))
                    : Integer(value).ToString(InvariantCulture);
                return style.Date ? Serial(double.Parse(value, NumberStyles.Float, InvariantCulture), style, mac) : text;
            default: return value;
        }
    }

    private readonly record struct Style(bool Date, bool Duration, bool ShowsTime);

    private static List<Style> Styles(IEnumerable<XmlReader> elements)
    {
        // All other built-ins are non-temporal, including locale-specific id 30.
        Dictionary<int, string> codes = new()
        {
            [14] = "mm-dd-yy",
            [15] = "d-mmm-yy",
            [16] = "d-mmm",
            [17] = "mmm-yy",
            [18] = "h:mm AM/PM",
            [19] = "h:mm:ss AM/PM",
            [20] = "h:mm",
            [21] = "h:mm:ss",
            [22] = "m/d/yy h:mm",
            [45] = "mm:ss",
            [46] = "[h]:mm:ss",
            [47] = "mmss.0"
        };
        List<Style> result = [];
        foreach (var xml in elements)
        {
            if (Element(xml, "numFmt"))
                codes[int.Parse(Required(xml, "numFmtId"), InvariantCulture)] = Required(xml, "formatCode");
            if (!Element(xml, "cellXfs")) continue;
            using var xfs = xml.ReadSubtree();
            while (xfs.Read())
            {
                if (!Element(xfs, "xf")) continue;
                int id = int.Parse(xfs.GetAttribute("numFmtId") ?? "0", InvariantCulture);
                string format = codes.GetValueOrDefault(id, "General");
                string first = format.Split(';', 2)[0];
                string date = Regex.Replace(first, "\".*?\"|\\[(?!hh?\\]|mm?\\]|ss?\\])[^\\]]*\\]", "");
                string time = Regex.Replace(format, "\"[^\"]*\"|\\[[^\\]]*\\]", "");
                result.Add(new(Regex.IsMatch(date, @"(?<![_\\])[dmhysDMHYS]"),
                    Regex.IsMatch(first, @"\[(hh?|mm?|ss?)\]", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant),
                    Regex.IsMatch(time, "[hs]|am/pm|a/p", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)));
            }
        }
        return result;
    }

    private static string Serial(double value, Style style, bool mac)
    {
        if (!double.IsFinite(value) || Math.Abs(value) >= 1e9) return "#VALUE!";
        double day = Math.Floor(value);
        double ms = (value - day) * 86400 * 1000;
        if (style.Duration)
        {
            long rounded = (long)Math.Round(Math.Round(ms * 1000) / 1000);
            if (Math.Abs(day + rounded / 86400000) > 999999999) return "#VALUE!";
            return Duration((long)day, rounded);
        }
        var diff = TimeSpan.FromMilliseconds(Math.Round(ms));
        if (value is >= 0 and < 1 && diff.Days == 0) return Clock(diff);
        if (!mac && value is > 0 and < 60) day++;
        var epoch = mac ? new DateTime(1904, 1, 1) : new DateTime(1899, 12, 30);
        try { return Stamp(epoch.AddDays(day) + diff, style); }
        catch (ArgumentOutOfRangeException) { return "#VALUE!"; }
    }

    private static string Clock(TimeSpan time) => time.ToString(time.Milliseconds == 0 ? @"hh\:mm\:ss" : @"hh\:mm\:ss\.ffffff", InvariantCulture);
    private static string Stamp(DateTime date, Style style) => date.ToString("yyyy-MM-dd", InvariantCulture) +
        (date.TimeOfDay == TimeSpan.Zero && !style.ShowsTime ? "" : "T" + Clock(date.TimeOfDay));

    private static string Duration(long days, long ms)
    {
        days += ms / 86400000;
        if (Math.Abs(days) > 999999999) throw new OverflowException();
        var time = TimeSpan.FromMilliseconds(ms % 86400000);
        string prefix = days == 0 ? "" : $"{days} day{(Math.Abs(days) == 1 ? "" : "s")}, ";
        return prefix + time.Hours.ToString(InvariantCulture) + Clock(time)[2..];
    }

    private static string Iso(string value, Style style)
    {
        var duration = Regex.Match(value, @"^PT(?:([0-9]+)H)?(?:([0-9]+)M)?(?:([0-9]+(?:\.[0-9]{1,3})?)S)?");
        if (duration.Length > 2)
        {
            double Part(int i) => duration.Groups[i].Success ? double.Parse(duration.Groups[i].Value, InvariantCulture) : 0;
            return Duration(0, checked((long)Math.Round(((Part(1) * 60 + Part(2)) * 60 + Part(3)) * 1000)));
        }
        var match = Regex.Match(value, @"^([0-9]{4}-[0-9]{2}-[0-9]{2})?T?([0-9]{2}:[0-9]{2}(?::[0-9]{2}(?:\.[0-9]{1,3})?)?)?");
        string day = match.Groups[1].Value, clock = match.Groups[2].Value;
        var time = clock.Length == 0 ? TimeSpan.Zero : TimeOnly.Parse(clock, InvariantCulture).ToTimeSpan();
        if (day.Length == 0) return clock.Length == 0 ? throw new FormatException() : Clock(time);
        var date = DateTime.ParseExact(day, "yyyy-MM-dd", InvariantCulture);
        return clock.Length == 0 ? day : Stamp(date + time, style);
    }
}
