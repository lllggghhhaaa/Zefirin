using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;

namespace Zefirin.Storage;

/// <summary>Keeps enough good copies of every file: makes missing ones, and looks for damage in the background.</summary>
public sealed partial class StorageEngine
{
    private const int MaxLost = 1000;

    private readonly Lock _stateLock = new();
    private readonly SemaphoreSlim _copying = new(1, 1);
    private readonly SemaphoreSlim _checking = new(1, 1);
    private readonly ConcurrentDictionary<(Guid Project, string Path, ulong Sequence), bool> _suspects = new();
    private readonly DateTimeOffset _opened = DateTimeOffset.UtcNow;
    private DriveState _state = null!; // Changes under _stateLock.
    private IReadOnlyList<KnownDrive> _missing = [];
    private long _lastCheckSave;

    /* ---- What the drives know about each other ---- */

    /// <summary>Opens the drives that are there. One may be missing only if nothing gets lost by that.</summary>
    private static (List<Drive> Drives, List<KnownDrive> Missing, DriveState State) OpenDrives(StorageOptions options, IReadOnlyCollection<Guid> required)
    {
        var roots = options.Drives.Select(Path.GetFullPath).ToList();
        var saved = DriveState.Newest(roots);
        var abandoned = (saved?.Abandoned ?? []).Union(options.AbandonDrives).ToList();
        var known = (saved?.Drives ?? []).Where(d => !abandoned.Contains(d.Id)).ToDictionary(d => d.Id);
        // Without a note about a drive, nothing speaks for it being safe to go on without.
        foreach (var id in required.Except(abandoned)) known.TryAdd(id, new KnownDrive(id, "", true));

        var drives = new List<Drive>();
        try
        {
            foreach (var root in roots.Where(Drive.Exists).ToList()) drives.Add(Drive.Open(options, root));
            // Those that were emptied may go, also for a new one in the same folder. They can't come back as they are,
            // since they wouldn't know what was deleted meanwhile.
            foreach (var gone in known.Values.Where(d => d.Emptied && drives.All(o => o.Id != d.Id)).ToList())
            {
                abandoned.Add(gone.Id);
                known.Remove(gone.Id);
            }

            foreach (var root in roots.Except(drives.Select(d => d.Root)).ToList())
            {
                // An empty folder where a drive used to be is most likely one that is not mounted. Using it would
                // fill the wrong disk.
                var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
                if (known.Values.Any(d => string.Equals(d.Path, root, comparison) && drives.All(o => o.Id != d.Id))) continue;
                drives.Add(Drive.Open(options, root));
            }

            drives.Sort((a, b) => roots.IndexOf(a.Root).CompareTo(roots.IndexOf(b.Root)));

            if (drives.Select(d => d.Id).Distinct().Count() != drives.Count)
                throw new InvalidDataException("Two drives have the same ID; one is a copy of the other.");
            if (drives.FirstOrDefault(d => abandoned.Contains(d.Id)) is { } back)
                throw new InvalidDataException($"The drive '{back.Root}' ({back.Id}) was abandoned. What it holds is out of date, so empty the folder to use it again.");

            var missing = known.Values.Where(d => drives.All(o => o.Id != d.Id)).ToList();
            var needed = missing.Where(d => !d.Replaced).ToList();
            if (missing.Count > 0 && (drives.Count == 0 || needed.Any(d => d.Exclusive) || needed.Count >= options.Copies))
                throw new InvalidDataException(
                    $"Missing drives: {string.Join(", ", missing.Select(d => $"{d.Id} {d.Path}".Trim()))}. They may hold files that are nowhere else. "
                    + "Connect them, or give up what only they hold by adding their IDs to AbandonDrives.");

            if (options.Copies < 1 || options.Copies > drives.Count + missing.Count)
                throw new ArgumentException($"{options.Copies} copies need as many drives, but there are {drives.Count + missing.Count}.", nameof(options));

            var state = new DriveState(
                (saved?.Version ?? 0) + 1,
                [
                    .. drives.Select(d => new KnownDrive(d.Id, d.Root, options.Copies == 1 || saved is null || known.GetValueOrDefault(d.Id) is { Exclusive: true },
                        Emptying: known.GetValueOrDefault(d.Id) is { Emptying: true })),
                    .. missing,
                ],
                abandoned, saved?.Check ?? new CheckProgress(), saved?.Lost ?? [], saved is { Balancing: true }, saved?.Differences ?? 0);
            foreach (var drive in drives) drive.Emptying = state.Drives.First(d => d.Id == drive.Id).Emptying;
            return (drives, missing, state);
        }
        catch
        {
            foreach (var drive in drives) drive.DisposeAsync().AsTask().GetAwaiter().GetResult();
            throw;
        }
    }

