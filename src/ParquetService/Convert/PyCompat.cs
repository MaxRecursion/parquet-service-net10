using System.Globalization;
using System.Numerics;
using System.Text;
using System.Text.RegularExpressions;
using static System.Globalization.CultureInfo;

namespace ParquetService.Convert;

internal static class PyCompat
{
    internal static int Length(string text) => text.EnumerateRunes().Count();
    internal static bool Space(char c) => char.IsWhiteSpace(c) || c is >= '\x1c' and <= '\x1f';
    internal static string Thousands(long number) => number.ToString("N0", InvariantCulture);
    internal static Regex Full(string pattern) => new($@"\A(?:{pattern})\z", RegexOptions.CultureInvariant);
    internal static string Names(IEnumerable<string> names) => string.Join(", ", names.Select(Repr));

    internal static IEnumerable<string[]> Table(string name)
    {
        using var reader = new StreamReader(typeof(PyCompat).Assembly.GetManifestResourceStream(
            $"ParquetService.Convert.{name}.tsv")!);
        while (reader.ReadLine() is string line) yield return line.Split('\t');
    }

    // Generated from CPython 3.14.11. Identity for every scalar absent from the table.
    private static readonly Dictionary<int, string[]> Unicode = Table("unicode").ToDictionary(r => char.ConvertToUtf32(r[0], 0));

    private static string Map(string text, int column)
    {
        var result = new StringBuilder(text.Length);
        foreach (var rune in text.EnumerateRunes())
            if (Unicode.TryGetValue(rune.Value, out var row)) result.Append(row[column]);
            else result.Append(rune);
        return result.ToString();
    }

    internal static string Fold(string text) => Map(text, 1);
    internal static string Upper(string text) => Map(text, 2);
    internal static string Digits(string text) => text.AsSpan().ContainsAnyExceptInRange('\0', '\x7f') ? Map(text, 3) : text;

    internal static string Number(string text)
    {
        string value = Digits(text.Trim());
        if (value.Contains('\0')) throw new FormatException();
        if (!value.Contains('_')) return value;
        for (int i = 0; i < value.Length; i++)
            if (value[i] == '_' && (i == 0 || i + 1 == value.Length ||
                !char.IsAsciiDigit(value[i - 1]) || !char.IsAsciiDigit(value[i + 1]))) throw new FormatException();
        return value.Replace("_", "", StringComparison.Ordinal);
    }

    internal static BigInteger Integer(string text)
    {
        string value = Number(text);
        if (value.Length > (value.StartsWith('+') || value.StartsWith('-') ? 4301 : 4300)) throw new FormatException();
        return BigInteger.Parse(value, NumberStyles.AllowLeadingSign, InvariantCulture);
    }

    // UUID(hex=...) counts code points before parsing the digits as int(hex, 16).
    private static readonly Regex UuidHex = Full(@"\+?(?:0[xX]_?)?[0-9a-fA-F](?:_?[0-9a-fA-F])*");

    internal static Guid Uuid(string text)
    {
        string hex = text.Replace("urn:", "", StringComparison.Ordinal)
            .Replace("uuid:", "", StringComparison.Ordinal).Trim('{', '}').Replace("-", "", StringComparison.Ordinal);
        if (Length(hex) != 32) throw new FormatException();
        hex = Digits(hex.Trim());
        if (!UuidHex.IsMatch(hex)) throw new FormatException();
        if (hex.StartsWith('+')) hex = hex[1..];
        if (hex.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) hex = hex[2..];
        return Guid.ParseExact(hex.Replace("_", "", StringComparison.Ordinal).PadLeft(32, '0'), "N");
    }

    internal static string Repr(string text)
    {
        char quote = text.Contains('\'') && !text.Contains('"') ? '"' : '\'';
        var result = new StringBuilder().Append(quote);
        foreach (var rune in text.EnumerateRunes())
        {
            int c = rune.Value;
            if (c == quote || c == '\\')
                result.Append('\\').Append((char)c);
            else if (c is '\n' or '\r' or '\t')
                result.Append(c == '\n' ? "\\n" : c == '\r' ? "\\r" : "\\t");
            else if (c != 32 && Rune.GetUnicodeCategory(rune) is UnicodeCategory.Control or UnicodeCategory.Format
                or UnicodeCategory.Surrogate or UnicodeCategory.PrivateUse or UnicodeCategory.OtherNotAssigned
                or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator or UnicodeCategory.SpaceSeparator)
                result.Append(c < 256 ? $"\\x{c:x2}" : c < 65536 ? $"\\u{c:x4}" : $"\\U{c:x8}");
            else
                result.Append(rune);
        }
        return result.Append(quote).ToString();
    }

    internal static string FloatRepr(double number)
    {
        if (!double.IsFinite(number))
            return double.IsNaN(number) ? "nan" : number < 0 ? "-inf" : "inf";
        string text = number.ToString("R", InvariantCulture).Replace('E', 'e');
        if (text.Contains('e') || text.Contains('.'))
            return text;
        // R switches at exponent 17, Python at 16.
        if (Math.Abs(number) < 1e16)
            return text + ".0";
        string digits = text.TrimStart('-').TrimEnd('0');
        return (number < 0 ? "-" : "") + (digits.Length == 1 ? digits : digits.Insert(1, ".")) + "e+16";
    }
}
