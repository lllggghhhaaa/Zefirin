using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Zefirin.Contracts;
using Zefirin.Imaging;
using Zefirin.Storage;

namespace Zefirin.Server;

/// <summary>Processes images on their first request and keeps the results in files.</summary>
internal sealed class ImageService(ServerOptions options, StorageEngine storage, ImageWorkers workers)
{
    // Part of every version: raise it when the same preset starts to give a different result.
    private const string ProcessorVersion = "1";
    private const int MaxCachedBytes = 256 * 1024 * 1024;
    private static readonly TimeSpan FailureLifetime = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan TouchAfter = TimeSpan.FromHours(1);

    private readonly string _root = options.Images.CachePath!;
    private readonly ConcurrentDictionary<string, (Task<(ImageJobResult, byte[])> Task, ImageTurn Turn)> _running = new();
    private readonly ConcurrentDictionary<string, long> _failed = new();
    private long _cachedCount, _processedCount, _failedCount, _ticks;

    // For the metrics, since the start.
    public long Cached => Interlocked.Read(ref _cachedCount);
    public long Processed => Interlocked.Read(ref _processedCount);
    public long Failed => Interlocked.Read(ref _failedCount);
    public double Seconds => TimeSpan.FromTicks(Interlocked.Read(ref _ticks)).TotalSeconds;

    /// <summary>Changes with the content and with the preset, so an address with it always shows the same image.</summary>
    public static string Version(Project project, FileEntry entry, ImagePreset? preset)
    {
        var settings = preset is null ? "info" : string.Create(
            System.Globalization.CultureInfo.InvariantCulture, $"{preset.Width}x{preset.Height}/{preset.Fit}/{preset.Position}/{preset.Quality}/{string.Join(',', preset.Formats ?? [])}/{preset.Formats is null}");
        // Added only where they matter, so that other addresses stay the same.
        if (preset?.Animated == true) settings += "/animated";
        if (preset?.Fit == ImageFit.Cover && project.FocusOf(entry) is { } focus) settings += string.Create(System.Globalization.CultureInfo.InvariantCulture, $"/{focus.X},{focus.Y}");
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{ProcessorVersion}|{entry.Hash}|{settings}")))[..16];
    }

    /// <param name="preset">Null for size and ThumbHash.</param>
    /// <param name="background">Nobody waits for the result.</param>
    /// <returns>A result whose Error is set if this image can't be processed.</returns>
    public async Task<(ImageJobResult Result, byte[] Data)> GetAsync(
        Project project, FileEntry entry, ImagePreset? preset, string format, CancellationToken cancellationToken, bool background = false)
    {
        // The hash comes first, so the cleaner sees which file it belongs to.
        var file = Path.Combine(ProjectFolder(project.Id), entry.Hash.ToString()[..2], $"{entry.Hash}-{Version(project, entry, preset)}-{format}");
        if (await ReadAsync(file, cancellationToken) is { } cached && !(cached.Item1.MaxPixels < options.Images.MaxPixels))
        {
            Interlocked.Increment(ref _cachedCount);
            return cached;
        }

        if (_failed.TryGetValue(file, out var until) && until > Environment.TickCount64)
            throw new ImageWorkerException("The image could not be processed.", busy: false);

        // Requests for the same image wait for one result, which is completed even if this client leaves.
        var mine = new TaskCompletionSource<(ImageJobResult, byte[])>(TaskCreationOptions.RunContinuationsAsynchronously);
        var turn = new ImageTurn(background);
        var (task, running) = _running.GetOrAdd(file, (mine.Task, turn));
        if (task == mine.Task) _ = ProduceAsync(file, project, entry, preset, format, turn, mine);
        else if (!background) workers.Hurry(running);
        return await task.WaitAsync(cancellationToken);
    }

    public string ProjectFolder(Guid project) => Path.Combine(_root, project.ToString("N"));

    private async Task ProduceAsync(
        string file, Project project, FileEntry entry, ImagePreset? preset, string format, ImageTurn turn, TaskCompletionSource<(ImageJobResult, byte[])> completion)
    {
        var started = Stopwatch.GetTimestamp();
        try
        {
            var result = await RunAsync(project, entry, preset, format, turn);
            Interlocked.Increment(ref result.Item1.Error is null ? ref _processedCount : ref _failedCount);
            // Without the cache it still works, only slower.
            try
            {
                if (!IsTooLarge(entry)) await WriteAsync(file, result); // The limit may be raised.
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
            }

            completion.SetResult(result);
        }
        catch (Exception e)
        {
            Interlocked.Increment(ref _failedCount);
            if (e is ImageWorkerException { Busy: false }) _failed[file] = Environment.TickCount64 + (long)FailureLifetime.TotalMilliseconds;
            completion.SetException(e);
            _ = completion.Task.Exception; // Nobody may be waiting any more.
        }
        finally
        {
            Interlocked.Add(ref _ticks, Stopwatch.GetElapsedTime(started).Ticks);
            _running.TryRemove(file, out _);
        }
    }

    private bool IsTooLarge(FileEntry entry) => entry.Length > options.Images.MaxFileBytes;

