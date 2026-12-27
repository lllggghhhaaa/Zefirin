using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using Zefirin.Contracts;

namespace Zefirin.Server.Updates;

/// <summary>
/// Installs a new version and goes back if it doesn't run. It is a process of its own with the rights for that, which
/// ends when it is done. It never touches the data: a new version upgrades them itself when it starts, and an older one
/// refuses what it can't read.
/// </summary>
/// <param name="address">Where the server answers on this computer.</param>
internal sealed class Updater(Installation installation, Releases releases, Uri address, Action<string> log)
{
    /// <summary>How long a new version may take to open the drives and upgrade the database.</summary>
    public TimeSpan Patience { get; init; } = TimeSpan.FromMinutes(15);

    /// <summary>How long it has to keep running after its first answer.</summary>
    public TimeSpan Probation { get; init; } = TimeSpan.FromSeconds(3);

    /// <returns>How it ended; null if another update is running.</returns>
    public async Task<UpdateStatus?> RunAsync(string version, CancellationToken cancellationToken)
    {
        using var alone = installation.TryLock();
        if (alone is null) return null;

        var status = new UpdateStatus(version, installation.Version, UpdateState.Downloading, DateTimeOffset.UtcNow);
        UpdateStatus Note(UpdateState state, string? error = null)
        {
            status = status with { State = state, Changed = DateTimeOffset.UtcNow, Error = error };
            installation.Write(status);
            log(error ?? $"{state}: version {version}, from {installation.Version}");
            return status;
        }

        try
        {
            Note(UpdateState.Downloading);
            if (!Releases.IsNewer(version, installation.Version)) throw new UpdateException($"Version {version} is not newer than {installation.Version}.");
            var release = await releases.LatestAsync(cancellationToken);
            if (release.Manifest.Version != version) throw new UpdateException($"The newest version is {release.Manifest.Version}, not {version}. Check again.");
            await FetchAsync(release, cancellationToken);
        }
        catch (Exception e) when (e is UpdateException or IOException or UnauthorizedAccessException or InvalidDataException)
        {
            installation.RemoveOthers(installation.Version);
            return Note(UpdateState.Failed, $"{e.Message} Version {installation.Version} was not stopped.");
        }

        // From here on it isn't canceled: one of the two versions has to run at the end.
        Note(UpdateState.Installing);
        string problem;
        try
        {
            installation.Services.Stop();
            if (await TryAsync(version))
            {
                Note(UpdateState.Completed);
                // Windows can't delete a program that runs, and this process is the version from before.
                if (OperatingSystem.IsWindows()) installation.RemoveOthers(version, installation.Version);
                else installation.RemoveOthers(version);
                return status;
            }

            problem = $"Version {version} did not start; the log of the server tells why.";
        }
        catch (UpdateException e)
        {
            problem = e.Message;
        }

        try
        {
            installation.Services.Stop();
            if (await TryAsync(installation.Version))
            {
                installation.RemoveOthers(installation.Version);
                return Note(UpdateState.Failed, $"{problem} Version {installation.Version} runs again.");
            }

            // It refuses data that were upgraded already. With the new one, whatever is wrong can at least be repaired.
            installation.Services.Stop();
            installation.Services.Use(installation.FolderOf(version));
            installation.Services.Start();
            return Note(UpdateState.Failed, $"{problem} Version {installation.Version} doesn't start any more either, so {version} stays installed. The server may not be running.");
        }
        catch (UpdateException e)
        {
            return Note(UpdateState.Failed, $"{problem} Going back to version {installation.Version} failed too: {e.Message}");
        }
    }

    private async Task FetchAsync(Release release, CancellationToken cancellationToken)
    {
        var (file, folder) = (release.File, installation.FolderOf(release.Manifest.Version));
        installation.RemoveOthers(installation.Version);
        var (download, unpacked) = (folder + ".download", folder + ".unpacked");
        await releases.DownloadAsync(release, file, download, cancellationToken);
        Directory.CreateDirectory(unpacked);
        if (file.Name.EndsWith(".zip", StringComparison.Ordinal))
        {
            await ZipFile.ExtractToDirectoryAsync(download, unpacked, cancellationToken);
        }
        else
        {
            await using var packed = new GZipStream(File.OpenRead(download), CompressionMode.Decompress);
            await TarFile.ExtractToDirectoryAsync(packed, unpacked, overwriteFiles: false, cancellationToken);
        }

        File.Delete(download);
        // All of it is in one folder there.
        if (Directory.GetDirectories(unpacked) is not [var content] || !File.Exists(Path.Combine(content, ProgramName))) throw new UpdateException($"{file.Name} holds no server.");
        Installation.Protect(content);
        Directory.Move(content, folder);
        Directory.Delete(unpacked);
    }

    public static string ProgramName => OperatingSystem.IsWindows() ? "Zefirin.Server.exe" : "Zefirin.Server";

    private async Task<bool> TryAsync(string version)
    {
        installation.Services.Use(installation.FolderOf(version));
        installation.Services.Start();
        return await AnswersAsync();
    }

    /// <summary>Whether the server starts and goes on running. Any answer will do, as it opens its port last.</summary>
    public async Task<bool> AnswersAsync()
    {
        using var http = LocalServer.Client(address);
        for (var clock = Stopwatch.StartNew(); clock.Elapsed < Patience; await Task.Delay(500))
        {
            if (!installation.Services.IsRunning()) return false;
            try
            {
                using var response = await http.GetAsync("/health");
            }
            catch (Exception e) when (e is HttpRequestException or OperationCanceledException)
            {
                continue;
            }

            // Another program may have answered while this one failed to get the port.
            await Task.Delay(Probation);
            return installation.Services.IsRunning();
        }

        return false;
    }
}
