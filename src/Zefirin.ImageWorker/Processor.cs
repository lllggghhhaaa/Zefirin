using Zefirin.Imaging;
using ImageMagick;
using ImageMagick.Configuration;

namespace Zefirin.ImageWorker;

internal static class Processor
{
    private const int MaxSide = 30_000;
    private const int MaxFrames = 1000;

    public static void Initialize(string folder, string scratch)
    {
        // Only the formats that are needed, no helper programs, no reading of files or addresses.
        var configuration = ConfigurationFiles.Default;
        configuration.Policy.Data = """
            <policymap>
              <policy domain="delegate" rights="none" pattern="*" />
              <policy domain="filter" rights="none" pattern="*" />
              <policy domain="path" rights="none" pattern="@*" />
              <policy domain="coder" rights="none" pattern="*" />
              <policy domain="coder" rights="read | write" pattern="{JPEG,PJPEG,PNG,GIF,WEBP,AVIF,HEIC,JXL,RGBA}" />
            </policymap>
            """;
        MagickNET.Initialize(configuration, folder);
        MagickNET.SetTempDirectory(scratch);

        ResourceLimits.Memory = 768 * 1024 * 1024;
        ResourceLimits.MaxMemoryRequest = 768 * 1024 * 1024;
        ResourceLimits.Disk = 0;
        ResourceLimits.Width = MaxSide;
        ResourceLimits.Height = MaxSide;
        ResourceLimits.Thread = 2;
    }

    public static (ImageJobResult Result, byte[] Image) Run(ImageJob job, byte[] data)
    {
        try
        {
            // What the bytes say counts, not what the upload was declared as.
            return Detect(data) is { } format ? job.Format is ImageJob.PngPack or ImageJob.PngUnpack ? Lossless.Run(job, data, format) : Process(job, data, format) : Failed("This is not an image of a supported type.");
        }
        catch (MagickException e)
        {
            Console.Error.WriteLine(e.Message); // Goes to the log of the server.
            return Failed("The image is damaged or uses something that is not supported.");
        }
    }

    internal static (ImageJobResult, byte[]) Failed(string error) => (new ImageJobResult(error, "", 0, 0, 0, 0), []);

    private static (ImageJobResult, byte[]) Process(ImageJob job, byte[] data, MagickFormat format)
    {
        // From the header, before anything is unpacked: a small file can claim to be gigantic.
        var info = new MagickImageInfo(data, new MagickReadSettings { Format = format });
        if (IsTooLarge(info, job))
        {
            var (failed, none) = Failed($"The image has more than {job.MaxPixels / 1_000_000} million pixels or a side over {MaxSide}.");
            return (failed with { MaxPixels = job.MaxPixels }, none);
        }

        if (job.Animated && job.Format != ImageJob.Info && format is MagickFormat.Gif or MagickFormat.WebP && Animate(job, data, format, info) is { } animated) return animated;

        var settings = new MagickReadSettings { Format = format, FrameIndex = 0, FrameCount = 1 };
        // JPEG can be unpacked at a fraction of its size, which is much faster. Twice the target keeps it sharp.
        if (format == MagickFormat.Jpeg && Math.Max(job.Width ?? 0, job.Height ?? 0) is > 0 and var side)
            settings.SetDefine(MagickFormat.Jpeg, "size", $"{side * 2}x{side * 2}");

        using var image = new MagickImage(data, settings);
        var turned = image.Orientation is Orientation.LeftTop or Orientation.RightTop or Orientation.RightBottom or Orientation.LeftBottom;
        image.AutoOrient();
        if (image.GetColorProfile() is not null || image.ColorSpace != ColorSpace.sRGB) ToSrgb(image);
        var (sourceWidth, sourceHeight) = turned ? ((int)info.Height, (int)info.Width) : ((int)info.Width, (int)info.Height);
        if (job.Format == ImageJob.Info)
        {
            image.Thumbnail(new MagickGeometry(ThumbHash.MaxSide, ThumbHash.MaxSide) { Greater = true });
            var hash = ThumbHash.Encode((int)image.Width, (int)image.Height, image.ToByteArray(MagickFormat.Rgba));
            return (new ImageJobResult(null, "", (int)image.Width, (int)image.Height, sourceWidth, sourceHeight), hash);
        }

        Resize(image, job);
        image.Strip(); // Metadata can hold the place where a photo was taken.

        var (target, contentType) = Target(job.Format, image);
        Configure(image, target, job.Quality);
        return (new ImageJobResult(null, contentType, (int)image.Width, (int)image.Height, sourceWidth, sourceHeight), image.ToByteArray(target));
    }

    internal static bool IsTooLarge(MagickImageInfo info, ImageJob job) =>
        (long)info.Width * info.Height > job.MaxPixels || info.Width > MaxSide || info.Height > MaxSide;