    private void SaveState(DriveState state)
    {
        lock (_stateLock)
        {
            _state = state with { Version = _state.Version + 1 };
            foreach (var drive in _drives)
            {
                try
                {
                    _state.Write(drive.Root);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    _onProblem?.Invoke($"Drive '{drive.Root}' can't be written to.", e);
                }
            }
        }
    }

    /// <summary>Call before confirming something that only this drive has.</summary>
    private void NoteExclusive(Drive drive)
    {
        lock (_stateLock)
        {
            if (_state.Drives.Any(d => d.Id == drive.Id && !d.Exclusive))
                SaveState(_state with { Drives = [.. _state.Drives.Select(d => d.Id == drive.Id ? d with { Exclusive = true } : d)] });
        }
    }

    /// <summary>Call when every file has all its copies.</summary>
    private void NoteAllCopied()
    {
        lock (_stateLock)
        {
            // Deletions are not counted, so with a drive away it stays open whether the others know all of them.
            var complete = _options.Copies > 1 && _missing.Count == 0 && _drives.All(d => d.Healthy);
            var drives = _state.Drives.Select(d =>
                _drives.FirstOrDefault(o => o.Id == d.Id) is { } drive
                    ? d with { Exclusive = d.Exclusive && !(complete && drive.ExclusiveFiles == 0), Replaced = false }
                    : d with { Replaced = true }).ToList();
            if (!drives.SequenceEqual(_state.Drives)) SaveState(_state with { Drives = drives });
        }
    }

    /* ---- Making copies ---- */

    private bool CanCount(Drive drive) => drive.Healthy || DateTimeOffset.UtcNow - drive.FailedAt < _options.CopyAgainAfter;

    private bool NeedsCopy(FileEntry entry)
    {
        var good = 0;
        foreach (var location in entry.Locations) good += CanCount(location.Drive) ? 1 : 0;
        return good < _options.Copies;
    }

    /// <summary>Files with fewer copies on working drives than there should be.</summary>
    private long CountMissingCopies() => _drives.All(d => d.Healthy)
        ? _drives.Sum(d => d.IncompleteFiles)
        : _projects.Values.Sum(p => p.Everything().LongCount(e => e.Locations.Count(l => l.Drive.Healthy) < _options.Copies));

