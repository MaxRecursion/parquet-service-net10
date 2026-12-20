using System.Buffers;
using System.Text;
using static ParquetService.Convert.Normalise;

namespace ParquetService.Convert.Readers;

internal static class CsvReader
{
    private enum State { Start, Plain, Quoted, Closing }

    internal static IEnumerable<(long, string[])> Read(string path, Options opts, string scratch)
    {
        using var input = Codecs.Open(path, opts.Encoding ?? "utf-8-sig");
        var delimiter = Rune.GetRuneAt(opts.Delimiter, 0);
        var separators = SearchValues.Create(opts.Delimiter + "\"\r\n");
        long physical = 1, start = 1;
        var state = State.Start;
        List<string> cells = [];
        var field = new StringBuilder();
        int length = 0;
        bool cr = false, nonempty = false;
        long count = 0, chars = 0;
        int? width = null;

        ConversionError Malformed(string why, int current = -1)
        {
            // csv.reader receives a complete physical line. Finish decoding it before
            // reporting syntax errors, without keeping the rest of the line.
            try
            {
                int c = current;
                if (c is not ('\r' or '\n'))
                    while ((c = input.Read()) is not (-1 or '\r' or '\n')) { }
                if (c == '\r') input.Peek();
            }
            catch (DecoderFallbackException) { return EncodingError(path, opts.Encoding); }
            return new("csv_malformed",
                $"The record that starts on line {start} is not valid CSV ({why}).",
                "Check that line for a missing closing quote or a quote inside an unquoted field.", start);
        }

        bool Header() => width == null && opts.Header;
        bool Discard() => !Header() && (count > (width ?? MaxChars) || chars > MaxChars);

        void Save()
        {
            nonempty |= length != 0;
            // Normalise strips one leading BOM before checking the first data row.
            if (width == null && !opts.Header && count == 0 && field.Length != 0 && field[0] == '\ufeff') chars--;
            count++;
            // Delay allocating empty prefixes. Once wider than the actual header,
            // discard the row but continue checking quotes and counting fields.
            if (Discard()) cells.Clear();
            else if (nonempty)
            {
                while (cells.Count < count - 1) cells.Add("");
                cells.Add(field.ToString());
            }
            field.Clear();
            length = 0;
            state = State.Start;
        }

        string[] Finish()
        {
            if (nonempty)
            {
                if (width != null && count != width) throw FieldCount(start, count, width.Value);
                if (Discard()) throw RowTooLarge(start);
                width ??= (int)count;
            }
            count = chars = 0;
            nonempty = false;
            return cells.ToArray();
        }

        while (true)
        {
            // Scan ordinary BMP text in the current decoded window only. Quotes,
            // line breaks and surrogate pairs take the scalar path below.
            if (state != State.Closing && !input.Unread.IsEmpty)
            {
                var span = input.Unread[..Math.Min(input.Unread.Length, 1024)];
                int stop = span.IndexOfAny(separators);
                if (stop >= 0) span = span[..stop];
                if (!Ascii.IsValid(span))
                {
                    int i = 0;
                    while (i < span.Length && !char.IsHighSurrogate(span[i])) i++;
                    span = span[..i];
                }
                if (!span.IsEmpty)
                {
                    cr = false;
                    if (state != State.Quoted) state = State.Plain;
                    input.Advance(span.Length);
                    length += span.Length;
                    if (length > MaxChars)
                        throw Malformed($"a cell is longer than {PyCompat.Thousands(MaxChars)} characters");
                    chars += span.Length;
                    if (!Discard() && count != width) field.Append(span);
                    continue;
                }
            }
            int c;
            try
            {
                c = input.Read();
                if (c == '\r') input.Peek();
                if (c is >= 0xd800 and <= 0xdbff) c = char.ConvertToUtf32((char)c, (char)input.Read());
            }
            catch (DecoderFallbackException) { throw EncodingError(path, opts.Encoding); }

            if (c == -1) break;
            bool paired = cr && c == '\n';
            cr = c == '\r';
            if (paired && state != State.Quoted) continue;
            if (!paired && c is '\r' or '\n') physical++;

            if (state == State.Quoted)
            {
                if (c == '"') { state = State.Closing; continue; }
            }
            else if (c is '\r' or '\n')
            {
                if (state != State.Start || count != 0) Save();
                yield return (start, Finish());
                cells.Clear();
                start = physical;
                continue;
            }
            else if (c == delimiter.Value)
            {
                Save();
                continue;
            }
            else if (state == State.Closing)
            {
                if (c != '"') throw Malformed($"'{delimiter}' expected after '\"'");
                state = State.Quoted;
            }
            else if (state == State.Start && c == '"')
            {
                state = State.Quoted;
                continue;
            }
            else state = State.Plain;

            if (++length > MaxChars)
                throw Malformed($"a cell is longer than {PyCompat.Thousands(MaxChars)} characters", c);
            chars++;
            if (Discard() || count == width) continue;
            if (c <= char.MaxValue) field.Append((char)c);
            else field.Append(new Rune(c));
        }
        if (state == State.Quoted) throw Malformed("a quoted cell is never closed");
        if (state != State.Start || count > 0)
        {
            Save();
            yield return (start, Finish());
        }
    }

    private static ConversionError EncodingError(string path, string? encoding)
    {
        var line = Codecs.FirstUndecodableLine(path, encoding ?? "utf-8");
        string where = line == null ? "" : $" (first problem on line {line})";
        return new ConversionError("invalid_encoding", $"The file is not valid {encoding ?? "UTF-8"}{where}.",
            encoding == null
                ? "Pass the file's character encoding in the encoding parameter, for example encoding=windows-1252, or save the file as UTF-8."
                : "Check the encoding parameter; omit it if the file is UTF-8.", line);
    }
}