    /// <summary>Null if it has only one image or is too large to keep all of them.</summary>
    private static (ImageJobResult, byte[])? Animate(ImageJob job, byte[] data, MagickFormat format, MagickImageInfo info)
    {
        // Counted without unpacking.
        using (var counted = new MagickImageCollection())
        {
            counted.Ping(data, new MagickReadSettings { Format = format });
            // Each takes the space of the whole picture once they are complete.
            if (counted.Count < 2 || counted.Count > MaxFrames || (long)info.Width * info.Height * counted.Count > job.MaxPixels) return null;
        }

        using var images = new MagickImageCollection(data, new MagickReadSettings { Format = format });
        images.Coalesce(); // Most hold only what changes.
        foreach (var image in images)
        {
            image.ResetPage();
            if (image.GetColorProfile() is not null || image.ColorSpace != ColorSpace.sRGB) ToSrgb(image);
            Resize(image, job);
            image.Strip();
            Configure(image, MagickFormat.WebP, job.Quality);
        }

        var gif = job.Format is ImageJob.Basic or "gif";
        if (gif) images.OptimizeTransparency();
        var (width, height) = ((int)images[0].Width, (int)images[0].Height);
        return (new ImageJobResult(null, gif ? "image/gif" : "image/webp", width, height, (int)info.Width, (int)info.Height), images.ToByteArray(gif ? MagickFormat.Gif : MagickFormat.WebP));
    }

    private static void ToSrgb(IMagickImage<byte> image)
    {
        if (image.GetColorProfile() is not null) image.TransformColorSpace(ColorProfiles.SRGB);
        image.ColorSpace = ColorSpace.sRGB;
    }

    private static void Resize(IMagickImage<byte> image, ImageJob job)
    {
        // Images are never enlarged: the browser does that just as well, with less to download.
        if (job is { Cover: true, Width: { } width, Height: { } height })
        {
            var scale = Math.Min(1, Math.Min((double)image.Width / width, (double)image.Height / height));
            var (w, h) = ((uint)Math.Max(1, Math.Round(width * scale)), (uint)Math.Max(1, Math.Round(height * scale)));
            image.Thumbnail(new MagickGeometry(w, h) { FillArea = true });
            if (job is { FocusX: { } x, FocusY: { } y })
            {
                image.Crop(new MagickGeometry(Start(x, image.Width, w), Start(y, image.Height, h), w, h));
                image.ResetPage();
                return;
            }

            image.Crop(w, h, job.Position switch
            {
                "top" => Gravity.North,
                "bottom" => Gravity.South,
                "left" => Gravity.West,
                "right" => Gravity.East,
                _ => Gravity.Center,
            });
            image.ResetPage();
        }
        else if (job.Width is not null || job.Height is not null)
        {
            var box = new MagickGeometry((uint)(job.Width ?? 0), (uint)(job.Height ?? 0)) { Greater = true };
            image.Thumbnail(box);
        }
    }

    // With the focus in the middle, as far as the edges allow.
    private static int Start(double focus, uint size, uint part) => (int)Math.Clamp(Math.Round((focus * size) - (part / 2.0)), 0, Math.Max(0, (long)size - part));

    private static (MagickFormat Format, string ContentType) Target(string format, MagickImage image) => format switch
    {
        "jxl" => (MagickFormat.Jxl, "image/jxl"),
        "avif" => (MagickFormat.Avif, "image/avif"),
        "webp" => (MagickFormat.WebP, "image/webp"),
        "png" => (MagickFormat.Png, "image/png"),
        "basic" when image.HasAlpha && !image.IsOpaque => (MagickFormat.Png, "image/png"),
        _ => (MagickFormat.Pjpeg, "image/jpeg"), // Progressive: shows a rough version early.
    };

    private static void Configure(IMagickImage<byte> image, MagickFormat format, int? quality)
    {
        // The scales differ: these defaults look about the same in every format.
        image.Quality = (uint)(format switch
        {
            MagickFormat.Avif => Math.Max(1, (quality ?? 78) - 18),
            MagickFormat.Png => 75, // Lossless; here the number means how hard to compress.
            _ => quality ?? 78,
        });

        if (format == MagickFormat.Pjpeg)
        {
            image.BackgroundColor = MagickColors.White;
            image.Alpha(AlphaAction.Remove);
        }

        image.Settings.SetDefine(MagickFormat.Jxl, "effort", "5");
        image.Settings.SetDefine(MagickFormat.Heic, "speed", "7");
        image.Settings.SetDefine(MagickFormat.WebP, "method", "4");
    }

    private static MagickFormat? Detect(ReadOnlySpan<byte> data)
    {
        if (data.StartsWith((ReadOnlySpan<byte>)[0xFF, 0xD8, 0xFF])) return MagickFormat.Jpeg;
        if (data.StartsWith((ReadOnlySpan<byte>)[0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A])) return MagickFormat.Png;
        if (data.StartsWith("GIF8"u8)) return MagickFormat.Gif;
        if (data.StartsWith("RIFF"u8) && data.Length > 12 && data[8..].StartsWith("WEBP"u8)) return MagickFormat.WebP;
        if (data.StartsWith((ReadOnlySpan<byte>)[0xFF, 0x0A])) return MagickFormat.Jxl;
        if (data.StartsWith((ReadOnlySpan<byte>)[0, 0, 0, 0x0C, 0x4A, 0x58, 0x4C, 0x20, 0x0D, 0x0A, 0x87, 0x0A])) return MagickFormat.Jxl;
        if (data.Length < 12 || !data[4..].StartsWith("ftyp"u8)) return null;
        var brand = data[8..12];
        if (brand.StartsWith("avif"u8)) return MagickFormat.Avif;
        return brand.StartsWith("heic"u8) || brand.StartsWith("heix"u8) || brand.StartsWith("mif1"u8) ? MagickFormat.Heic : null;
    }
}
