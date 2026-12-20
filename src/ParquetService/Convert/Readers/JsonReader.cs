using System.Buffers;
using System.Buffers.Text;
using System.Text;

namespace ParquetService.Convert.Readers;

internal static class JsonReader
{
    private const int Chunk = 1 << 20;
    private static readonly string[] Required = ["encoding", "data"];
    private const string Hint = """Send one JSON object: {"filename": "...", "encoding": "base64" or "text", "data": "..."}.""";
    private static ConversionError Invalid(string message) => new("json_invalid", message, Hint);

    internal static IEnumerable<(long, string[])> Read(string path, Options opts, string scratch)
    {
        string raw = Path.Combine(scratch, "json_data.raw");
        var fields = Extract(path, raw);
        var missing = Required.Except(fields.Keys).ToArray();
        if (missing.Length > 0)
            throw Invalid($"The JSON object has no {string.Join(" or ", missing)} field.");
        switch (fields["encoding"])
        {
            case "text":
                if (opts.Encoding is not (null or "utf-8"))
                    throw new ConversionError("invalid_option",
                        "The encoding parameter applies only to base64 data; text data is already Unicode.",
                        "Remove the encoding parameter, or send the original bytes as base64.");
                break;
            case "base64":
                string decoded = Path.Combine(scratch, "json_data.csv");
                DecodeBase64(raw, decoded);
                File.Delete(raw);
                raw = decoded;
                break;
            default: throw Invalid("The \"encoding\" field must be \"base64\" or \"text\".");
        }
        foreach (var row in CsvReader.Read(raw, opts, scratch)) yield return row;
    }

    private static ConversionError BadBase64(string why) => new("json_invalid_base64",
        $"The data field is not valid base64: {why}.",
        "Use standard base64 with padding (RFC 4648 section 4), not the URL-safe alphabet.");

    internal static void DecodeBase64(string source, string destination, int chunk = Chunk)
    {
        using var input = File.OpenRead(source);
        using var output = File.Create(destination);
        var buffer = new byte[chunk + 3];
        int pending = 0, n;
        bool finished = false;
        while ((n = input.Read(buffer, pending, chunk)) > 0)
        {
            int size = pending;
            for (int i = pending; i < n + pending; i++)
                if (!White(buffer[i])) buffer[size++] = buffer[i];
            pending = size % 4;
            var block = buffer.AsSpan(0, size - pending);
            if (block.IsEmpty) continue;
            int pad = block.IndexOf((byte)'=');
            if (finished || (pad >= 0 && (pad < block.Length - 2 || block[^1] != '=')))
                throw BadBase64("padding (=) appears before the end");
            finished = pad >= 0;
            if (finished)
            {
                // Python ignores unused pad bits. .NET 10 requires them to be zero.
                ReadOnlySpan<byte> alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/"u8;
                int digit = alphabet.IndexOf(block[pad - 1]);
                if (digit >= 0) block[pad - 1] = alphabet[digit & (pad == block.Length - 2 ? 0x30 : 0x3c)];
            }
            if (Base64.DecodeFromUtf8InPlace(block, out int written) != OperationStatus.Done)
                throw BadBase64("it contains characters outside the base64 alphabet");
            output.Write(block[..written]);
            buffer.AsSpan(block.Length, pending).CopyTo(buffer);
        }
        if (pending > 0) throw BadBase64("its length is not a multiple of 4");
    }

    private static bool White(byte value) => value is 32 or 9 or 10 or 13;

    internal static Dictionary<string, string> Extract(string path, string dataPath, int chunk = Chunk)
    {
        using var input = File.OpenRead(path);
        using var output = File.Create(dataPath);
        var scanner = new Scanner(input, chunk);
        Dictionary<string, string> fields = [];
        scanner.SkipBom();
        scanner.Expect('{');
        if (scanner.Token() != '}')
        {
            while (true)
            {
                string key = scanner.Small();
                if (key is not ("filename" or "encoding" or "data"))
                    throw Invalid($"Unknown field {PyCompat.Repr(string.Concat(key.EnumerateRunes().Take(40)))} in the JSON object.");
                if (!fields.TryAdd(key, ""))
                    throw Invalid($"The field {PyCompat.Repr(key)} appears twice.");
                scanner.Expect(':');
                if (scanner.Token() != '"') throw scanner.Error($"the value of \"{key}\" must be a string");
                if (key == "data") scanner.CopyString(output);
                else fields[key] = scanner.Small();
                int token = scanner.Token();
                if (token == '}') break;
                if (token != ',') throw scanner.Error("expected , or }");
                scanner.Expect(',');
            }
        }
        scanner.Expect('}');
        if (scanner.Token() != -1) throw scanner.Error("unexpected content after the JSON object");
        return fields;
    }