    /// <summary>Makes the copies that are missing and replaces damaged ones. Runs by itself every MaintenanceInterval.</summary>
    public async Task RestoreCopiesAsync()
    {
        await _copying.WaitAsync(_stopping.Token);
        try
        {
            foreach (var (project, path, sequence) in _suspects.Keys)
            {
                _suspects.TryRemove((project, path, sequence), out _);
                await RestoreAsync(project, path, sequence, verify: true, null);
            }

            if (_options.Copies == 1) return;

            // A drive that is only away for a moment should not set off copying everything.
            if (_missing.Any(d => !d.Replaced) && DateTimeOffset.UtcNow - _opened < _options.CopyAgainAfter) return;
            var failed = _drives.Any(d => !CanCount(d));
            if (_drives.Count(d => d.Healthy) < _options.Copies) return;
            if (!failed && _drives.Sum(d => d.IncompleteFiles) == 0)
            {
                if (_drives.All(d => d.Healthy)) NoteAllCopied();
                return;
            }

            var complete = true;
            foreach (var (project, index) in _projects)
            {
                await Parallel.ForEachAsync(index.Everything().Where(NeedsCopy), new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = _stopping.Token },
                    async (entry, _) =>
                    {
                        if (!await RestoreAsync(project, entry.Path, entry.Sequence, verify: false, null)) complete = false;
                    });
            }

            if (complete && _drives.All(d => d.Healthy) && _drives.Sum(d => d.IncompleteFiles) == 0) NoteAllCopied();
        }
        finally
        {
            _copying.Release();
        }
    }

    /// <summary>Brings a file back to its number of copies. False if that is not possible now.</summary>
    /// <param name="verify">Also reads the copies there are and replaces the damaged ones.</param>
    private async Task<bool> RestoreAsync(Guid project, string path, ulong sequence, bool verify, Throttle? throttle)
    {
        if (_projects.GetValueOrDefault(project) is not { Dropped: false } index) return true;
        for (var attempt = 0; attempt < 5; attempt++)
        {
            if (index.Find(path, sequence) is not { } entry) return true;

            var good = new List<Location>();
            var damaged = new List<Location>();
            var moved = false;
            foreach (var location in entry.Locations)
            {
                var intact = verify ? await IsIntactAsync(project, entry, location, throttle) : true;
                if (intact is null) moved = true;
                else (intact.Value ? good : damaged).Add(location);
            }

            // Compaction or a new version was faster.
            if (moved || !ReferenceEquals(index.Find(path, sequence), entry)) continue;

            if (good.Count == 0)
            {
                NoteLost(project, entry);
                return false;
            }

            var done = true;
            foreach (var location in damaged)
            {
                _onProblem?.Invoke($"'{path}' in project {project} is damaged on drive '{location.Drive.Root}'. It is replaced with a good copy.", null);
                var replaced = location.Drive.Healthy && location.Drive.Available >= entry.StoredLength && await CopyAsync(index, project, entry, good[0], location.Drive, location);
                if (replaced) Interlocked.Increment(ref _repaired);
                done &= replaced;
            }

            if (_options.Copies == 1) return done;
            while (index.Find(path, sequence) is { } current && NeedsCopy(current))
            {
                if (PickDrive(entry.StoredLength, [.. current.Locations.Select(l => l.Drive)]) is not { } target) return false;
                if (!await CopyAsync(index, project, current, good[Math.Max(0, good.FindIndex(g => g.Drive.Healthy))], target, null))
                {
                    _suspects[(project, path, sequence)] = true; // Perhaps the copy it was made from is the damaged one.
                    return false;
                }
            }

            return done;
        }

        return false;
    }

    /// <summary>Copies a file to a drive. The new record is the same as the old, so it counts as the same version.</summary>
    /// <param name="damaged">The copy it takes the place of.</param>
    private async Task<bool> CopyAsync(ProjectIndex index, Guid project, FileEntry entry, Location from, Drive to, Location? damaged)
    {
        var incoming = Guid.CreateVersion7();
        var pathLock = PathLock(project, entry.Path);
        try
        {
            // Without the lock, as a large file takes long.
            if (entry.IsExternal && !await CopyExternalAsync(from.Drive.ExternalPath(project, entry.ExternalId), to.IncomingPath(incoming), entry)) return false;

            await pathLock.WaitAsync();
            try
            {
                if (index.Dropped || index.Find(entry.Path, entry.Sequence) is not { } current || current.Rewrites != entry.Rewrites) return true; // It is gone, or stored in another way now.
                if (damaged is { } old ? !current.Locations.Contains(old) : current.Locations.Any(l => l.Drive == to)) return true;

                byte[]? data = [];
                if (entry.IsExternal)
                {
                    to.MoveIntoPlace(project, entry.ExternalId, incoming);
                }
                else
                {
                    // Compaction may move it at any time, but never to another drive.
                    for (data = null; data is null;)
                    {
                        if (index.Find(entry.Path, entry.Sequence) is not { } latest || latest.Locations.FirstOrDefault(l => l.Drive == from.Drive) is not { Segment: not null } source) return false;
                        data = await from.Drive.ReadInlineAsync(latest, source, CancellationToken.None);
                    }
                }

                var record = ToRecord(project, entry);
                var bytes = record.Encode(data);
                await to.AppendAsync(bytes, position =>
                {
                    if (!index.TryRelocate(entry.Path, entry.Sequence, damaged, LocationOf(record, position, bytes.Length)))
                        position.Segment.MarkDead(entry.Sequence, DateTimeOffset.UtcNow);
                });
                return true;
            }
            finally
            {
                pathLock.Release();
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or StorageException)
        {
            // Replaced, deleted or moved during the copy: then its file is gone, and that is no problem.
            if (index.Find(entry.Path, entry.Sequence) is not { } current) return true;
            if (current.Locations.All(l => l.Drive != from.Drive)) return false;
            _onProblem?.Invoke($"Copying '{entry.Path}' in project {project} from '{from.Drive.Root}' to '{to.Root}' failed.", e);
            return false;
        }
        finally
        {
            if (entry.IsExternal) to.DeleteIncoming(incoming);
        }
    }

    private async Task<bool> CopyExternalAsync(string from, string to, FileEntry entry)
    {
        await using (var source = new FileStream(from, new FileStreamOptions
        {
            Share = FileShare.Read | FileShare.Delete,
            Options = FileOptions.Asynchronous | FileOptions.SequentialScan,
            BufferSize = 0,
        }))
        await using (var target = new FileStream(to, new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Options = FileOptions.Asynchronous, BufferSize = 0 }))
        {
            await source.CopyToAsync(target, CopyBufferSize, _stopping.Token);
            var handle = target.SafeFileHandle;
            await Task.Factory.StartNew(() => RandomAccess.FlushToDisk(handle), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        }

        return await IsFileIntactAsync(to, entry, null);
    }

    /* ---- Checking ---- */

    /// <summary>Limits how fast the background check reads.</summary>
    private sealed class Throttle(long bytesPerSecond)
    {
        private readonly long _started = Stopwatch.GetTimestamp();
        private long _bytes;

        public async ValueTask ReadAsync(long bytes, CancellationToken cancellationToken)
        {
            if (bytesPerSecond <= 0) return;
            var ahead = TimeSpan.FromSeconds((double)Interlocked.Add(ref _bytes, bytes) / bytesPerSecond) - Stopwatch.GetElapsedTime(_started);
            if (ahead > TimeSpan.FromMilliseconds(50)) await Task.Delay(ahead, cancellationToken);
        }
    }

    /// <summary>Whether all bytes of a copy are as they were written. Null if compaction has just moved it.</summary>
    private async Task<bool?> IsIntactAsync(Guid project, FileEntry entry, Location location, Throttle? throttle)
    {
        try
        {
            if (await Drive.IsRecordIntactAsync(entry, location, _stopping.Token) is not true and var result) return result;
            if (throttle is not null) await throttle.ReadAsync(entry.RecordSize, _stopping.Token);
            if (!entry.IsExternal) return true;
            return await IsFileIntactAsync(location.Drive.ExternalPath(project, entry.ExternalId), entry, throttle);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private async Task<bool> IsFileIntactAsync(string path, FileEntry entry, Throttle? throttle)
    {
        var file = new FileStream(path, new FileStreamOptions
        {
            Share = FileShare.Read | FileShare.Delete,
            Options = FileOptions.Asynchronous | FileOptions.SequentialScan,
            BufferSize = 0,
        });
        await using (file)
        {
            if (file.Length != entry.StoredLength) return false;
            if (entry.IsJxl || entry.IsDifference)
            {
                var packed = new byte[(int)entry.StoredLength];
                await file.ReadExactlyAsync(packed, _stopping.Token);
                if (throttle is not null) await throttle.ReadAsync(packed.Length, _stopping.Token);
                return Crc32C.Compute(packed) == entry.DataCrc;
            }

            if (entry.IsCompressed)
            {
                try
                {
                    var chunks = await ChunkedStream.OpenAsync(file, entry.Length, _stopping.Token);
                    for (var i = 0; i < chunks.Chunks; i++)
                    {
                        var size = await chunks.CheckFrameAsync(i, _stopping.Token);
                        if (throttle is not null) await throttle.ReadAsync(size, _stopping.Token);
                    }

                    return true;
                }
                catch (StorageException)
                {
                    return false;
                }
            }

            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = ArrayPool<byte>.Shared.Rent(CopyBufferSize);
            try
            {
                while (await file.ReadAsync(buffer.AsMemory(0, CopyBufferSize), _stopping.Token) is > 0 and var read)
                {
                    sha.AppendData(buffer, 0, read);
                    if (throttle is not null) await throttle.ReadAsync(read, _stopping.Token);
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }

            return BlobHash.Read(sha.GetHashAndReset()) == entry.Hash;
        }
    }

    private long _repaired;

    private void NoteLost(Guid project, FileEntry entry)
    {
        lock (_stateLock)
        {
            if (_state.Lost.Any(l => l.Project == project && l.Path == entry.Path && l.Sequence == entry.Sequence)) return;
            _onProblem?.Invoke($"'{entry.Path}' in project {project} is damaged, and there is no good copy.", null);
            var lost = _state.Lost.Where(IsStillLost).Append(new LostFile(project, entry.Path, entry.Sequence)).TakeLast(MaxLost);
            SaveState(_state with { Lost = [.. lost] });
        }
    }

    // Until it is replaced or deleted.
    private bool IsStillLost(LostFile file) => _projects.GetValueOrDefault(file.Project)?.Find(file.Path, file.Sequence) is not null;

    public StorageHealth Health()
    {
        DriveState state;
        lock (_stateLock) state = _state;
        var check = state.Check;
        return new StorageHealth(
            _options.Copies, CountMissingCopies(), check.Started, check.Finished, check.Started is not null && (check.Finished is null || check.Finished < check.Started),
            check.Files, check.Repaired, [.. state.Lost.Where(IsStillLost).Select(l => new DamagedFile(l.Project, l.Path))], state.Balancing, Interlocked.Read(ref _balanced), _newlyDamaged);
    }

    private int _newlyDamaged;

    /// <summary>Begins a new check of all files; it runs in the background.</summary>
    public void RequestCheck()
    {
        lock (_stateLock) SaveState(_state with { Check = new CheckProgress(DateTimeOffset.UtcNow, _state.Check.Finished) });
        _checkRequested.Release();
    }

    private readonly SemaphoreSlim _checkRequested = new(0);

    private async Task CheckLoopAsync()
    {
        try
        {
            var started = true;
            while (true)
            {
                CheckProgress check;
                lock (_stateLock) check = _state.Check;
                var running = check.Started is not null && (check.Finished is null || check.Finished < check.Started);
                var due = _options.CheckInterval > TimeSpan.Zero && (check.Started is null || DateTimeOffset.UtcNow - check.Started > _options.CheckInterval);
                try
                {
                    if (running || due) await CheckAsync();
                    else if (started) await CheckHeadersAsync();
                    started = false;
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    _onProblem?.Invoke("Checking the files failed. It is tried again.", e);
                }

                await _checkRequested.WaitAsync(_options.MaintenanceInterval, _stopping.Token);
            }
        }
        catch (OperationCanceledException)
        {
            // Shutting down. The next start goes on from here.
        }
    }

    /// <summary>Reads all copies of all files and replaces damaged ones. Goes on where an earlier check was interrupted.</summary>
    public async Task CheckAsync()
    {
        await _checking.WaitAsync(_stopping.Token);
        try
        {
            CheckProgress check;
            lock (_stateLock)
            {
                check = _state.Check;
                if (check.Started is null || check.Finished >= check.Started) check = new CheckProgress(DateTimeOffset.UtcNow, check.Finished);
            }

            var started = check.Started;
            var throttle = new Throttle(_options.CheckBytesPerSecond);
            var before = Interlocked.Read(ref _repaired) - check.Repaired;

            // The headers first: otherwise a file with a sound content would count as damaged.
            await CheckHeadersAsync(throttle);

            foreach (var project in _projects.Keys.Order().ToList())
            {
                if (check.Project is { } reached && project.CompareTo(reached) < 0) continue;
                var cursor = check.Project == project ? check.Path : null;
                IReadOnlyList<string> paths;
                do
                {
                    paths = _projects.GetValueOrDefault(project)?.NextPaths(cursor, 200) ?? [];
                    foreach (var path in paths)
                    {
                        foreach (var version in _projects[project].Versions(path))
                        {
                            await RestoreAsync(project, path, version.Sequence, verify: true, throttle);
                            check = check with { Files = check.Files + (version.IsDeletion ? 0 : 1) };
                        }

                        check = check with { Project = project, Path = path, Repaired = Interlocked.Read(ref _repaired) - before };
                        if (!SaveCheck(ref check, started, false)) return;
                        cursor = path;
                    }
                }
                while (paths.Count > 0);
            }

            check = check with { Finished = DateTimeOffset.UtcNow, Project = null, Path = null };
            SaveCheck(ref check, started, true);
        }
        finally
        {
            _checking.Release();
        }
    }

    /// <summary>Looks for damaged headers in finished segments, which a start with indexes doesn't read, and repairs them.</summary>
    public Task CheckHeadersAsync() => CheckHeadersAsync(new Throttle(_options.CheckBytesPerSecond));

    private async Task CheckHeadersAsync(Throttle throttle)
    {
        foreach (var segment in _drives.Where(d => d.Healthy).SelectMany(d => d.Segments).ToList())
        {
            if (!segment.Indexed) continue;
            RepairHeaders(segment);
            await throttle.ReadAsync(segment.Size, _stopping.Token);
        }
    }

    private void RepairHeaders(Segment segment)
    {
        try
        {
            if (Drive.RepairHeaders(segment) is > 0 and var count) _onProblem?.Invoke($"'{segment.Path}' was damaged in {count} places. They are repaired from its index.", null);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _onProblem?.Invoke($"'{segment.Path}' can't be checked.", e);
        }
    }

    // Kept in memory each time, but written at most every 30 seconds. False if a new check was asked for meanwhile.
    private bool SaveCheck(ref CheckProgress check, DateTimeOffset? started, bool now)
    {
        lock (_stateLock)
        {
            if (_state.Check.Started is { } current && current > started) return false;
            var state = _state with { Check = check };
            if (now || Environment.TickCount64 - _lastCheckSave > 30_000)
            {
                _lastCheckSave = Environment.TickCount64;
                SaveState(state);
            }
            else
            {
                _state = state;
            }

            return true;
        }
    }
}
