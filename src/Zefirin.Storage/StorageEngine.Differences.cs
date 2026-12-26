namespace Zefirin.Storage;

/// <summary>
/// Older versions as differences. A version often has nearly all in common with the next one, so only how it differs is
/// stored: the hash of the newer content, then a zstd frame that needs that content for reading. The newer one may be a
/// difference too. It is found by its hash, not by its number: restoring or storing it in another way gives it a new
/// number. It always is a newer version, so these chains have an end; and as versions go away from the oldest on, the
/// newer one is still there. Where a single one is removed, those that need it are stored as a whole before.
/// </summary>
public sealed partial class StorageEngine
{
    // Both are in memory for reading.
    private const int MaxDifferent = 16 * 1024 * 1024;

    // Less than that can't get smaller by half, as each record has a header.
    private const int MinStored = 512;

    /// <summary>So many versions at most have to be read for one, besides that one.</summary>
    private const int MaxChain = 8;

    // Nobody waits for it, and what is stored this way stays for long.
    private const int DifferenceLevel = 6;

    private readonly SemaphoreSlim _differing = new(1);

    /// <summary>
    /// Stores older versions as differences that became older ones since the last time. Runs by itself. Returns the
    /// bytes this freed, with all copies.
    /// </summary>
    public async Task<long> StoreDifferencesAsync()
    {
        if (!_options.VersionDifferences || _options.CompressionLevel == 0) return 0;
        await _differing.WaitAsync(_stopping.Token);
        try
        {
            ulong since;
            lock (_stateLock) since = _state.Differences;
            var upTo = Interlocked.Read(ref _sequence);
            if (since > upTo) since = 0; // From other drives.

            long freed = 0;
            var (looked, complete) = (false, true);
            var throttle = new Throttle(_options.MoveBytesPerSecond);
            foreach (var (project, index) in _projects)
            {
                if (index.Dropped) continue;
                foreach (var path in index.WithVersions(since))
                {
                    _stopping.Token.ThrowIfCancellationRequested();
                    looked = true;
                    try
                    {
                        freed += await StoreDifferencesAsync(index, project, path, since, throttle);
                    }
                    catch (StorageException e) when (e.Error is not (StorageError.Unavailable or StorageError.QuotaExceeded))
                    {
                        // Damaged, which the check reports, or the project was deleted.
                    }
                    catch (Exception e) when (e is StorageException or IOException or UnauthorizedAccessException)
                    {
                        complete = false; // No room, or a drive failed: next time.
                        break;
                    }
                }
            }

            if (looked && complete)
                lock (_stateLock) SaveState(_state with { Differences = upTo });
            return freed;
        }
        finally
        {
            _differing.Release();
        }
    }

    private async Task<long> StoreDifferencesAsync(ProjectIndex index, Guid project, string path, ulong since, Throttle throttle)
    {
        var versions = index.Versions(path).Where(v => !v.IsDeletion).ToList();
        long freed = 0;
        var chain = 0; // How many versions the newer one needs.
        byte[]? newer = null; // Its content, if it was read.
        for (var i = versions.Count - 2; i >= 0; i--)
        {
            var (old, basis) = (versions[i], versions[i + 1]);
            if (old.IsDifference)
            {
                (chain, newer) = (chain + 1, null);
                continue;
            }

            // How many versions would need this one.
            var needing = 0;
            while (needing < i && needing < MaxChain && versions[i - needing - 1].IsDifference) needing++;
            byte[]? content = null;
            var stored = false;
            if (basis.Sequence > since && old.StoredLength > MinStored && CanDiffer(old) && CanDiffer(basis) && chain + 1 + needing <= MaxChain)
            {
                await throttle.ReadAsync(old.StoredLength + (newer is null ? basis.StoredLength : 0), _stopping.Token);
                newer ??= await ReadAllAsync(project, basis, _stopping.Token);
                content = await ReadAllAsync(project, old, _stopping.Token);
                if (newer is not null && content is not null && await StoreDifferenceAsync(index, project, old, basis, content, newer) is > 0 and var saved)
                {
                    freed += saved;
                    stored = true;
                }
            }

            (chain, newer) = (stored ? chain + 1 : 0, content);
        }

        return freed;
    }

    private static bool CanDiffer(FileEntry file) => file is { IsCold: false, IsJxl: false, Length: <= MaxDifferent } && !Compression.IsCompressedType(file.ContentType);

