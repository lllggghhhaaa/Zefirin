namespace Zefirin.Storage;

/// <summary>What to keep of a project's replaced and deleted files.</summary>
/// <param name="Keep">For how long after they were replaced or deleted.</param>
/// <param name="MaxVersions">Of one path, besides the current file.</param>
/// <param name="TotalBytes">Older versions are removed early when they and the files take more than this together.</param>
public sealed record KeepPolicy(TimeSpan Keep, int MaxVersions = int.MaxValue, long? TotalBytes = null);

/// <param name="Replaced">When it was replaced or deleted; null for the current file.</param>
public sealed record FileVersion(FileEntry File, DateTimeOffset? Replaced);

/// <param name="Next">Pass as cursor for the next page; null on the last one.</param>
public sealed record VersionPage(IReadOnlyList<FileVersion> Files, string? Next);

/// <summary>Older versions of files, and deleted files.</summary>
public sealed partial class StorageEngine
{
    /// <summary>Asked for each project; null means that nothing is kept. Without it, nothing new is kept and nothing old removed.</summary>
    public Func<Guid, KeepPolicy?>? KeepPolicy { get; set; }

    /// <summary>How long the original stays readable after a converted file took its place, if that was asked for.</summary>
    public TimeSpan KeepOriginals { get; set; }

    /// <summary>The file from which the current one was made, as long as it is there. Null if it is gone, or the current one is not converted.</summary>
    public FileEntry? OriginalOf(Guid project, FileEntry file)
    {
        if (!file.IsConverted) return null;
        var versions = _projects.GetValueOrDefault(project)?.Versions(file.Path) ?? [];
        for (var i = versions.Count - 1; i > 0; i--)
            if (versions[i].Sequence == file.Sequence) return ProjectIndex.IsOriginal(versions[i - 1], versions[i]) ? versions[i - 1] : null;
        return null;
    }

    /// <summary>Files that were made from this upload, or are the upload itself.</summary>
    public IReadOnlyList<FileEntry> WithContent(Guid project, BlobHash hash) => _projects.GetValueOrDefault(project)?.WithContent(hash) ?? [];

    /// <summary>All versions of a file that can be read, newest first.</summary>
    public IReadOnlyList<FileVersion> Versions(Guid project, string path)
    {
        var versions = _projects.GetValueOrDefault(project)?.Versions(path) ?? [];
        var found = new List<FileVersion>();
        for (var i = versions.Count - 1; i >= 0; i--)
            if (!versions[i].IsDeletion) found.Add(new FileVersion(versions[i], i + 1 < versions.Count ? versions[i + 1].Modified : null));
        return found;
    }

    /// <summary>All older versions under a prefix, also those of deleted files.</summary>
    public IReadOnlyList<FileEntry> OlderVersions(Guid project, string prefix = "") => _projects.GetValueOrDefault(project)?.Older(prefix) ?? [];

