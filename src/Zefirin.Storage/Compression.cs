using System.Buffers;
using System.Buffers.Binary;
using System.IO.Compression;
using System.Numerics;

namespace Zefirin.Storage;

/// <summary>Decides what to compress with zstd, and does it for data that is in memory.</summary>
internal static class Compression
{
    /// <summary>Bytes looked at to find out whether a large file is worth compressing.</summary>
    public const int SampleSize = 64 * 1024;

    private const int MinLength = 256;
    public const int MinLengthWithDictionary = 48;

    // Compressed already; trying again would only cost time.
    private static readonly HashSet<string> CompressedTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "image/png", "image/jpeg", "image/gif", "image/webp", "image/avif", "image/jxl", "image/heic", "image/heif",
        "audio/mpeg", "audio/mp4", "audio/aac", "audio/ogg", "audio/opus", "audio/webm", "audio/flac",
        "font/woff", "font/woff2",
        "application/zip", "application/gzip", "application/x-gzip", "application/zstd", "application/x-bzip2", "application/x-xz",
        "application/x-7z-compressed", "application/vnd.rar", "application/x-rar-compressed",
    };

    /// <summary>
    /// Compresses into a rented array that the caller returns. Null if the data doesn't get at least a tenth smaller,
    /// because then reading it back faster is worth more.
    /// </summary>
    public static byte[]? TryCompress(string contentType, ReadOnlySpan<byte> data, int level, out int length, ZstandardDictionary? dictionary = null)
    {
        length = 0;
        if (level <= 0 || data.Length < (dictionary is null ? MinLength : MinLengthWithDictionary) || IsCompressedType(contentType)) return null;

        var limit = data.Length - data.Length / 10;
        var buffer = ArrayPool<byte>.Shared.Rent(limit);
        if (dictionary is null
            ? ZstandardEncoder.TryCompress(data, buffer.AsSpan(0, limit), out length, level, 0)
            : ZstandardEncoder.TryCompress(data, buffer.AsSpan(0, limit), out length, dictionary, 0)) return buffer;
        ArrayPool<byte>.Shared.Return(buffer);
        return null;
    }

    // The client takes longer than this level does, so it notices nothing.
    private const int SlowClientLevel = 6;
    private static readonly int MaxStronger = Math.Max(1, Environment.ProcessorCount / 4);
    private static int _stronger;

    /// <summary>Compresses a chunk of a large file. False if it doesn't fit into the target.</summary>
    /// <param name="slowClient">The data came slowly, so there is time to make it smaller, unless many are at it already.</param>
    public static bool TryCompressChunk(ReadOnlySpan<byte> data, Span<byte> target, out int length, int level, bool slowClient)
    {
        // Who chose a lower level than the default wants to save work.
        if (!slowClient || level is < 3 or >= SlowClientLevel) return ZstandardEncoder.TryCompress(data, target, out length, level, 0);
        try
        {
            if (Interlocked.Increment(ref _stronger) <= MaxStronger) level = SlowClientLevel;
            return ZstandardEncoder.TryCompress(data, target, out length, level, 0);
        }
        finally
        {
            Interlocked.Decrement(ref _stronger);
        }
    }

    /// <summary>Compresses data to how it differs from other data, which must be there again for reading it. Null if that takes more than the limit.</summary>
    public static byte[]? TryDifference(ReadOnlySpan<byte> data, ReadOnlyMemory<byte> basis, int limit, int level)
    {
        if (limit <= 0) return null;
        var target = ArrayPool<byte>.Shared.Rent(limit);
        try
        {
            // It must see all of both. For large ones, only that mode finds what is far away.
            var window = Math.Clamp(BitOperations.Log2((uint)(data.Length + basis.Length)) + 1, ZstandardCompressionOptions.MinWindowLog2, MaxWindow);
            using var encoder = new ZstandardEncoder(new ZstandardCompressionOptions { Quality = level, WindowLog2 = window, EnableLongDistanceMatching = data.Length + basis.Length > 2 * 1024 * 1024 });
            encoder.SetPrefix(basis);
            return encoder.Compress(data, target.AsSpan(0, limit), out var read, out var written, isFinalBlock: true) == OperationStatus.Done && read == data.Length
                ? target.AsSpan(0, written).ToArray() : null;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(target);
        }
    }

    public static bool TryApply(ReadOnlySpan<byte> difference, ReadOnlyMemory<byte> basis, Span<byte> target)
    {
        using var decoder = new ZstandardDecoder(MaxWindow);
        decoder.SetPrefix(basis);
        return decoder.Decompress(difference, target, out _, out var written) == OperationStatus.Done && written == target.Length;
    }

    private const int MaxWindow = 27;

    public static bool IsWorthwhile(string contentType, ReadOnlySpan<byte> start, int level)
    {
        if (TryCompress(contentType, start[..Math.Min(start.Length, SampleSize)], level, out _) is not { } buffer) return false;
        ArrayPool<byte>.Shared.Return(buffer);
        return true;
    }

    public static bool TryDecompress(ReadOnlySpan<byte> data, Span<byte> target) =>
        ZstandardDecoder.TryDecompress(data, target, out var written) && written == target.Length;

    public static bool TryDecompress(ReadOnlySpan<byte> data, Span<byte> target, ZstandardDictionary dictionary) =>
        ZstandardDecoder.TryDecompress(data, target, out var written, dictionary) && written == target.Length;

    /// <summary>ID of the dictionary that is needed to decompress this, from the start of the zstd frame; 0 for none.</summary>
    public static uint DictionaryOf(ReadOnlySpan<byte> data)
    {
        if (data.Length < 10) return 0;
        var at = (data[4] & 0x20) != 0 ? 5 : 6;
        return (data[4] & 3) switch
        {
            0 => 0,
            1 => data[at],
            2 => BinaryPrimitives.ReadUInt16LittleEndian(data[at..]),
            _ => BinaryPrimitives.ReadUInt32LittleEndian(data[at..]),
        };
    }

    public static bool IsCompressedType(string contentType)
    {
        var end = contentType.IndexOf(';');
        var type = (end < 0 ? contentType : contentType[..end]).Trim();
        return CompressedTypes.Contains(type) || type.StartsWith("video/", StringComparison.OrdinalIgnoreCase);
    }
}
