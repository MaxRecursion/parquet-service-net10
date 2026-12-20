using System.Globalization;
using DuckDB.NET.Data;
using static ParquetService.Convert.PyCompat;
using static ParquetService.Convert.Sql;

namespace ParquetService.Convert;

internal static class Types
{
    // RE2 inside DuckDB. Casts alone would round fractions and discard leading zeros.
    private static readonly string[] Candidates = ["BOOLEAN", "BIGINT", "DOUBLE", "DATE", "TIMESTAMP", "TIMESTAMPTZ"];
    private const string Integer = @"[+-]?(0|[1-9][0-9]*)";
    private const string Number = Integer + @"(\.[0-9]+)?([eE][+-]?[0-9]+)?";
    private const string Date = @"[0-9]{4}-[0-9]{2}-[0-9]{2}";
    private const string Timestamp = Date + @"[T ][0-9]{2}:[0-9]{2}(:[0-9]{2}(\.[0-9]{1,6})?)?";
    private const string Zoned = Timestamp + @"(Z|[+-][0-9]{2}:[0-9]{2})";
    private const string AnyNumber = @"[+-]?([0-9]+(\.[0-9]*)?|\.[0-9]+)([eE][+-]?[0-9]+)?";

    private static string Match(string col, string pattern) => $"regexp_full_match({col}, {Literal(pattern)})";

    private static string DecimalPattern(string type)
    {
        var parts = type[8..^1].Split(',');
        int p = int.Parse(parts[0], CultureInfo.InvariantCulture);
        int s = int.Parse(parts[1], CultureInfo.InvariantCulture);
        string whole = p > s ? $"0*[0-9]{{1,{p - s}}}" : "0*";
        return "[+-]?" + whole + (s > 0 ? $@"(\.[0-9]{{1,{s}}})?" : "");
    }

    private static string Fits(string col, string type, string pattern) =>
        $"{Match(col, pattern)} AND TRY_CAST({col} AS {type}) IS NOT NULL";

    // Only canonical types from Options and generated cN identifiers reach this method.
    private static string Valid(string type, string col, Options opts, bool inferred)
    {
        string Temporal(string pattern, string? format) => $"({Fits(col, type, pattern)})" +
            (format == null ? "" : $" OR try_strptime({col}, {Literal(format)}) IS NOT NULL");
        string sql = type switch
        {
            "BIGINT" or "INTEGER" => Fits(col, type, inferred ? Integer : "[+-]?[0-9]+"),
            "DOUBLE" => $"{Match(col, inferred ? Number : AnyNumber)} AND isfinite(TRY_CAST({col} AS DOUBLE))",
            "BOOLEAN" => Match(col, "(?i)(true|false)"),
            "DATE" => Temporal(Date, opts.DateFormat),
            "TIMESTAMP" => Temporal(Timestamp, opts.TimestampFormat),
            "TIMESTAMPTZ" => Fits(col, type, inferred ? Zoned : Zoned + "|" + Timestamp),
            _ => Fits(col, type, DecimalPattern(type))
        };
        return $"coalesce({sql}, false)";
    }

    internal static string Cast(string type, string col, Options opts) => type switch
    {
        "VARCHAR" => col,
        "DATE" when opts.DateFormat != null =>
            $"CASE WHEN {Fits(col, type, Date)} THEN CAST({col} AS DATE) ELSE CAST(strptime({col}, {Literal(opts.DateFormat)}) AS DATE) END",
        "TIMESTAMP" when opts.TimestampFormat != null =>
            $"CASE WHEN {Fits(col, type, Timestamp)} THEN CAST({col} AS TIMESTAMP) ELSE strptime({col}, {Literal(opts.TimestampFormat)}) END",
        _ => $"CAST({col} AS {type})"
    };

    internal static string[] Decide(DuckDBConnection con, string[] names, Options opts)
    {
        var index = Enumerable.Range(0, names.Length).ToDictionary(i => Fold(names[i]));
        var unknown = opts.Columns.Keys.Where(n => !index.ContainsKey(Fold(n))).ToArray();
        if (unknown.Length > 0)
            throw new ConversionError("unknown_columns", $"The columns option names columns the file does not have: {Names(unknown)}.",
                $"Columns in the file: {Names(names.Take(50))}.");
        OrderedDictionary<int, string> overrides = [];
        foreach (var (name, type) in opts.Columns)
            overrides[index[Fold(name)]] = type;

        List<string> candidates = [];
        foreach (var (name, format, type) in new[] { ("date_format", opts.DateFormat, "DATE"), ("timestamp_format", opts.TimestampFormat, "TIMESTAMP") })
        {
            if (format == null) continue;
            try { Parquet.Execute(con, $"SELECT try_strptime('', {Literal(format)})"); }
            catch (DuckDBException)
            {
                throw new ConversionError("invalid_option", $"{name} is not a valid strptime pattern.", Options.FormatHint);
            }
            candidates.Add(type);
        }
        CheckOverrides(con, names, overrides, opts);
        var types = Enumerable.Range(0, names.Length).Select(i => overrides.GetValueOrDefault(i, "VARCHAR")).ToArray();
        var infer = Enumerable.Range(0, names.Length).Where(i => !overrides.ContainsKey(i)).ToArray();
        if (opts.Types == "text" || infer.Length == 0) return types;

        candidates.AddRange(Candidates.Except(candidates).ToArray());
        List<string> selects = [];
        foreach (int i in infer)
        {
            string col = $"c{i}";
            selects.Add($"count({col})");
            selects.Add($"coalesce(bool_or({Match(col, Integer)} AND TRY_CAST({col} AS BIGINT) IS NULL), false)");
            foreach (string type in candidates)
                selects.Add($"coalesce(bool_and({col} IS NULL OR {Valid(type, col, opts, true)}), false)");
        }
        using var cmd = con.CreateCommand();
        cmd.CommandText = $"SELECT {string.Join(", ", selects)} FROM src";
        using var row = cmd.ExecuteReader();
        row.Read();
        for (int n = 0; n < infer.Length; n++)
        {
            int start = n * (2 + candidates.Count);
            if (row.GetInt64(start) == 0 || row.GetBoolean(start + 1)) continue;
            for (int j = 0; j < candidates.Count; j++)
            {
                if (!row.GetBoolean(start + 2 + j)) continue;
                types[infer[n]] = candidates[j];
                break;
            }
        }
        return types;
    }

    private static void CheckOverrides(DuckDBConnection con, string[] names, OrderedDictionary<int, string> overrides, Options opts)
    {
        var indices = overrides.Keys.Where(i => overrides[i] != "VARCHAR").ToArray();
        if (indices.Length == 0) return;
        var checks = indices.Select(i => $"min(line) FILTER (WHERE c{i} IS NOT NULL AND NOT {Valid(overrides[i], $"c{i}", opts, false)})");
        using var cmd = con.CreateCommand();
        cmd.CommandText = $"SELECT {string.Join(", ", checks)} FROM src";
        using var row = cmd.ExecuteReader();
        row.Read();
        var failures = Enumerable.Range(0, indices.Length).Where(j => !row.IsDBNull(j))
            .Select(j => (row.GetInt64(j), indices[j])).ToArray();
        if (failures.Length == 0) return;
        var (line, column) = failures.Min();
        throw new ConversionError("value_does_not_fit",
            $"Line {line}, column {Repr(names[column])}: the value does not fit {overrides[column]}.",
            "Fix the value, or choose a wider type in the columns option.", line, names[column]);
    }
}
