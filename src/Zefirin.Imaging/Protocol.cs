using System.Buffers.Binary;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace Zefirin.Imaging;

/// <summary>What the server asks of the worker process.</summary>
/// <param name="Format">jxl, avif, webp, jpeg or png; "basic" picks jpeg, or png for images with transparency. "info" returns the ThumbHash instead of an image.</param>
/// <param name="Cover">Fills Width × Height and crops the rest, instead of fitting inside.</param>
/// <param name="Position">What cropping keeps: center, top, bottom, left or right.</param>
/// <param name="Animated">Animations stay some: as GIF for "basic" and "gif", otherwise as WebP.</param>
/// <param name="FocusX">From 0 to 1; with FocusY it takes the place of Position.</param>
public sealed record ImageJob(
    string Format, int? Width, int? Height, bool Cover, string Position, int? Quality, long MaxPixels, bool Animated = false,
    double? FocusX = null, double? FocusY = null)
{
    public const string Info = "info", Basic = "basic";

    /// <summary>Between PNG and JPEG XL without loss, at full size and with the color profile. Packing fails if it isn't worth it or a pixel would change.</summary>
    public const string PngPack = "png-pack", PngUnpack = "png-unpack";

    /// <summary>For workers started with a library for JPEG XL. Unpacking gets the length of the JPEG as Width.</summary>
    public const string JpegTest = "jpeg-test", JpegPack = "jpeg-pack", JpegUnpack = "jpeg-unpack";

    /// <summary>Not for images: says what the sandbox doesn't prevent. Position is a file outside of it.</summary>
    public const string SandboxTest = "sandbox-test";
}

/// <param name="Error">Set if the image could not be processed; fit to show to the client.</param>
/// <param name="SourceWidth">Size of the original, after turning it upright.</param>
/// <param name="MaxPixels">Set if the image has more pixels than this, which was the limit.</param>
public sealed record ImageJobResult(string? Error, string ContentType, int Width, int Height, int SourceWidth, int SourceHeight, long? MaxPixels = null);

[JsonSerializable(typeof(ImageJob))]
[JsonSerializable(typeof(ImageJobResult))]
public sealed partial class ImagingJson : JsonSerializerContext;

/// <summary>Messages between server and worker: length and JSON, then length and image data. Little endian.</summary>
public static class Protocol
{
    private const int MaxHeader = 64 * 1024;

    public static async Task WriteAsync<T>(Stream stream, T header, JsonTypeInfo<T> type, ReadOnlyMemory<byte> data, CancellationToken cancellationToken = default)
    {
        var json = JsonSerializer.SerializeToUtf8Bytes(header, type);
        var start = new byte[4 + json.Length + 4];
        BinaryPrimitives.WriteInt32LittleEndian(start, json.Length);
        json.CopyTo(start, 4);
        BinaryPrimitives.WriteInt32LittleEndian(start.AsSpan(4 + json.Length), data.Length);
        await stream.WriteAsync(start, cancellationToken);
        await stream.WriteAsync(data, cancellationToken);
        await stream.FlushAsync(cancellationToken);
    }

    /// <summary>Null at the end of the stream.</summary>
    public static async Task<(T Header, byte[] Data)?> ReadAsync<T>(Stream stream, JsonTypeInfo<T> type, int maxData, CancellationToken cancellationToken = default)
        where T : class
    {
        var length = new byte[4];
        if (await stream.ReadAtLeastAsync(length, 4, throwOnEndOfStream: false, cancellationToken) < 4) return null;
        var json = await ReadBlockAsync(stream, length, MaxHeader, cancellationToken);
        await stream.ReadExactlyAsync(length, cancellationToken);
        var data = await ReadBlockAsync(stream, length, maxData, cancellationToken);
        return (JsonSerializer.Deserialize(json, type) ?? throw new InvalidDataException("Empty message."), data);
    }

    private static async Task<byte[]> ReadBlockAsync(Stream stream, byte[] length, int max, CancellationToken cancellationToken)
    {
        var count = BinaryPrimitives.ReadInt32LittleEndian(length);
        if (count < 0 || count > max) throw new InvalidDataException($"A message of {count} bytes is not allowed.");
        var block = GC.AllocateUninitializedArray<byte>(count);
        await stream.ReadExactlyAsync(block, cancellationToken);
        return block;
    }
}
