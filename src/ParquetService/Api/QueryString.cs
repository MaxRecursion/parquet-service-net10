using System.Net;
using ParquetService.Convert;

namespace ParquetService.Api;

internal static class QueryString
{
    internal static IEnumerable<(string Name, string Value)> Parse(string? raw)
    {
        if (string.IsNullOrEmpty(raw)) yield break;
        foreach (string field in (raw.StartsWith('?') ? raw[1..] : raw).Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var pair = field.Split('=', 2);
            yield return (WebUtility.UrlDecode(pair[0]), pair.Length > 1 ? WebUtility.UrlDecode(pair[1]) : "");
        }
    }

    internal static Dictionary<string, string> Upload(string? raw)
    {
        Dictionary<string, string> result = new(StringComparer.Ordinal);
        foreach (var (name, value) in Parse(raw))
            if (value.Contains('\0') || !result.TryAdd(name, value)) throw new ConversionError("invalid_option");
        return result;
    }

    internal static (int Limit, Guid? Cursor) Page(string? raw)
    {
        string limit = "20";
        string? cursor = null;
        foreach (var pair in Parse(raw))
            if (pair.Name == "limit") limit = pair.Value;
            else if (pair.Name == "cursor") cursor = pair.Value;
        try
        {
            var count = PyCompat.Integer(limit);
            if (count < 1 || count > 100) throw new FormatException();
            return ((int)count, cursor == null ? null : PyCompat.Uuid(cursor));
        }
        catch (FormatException) { throw new ConversionError("invalid_page"); }
    }
}