    /// <summary>Returns the bytes this freed; 0 if it isn't worth it or something has changed.</summary>
    private async Task<long> StoreDifferenceAsync(ProjectIndex index, Guid project, FileEntry old, FileEntry basis, byte[] content, byte[] newer)
    {
        // It is written once more for this, so it has to get much smaller.
        var limit = old.StoredLength / 2 - BlobHash.Size - LogRecord.HeaderSize;
        if (Compression.TryDifference(content, newer, (int)Math.Min(limit, int.MaxValue / 2), DifferenceLevel) is not { } frame) return 0;

        // The content itself goes away, so first see whether it comes back.
        var again = new byte[content.Length];
        if (!Compression.TryApply(frame, newer, again) || !again.AsSpan().SequenceEqual(content)) return 0;

        // Where the content is now, so that no drive without the others takes it for still there.
        var data = new byte[BlobHash.Size + frame.Length];
        basis.Hash.Write(data);
        frame.CopyTo(data, BlobHash.Size);
        var drives = DrivesForDeletion([old]);
        if (drives.Any(d => !d.Healthy || d.Available < data.Length)) return 0;
        var stored = await StoreOtherwiseAsync(drives, ToRecord(project, old) with { IsDifference = true }, data, async (on, record, inline) =>
        {
            var pathLock = PathLock(project, old.Path);
            await pathLock.WaitAsync();
            try
            {
                if (index.Dropped) throw ProjectDeleted();
                if (index.Find(old.Path)?.Sequence == old.Sequence || FindBasis(index, old, basis.Hash) is null)
                    throw new StorageException(StorageError.PreconditionFailed, "The versions were changed in the meantime.");
                return (await RewriteAsync(index, on, old, record, inline), false);
            }
            finally
            {
                pathLock.Release();
            }
        });
        return stored ? (old.StoredLength - data.Length) * old.Locations.Length : 0;
    }

    /// <summary>The newer version with the content that a difference was made to. One that is a whole file if there is a choice.</summary>
    private static FileEntry? FindBasis(ProjectIndex index, FileEntry difference, BlobHash content, ulong? except = null) =>
        index.Versions(difference.Path).Where(v => !v.IsDeletion && v.Sequence > difference.Sequence && v.Sequence != except && v.Hash == content)
            .OrderBy(v => v.IsDifference).ThenBy(v => v.IsCold).FirstOrDefault();

    private async Task<FileContent> OpenDifferenceAsync(Guid project, FileEntry entry, byte[] stored, CancellationToken cancellationToken)
    {
        if (stored.Length > BlobHash.Size && Crc32C.Compute(stored) == entry.DataCrc && _projects.GetValueOrDefault(project) is { } index)
        {
            var hash = BlobHash.Read(stored);
            for (var attempt = 0; attempt < 5 && FindBasis(index, entry, hash) is { } basis; attempt++)
            {
                if (await ReadAllAsync(project, basis, cancellationToken) is not { } newer) continue; // It has just got a new number.
                var content = new byte[(int)entry.Length];
                if (!Compression.TryApply(stored.AsSpan(BlobHash.Size), newer, content) || Hash(content) != entry.Hash) break;
                return new FileContent(entry, content, null);
            }
        }

        throw new StorageException(StorageError.Corrupt, $"'{entry.Path}' is damaged, or the newer version that it was compared with is missing.");
    }

    /// <summary>The content of a version, or null if it is gone.</summary>
    private async Task<byte[]?> ReadAllAsync(Guid project, FileEntry version, CancellationToken cancellationToken) =>
        await OpenAsync(project, version.Path, cancellationToken: cancellationToken, version: version.Sequence) is { } content ? await ReadAllAsync(content, cancellationToken) : null;

    private static async Task<byte[]> ReadAllAsync(FileContent content, CancellationToken cancellationToken)
    {
        if (content.Stream is not { } stream) return content.Bytes.ToArray();
        await using (stream)
        {
            var data = new byte[(int)content.Entry.Length];
            await stream.ReadExactlyAsync(data, cancellationToken);
            return data;
        }
    }

    /// <summary>Stores a difference as a whole file again. Nothing happens if it has changed.</summary>
    private async Task StoreWholeAsync(Guid project, FileEntry difference)
    {
        if (await ReadAllAsync(project, difference, _stopping.Token) is not { } content) return;
        await InPlaceAsync(() => PutAsync(project, difference.Path, difference.ContentType, new MemoryStream(content), new PutOptions { ExpectedHash = difference.Hash, InPlaceOf = difference }, _stopping.Token));
    }

    /// <summary>Older versions that can't be read any more without this one. Needs the path's lock.</summary>
    private async Task<List<FileEntry>> NeedingAsync(ProjectIndex index, Guid project, FileEntry version, HashSet<ulong> damaged)
    {
        var needing = new List<FileEntry>();
        foreach (var older in index.Versions(version.Path))
        {
            if (!older.IsDifference || older.Sequence >= version.Sequence || damaged.Contains(older.Sequence)) continue;
            try
            {
                var stored = older.IsExternal ? await ReadLargeAsync(older) : await ReadStoredAsync(index, older);
                if (BlobHash.Read(stored) == version.Hash && FindBasis(index, older, version.Hash, except: version.Sequence) is null) needing.Add(older);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or StorageException { Error: StorageError.Corrupt })
            {
                damaged.Add(older.Sequence);
            }
        }

        return needing;

        async Task<byte[]> ReadLargeAsync(FileEntry older)
        {
            for (var i = 0; i < older.Locations.Length; i++)
            {
                try
                {
                    var stored = await File.ReadAllBytesAsync(InReadingOrder(older, i).Drive.ExternalPath(project, older.ExternalId), _stopping.Token);
                    if (stored.Length == older.StoredLength && Crc32C.Compute(stored) == older.DataCrc) return stored;
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    // Perhaps another drive has it.
                }
            }

            throw new StorageException(StorageError.Corrupt, $"'{older.Path}' can't be read.");
        }
    }
}
