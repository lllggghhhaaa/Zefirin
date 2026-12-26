using System.Reflection;
using System.Runtime.InteropServices;

namespace Zefirin.ImageWorker;

/// <summary>
/// Stores JPEGs as JPEG XL and gets back exactly the same bytes, with libjxl. The image library has a libjxl inside
/// but doesn't offer this.
/// </summary>
internal static unsafe class Jxl
{
    private const string Name = "jxl";

    /// <param name="library">The file jxl.dll, libjxl.so or libjxl.dylib, or the folder it is in.</param>
    public static void Load(string library)
    {
        var file = Directory.Exists(library) ? Path.Combine(library, OperatingSystem.IsWindows() ? "jxl.dll" : OperatingSystem.IsMacOS() ? "libjxl.dylib" : "libjxl.so") : library;
        var handle = NativeLibrary.Load(Path.GetFullPath(file));
        NativeLibrary.SetDllImportResolver(Assembly.GetExecutingAssembly(), (name, _, _) => name == Name ? handle : 0);
        _ = Version;
    }

    public static uint Version => JxlEncoderVersion();

    /// <summary>Null if libjxl can't take this JPEG.</summary>
    /// <param name="effort">Up to 7 they hardly differ for JPEGs; from 8 on it takes many times longer.</param>
    public static byte[]? Pack(byte[] jpeg, int effort = 7)
    {
        var encoder = JxlEncoderCreate(0);
        if (encoder == 0) throw new InvalidOperationException("libjxl could not start an encoder.");
        try
        {
            // Without this, the pixels survive but not the file.
            if (JxlEncoderStoreJPEGMetadata(encoder, 1) != 0) return null;
            var settings = JxlEncoderFrameSettingsCreate(encoder, 0);
            if (JxlEncoderFrameSettingsSetOption(settings, Effort, effort) != 0) return null;
            fixed (byte* input = jpeg)
                if (JxlEncoderAddJPEGFrame(settings, input, (nuint)jpeg.Length) != 0) return null;
            JxlEncoderCloseInput(encoder);

            var output = new byte[jpeg.Length + 4096];
            var written = 0;
            while (true)
            {
                int status;
                fixed (byte* start = output)
                {
                    var next = start + written;
                    var left = (nuint)(output.Length - written);
                    status = JxlEncoderProcessOutput(encoder, &next, &left);
                    written = (int)(next - start);
                }

                if (status == 0) return output[..written];
                if (status != EncoderNeedsOutput) return null;
                Array.Resize(ref output, output.Length * 2);
            }
        }
        finally
        {
            JxlEncoderDestroy(encoder);
        }
    }

    /// <param name="length">Of the JPEG. Null is returned if the result is not that long.</param>
    public static byte[]? Unpack(byte[] packed, int length)
    {
        var decoder = JxlDecoderCreate(0);
        if (decoder == 0) throw new InvalidOperationException("libjxl could not start a decoder.");
        var output = new byte[length];
        try
        {
            fixed (byte* input = packed, target = output)
            {
                if (JxlDecoderSubscribeEvents(decoder, JpegReconstruction | FullImage) != 0) return null;
                if (JxlDecoderSetInput(decoder, input, (nuint)packed.Length) != 0) return null;
                JxlDecoderCloseInput(decoder);
                if (JxlDecoderProcessInput(decoder) != JpegReconstruction) return null;
                if (JxlDecoderSetJPEGBuffer(decoder, target, (nuint)length) != 0) return null;
                if (JxlDecoderProcessInput(decoder) != FullImage) return null;
                return JxlDecoderReleaseJPEGBuffer(decoder) == 0 ? output : null;
            }
        }
        finally
        {
            JxlDecoderDestroy(decoder);
        }
    }

    // The few functions of libjxl that this needs. A status of 0 is success.
    private const int Effort = 0;
    private const int EncoderNeedsOutput = 2;
    private const int FullImage = 0x1000;
    private const int JpegReconstruction = 0x2000;

    [DllImport(Name)] private static extern uint JxlEncoderVersion();
    [DllImport(Name)] private static extern nint JxlEncoderCreate(nint memoryManager);
    [DllImport(Name)] private static extern void JxlEncoderDestroy(nint encoder);
    [DllImport(Name)] private static extern int JxlEncoderStoreJPEGMetadata(nint encoder, int store);
    [DllImport(Name)] private static extern nint JxlEncoderFrameSettingsCreate(nint encoder, nint source);
    [DllImport(Name)] private static extern int JxlEncoderFrameSettingsSetOption(nint settings, int option, long value);
    [DllImport(Name)] private static extern int JxlEncoderAddJPEGFrame(nint settings, byte* data, nuint size);
    [DllImport(Name)] private static extern void JxlEncoderCloseInput(nint encoder);
    [DllImport(Name)] private static extern int JxlEncoderProcessOutput(nint encoder, byte** next, nuint* left);

    [DllImport(Name)] private static extern nint JxlDecoderCreate(nint memoryManager);
    [DllImport(Name)] private static extern void JxlDecoderDestroy(nint decoder);
    [DllImport(Name)] private static extern int JxlDecoderSubscribeEvents(nint decoder, int events);
    [DllImport(Name)] private static extern int JxlDecoderSetInput(nint decoder, byte* data, nuint size);
    [DllImport(Name)] private static extern void JxlDecoderCloseInput(nint decoder);
    [DllImport(Name)] private static extern int JxlDecoderProcessInput(nint decoder);
    [DllImport(Name)] private static extern int JxlDecoderSetJPEGBuffer(nint decoder, byte* data, nuint size);
    [DllImport(Name)] private static extern nuint JxlDecoderReleaseJPEGBuffer(nint decoder);
}
