using System.Buffers;
using System.Globalization;
using System.Text;
using static ParquetService.Convert.PyCompat;

namespace ParquetService.Convert;

internal delegate IEnumerable<(long Line, string[] Cells)> Reader(string input, Options opts, string scratch);

internal static class Normalise
{
    internal const int MaxChars = 1 << 20;
    private static readonly SearchValues<char> Quoted = SearchValues.Create(",\"\r\n");

    internal static (string[] Names, long Rows) Run(IEnumerable<(long Line, string[] Cells)> rows, Options opts, string path)
    {
        using var output = new StreamWriter(path, false, new UTF8Encoding(false), 65536);
        string[]? names = null;
        long count = 0;
        foreach (var (line, cells) in rows)
        {
            if (cells.All(string.IsNullOrEmpty)) continue;
            if (names == null)
            {
                if (cells[0].StartsWith('\ufeff')) cells[0] = cells[0][1..];
                if (opts.Header)
                {
                    names = cells;
                    CheckNames(names, line);
                    continue;
                }
                names = Enumerable.Range(1, cells.Length).Select(i => $"column_{i}").ToArray();
                if (cells.All(string.IsNullOrEmpty)) continue;
            }
            if (cells.Length != names.Length)
                throw FieldCount(line, cells.Length, names.Length);
            if (cells.Sum(c => (long)Length(c)) > MaxChars)
                throw RowTooLarge(line);
            output.Write(line.ToString(CultureInfo.InvariantCulture));
            foreach (string cell in cells)
            {
                output.Write(',');
                if (!cell.AsSpan().ContainsAny(Quoted))
                    output.Write(cell);
                else
                {
                    output.Write('"');
                    output.Write(cell.Replace("\"", "\"\"", StringComparison.Ordinal));
                    output.Write('"');
                }
            }
            output.Write('\n');
            count++;
        }
        if (names == null)
            throw new ConversionError("empty_file", "The file has no rows.", "Send a file with data.");
        return (names, count);
    }

    internal static ConversionError RowTooLarge(long line) =>
        new ConversionError("row_too_large", $"Line {line} is longer than {Thousands(MaxChars)} characters.",
            "Check that line for a missing closing quote.", line);

    internal static ConversionError FieldCount(long line, long actual, int expected) =>
        new ConversionError("csv_field_count", $"Line {line} has {actual} fields but the header has {expected}.",
            "Look on that line for an unquoted delimiter or a missing quote.", line);

    private static void CheckNames(string[] names, long line)
    {
        if (names.Length == 1)
            foreach (var (c, label) in new[] { (';', "semicolons"), ('|', "pipes"), ('\t', "tabs") })
                if (names[0].Contains(c))
                    throw new ConversionError("delimiter_suspected", $"The header has one column and contains {label}.",
                        $"If the file is separated by {label}, pass delimiter={(c == '\t' ? "tab" : c.ToString())}.", line);
        var empty = Enumerable.Range(1, names.Length).Where(i => names[i - 1].All(Space)).ToArray();
        if (empty.Length > 0)
            throw new ConversionError("empty_column_names", $"Column(s) {string.Join(", ", empty)} have no name in the header on line {line}.",
                "Give every column a name, or pass header=false.", line);
        if (names.Any(n => n.Contains('\0')))
            throw new ConversionError("invalid_column_names", "A column name contains a NUL character.", "Remove it from the header.", line);
        var counts = names.CountBy(Fold).ToDictionary();
        var duplicates = names.Where(n => counts[Fold(n)] > 1).ToArray();
        if (duplicates.Length > 0)
            throw new ConversionError("duplicate_column_names",
                $"These column names appear more than once (ignoring case): {Names(duplicates)}.",
                "Rename them so every column name is unique.", line);
    }
}
