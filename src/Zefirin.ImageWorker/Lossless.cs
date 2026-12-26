using System.Buffers.Binary;
using ImageMagick;
using Zefirin.Imaging;

namespace Zefirin.ImageWorker;

/// <summary>PNG to JPEG XL and back, so that every pixel and the color profile stay the same.</summary>
internal static class Lossless
{
    // The primaries of sRGB, as PNG writes them.
    private static readonly uint[] SrgbPrimaries = [31270, 32900, 64000, 33000, 30000, 60000, 15000, 6000];

    // JPEG XL always says which colors it has: an image without a profile, which means sRGB, comes back with one of these.
    private static readonly Lazy<byte[][]> Implied = new(() => [.. new[] { false, true }.Select(gray =>
    {
        using var image = new MagickImage((byte[])[200, gray ? (byte)200 : (byte)0, 200, 255], new MagickReadSettings { Format = MagickFormat.Rgba, Width = 1, Height = 1, Depth = 8 });
        if (gray) image.ColorType = ColorType.Grayscale;
        image.Quality = 100;
        using var packed = new MagickImage(image.ToByteArray(MagickFormat.Jxl), new MagickReadSettings { Format = MagickFormat.Jxl });
        return packed.GetColorProfile()?.ToByteArray() ?? [];
    })]);

    public static (ImageJobResult, byte[]) Run(ImageJob job, byte[] data, MagickFormat format) => job.Format == ImageJob.PngPack ? Pack(job, data, format) : Unpack(data, format);

    private static (ImageJobResult, byte[]) Pack(ImageJob job, byte[] png, MagickFormat format)
    {
        if (format != MagickFormat.Png || !IsPlain(png)) return Processor.Failed("This PNG has something that would get lost.");
        if (Processor.IsTooLarge(new MagickImageInfo(png, new MagickReadSettings { Format = format }), job)) return Processor.Failed("The image is too large.");

        using var image = new MagickImage(png, new MagickReadSettings { Format = format });
        image.Quality = 100; // Without loss.
        image.Settings.SetDefine(MagickFormat.Jxl, "effort", "7");
        var packed = image.ToByteArray(MagickFormat.Jxl);
        // Less than a tenth is not worth it.
        if (packed.Length > png.Length - png.Length / 10) return Processor.Failed("It would not get smaller.");

        // The PNG goes away, so see what others would get from now on.
        using var again = new MagickImage(ToPng(packed), new MagickReadSettings { Format = MagickFormat.Png });
        return IsSame(image, again) ? Done(image, "image/jxl", packed) : Processor.Failed("It would change.");
    }

    private static (ImageJobResult, byte[]) Unpack(byte[] packed, MagickFormat format)
    {
        if (format != MagickFormat.Jxl) return Processor.Failed("This is not a JPEG XL.");
        // Its size was checked when it was packed.
        using var image = new MagickImage(packed, new MagickReadSettings { Format = format });
        return Done(image, "image/png", ToPng(image));
    }

    private static (ImageJobResult, byte[]) Done(MagickImage image, string type, byte[] data) =>
        (new ImageJobResult(null, type, (int)image.Width, (int)image.Height, (int)image.Width, (int)image.Height), data);

    private static byte[] ToPng(byte[] packed)
    {
        using var image = new MagickImage(packed, new MagickReadSettings { Format = MagickFormat.Jxl });
        return ToPng(image);
    }

    private static byte[] ToPng(MagickImage image)
    {
        if (image.GetColorProfile() is { } profile && Implied.Value.Any(i => i.AsSpan().SequenceEqual(profile.ToByteArray()))) image.RemoveProfile(profile);
        image.Quality = 75; // How hard to compress.
        image.Settings.SetDefine(MagickFormat.Png, "exclude-chunks", "date,time"); // The same bytes every time.
        return image.ToByteArray(MagickFormat.Png);
    }

    private static bool IsSame(MagickImage a, MagickImage b)
    {
        if (a.Width != b.Width || a.Height != b.Height) return false;
        if (!(a.GetColorProfile()?.ToByteArray() ?? []).AsSpan().SequenceEqual(b.GetColorProfile()?.ToByteArray() ?? [])) return false;
        using var x = a.GetPixels();
        using var y = b.GetPixels();
        for (var row = 0; row < a.Height; row++)
            if (!x.ToByteArray(0, row, a.Width, 1, "RGBA").AsSpan().SequenceEqual(y.ToByteArray(0, row, b.Width, 1, "RGBA"))) return false;
        return true;
    }

    /// <summary>False if it has more than 8 bits per color, moves, or has settings that JPEG XL would not get from here.</summary>
    private static bool IsPlain(ReadOnlySpan<byte> png)
    {
        if (png.Length < 33 || png[24] > 8) return false;
        var (standard, profile, others) = (false, false, false);
        for (var at = 8; at + 12 <= png.Length;)
        {
            var length = BinaryPrimitives.ReadUInt32BigEndian(png[at..]);
            if (length > png.Length - at - 12) return false;
            var type = png.Slice(at + 4, 4);
            var data = png.Slice(at + 8, (int)length);
            if (type.SequenceEqual("acTL"u8) || type.SequenceEqual("eXIf"u8) || type.SequenceEqual("cICP"u8)) return false;
            if (type.SequenceEqual("IEND"u8)) return standard || profile || !others;
            if (type.SequenceEqual("sRGB"u8)) standard = true;
            else if (type.SequenceEqual("iCCP"u8)) profile = true;
            else if (type.SequenceEqual("gAMA"u8)) others |= data.Length != 4 || BinaryPrimitives.ReadUInt32BigEndian(data) != 45455;
            else if (type.SequenceEqual("cHRM"u8)) others |= !IsSrgb(data);
            at += 12 + (int)length;
        }

        return false; // It is cut off.
    }

    private static bool IsSrgb(ReadOnlySpan<byte> primaries)
    {
        if (primaries.Length != 32) return false;
        for (var i = 0; i < SrgbPrimaries.Length; i++)
            if (BinaryPrimitives.ReadUInt32BigEndian(primaries[(i * 4)..]) != SrgbPrimaries[i]) return false;
        return true;
    }
}