    // Preserve unconsumed bytes across refills, including a partial escape.
    private sealed class Scanner(Stream input, int chunk)
    {
        private static readonly SearchValues<byte> Special = SearchValues.Create(
            Enumerable.Range(0, 32).Select(i => (byte)i).Append((byte)'"').Append((byte)'\\').ToArray());
        private static readonly UTF8Encoding Strict = new(false, true);
        private readonly byte[] buffer = new byte[chunk + 6];
        private int pos, end;
        private long consumed;
        private Span<byte> Rest => buffer.AsSpan(pos, end - pos);

        private bool Fill(int count)
        {
            while (end - pos < count)
            {
                Rest.CopyTo(buffer);
                consumed += pos;
                end -= pos;
                pos = 0;
                int n = input.Read(buffer, end, chunk);
                if (n == 0) return false;
                end += n;
            }
            return true;
        }

        internal ConversionError Error(string why) => Invalid($"Invalid JSON at byte {consumed + pos + 1}: {why}.");

        internal void SkipBom()
        {
            if (Fill(3) && Rest.StartsWith(Encoding.UTF8.Preamble)) pos += 3;
        }

        internal int Token()
        {
            while (Fill(1))
            {
                if (!White(buffer[pos])) return buffer[pos];
                pos++;
            }
            return -1;
        }

        internal void Expect(char c)
        {
            if (Token() != c) throw Error($"expected {c}");
            pos++;
        }

        internal string Small()
        {
            using var data = new MemoryStream();
            CopyString(data, true);
            try { return Strict.GetString(data.GetBuffer(), 0, (int)data.Length); }
            catch (DecoderFallbackException) { throw Error("a key or short value is not valid UTF-8"); }
        }

        internal void CopyString(Stream sink, bool small = false)
        {
            Expect('"');
            while (Fill(1))
            {
                int n = Rest.IndexOfAny(Special);
                bool refill = n < 0;
                if (refill) n = end - pos;
                if (small && sink.Length + n > 4096) throw Error("a key or short value is longer than 4096 bytes");
                sink.Write(Rest[..n]);
                pos += n;
                if (refill) continue;
                if (buffer[pos] == '"') { pos++; return; }
                if (buffer[pos] < 32) throw Error("a control character inside a string must be escaped");
                Escape(sink, small);
                if (small && sink.Length > 4096) throw Error("a key or short value is longer than 4096 bytes");
            }
            throw Error("a string is never closed");
        }

        private void Escape(Stream sink, bool small)
        {
            if (!Fill(2)) throw Error("a string is never closed");
            char kind = (char)buffer[pos + 1];
            if (kind != 'u')
            {
                sink.WriteByte((byte)(kind switch
                {
                    '"' or '\\' or '/' => kind,
                    'b' => '\b',
                    'f' => '\f',
                    'n' => '\n',
                    'r' => '\r',
                    't' => '\t',
                    _ => throw Error("unknown escape sequence")
                }));
                if (small && sink.Length > 4096) throw Error("a key or short value is longer than 4096 bytes");
                pos += 2;
                return;
            }
            const string unpaired = "an unpaired surrogate escape";
            char first = Hex4();
            int cp = first;
            if (char.IsHighSurrogate(first))
            {
                if (!Fill(2) || !Rest.StartsWith("\\u"u8)) throw Error(unpaired);
                char low = Hex4();
                if (!char.IsLowSurrogate(low)) throw Error(unpaired);
                cp = char.ConvertToUtf32(first, low);
            }
            else if (char.IsLowSurrogate(first)) throw Error(unpaired);
            Span<byte> bytes = stackalloc byte[4];
            int count = new Rune(cp).EncodeToUtf8(bytes);
            sink.Write(bytes[..count]);
        }

        private char Hex4()
        {
            if (!Fill(6)) throw Error("a string is never closed");
            if (!Utf8Parser.TryParse(Rest.Slice(2, 4), out ushort code, out int n, 'X') || n != 4)
                throw Error("invalid \\u escape");
            pos += 6;
            return (char)code;
        }
    }
}
