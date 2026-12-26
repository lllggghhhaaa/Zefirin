using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using Zefirin.Contracts;
using Zefirin.Server.Adapters;
using Zefirin.Storage;

namespace Zefirin.Server;

/// <summary>
/// Moves files that haven't changed for long to one of the project's connections, and fetches them when someone
/// reads them. What was fetched stays in a cache for a while.
/// </summary>
internal sealed class ColdStorage(Catalog catalog, StorageEngine storage, Transfers transfers, ServerOptions options, ILogger<ColdStorage> logger) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromHours(1);
    private static readonly TimeSpan SweepInterval = TimeSpan.FromDays(1);

    private readonly string _cache = options.ColdCachePath!;
    private readonly ConcurrentDictionary<string, Lazy<Task>> _fetching = new();
    private readonly ConcurrentDictionary<Guid, string> _problems = new();
    private readonly ConcurrentDictionary<Guid, DateTimeOffset> _swept = new();
    private readonly SemaphoreSlim _running = new(1); // Moving away and deleting there must never overlap.
    private readonly SemaphoreSlim _wake = new(0);
    private readonly ConcurrentDictionary<ColdFolder, bool> _toClear = new();
    private long _cachedCount, _fetchedCount, _fetchedBytes, _failedCount;

    // For the metrics, since the start.
    public long Cached => Interlocked.Read(ref _cachedCount);
    public long Fetched => Interlocked.Read(ref _fetchedCount);
    public long FetchedBytes => Interlocked.Read(ref _fetchedBytes);
    public long Failed => Interlocked.Read(ref _failedCount);

    /// <summary>Files there that nothing here points to are kept this long.</summary>
    internal TimeSpan KeepUnused { get; set; } = TimeSpan.FromDays(1);

    /// <summary>Why the last run for a project was not complete; null if it was.</summary>
    public string? Problem(Guid project) => _problems.GetValueOrDefault(project);

    public void RunSoon() => _wake.Release();

    public override Task StartAsync(CancellationToken cancellationToken)
    {
        storage.OpenCold = OpenAsync;
        return base.StartAsync(cancellationToken);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await _wake.WaitAsync(TimeSpan.FromMinutes(5), stoppingToken);
        while (true)
        {
            await RunAsync(stoppingToken);
            await _wake.WaitAsync(Interval, stoppingToken);
        }
    }

    /// <summary>A folder in another storage that only files of this project were moved to.</summary>
    /// <param name="Connection">With its settings of that time, since the project may be deleted by now.</param>
    internal sealed record ColdFolder(Guid Id, Connection Connection, string Path);

    /// <summary>Where the project has cold files, or had them.</summary>
    public async Task<IReadOnlyList<ColdFolder>> FoldersAsync(Project project)
    {
        var places = new HashSet<(string Connection, string Path)>();
        if (project.Cold is { } settings) places.Add((settings.Connection, Folder(settings, project.Id)));
        await foreach (var (_, _, place) in storage.ColdFilesAsync(project.Id, _ => { }))
            if (place.Split('\n', 2) is [var connection, var path]) places.Add((connection, path[..(path.LastIndexOf('/') + 1)]));
        return [.. places.Where(p => p.Path.EndsWith($"{project.Id:N}/", StringComparison.Ordinal))
            .Select(p => project.Connections?.GetValueOrDefault(p.Connection) is { } c ? new ColdFolder(project.Id, c.Settings, p.Path) : null).OfType<ColdFolder>()];
    }

    /// <summary>Deletes what Zefirin stored in these folders, soon and in the background. Only when nothing needs it any more.</summary>
    public void Clear(IReadOnlyList<ColdFolder> folders)
    {
        foreach (var folder in folders) _toClear[folder] = true;
        if (folders.Count > 0) RunSoon();
    }

    private async Task ClearAsync(CancellationToken stopping)
    {
        foreach (var folder in _toClear.Keys)
        {
            // Turned on again meanwhile: then the usual cleaning takes care of it.
            if (catalog.Find(folder.Id) is { } project && (project.Cold is not null || storage.HasColdFiles(folder.Id)))
            {
                _toClear.TryRemove(folder, out _);
                continue;
            }

            if (storage.DriveStats().Any(d => d.Missing || !d.Healthy)) return;
            try
            {
                await DeleteUnusedAsync(transfers.Adapter(folder.Connection), folder.Path, _ => true, stopping);
                _toClear.TryRemove(folder, out _);
            }
            catch (AdapterException e)
            {
                logger.LogWarning(e, "What is no longer needed in cold storage could not be deleted. It is tried again in an hour");
            }
        }
    }

    /// <summary>One round for all projects.</summary>
    internal async Task RunAsync(CancellationToken stopping)
    {
        await _running.WaitAsync(stopping);
        try
        {
            foreach (var project in catalog.Projects)
            {
                try
                {
                    if (project.Cold is null && !storage.HasColdFiles(project.Id)) _problems.TryRemove(project.Id, out _);
                    else if (await (project.Cold is null ? BringBackAsync(project, stopping) : MoveAwayAsync(project, project.Cold, stopping)) is { } problem) _problems[project.Id] = problem;
                    else _problems.TryRemove(project.Id, out _);
                }
                catch (Exception e) when (!stopping.IsCancellationRequested)
                {
                    logger.LogWarning(e, "Cold storage of project '{Project}' stopped. It goes on in an hour", project.Slug);
                    _problems[project.Id] = e is AdapterException ? e.Message : "The server's drives could not complete it.";
                }
            }

            await ClearAsync(stopping);
            CleanCache();
        }
        catch (Exception e) when (!stopping.IsCancellationRequested)
        {
            logger.LogError(e, "Cleaning up cold storage failed. It is tried again in an hour"); // Not caught, it would stop the server.
        }
        finally
        {
            _running.Release();
        }
    }

    private static string Folder(ColdSettings settings, Guid project) => $"{settings.To}{project:N}/";

    private IAdapter? Adapter(Project project, string connection) => project.Connections?.GetValueOrDefault(connection) is { } c ? transfers.Adapter(c.Settings) : null;

    private async Task<string?> MoveAwayAsync(Project project, ColdSettings settings, CancellationToken stopping)
    {
        if (Adapter(project, settings.Connection) is not { } adapter) return "The connection is gone.";
        var folder = Folder(settings, project.Id);
        await SweepAsync(project, settings, adapter, folder, stopping);

        var (failed, inARow) = (0, 0);
        string? problem = null;
        // A difference to a newer version takes little here, and there it would be the whole file.
        foreach (var file in Candidates())
        {
            if (file.IsCold || file.IsDifference || file.Length < Math.Max(settings.MinBytes, 1024) || file.Modified > DateTimeOffset.UtcNow.AddDays(-settings.AfterDays)) continue;
            if (catalog.Find(project.Id)?.Cold != settings) return null; // Changed meanwhile; the next round is about to start.
            var path = folder + file.Hash;
            try
            {
                // The same content may be there already, under another path.
                if (await adapter.HeadAsync(path, stopping) is not { } head || head.Length != file.Length || (head.Hash is not null && head.Hash != file.Hash)) await UploadAsync(adapter, project.Id, file, path, stopping);
                await storage.FreezeAsync(project.Id, file, $"{settings.Connection}\n{path}");
                inARow = 0;
            }
            catch (AdapterException e) when (!e.Unreachable && inARow < 9)
            {
                // Perhaps only this file; if many fail one after another, it is the storage.
                (failed, inARow, problem) = (failed + 1, inARow + 1, e.Message);
                logger.LogWarning(e, "'{Path}' of project '{Project}' could not be moved to cold storage", file.Path, project.Slug);
            }
            catch (StorageException e) when (e.Error == StorageError.Corrupt)
            {
                failed++; // Shown as damaged by the storage itself.
                logger.LogError(e, "'{Path}' of project '{Project}' can't be moved to cold storage", file.Path, project.Slug);
            }
        }

        return failed > 0 ? $"{failed} files could not be moved. {problem ?? "They are damaged."}" : null;

        IEnumerable<FileEntry> Candidates()
        {
            string? cursor = null;
            do
            {
                var page = storage.List(project.Id, settings.Prefix ?? "", cursor);
                foreach (var file in page.Files) yield return file;
                cursor = page.Next;
            }
            while (cursor is not null);

            foreach (var file in storage.OlderVersions(project.Id, settings.Prefix ?? "")) yield return file;
        }
    }

    private async Task UploadAsync(IAdapter adapter, Guid project, FileEntry file, string path, CancellationToken stopping)
    {
        if (await storage.OpenAsync(project, file.Path, cancellationToken: stopping, version: file.Version) is not { } content) return; // Then freezing finds that it has changed.
        await using (content.Stream)
        {
            // Both check the hash, so what arrives there is the file.
            if (content.Stream is null) await adapter.PutAsync(path, content.Bytes, file.ContentType, file.Hash, stopping);
            else if (file.Length <= Transfers.InMemoryLength)
            {
                var data = new byte[(int)file.Length];
                await content.Stream.ReadExactlyAsync(data, stopping);
                await adapter.PutAsync(path, data, file.ContentType, file.Hash, stopping);
            }
            else await adapter.PutAsync(path, content.Stream, file.Length, file.ContentType, file.Hash, stopping);
        }

        // From here on it is the only copy: ask once more whether it is really there.
        if (await adapter.HeadAsync(path, stopping) is not { } head || head.Length != file.Length || (head.Hash is not null && head.Hash != file.Hash))
            throw new AdapterException(HttpStatusCode.BadGateway, null, "The storage doesn't have a file that was just stored there.");
    }

    /// <summary>Deletes what is there but not needed here any more. Only in the project's own folder, and only names that Zefirin gives.</summary>
    private async Task SweepAsync(Project project, ColdSettings settings, IAdapter adapter, string folder, CancellationToken stopping)
    {
        if (_swept.TryGetValue(project.Id, out var last) && DateTimeOffset.UtcNow - last < SweepInterval) return;
        // With a drive missing, files may be unknown that still exist.
        if (storage.DriveStats().Any(d => d.Missing || !d.Healthy)) return;
        var used = new HashSet<string>(StringComparer.Ordinal);
        await foreach (var (_, _, place) in storage.ColdFilesAsync(project.Id)) used.Add(place);

        await DeleteUnusedAsync(adapter, folder, f => !used.Contains($"{settings.Connection}\n{f.Path}") && f.Modified <= DateTimeOffset.UtcNow - KeepUnused, stopping);
        _swept[project.Id] = DateTimeOffset.UtcNow;
    }

    private static async Task DeleteUnusedAsync(IAdapter adapter, string folder, Func<RemoteFile, bool> isUnused, CancellationToken stopping)
    {
        string? after = null;
        for (var more = true; more;)
        {
            (var files, more) = await adapter.ListAsync(folder, after, 1000, stopping);
            foreach (var file in files)
            {
                after = file.Path;
                if (BlobHash.TryParse(file.Path.AsSpan(folder.Length), out _) && isUnused(file)) await adapter.DeleteAsync(file.Path, stopping);
            }

            if (files.Count == 0) break;
        }
    }

    private async Task<string?> BringBackAsync(Project project, CancellationToken stopping)
    {
        var folders = await FoldersAsync(project);
        var failed = 0;
        string? problem = null;
        await foreach (var (file, _, _) in storage.ColdFilesAsync(project.Id, _ => (failed, problem) = (failed + 1, "The note of where it is, is damaged.")).WithCancellation(stopping))
        {
            if (catalog.Find(project.Id) is not { Cold: null }) return null;
            try
            {
                try
                {
                    await BringBackAsync(project, file, stopping);
                }
                catch (StorageException e) when (e.Error == StorageError.HashMismatch)
                {
                    // Damaged in the cache; it is still good where it comes from.
                    File.Delete(CachePath(file));
                    await BringBackAsync(project, file, stopping);
                }
            }
            catch (Exception e) when (e is AdapterException { Unreachable: false } or StorageException { Error: StorageError.Corrupt or StorageError.HashMismatch })
            {
                // Damaged or gone. The others must come back all the same.
                (failed, problem) = (failed + 1, e.Message);
                logger.LogWarning(e, "'{Path}' of project '{Project}' could not be brought back from cold storage", file.Path, project.Slug);
            }
        }

        if (failed > 0) return $"{failed} files could not be brought back. {problem}";
        foreach (var folder in folders) _toClear[folder] = true; // All of it is here again.
        return null;
    }

    private async Task BringBackAsync(Project project, FileEntry file, CancellationToken stopping)
    {
        if (await storage.OpenAsync(project.Id, file.Path, cancellationToken: stopping, version: file.Version) is not { Stream: { } content }) return;
        await using (content) await storage.ThawAsync(project.Id, file, content, stopping);
    }

    /* ---- Reading ---- */

    private string CachePath(FileEntry file) => Path.Combine(_cache, file.Hash.ToString());

    private async Task<Stream> OpenAsync(Guid projectId, FileEntry file, string place, CancellationToken cancellationToken)
    {
        var cached = CachePath(file);
        for (var attempt = 0; ; attempt++)
        {
            if (OpenCached(cached, file.Length) is { } stream)
            {
                if (attempt == 0) Interlocked.Increment(ref _cachedCount);
                return stream;
            }

            if (attempt == 3) throw new IOException("The cache of cold files can't be used.");
            // Everyone who wants it waits for one download, which goes on if one of them leaves.
            var fetch = _fetching.GetOrAdd(cached, _ => new Lazy<Task>(() => Task.Run(async () =>
            {
                try
                {
                    await FetchAsync(projectId, file, place, cached);
                    Interlocked.Increment(ref _fetchedCount);
                    Interlocked.Add(ref _fetchedBytes, file.Length);
                }
                catch
                {
                    Interlocked.Increment(ref _failedCount);
                    throw;
                }
                finally
                {
                    _fetching.TryRemove(cached, out var _);
                }
            }, CancellationToken.None)));
            await fetch.Value.WaitAsync(cancellationToken);
        }
    }

    private static FileStream? OpenCached(string path, long length)
    {
        FileStream stream;
        try
        {
            stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 0, FileOptions.Asynchronous);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null; // Not there, or just being replaced or deleted.
        }

        if (stream.Length != length)
        {
            stream.Dispose();
            return null;
        }

        try
        {
            // Many systems don't record when a file was read, and the cleaner needs to know.
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Then it may be deleted sooner.
        }

        return stream;
    }

    private async Task FetchAsync(Guid projectId, FileEntry file, string place, string target)
    {
        var parts = place.Split('\n', 2);
        if (catalog.Find(projectId) is not { } project || Adapter(project, parts[0]) is not { } adapter) throw new AdapterException(HttpStatusCode.NotFound, null, $"The connection '{parts[0]}' is gone.");
        Directory.CreateDirectory(_cache);
        var temporary = $"{target}.{Guid.NewGuid():N}.tmp";
        try
        {
            var (_, content) = await adapter.OpenAsync(parts[1], CancellationToken.None);
            await using (content)
            await using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 0, FileOptions.Asynchronous))
            {
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                var buffer = new byte[256 * 1024];
                while (await content.ReadAsync(buffer) is > 0 and var read)
                {
                    hash.AppendData(buffer, 0, read);
                    await output.WriteAsync(buffer.AsMemory(0, read));
                }

                if (BlobHash.Read(hash.GetHashAndReset()) != file.Hash) throw new AdapterException(HttpStatusCode.BadGateway, null, $"The content of '{file.Path}' in cold storage is damaged.");
                // Only its length is checked later, so after a power cut a file under its final name must be complete.
                var handle = output.SafeFileHandle;
                await Task.Factory.StartNew(() => RandomAccess.FlushToDisk(handle), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            }

            File.Move(temporary, target, overwrite: true);
        }
        finally
        {
            try
            {
                File.Delete(temporary);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // It must not hide why fetching failed. What is left, the cleaner deletes.
            }
        }
    }

    private void CleanCache()
    {
        if (!Directory.Exists(_cache)) return;
        var files = new DirectoryInfo(_cache).GetFiles();
        var total = files.Sum(f => f.Length);
        foreach (var file in files.OrderBy(f => f.LastWriteTimeUtc))
        {
            var left = file.Extension == ".tmp" && file.LastWriteTimeUtc < DateTime.UtcNow.AddDays(-1);
            if (total <= options.ColdCacheBytes && !left) continue;
            try
            {
                file.Delete();
                total -= file.Length;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // Being read; next time.
            }
        }
    }
}
