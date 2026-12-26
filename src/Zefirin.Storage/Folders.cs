using System.Runtime.InteropServices;

namespace Zefirin.Storage;

public static partial class Folders
{
    private const int InvalidArgument = 22;

    /// <summary>
    /// Makes the names in a folder survive a power cut. On Unix, flushing a file does that for its content only.
    /// Windows does it by itself.
    /// </summary>
    /// <exception cref="IOException">The drive failed.</exception>
    public static void Flush(string path)
    {
        if (OperatingSystem.IsWindows()) return;
        var folder = Open(path, 0); // Only for reading.
        if (folder < 0) throw Failed(path);
        try
        {
            // Some network file systems can't do this.
            if (FlushToDisk(folder) != 0 && Marshal.GetLastPInvokeError() != InvalidArgument) throw Failed(path);
        }
        finally
        {
            _ = Close(folder);
        }
    }

    private static IOException Failed(string path) => new($"The folder '{path}' could not be flushed: {Marshal.GetLastPInvokeErrorMessage()}");

    [LibraryImport("libc", EntryPoint = "open", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int Open(string path, int flags);

    [LibraryImport("libc", EntryPoint = "fsync", SetLastError = true)]
    private static partial int FlushToDisk(int file);

    [LibraryImport("libc", EntryPoint = "close")]
    private static partial int Close(int file);
}
