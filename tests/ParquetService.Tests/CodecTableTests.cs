using System.Globalization;
using System.IO.Compression;
using System.Text;
using static System.Convert;

namespace ParquetService.Tests;

public sealed class CodecTableTests : ConverterTests
{
    [Fact]
    public void StrictTextAndErrorOffsetsMatchPython()
    {
        using var resource = typeof(CodecTableTests).Assembly.GetManifestResourceStream(
            "ParquetService.Tests.codec-golden.tsv.gz")!;
        using var gzip = new GZipStream(resource, CompressionMode.Decompress);
        using var reader = new StreamReader(gzip);
        Dictionary<string, int> counts = [];
        while (reader.ReadLine() is string line)
        {
            string[] fields = line.Split('\t');
            string name = fields[0];
            counts[name] = counts.GetValueOrDefault(name) + 1;
            byte[] raw = FromHexString(fields[1]);
            Assert.Equal(fields[2], Decode(name, raw, raw.Length));
            Assert.Equal(fields[2], Decode(name, raw, 1));
        }
        Assert.Equal(15, counts.Count);
        Assert.All(counts.Values, count => Assert.True(count >= 2000));
    }

    private static string Decode(string name, byte[] raw, int chunk)
    {
        var decoder = Codecs.Multibyte(name)!;
        var chars = new char[raw.Length * 2];
        int offset = 0, count = 0;
        try
        {
            for (; offset < raw.Length; offset += chunk)
                count += decoder.GetChars(raw.AsSpan(offset, chunk), chars.AsSpan(count), false);
            count += decoder.GetChars([], chars.AsSpan(count), true);
            return ToHexStringLower(Encoding.UTF8.GetBytes(chars, 0, count));
        }
        catch (DecoderFallbackException e)
        {
            return "-" + (offset + e.Index).ToString(CultureInfo.InvariantCulture);
        }
    }

    [Theory]
    [InlineData("big5", "a6572ca67e0d0aa4a4a4e52ca4e90d0a", "中文")]
    [InlineData("big5hkscs", "a6572ca67e0d0a88452ca4e90d0a", "𠄌")]
    [InlineData("cp932", "96bc2c944e0d0aeee02c93fa0d0a", "髙")]
    [InlineData("euc_jp", "ccbe2cc7af0d0ac5ecb5fe2cc6fc0d0a", "東京")]
    [InlineData("gbk", "c3fb2cc4ea0d0ababad7d62cc8d50d0a", "汉字")]
    [InlineData("shift_jis", "96bc2c944e0d0a938c8b9e2c93fa0d0a", "東京")]
    [InlineData("euc_kr", "d9a32cd2b40d0ac7d1b1db2ceced0d0a", "한글")]
    public void CsvAndBase64ToParquet(string name, string hex, string value)
    {
        byte[] csv = FromHexString(hex);
        foreach (string format in new[] { "csv", "json" })
        {
            byte[] Wrap(byte[] data) => format == "csv" ? data :
                Encoding.UTF8.GetBytes(Command.Dumps(new { encoding = "base64", data = ToBase64String(data) }));

            Schema(RunBytes(Wrap(csv), format, "--encoding", name), "名:VARCHAR 年:VARCHAR");
            Row(Assert.Single(Rows()), value, "日");

            byte[] invalid = [.. csv, .. new byte[8191 - csv.Length], csv[0], 10];
            var error = Error(RunBytes(Wrap(invalid), format, "--encoding", name), "invalid_encoding", 3);
            Assert.Equal($"The file is not valid {name} (first problem on line 3).", error.GetProperty("message").GetString());
        }
    }

    [Theory]
    [InlineData("gb18030", "80", "csv_malformed")]
    [InlineData("gb18030", "ff", "csv_malformed")]
    [InlineData("gb18030", "8030", "csv_malformed")]
    [InlineData("gb18030", "ff3081", "csv_malformed")]
    [InlineData("gb18030", "800a", "invalid_encoding")]
    [InlineData("shift_jis", "80", "invalid_encoding")]
    [InlineData("big5", "ff", "csv_malformed")]
    [InlineData("euc_jp", "8f00", "csv_malformed")]
    [InlineData("euc_kr", "a4d40000000000", "csv_malformed")]
    public void PythonWindowDeterminesWhichErrorWins(string name, string hex, string expected)
    {
        byte[] suffix = FromHexString(hex);
        var prefix = Encoding.ASCII.GetBytes("a\n\"x\"y\n".PadRight(8192 - suffix.Length, 'x'));
        Error(RunBytes([.. prefix, .. suffix, 10], "csv", "--encoding", name), expected, expected == "csv_malformed" ? 2 : 3);
    }
}
