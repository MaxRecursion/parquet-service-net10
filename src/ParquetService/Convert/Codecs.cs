using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;

namespace ParquetService.Convert;

internal static class Codecs
{
    private static readonly Dictionary<string, string> Modules = [];
    private static readonly Dictionary<string, string> Aliases = [];
    private static readonly Dictionary<string, char[]> Pages = [];
    private static readonly Dictionary<string, Lazy<uint[]>> Tables = [];

    static Codecs()
    {
        foreach (var row in PyCompat.Table("codecs"))
        {
            foreach (var key in row[1].Split(' ')) Modules.Add(key, row[0]);
            foreach (var key in row[2].Split(' ', StringSplitOptions.RemoveEmptyEntries)) Aliases.Add(key, row[0]);
            if (row[3].Length == 0) continue;
            if (row[3] == "multi")
            {
                Tables.Add(row[0], new(() => LoadTable(row[0])));
                continue;
            }
            var page = new char[256];
            for (int i = 0; i < page.Length; i++)
                page[i] = (char)int.Parse(row[3].AsSpan(i * 4, 4), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            Pages.Add(row[0], page);
        }
    }

    internal static string? Lookup(string name)
    {
        string key = Regex.Replace(name, "[^A-Za-z0-9.]+", "_").Trim('_').ToLowerInvariant();
        return Aliases.GetValueOrDefault(key) ?? Aliases.GetValueOrDefault(key.Replace('.', '_')) ?? Modules.GetValueOrDefault(key);
    }

    private static (Encoding Encoding, int Skip) Decoder(string name, ReadOnlySpan<byte> head)
    {
        if (name is "utf-8" or "utf-8-sig")
            return (new UTF8Encoding(false, true), name == "utf-8-sig" && head.StartsWith(Encoding.UTF8.Preamble) ? 3 : 0);
        if (name.StartsWith("utf-16", StringComparison.Ordinal))
        {
            bool be = name == "utf-16-be" || (name == "utf-16" && head.StartsWith(Encoding.BigEndianUnicode.Preamble));
            return (new UnicodeEncoding(be, false, true), name == "utf-16" && (be || head.StartsWith(Encoding.Unicode.Preamble)) ? 2 : 0);
        }
        if (name.StartsWith("utf-32", StringComparison.Ordinal))
        {
            bool be = name == "utf-32-be" || (name == "utf-32" && head.StartsWith(new byte[] { 0, 0, 254, 255 }));
            return (new UTF32Encoding(be, false, true), name == "utf-32" && (be || head.StartsWith(Encoding.UTF32.Preamble)) ? 4 : 0);
        }
        return (Encoding.GetEncoding(54936 /* gb18030 */, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback), 0);
    }

    private static int DecodePage(char[] page, ReadOnlySpan<byte> bytes, Span<char> chars)
    {
        for (int i = 0; i < bytes.Length; i++)
        {
            char c = page[bytes[i]];
            if (c == '\uffff') throw new DecoderFallbackException();
            chars[i] = c;
        }
        return bytes.Length;
    }

    private static uint[] LoadTable(string name)
    {
        using var resource = typeof(Codecs).Assembly.GetManifestResourceStream(
            $"ParquetService.Convert.CodecTables.{name}.zlib")!;
        using var stream = new ZLibStream(resource, CompressionMode.Decompress);
        using var reader = new BinaryReader(stream);
        var table = new uint[reader.ReadInt32() * 256];
        for (int i = 0; i < table.Length; i++) table[i] = reader.ReadUInt32();
        return table;
    }

    internal static TableDecoder? Multibyte(string name) =>
        Tables.TryGetValue(name, out var table) ? new(table.Value) : null;

    // gen_codec_tables.py stores a row per incomplete prefix, including those
    // Python waits to reject. Index is relative to this block, negative on carry.
    internal sealed class TableDecoder(uint[] table)
    {
        private int row, pending;

        internal int GetChars(ReadOnlySpan<byte> bytes, Span<char> chars, bool final)
        {
            int count = 0;
            for (int i = 0; i < bytes.Length; i++)
            {
                uint value = table[row + bytes[i]];
                if (value == uint.MaxValue) throw Invalid(i - pending);
                if (value >= 0xffff0000)
                {
                    row = (ushort)value * 256;
                    pending++;
                    continue;
                }
                chars[count++] = (char)value;
                if (value > char.MaxValue) chars[count++] = (char)(value >> 16);
                row = pending = 0;
            }
            if (final && pending != 0) throw Invalid(bytes.Length - pending);
            return count;
        }

        private static DecoderFallbackException Invalid(int index) => new("Invalid byte sequence.", [], index);
    }

    internal static ChunkReader Open(string path, string name) => new ChunkReader(path, name);

    // TextIOWrapper decodes whole 8 KiB windows (including the BOM) before yielding text.
    internal sealed class ChunkReader(string path, string name) : TextReader
    {
        private readonly FileStream input = File.OpenRead(path);
        private const int Window = 8192;
        private readonly byte[] bytes = new byte[Window + 3];
        private readonly char[] chars = new char[16384];
        private readonly char[]? page = Pages.GetValueOrDefault(name);
        private readonly TableDecoder? multi = Multibyte(name);
        private Decoder? decoder;
        private int pos, end, carry;
        internal ReadOnlySpan<char> Unread => chars.AsSpan(pos, end - pos);
        internal void Advance(int count) => pos += count;

        // CPython checks the unit length before validating even 80 and FF leads.
        private static int GbPrefix(ReadOnlySpan<byte> block)
        {
            int i = 0;
            while (i < block.Length)
            {
                int size = block[i] < 128 ? 1 :
                    i + 1 < block.Length && block[i + 1] is >= 0x30 and <= 0x39 ? 4 : 2;
                if (i + size > block.Length) break;
                i += size;
            }
            return i;
        }
        private bool deferred;

        public override int Peek()
        {
            while (pos == end)
            {
                if (deferred) throw new DecoderFallbackException();
                int n = input.ReadAtLeast(bytes.AsSpan(carry, Window), Window, false);
                var block = bytes.AsSpan(0, carry + n);
                pos = end = 0;
                if (page != null) end = DecodePage(page, block, chars);
                else if (multi != null) end = multi.GetChars(block, chars, n == 0);
                else
                {
                    if (decoder == null)
                    {
                        var (encoding, skip) = Decoder(name, block);
                        if (n > 0 && skip == 0 && name is "utf-16" or "utf-32") throw new DecoderFallbackException();
                        if (name == "utf-8-sig" && n < 3 && Encoding.UTF8.Preamble.StartsWith(block)) return -1;
                        decoder = encoding.GetDecoder();
                        block = block[skip..];
                    }
                    // Python waits for a third byte before rejecting a surrogate prefix.
                    if (name is "utf-8" or "utf-8-sig" && block.Length >= 2 &&
                        block[^2] == 0xed && block[^1] is >= 0xa0 and <= 0xbf)
                    {
                        deferred = true;
                        block = block[..^2];
                    }
                    // Flush before a deferred ED: any unfinished earlier lead is invalid now.
                    int size = name == "gb18030" && n != 0 ? GbPrefix(block) : block.Length;
                    end = decoder.GetChars(block[..size], chars, n == 0 || deferred);
                    carry = block.Length - size;
                    if (carry != 0) block[size..].CopyTo(bytes);
                }
                if (n == 0 && end == 0) return -1;
            }
            return chars[pos];
        }

        public override int Read()
        {
            int c = Peek();
            if (c >= 0) pos++;
            return c;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) input.Dispose();
            base.Dispose(disposing);
        }
    }

    // Python diagnoses decoding errors by decoding LF-delimited byte strings separately.
    internal static long? FirstUndecodableLine(string path, string name)
    {
        using var file = File.OpenRead(path);
        var bytes = new byte[8192];
        var chars = new char[16384];
        long line = 1;
        var multi = Multibyte(name);
        Decoder? decoder = null;
        try
        {
            int n;
            while ((n = file.Read(bytes)) != 0)
            {
                var rest = bytes.AsSpan(0, n);
                while (!rest.IsEmpty)
                {
                    int end = rest.IndexOf((byte)10);
                    var part = end < 0 ? rest : rest[..(end + 1)];
                    rest = rest[part.Length..];
                    if (multi != null) multi.GetChars(part, chars, end >= 0);
                    else if (Pages.TryGetValue(name, out var page)) DecodePage(page, part, chars);
                    else
                    {
                        decoder ??= Decoder(name, part).Encoding.GetDecoder();
                        decoder.GetChars(part, chars, end >= 0);
                    }
                    if (end >= 0) { line++; decoder = null; }
                }
            }
            decoder?.GetChars([], chars, true);
            multi?.GetChars([], chars, true);
            return null;
        }
        catch (DecoderFallbackException) { return line; }
    }
}