    private async Task<(ImageJobResult, byte[])> RunAsync(Project project, FileEntry entry, ImagePreset? preset, string format, ImageTurn turn)
    {
        var images = options.Images;
        if (IsTooLarge(entry))
            return (new ImageJobResult($"Images over {images.MaxFileBytes / 1024 / 1024} MB are not processed.", "", 0, 0, 0, 0), []);

        // By its version only if it is an older one: a file stored in another way has a new number.
        var content = await storage.OpenAsync(project.Id, entry.Path, version: storage.Find(project.Id, entry.Path)?.Hash == entry.Hash ? null : entry.Version);
        await using var stream = content?.Stream;
        if (content is null || content.Entry.Hash != entry.Hash) throw new ImageWorkerException("The file was changed in the meantime. Try again.", busy: true);
        var data = content.Bytes;
        if (stream is not null)
        {
            var buffer = new byte[(int)entry.Length];
            await stream.ReadExactlyAsync(buffer);
            data = buffer;
        }

        return await workers.RunAsync(new ImageJob(
            format, preset?.Width, preset?.Height, preset?.Fit == ImageFit.Cover, (preset?.Position ?? ImagePosition.Center).ToString().ToLowerInvariant(),
            preset?.Quality, images.MaxPixels, preset?.Animated == true, preset is null ? null : project.FocusOf(entry)?.X, preset is null ? null : project.FocusOf(entry)?.Y), data, turn);
    }

    private static async Task<(ImageJobResult, byte[])?> ReadAsync(string file, CancellationToken cancellationToken)
    {
        try
        {
            await using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 0, FileOptions.Asynchronous);
            var result = await Protocol.ReadAsync(stream, ImagingJson.Default.ImageJobResult, MaxCachedBytes, cancellationToken);
            // Many systems don't record when a file was read, and the cleaner needs to know.
            if (DateTime.UtcNow - File.GetLastWriteTimeUtc(file) > TouchAfter) File.SetLastWriteTimeUtc(file, DateTime.UtcNow);
            return result;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or JsonException)
        {
            return null;
        }
    }

    private static async Task WriteAsync(string file, (ImageJobResult Result, byte[] Data) content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        var temporary = $"{file}.{Guid.NewGuid():N}.tmp";
        await using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 0, FileOptions.Asynchronous))
        {
            await Protocol.WriteAsync(stream, content.Result, ImagingJson.Default.ImageJobResult, content.Data);
            stream.Flush(flushToDisk: true); // After a power cut, a file under its final name is complete.
        }

        File.Move(temporary, file, overwrite: true);
    }

    /// <summary>Deletes results of files that no longer exist, then those not used for longest until the rest fits.</summary>
    public void Clean(IReadOnlySet<Guid> projects)
    {
        foreach (var (file, until) in _failed)
            if (until < Environment.TickCount64) _failed.TryRemove(file, out _);

        if (!Directory.Exists(_root)) return;
        var kept = new List<System.IO.FileInfo>();
        foreach (var folder in new DirectoryInfo(_root).EnumerateDirectories())
        {
            if (!Guid.TryParseExact(folder.Name, "N", out var id)) continue; // Not from here.
            // Listed before asking for the hashes: what is created meanwhile waits for the next time.
            var files = folder.EnumerateFiles("*", SearchOption.AllDirectories).ToList();
            var hashes = projects.Contains(id) ? Hashes(id) : [];
            foreach (var file in files)
            {
                var stale = file.Extension == ".tmp" ? file.LastWriteTimeUtc < DateTime.UtcNow.AddHours(-1) : !(BlobHash.TryParse(file.Name.AsSpan(0, Math.Max(0, file.Name.IndexOf('-'))), out var hash) && hashes.Contains(hash));
                if (stale) TryDelete(file);
                else kept.Add(file);
            }

            if (!projects.Contains(id)) TryDeleteFolder(folder);
        }

        var total = kept.Sum(f => f.Length);
        foreach (var file in kept.OrderBy(f => f.LastWriteTimeUtc))
        {
            if (total <= options.Images.CacheBytes) break;
            total -= file.Length;
            TryDelete(file);
        }
    }

    private HashSet<BlobHash> Hashes(Guid project)
    {
        var hashes = new HashSet<BlobHash>();
        for (string? cursor = null; ;)
        {
            var page = storage.List(project, "", cursor, 1000, false);
            foreach (var entry in page.Files) hashes.Add(entry.Hash);
            if ((cursor = page.Next) is null) return hashes;
        }
    }

    private static void TryDelete(System.IO.FileInfo file)
    {
        try
        {
            file.Delete();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Being read; next time.
        }
    }

    private static void TryDeleteFolder(DirectoryInfo folder)
    {
        try
        {
            folder.Delete(recursive: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }
}

internal sealed class ImageCacheCleaner(ImageService images, ImageWorkers workers, Catalog catalog, ILogger<ImageCacheCleaner> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1));
        for (var minute = 0; await timer.WaitForNextTickAsync(stoppingToken); minute++)
        {
            try
            {
                workers.StopIdle();
                if (minute % 30 == 0) images.Clean(catalog.Projects.Select(p => p.Id).ToHashSet());
            }
            catch (Exception e)
            {
                logger.LogWarning(e, "Cleaning the image cache failed. It is tried again");
            }
        }
    }
}
