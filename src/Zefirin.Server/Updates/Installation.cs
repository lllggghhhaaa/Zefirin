using System.Text.Json;
using Zefirin.Contracts;

namespace Zefirin.Server.Updates;

/// <summary>
/// Where "install" put the program: each version in a folder of its own, so that changing to another one is a single
/// step, and back too. Only administrators can write there. The server can only leave a request.
/// </summary>
/// <param name="version">The one this process is.</param>
internal sealed class Installation(string root, string version, ServerServices services)
{
    public static string DefaultRoot { get; } = OperatingSystem.IsWindows() ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Zefirin") : "/opt/zefirin";

    public static string DefaultSettings { get; } =
        OperatingSystem.IsWindows() ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Zefirin", "settings.json") : "/etc/zefirin/settings.json";

    /// <summary>The one this program belongs to; null if it was started from anywhere else.</summary>
    public static Installation? Find()
    {
        var folder = Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return string.Equals(Path.GetDirectoryName(folder), Path.Combine(DefaultRoot, "versions"), comparison) ? new Installation(DefaultRoot, Path.GetFileName(folder), ServerServices.Create()) : null;
    }

    public string Root => root;

    public string Version => version;

    public ServerServices Services => services;

    public string Versions => Path.Combine(root, "versions");

    /// <summary>The only place here the server can write to.</summary>
    public string Requests => Path.Combine(root, "requests");

    public string FolderOf(string number) => Path.Combine(Versions, number);

    private string RequestPath => Path.Combine(Requests, "update");

    private string StatusPath => Path.Combine(root, "status.json");

    private string LockPath => Path.Combine(root, "update.lock");

    /// <summary>What the server does to have a version installed.</summary>
    public void Request(string number)
    {
        File.WriteAllText(RequestPath + ".tmp", number);
        File.Move(RequestPath + ".tmp", RequestPath, overwrite: true); // On Linux, this is what starts the updater.
        services.StartUpdater();
    }

    /// <summary>
    /// Takes the request. It comes from a process with fewer rights, so it can name a version and nothing else: the
    /// updater finds out by itself what that is and where to get it.
    /// </summary>
    public string? TakeRequest()
    {
        if (!File.Exists(RequestPath)) return null;
        try
        {
            using var file = File.OpenRead(RequestPath);
            var bytes = new byte[32];
            var text = System.Text.Encoding.ASCII.GetString(bytes, 0, file.ReadAtLeast(bytes, bytes.Length, throwOnEndOfStream: false)).Trim();
            Releases.Parse(text);
            return text;
        }
        finally
        {
            File.Delete(RequestPath); // Otherwise it would start again and again.
        }
    }

    /// <summary>Null while another update runs. It ends with the process, so an interrupted one is noticed.</summary>
    public FileStream? TryLock()
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                return new FileStream(LockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException) when (attempt < 20)
            {
                Thread.Sleep(100); // Someone may only be looking.
            }
            catch (IOException)
            {
                return null;
            }
        }
    }

    private bool IsLocked()
    {
        try
        {
            using var file = new FileStream(LockPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            return false;
        }
        catch (FileNotFoundException)
        {
            return false;
        }
        catch (IOException)
        {
            return true;
        }
    }

    public void Write(UpdateStatus status)
    {
        File.WriteAllBytes(StatusPath + ".tmp", JsonSerializer.SerializeToUtf8Bytes(status, UpdateJson.Default.UpdateStatus));
        File.Move(StatusPath + ".tmp", StatusPath, overwrite: true);
    }

    public UpdateStatus? Status()
    {
        var locked = IsLocked();
        try
        {
            if (!locked && File.Exists(RequestPath)) return new UpdateStatus(File.ReadAllText(RequestPath), version, UpdateState.Waiting, File.GetLastWriteTimeUtc(RequestPath));
            if (!File.Exists(StatusPath)) return null;
            var status = JsonSerializer.Deserialize(File.ReadAllBytes(StatusPath), UpdateJson.Default.UpdateStatus);
            // It may have finished between the two looks.
            if (!locked && status?.State is UpdateState.Downloading or UpdateState.Installing) status = JsonSerializer.Deserialize(File.ReadAllBytes(StatusPath), UpdateJson.Default.UpdateStatus);
            return !locked && status?.State is UpdateState.Downloading or UpdateState.Installing
                ? status with { State = UpdateState.Failed, Error = $"The update was interrupted. Version {version} runs now. Start the update again if you still want it." }
                : status;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    /// <summary>Whether a program of another version runs.</summary>
    public bool IsOtherRunning()
    {
        var found = false;
        foreach (var process in System.Diagnostics.Process.GetProcesses())
        {
            using (process)
            {
                try
                {
                    found |= process.MainModule?.FileName is { } path && path.StartsWith(Versions + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                        && !path.StartsWith(FolderOf(version) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
                }
                catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException or NotSupportedException)
                {
                    // One of the system's own, or it has just ended.
                }
            }
        }

        return found;
    }

    /// <summary>
    /// Leaves writing to the owner, an administrator, whatever rights the files had where they came from. On Windows,
    /// they have those of the folder that they are in now.
    /// </summary>
    public static void Protect(string folder)
    {
        if (OperatingSystem.IsWindows()) return;
        foreach (var path in Directory.EnumerateFileSystemEntries(folder, "*", SearchOption.AllDirectories).Append(folder))
        {
            var mode = File.GetUnixFileMode(path) & (UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            var all = UnixFileMode.UserRead | UnixFileMode.GroupRead | UnixFileMode.OtherRead | UnixFileMode.UserWrite;
            if (mode.HasFlag(UnixFileMode.UserExecute)) all |= UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute;
            File.SetUnixFileMode(path, all);
        }
    }

    /// <summary>Removes all versions but these, and what is left of downloads.</summary>
    public void RemoveOthers(params string[] numbers)
    {
        foreach (var path in Directory.EnumerateFileSystemEntries(Versions).Where(p => !numbers.Contains(Path.GetFileName(p))).ToList())
        {
            try
            {
                if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
                else File.Delete(path);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // Still in use. The next update tries it again.
            }
        }
    }
}
