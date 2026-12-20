namespace ParquetService.Convert;

// Exit 2 is final. Retry is only the HTTP Retry-After interval.
internal sealed class ConversionError(string code, string message = "", string hint = "",
    long? line = null, string? column = null, int retry = 5) : Exception(message)
{
    internal string Code => code;
    internal string Hint => hint;
    internal long? Line => line;
    internal string? Column => column;
    internal int Retry => retry;
    internal object AsDict() => new { code, message = Message, hint, line, column };
}
