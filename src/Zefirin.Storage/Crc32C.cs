using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Zefirin.Storage;

/// <summary>
/// CRC-32C, hardware accelerated on x64 and Arm. The instruction takes several cycles but a new one can start in each,
/// so three parts of the data are done side by side and put together afterwards.
/// </summary>
internal static class Crc32C
{
    private const int LongPart = 4096;
    private const int ShortPart = 256;

    private static readonly uint[] LongShift = ShiftTable(LongPart);
    private static readonly uint[] ShortShift = ShiftTable(ShortPart);

    public static uint Compute(ReadOnlySpan<byte> data) => ~Append(~0u, data);

    public static uint Compute(ReadOnlySpan<byte> first, ReadOnlySpan<byte> second) => ~Append(Append(~0u, first), second);

    /// <summary>Checksum of data that comes in pieces; start with 0.</summary>
    public static uint Continue(uint crc, ReadOnlySpan<byte> data) => ~Append(~crc, data);

    private static uint Append(uint crc, ReadOnlySpan<byte> data)
    {
        if (data.Length >= 3 * LongPart) crc = AppendParts(crc, ref data, LongPart, LongShift);
        if (data.Length >= 3 * ShortPart) crc = AppendParts(crc, ref data, ShortPart, ShortShift);
        return AppendOne(crc, data);
    }

    private static uint AppendOne(uint crc, ReadOnlySpan<byte> data)
    {
        while (data.Length >= sizeof(ulong))
        {
            crc = BitOperations.Crc32C(crc, MemoryMarshal.Read<ulong>(data));
            data = data[sizeof(ulong)..];
        }

        foreach (var b in data) crc = BitOperations.Crc32C(crc, b);
        return crc;
    }

    /// <summary>Takes as many times three parts off the data as there are.</summary>
    private static uint AppendParts(uint crc, ref ReadOnlySpan<byte> data, int part, uint[] shift)
    {
        while (data.Length >= 3 * part)
        {
            uint second = 0, third = 0;
            ref var start = ref MemoryMarshal.GetReference(data);
            for (nint i = 0; i < part; i += sizeof(ulong)) // All reads are within the three parts.
            {
                crc = BitOperations.Crc32C(crc, Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref start, i)));
                second = BitOperations.Crc32C(second, Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref start, i + part)));
                third = BitOperations.Crc32C(third, Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref start, i + 2 * part)));
            }

            crc = Shift(shift, Shift(shift, crc) ^ second) ^ third;
            data = data[(3 * part)..];
        }

        return crc;
    }

    /// <summary>What the checksum becomes when as many zeros follow as the table was made for.</summary>
    private static uint Shift(uint[] table, uint crc) =>
        table[crc & 0xFF] ^ table[256 + (crc >> 8 & 0xFF)] ^ table[512 + (crc >> 16 & 0xFF)] ^ table[768 + (crc >> 24)];

    private static uint[] ShiftTable(int zeros)
    {
        // Each bit has its own effect, and those of several bits are combined with XOR.
        Span<uint> bits = stackalloc uint[32];
        for (var bit = 0; bit < 32; bit++)
        {
            bits[bit] = 1u << bit;
            for (var i = 0; i < zeros; i += sizeof(ulong)) bits[bit] = BitOperations.Crc32C(bits[bit], 0ul);
        }

        var table = new uint[4 * 256];
        for (var i = 0; i < table.Length; i++)
        {
            for (var bit = 0; bit < 8; bit++)
                if ((i >> bit & 1) != 0) table[i] ^= bits[i / 256 * 8 + bit];
        }

        return table;
    }
}
