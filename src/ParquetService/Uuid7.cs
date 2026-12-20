using System.Buffers.Binary;
using System.Security.Cryptography;

namespace ParquetService;

internal static class Uuid7
{
    private static readonly Lock Gate = new();
    private static long last = -1;
    private static long counter;

    internal static Guid New() => New(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());

    // Same layout as Python: 48 time bits, a 42-bit counter across the version
    // and variant fields, then 32 random bits. Reserve one bit for overflow.
    internal static Guid New(long milliseconds)
    {
        Span<byte> bytes = stackalloc byte[16];
        RandomNumberGenerator.Fill(bytes);
        lock (Gate)
        {
            if (milliseconds > last)
            {
                last = milliseconds;
                counter = BinaryPrimitives.ReadInt64BigEndian(bytes) & ((1L << 41) - 1);
            }
            else if (++counter == 1L << 42)
            {
                last++;
                counter = 0;
            }
            BinaryPrimitives.WriteInt64BigEndian(bytes, (last << 16) | 0x7000 | (counter >> 30));
            BinaryPrimitives.WriteUInt32BigEndian(bytes[8..], 0x80000000 | ((uint)counter & 0x3fffffff));
        }
        return new Guid(bytes, bigEndian: true);
    }
}
