using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using static ParquetService.Convert.PyCompat;

namespace ParquetService.Convert;

internal sealed record Options(bool Header = true, string Delimiter = ",", string? Encoding = null,
    string? Sheet = null, string Types = "infer", string? DateFormat = null, string? TimestampFormat = null)
{
    internal OrderedDictionary<string, string> Columns { get; init; } = [];
    internal static readonly string[] Formats = ["csv", "xlsx", "json"];
    internal static readonly string[] Keys =
        ["header", "delimiter", "encoding", "sheet", "types", "columns", "date_format", "timestamp_format"];
    internal const string FormatHint = "See https://duckdb.org/docs/stable/sql/functions/dateformat.";
    private static readonly Regex Pattern = Full("[^%]*(%[a-zA-Z%][^%]*)+");
    private static readonly Regex TypePattern = Full(
        @"(VARCHAR|BIGINT|INTEGER|DOUBLE|BOOLEAN|DATE|TIMESTAMP|TIMESTAMPTZ)|DECIMAL\(([0-9]{1,2}),([0-9]{1,2})\)");

    internal OrderedDictionary<string, object> AsJson()
    {
        OrderedDictionary<string, object> result = [];
        if (!Header) result["header"] = false;
        if (Delimiter != ",") result["delimiter"] = Delimiter;
        if (Encoding != null) result["encoding"] = Encoding;
        if (Sheet != null) result["sheet"] = Sheet;
        if (Types != "infer") result["types"] = Types;
        if (Columns.Count > 0) result["columns"] = Columns;
        if (DateFormat != null) result["date_format"] = DateFormat;
        if (TimestampFormat != null) result["timestamp_format"] = TimestampFormat;
        return result;
    }

    internal IEnumerable<string> ToArgs()
    {
        foreach (var (key, value) in AsJson())
        {
            yield return "--" + key.Replace('_', '-');
            yield return value as string ?? Command.Json(value);
        }
    }

    internal static string? CanonicalType(string text)
    {
        var match = TypePattern.Match(string.Concat(Digits(Upper(text)).Where(c => !Space(c))));
        if (!match.Success) return null;
        if (match.Groups[1].Success) return match.Value;
        int p = int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture);
        int s = int.Parse(match.Groups[3].Value, CultureInfo.InvariantCulture);
        return p is >= 1 and <= 38 && s <= p ? $"DECIMAL({p},{s})" : null;
    }

    private static ConversionError Bad(string message, string hint) => new("invalid_option", message, hint);

    internal static Options Parse(string format, IReadOnlyDictionary<string, string> raw)
    {
        if (!Formats.Contains(format))
            throw Bad($"Unknown format {Repr(format)}.", "Use csv, xlsx or json.");
        var unknown = raw.Keys.Except(Keys).Order(StringComparer.Ordinal).ToArray();
        if (unknown.Length > 0)
            throw Bad($"Unknown option(s): {string.Join(", ", unknown)}.", $"Known: {string.Join(", ", Keys)}.");
        foreach (string key in new[] { "delimiter", "encoding", "sheet" })
            if (raw.ContainsKey(key) && (key == "sheet") != (format == "xlsx"))
                throw Bad($"The {key} option does not apply to {format} files.",
                    $"Use it only with {(key == "sheet" ? "xlsx" : "csv or json")}.");

        string header = raw.GetValueOrDefault("header", "true");
        if (header is not ("true" or "false"))
            throw Bad("header must be true or false.", "Example: header=false.");
        string delimiter = raw.GetValueOrDefault("delimiter", ",");
        if (delimiter == "tab") delimiter = "\t";
        if (Length(delimiter) != 1 || delimiter is "\"" or "\r" or "\n")
            throw Bad("delimiter must be one character other than a quote or a line break.",
                "Examples: delimiter=; or delimiter=| or delimiter=tab.");
        string? encoding = null;
        if (raw.TryGetValue("encoding", out var name))
            encoding = Codecs.Lookup(name) ?? throw Bad($"Unknown character encoding {Repr(name)}.",
                "Examples: encoding=windows-1252, encoding=latin-1, encoding=utf-16.");
        var sheet = raw.GetValueOrDefault("sheet");
        if (sheet != null && Length(sheet) is 0 or > 31)
            throw Bad("sheet must be 1 to 31 characters.", "Use the tab's exact name.");
        string types = raw.GetValueOrDefault("types", "infer");
        if (types is not ("infer" or "text"))
            throw Bad("types must be infer or text.", "types=text keeps every column.");
        var columns = raw.TryGetValue("columns", out var json) ? ParseColumns(json) : [];
        foreach (string key in new[] { "date_format", "timestamp_format" })
            if (raw.TryGetValue(key, out var pattern) && (Length(pattern) > 64 || !Pattern.IsMatch(pattern)))
                throw Bad($"{key} must be a strptime pattern such as %d/%m/%Y.", FormatHint);
        return new(header == "true", delimiter, encoding, sheet, types,
            raw.GetValueOrDefault("date_format"), raw.GetValueOrDefault("timestamp_format"))
        { Columns = columns };
    }

    private static OrderedDictionary<string, string> ParseColumns(string json)
    {
        const string hint = "Example: columns={\"id\":\"VARCHAR\",\"amount\":\"DECIMAL(18,2)\"}.";
        try
        {
            // Python accepts named floating-point constants. They fail the same
            // type check as null. Skip quoted strings, including escaped quotes.
            if (json.Contains("NaN", StringComparison.Ordinal) || json.Contains("Infinity", StringComparison.Ordinal))
                json = Regex.Replace(json, """(?:"(?:[^"\\]|\\.)*")|NaN|-?Infinity""",
                    m => m.Value[0] == '"' ? m.Value : "null", RegexOptions.NonBacktracking);
            // CPython 3.14's C scanner is stack-limited. The reference CLI on
            // macOS arm64 accepts 57,047 nested arrays, well past sys.getrecursionlimit().
            const int depth = 57047;
            if (json.Length > 4300)
            {
                var tokens = new Utf8JsonReader(System.Text.Encoding.UTF8.GetBytes(json), new JsonReaderOptions { MaxDepth = depth });
                while (tokens.Read())
                    if (tokens.TokenType == JsonTokenType.Number && tokens.ValueSpan.TrimStart((byte)'-').Length > 4300 &&
                        !tokens.ValueSpan.ContainsAny((byte)'.', (byte)'e', (byte)'E')) throw new JsonException();
            }
            using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = depth });
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.EnumerateObject().Any())
                throw Bad("columns must be a non-empty JSON object.", hint);
            OrderedDictionary<string, string> result = [];
            foreach (var item in root.EnumerateObject())
            {
                string name = item.Name;
                if (name.Contains('\0')) throw new InvalidOperationException();
                if (result.ContainsKey(name)) continue;
                var value = root.GetProperty(name); // Last duplicate wins, at its first position.
                string? type = null;
                if (value.ValueKind == JsonValueKind.String)
                {
                    try { type = CanonicalType(value.GetString()!); }
                    catch (InvalidOperationException) { } // Unpaired surrogate in type text.
                }
                result[name] = type ?? throw Bad($"Column {Repr(name)} has an unsupported type.",
                    "Supported: VARCHAR, BIGINT, INTEGER, DOUBLE, BOOLEAN, DATE, TIMESTAMP, TIMESTAMPTZ, DECIMAL(p,s) with p up to 38.");
            }
            return result;
        }
        catch (JsonException) { throw Bad("columns is not valid JSON.", hint); }
        catch (InvalidOperationException) { throw Bad("A column name contains an invalid character.", hint); }
    }
}
