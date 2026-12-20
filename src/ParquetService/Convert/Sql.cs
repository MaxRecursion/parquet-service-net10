namespace ParquetService.Convert;

internal static class Sql
{
    internal static string Ident(string name) => Quote(name, '"');
    internal static string Literal(string value) => Quote(value, '\'');

    private static string Quote(string text, char quote)
    {
        if (text.Contains('\0'))
            throw new ArgumentException("NUL in SQL text", nameof(text));
        return quote + text.Replace(quote.ToString(), new string(quote, 2), StringComparison.Ordinal) + quote;
    }
}