    /// <summary>Deleted files under a prefix that can be restored, each with its last version.</summary>
    public VersionPage Trash(Guid project, string prefix = "", string? cursor = null, int limit = 1000)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        return _projects.GetValueOrDefault(project)?.Trash(prefix, cursor, limit) ?? new VersionPage([], null);
    }

    /// <summary>Makes an older version the current file. A current file becomes an older version. Null if there is no such version.</summary>
    /// <param name="version">Null for the last one of a deleted file.</param>
    public async Task<FileEntry?> RestoreVersionAsync(Guid project, string path, ulong? version = null, Quota? quota = null)
    {
        var index = Index(project);
        while (true)
        {
            var (entry, difference) = await RestoreVersionAsync(index, project, path, version, quota);
            if (difference is null) return entry;
            await StoreWholeAsync(project, difference); // The current file is never a difference.
        }
    }

    /// <summary>Returns the version instead if it must be stored as a whole before.</summary>
    private async Task<(FileEntry? Entry, FileEntry? Difference)> RestoreVersionAsync(ProjectIndex index, Guid project, string path, ulong? version, Quota? quota)
    {
        var pathLock = PathLock(project, path);
        await pathLock.WaitAsync();
        using var reservation = new Reservation(index);
        try
        {
            if (index.Dropped) throw ProjectDeleted();
            var current = index.Find(path);
            var old = version is { } number ? index.Find(path, number) : current is null ? index.Versions(path).LastOrDefault(v => !v.IsDeletion) : null;
            if (old is null || old.IsDeletion) return (null, null);
            if (old.IsDifference) return (null, old);
            if (old.Sequence == current?.Sequence) return (current, null);
            reservation.Resize(quota, old.Length, current);

            // A large file stays where it is and only gets a new record. Its other copies follow, should one be missing.
            byte[] data = [];
            IReadOnlyList<Drive> drives = [.. old.Locations.Select(l => l.Drive).Where(d => d.Healthy)];
            if (!old.IsExternal)
            {
                data = await ReadStoredAsync(index, old);
                drives = PickDrives(data.Length);
            }

            var sequence = Interlocked.Increment(ref _sequence);
            var record = ToRecord(project, old) with { Sequence = sequence, Time = DateTimeOffset.UtcNow, RestoredFrom = old.Sequence, KeepFrom = KeepFrom(index, project, path, sequence), Rewrites = 0 };
            var entry = await ApplyAsync(index, drives, record, data, reservation);

            // If this gets lost in a crash, the next start does it.
            await PurgeLockedAsync(index, project, path, old.Sequence, upTo: false);
            return (entry.Entry, null);
        }
        finally
        {
            pathLock.Release();
        }
    }

    private static async Task<byte[]> ReadStoredAsync(ProjectIndex index, FileEntry file)
    {
        StorageException? problem = null;
        for (var skip = 0; index.Find(file.Path, file.Sequence) is { } entry && entry.Rewrites == file.Rewrites && skip < entry.Locations.Length;)
        {
            var location = InReadingOrder(entry, skip);
            try
            {
                if (await location.Drive.ReadInlineAsync(entry, location, CancellationToken.None) is { } data) return data;
            }
            catch (StorageException e) when (e.Error == StorageError.Corrupt)
            {
                problem = e;
                skip++;
            }
        }

        throw problem ?? new StorageException(StorageError.Corrupt, $"'{file.Path}' can't be read.");
    }

    /// <summary>Removes one older version for good, or all of them. The current file stays. Returns how many there were.</summary>
    public async Task<int> PurgeAsync(Guid project, string path, ulong? version = null)
    {
        var index = Index(project);
        var damaged = new HashSet<ulong>();
        while (true)
        {
            var (removed, needing) = await PurgeAsync(index, project, path, version, damaged);
            foreach (var other in needing)
            {
                try
                {
                    await StoreWholeAsync(project, other);
                }
                catch (StorageException e) when (e.Error == StorageError.Corrupt)
                {
                    damaged.Add(other.Sequence); // It can't be read with the version that is to go either.
                }
            }

            if (needing.Count == 0) return removed;
        }
    }

    /// <summary>Does nothing but return older versions that must be stored as a whole before, if there are any.</summary>
    /// <param name="damaged">Those that can't be.</param>
    private async Task<(int Removed, List<FileEntry> Needing)> PurgeAsync(ProjectIndex index, Guid project, string path, ulong? version, HashSet<ulong> damaged)
    {
        var pathLock = PathLock(project, path);
        await pathLock.WaitAsync();
        try
        {
            if (index.Dropped) throw ProjectDeleted();
            if (version is { } number)
            {
                if (index.Find(path, number) is not { IsDeletion: false } old || index.Find(path)?.Sequence == number) return (0, []);
                var needing = await NeedingAsync(index, project, old, damaged);
                return needing.Count > 0 ? (0, needing) : (await PurgeLockedAsync(index, project, path, number, upTo: false), []);
            }

            var newest = index.Versions(path).LastOrDefault(v => !v.IsDeletion && v.Sequence != index.Find(path)?.Sequence);
            return (newest is null ? 0 : await PurgeLockedAsync(index, project, path, newest.Sequence, upTo: true), []);
        }
        finally
        {
            pathLock.Release();
        }
    }

    /// <summary>Removes deleted files under a prefix for good. Returns how many versions there were.</summary>
    public async Task<int> EmptyTrashAsync(Guid project, string prefix = "", CancellationToken cancellationToken = default)
    {
        var removed = 0;
        string? cursor = null;
        do
        {
            var page = Trash(project, prefix, cursor);
            await Parallel.ForEachAsync(page.Files, new ParallelOptions { MaxDegreeOfParallelism = 64, CancellationToken = cancellationToken },
                async (file, _) => Interlocked.Add(ref removed, await PurgeAsync(project, file.File.Path)));
            cursor = page.Next;
        }
        while (cursor is not null);
        return removed;
    }

    /// <summary>Needs the path's lock.</summary>
    private async Task<int> PurgeLockedAsync(ProjectIndex index, Guid project, string path, ulong version, bool upTo)
    {
        bool Matches(ulong sequence) => upTo ? sequence <= version : sequence == version;
        var affected = index.Versions(path).Where(v => Matches(v.Sequence)).ToList();
        if (affected.Count == 0) return 0;

        var record = Purge(project, path, version, upTo, Interlocked.Increment(ref _sequence));
        var bytes = record.Encode(default);
        List<FileEntry> removed = [];
        await AppendAsync(DrivesForDeletion(affected), bytes, positions =>
        {
            foreach (var position in positions) position.Segment.AddDeletion(bytes.Length, record.Sequence);
            removed = index.RemoveVersions(path, Matches);
        });
        DeleteExternals(index, project, path, removed);
        return removed.Count(r => !r.IsDeletion);
    }

    private static LogRecord Purge(Guid project, string path, ulong version, bool upTo, ulong sequence) => new()
    {
        Kind = upTo ? RecordKind.PurgeUpTo : RecordKind.PurgeVersion,
        Sequence = sequence,
        Project = project,
        Time = DateTimeOffset.UtcNow,
        Path = path,
        Length = (long)version,
    };

    /// <summary>The oldest version that stays when a new record is written now.</summary>
    private ulong KeepFrom(ProjectIndex index, Guid project, string path, ulong sequence)
    {
        if (KeepPolicy?.Invoke(project) is not { } policy) return sequence;
        var (now, kept, from) = (DateTimeOffset.UtcNow, 0, sequence);
        var versions = index.Versions(path);
        for (var i = versions.Count - 1; i >= 0; i--)
        {
            if (i + 1 < versions.Count && now - versions[i + 1].Modified > policy.Keep) break;
            if (!versions[i].IsDeletion && ++kept > policy.MaxVersions) break;
            from = versions[i].Sequence;
        }

        return from;
    }

    /// <summary>Removes the versions whose time is up.</summary>
    private async Task ExpireVersionsAsync()
    {
        if (KeepPolicy is not { } policies) return;
        foreach (var (project, index) in _projects)
        {
            if (index.Dropped || index.Stats.Versions == 0) continue;
            await Parallel.ForEachAsync(index.Expired(DateTimeOffset.UtcNow, policies(project), KeepOriginals), new ParallelOptions { MaxDegreeOfParallelism = 64, CancellationToken = _stopping.Token },
                async (expired, _) =>
                {
                    var pathLock = PathLock(project, expired.Path);
                    await pathLock.WaitAsync();
                    try
                    {
                        // One that has been restored since has a new number.
                        var current = index.Find(expired.Path)?.Sequence;
                        if (!index.Dropped && (current is null || current > expired.UpTo))
                            await PurgeLockedAsync(index, project, expired.Path, expired.UpTo, upTo: true);
                    }
                    finally
                    {
                        pathLock.Release();
                    }
                });
        }
    }

    /// <summary>Deletes the data of removed versions. A restored version may share it with the old one.</summary>
    private static void DeleteExternals(ProjectIndex index, Guid project, string path, IReadOnlyList<FileEntry> removed)
    {
        if (!removed.Any(r => r.IsExternal)) return;
        var used = index.Versions(path).Select(v => v.ExternalId).ToHashSet();
        foreach (var entry in removed)
            if (entry.IsExternal && !used.Contains(entry.ExternalId)) DeleteExternal(project, entry);
    }
}
