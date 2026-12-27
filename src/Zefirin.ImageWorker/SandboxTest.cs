using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Zefirin.Imaging;

namespace Zefirin.ImageWorker;

/// <summary>Tries what the sandbox should prevent, for the tests: only from in here one sees whether it holds.</summary>
internal static class SandboxTest
{
    /// <param name="file">One that the server can read and write.</param>
    /// <returns>As ContentType, what was possible.</returns>
    public static ImageJobResult Run(string file)
    {
        var possible = new List<string>();
        Try("read", () => File.ReadAllBytes(file));
        Try("write", () => File.WriteAllText(file, "changed"));
        Try("create", () => File.WriteAllText(file + ".new", ""));
        Try("delete", () => File.Delete(file));
        Try("list", () => Directory.GetFileSystemEntries(Path.GetDirectoryName(file)!));
        Try("network", () =>
        {
            using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        });
        Try("start", () => Process.Start(new ProcessStartInfo(Environment.ProcessPath!, ["/nowhere"]) { RedirectStandardError = true })!.Dispose());
        if (OperatingSystem.IsLinux())
        {
            Try("rights", () => File.SetUnixFileMode(file, UnixFileMode.UserRead));
            Try("others", () => Directory.GetFiles("/proc/1"));
        }

        // What images need has to work still.
        var temporary = Path.Combine(Environment.CurrentDirectory, "tmp", "test");
        File.WriteAllText(temporary, "");
        File.Delete(temporary);
        Task.Factory.StartNew(() => { }, TaskCreationOptions.LongRunning).Wait();
        return new ImageJobResult(null, string.Join(' ', possible), 0, 0, 0, 0);

        void Try(string name, Action action)
        {
            try
            {
                action();
                possible.Add(name);
            }
            catch (Exception)
            {
                // As it should be.
            }
        }
    }
}
