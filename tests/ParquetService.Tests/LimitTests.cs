using System.Buffers.Text;
using ParquetService.Api;

namespace ParquetService.Tests;

public sealed class LimitTests
{
    [Theory]
    [InlineData(-1, 1, 60)]
    [InlineData(-0.5, 10, 3)]
    [InlineData(-0.500001, 10, 4)]
    [InlineData(-0.001, 1, 1)]
    [InlineData(-1, 120, 1)]
    public void RoundUpFractionalWait(double tokens, int rate, int expected) =>
        Assert.Equal(expected, Limits.RetryAfter(tokens, rate));

    [Fact]
    public void PrintableLatin1()
    {
        Assert.False(Limits.PrintableKey(""));
        Assert.True(Limits.PrintableKey(new string('é', 255)));
        Assert.False(Limits.PrintableKey(new string('x', 256)));
        for (int c = 0; c <= 256; c++)
        {
            bool printable = c is >= 32 and < 127 or > 160 and < 256 and not 173;
            Assert.Equal(printable, Limits.PrintableKey($"a{(char)c}b"));
        }
    }

    [Fact]
    public void KeyFormat()
    {
        var (id, secret) = Admin.NewKey();
        Assert.Matches("^[a-f0-9]{12}$", id);
        Assert.True(secret.Length == 43 && secret.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'));
        Assert.Equal(32, Base64Url.DecodeFromChars(secret).Length);
    }
}
