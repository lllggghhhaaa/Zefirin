namespace Zefirin.Storage;

/// <summary>
/// Moves files between drives, to empty one or to fill all evenly. The copy on the new drive is complete before the
/// old one is given up, so a crash leaves one copy too many at worst.
/// </summary>
public sealed partial class StorageEngine
{
    private readonly SemaphoreSlim _moving = new(1, 1);
    private readonly SemaphoreSlim _moveRequested = new(0);
    private long _balanced;

    /// <summary>Starts or stops emptying a drive. It gets no new files meanwhile. False if there is no such drive.</summary>
    /// <exception cref="InvalidOperationException">The other drives can't take over.</exception>
    public bool SetEmptying(Guid id, bool emptying)
    {
        if (_drives.FirstOrDefault(d => d.Id == id) is not { } drive) return false;
        lock (_stateLock)
        {
            if (emptying && !drive.Emptying)
            {
                var others = _drives.Where(d => d != drive && d.Healthy && !d.Emptying).ToList();
                if (others.Count < _options.Copies)
                    throw new InvalidOperationException($"{_options.Copies} {(_options.Copies == 1 ? "other working drive is" : "other working drives are")} needed to take over the files. Add a drive first.");
                if (others.Sum(d => d.Available) < drive.UsedBytes)
                    throw new InvalidOperationException("The other drives don't have enough free space. Add a drive first.");
            }

            drive.Emptying = emptying;
            drive.Emptied = false;
            drive.EmptyingProblem = null;
            SaveState(_state with { Drives = [.. _state.Drives.Select(d => d.Id == id ? d with { Emptying = emptying, Emptied = false } : d)] });
        }

        _moveRequested.Release();
        return true;
    }

    /// <summary>Starts or stops moving files so that all drives are filled to the same share.</summary>
    public void SetBalancing(bool balancing)
    {
        lock (_stateLock)
        {
            if (balancing && !_state.Balancing) Interlocked.Exchange(ref _balanced, 0);
            SaveState(_state with { Balancing = balancing });
        }

        _moveRequested.Release();
    }

    private bool Balancing
    {
        get
        {
            lock (_stateLock) return _state.Balancing;
        }
    }

    private async Task MoveLoopAsync()
    {
        try
        {
            while (true)
            {
                try
                {
                    await MoveFilesAsync();
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    _onProblem?.Invoke("Moving files between drives failed. It is tried again.", e);
                }

                await _moveRequested.WaitAsync(_options.MaintenanceInterval, _stopping.Token);
            }
        }
        catch (OperationCanceledException)
        {
            // Shutting down. The next start goes on.
        }
    }

    /// <summary>Does the moving that was asked for. Runs by itself.</summary>
    public async Task MoveFilesAsync()
    {
        await _moving.WaitAsync(_stopping.Token);
        try
        {
            foreach (var drive in _drives.Where(d => d is { Emptying: true, Emptied: false })) await EmptyAsync(drive);
            if (Balancing) await BalanceAsync();
        }
        finally
        {
            _moving.Release();
        }
    }

    private ParallelOptions Movers => new() { MaxDegreeOfParallelism = 16, CancellationToken = _stopping.Token };

    // A failed drive can't note that a file has left it. There it is enough that the file is elsewhere.
    private bool DependsOn(FileEntry entry, Drive drive) =>
        entry.Locations.Any(l => l.Drive == drive) && (drive.Healthy || entry.Locations.Count(l => l.Drive != drive && l.Drive.Healthy) < _options.Copies);

    private async Task EmptyAsync(Drive drive)
    {
        var throttle = new Throttle(_options.MoveBytesPerSecond);
        long failed = 0, noRoom = 0;
        foreach (var (project, index) in _projects)
        {
            await Parallel.ForEachAsync(index.Everything().Where(e => DependsOn(e, drive)), Movers, async (entry, _) =>
            {
                if (!drive.Emptying) return;
                var result = await MoveAsync(index, project, entry, drive, null, throttle);
                if (result == Moved.NoRoom) Interlocked.Increment(ref noRoom);
                if (result == Moved.Failed) Interlocked.Increment(ref failed);
            });
        }

        lock (_stateLock)
        {
            if (!drive.Emptying) return;
            drive.EmptyingProblem = noRoom > 0 ? "The other drives have no room for the rest. Add a drive or delete files."
                : failed > 0 ? $"{failed} files could not be moved. If they are damaged, upload them again or delete them." : null;

            // Set first and then looked at: a write that ends at the same moment sees the mark, or is seen here.
            drive.Emptied = true;
            Interlocked.MemoryBarrier();
            drive.Emptied = !IsInUse(drive);
            if (drive.Emptied) SaveState(_state with { Drives = [.. _state.Drives.Select(d => d.Id == drive.Id ? d with { Emptied = true } : d)] });
        }
    }

    private bool IsInUse(Drive drive) =>
        _uploads.Values.Any(u => u.Drive == drive)
        || (drive.Healthy ? drive.Files > 0 : _projects.Values.Any(p => p.Everything().Any(e => DependsOn(e, drive))));

    /// <summary>Call before confirming something new that is on this drive: it must not be taken out now.</summary>
    private void NoteInUse(Drive drive)
    {
        Interlocked.MemoryBarrier();
        if (!drive.Emptied) return;
        lock (_stateLock)
        {
            if (!drive.Emptied || !IsInUse(drive)) return;
            drive.Emptied = false;
            SaveState(_state with { Drives = [.. _state.Drives.Select(d => d.Id == drive.Id ? d with { Emptied = false } : d)] });
        }
    }

    private async Task BalanceAsync()
    {
        // How much each drive should gain; negative if it has too much. Garbage counts as free, as it goes away.
        var drives = _drives.Where(d => d is { Healthy: true, Emptying: false }).ToList();
        var room = drives.ToDictionary(d => d, _ => 0L);
        double used = drives.Sum(d => d.UsedBytes), capacity = drives.Sum(d => d.Capacity);
        if (capacity > 0)
            foreach (var drive in drives) room[drive] = (long)(used * (drive.Capacity / capacity)) - drive.UsedBytes;

        var throttle = new Throttle(_options.MoveBytesPerSecond);
        var complete = true;
        foreach (var (project, index) in _projects)
        {
            await Parallel.ForEachAsync(index.Everything(), Movers, async (entry, _) =>
            {
                if (!Balancing)
                {
                    complete = false;
                    return;
                }

                var size = entry.RecordSize + (entry.IsExternal ? entry.StoredLength : 0);
                Drive? from = null, to = null;
                lock (room)
                {
                    foreach (var location in entry.Locations)
                        if (room.TryGetValue(location.Drive, out var over) && (from is null || over < room[from])) from = location.Drive;
                    if (from is null) return;

                    // One copy too many, from a move that was interrupted.
                    var extra = entry.Locations.Count(l => l.Drive.Healthy) > _options.Copies;
                    if (!extra)
                    {
                        // Never past the goal, so nothing goes back and forth.
                        if (-room[from] < size) return;
                        foreach (var (drive, free) in room)
                            if (free >= size && drive.Available >= size && (to is null || free > room[to]) && entry.Locations.All(l => l.Drive != drive)) to = drive;
                        if (to is null) return;
                        room[to] -= size;
                    }

                    room[from] += size;
                }

                if (await MoveAsync(index, project, entry, from, to, throttle) == Moved.Yes)
                {
                    Interlocked.Increment(ref _balanced);
                    return;
                }

                lock (room)
                {
                    room[from] -= size;
                    if (to is not null) room[to] += size;
                }
            });
        }

        if (!complete) return;
        lock (_stateLock) SaveState(_state with { Balancing = false });
    }

    private enum Moved
    {
        Yes,
        NoRoom,
        Failed,
    }

    /// <summary>Takes a file off a drive; before that, it is copied to another if it would have too few copies.</summary>
    /// <param name="to">Null for any drive with room.</param>
    private async Task<Moved> MoveAsync(ProjectIndex index, Guid project, FileEntry entry, Drive from, Drive? to, Throttle throttle)
    {
        for (var attempt = 0; attempt < 5; attempt++)
        {
            if (index.Dropped || index.Find(entry.Path, entry.Sequence) is not { } current || !DependsOn(current, from)) return Moved.Yes;
            var others = current.Locations.Where(l => l.Drive != from && l.Drive.Healthy).ToList();
            if (others.Count >= _options.Copies)
            {
                // They may be older than this move, so don't rely on them unseen.
                var good = 0;
                foreach (var other in others)
                    if (await IsIntactAsync(project, current, other, null) == true) good++;
                if (good < _options.Copies)
                {
                    await RestoreAsync(project, entry.Path, entry.Sequence, verify: true, null);
                    continue;
                }

                if (await LeaveAsync(index, project, current, from)) return Moved.Yes;
                continue;
            }

            if ((to ?? PickDrive(current.StoredLength, [.. current.Locations.Select(l => l.Drive)])) is not { } target) return Moved.NoRoom;
            await throttle.ReadAsync(current.RecordSize + (current.IsExternal ? current.StoredLength : 0), _stopping.Token);

            // From the drive itself, or from another copy if that one is damaged.
            var copied = false;
            foreach (var source in current.Locations.OrderByDescending(l => l.Drive == from))
                if (copied = await CopyAsync(index, project, current, source, target, null)) break;
            if (copied) continue;

            await RestoreAsync(project, entry.Path, entry.Sequence, verify: true, null); // Reports it if it is lost.
            return Moved.Failed;
        }

        return Moved.Failed;
    }

    /// <summary>Notes on a drive that it no longer has a file, then deletes it there.</summary>
    private async Task<bool> LeaveAsync(ProjectIndex index, Guid project, FileEntry entry, Drive drive)
    {
        var pathLock = PathLock(project, entry.Path);
        await pathLock.WaitAsync();
        try
        {
            if (index.Dropped || index.Find(entry.Path, entry.Sequence) is not { } current || current.Locations.All(l => l.Drive != drive)) return true;
            if (current.Locations.Count(l => l.Drive != drive && l.Drive.Healthy) < _options.Copies) return false;
            if (current.Generation == ushort.MaxValue) return false; // After 65,535 moves it stays.

            var record = new LogRecord
            {
                Kind = RecordKind.Leave,
                Sequence = Interlocked.Increment(ref _sequence),
                Project = project,
                Time = DateTimeOffset.UtcNow,
                Path = entry.Path,
                Length = (long)entry.Sequence,
                Generation = current.Generation,
            };
            var bytes = record.Encode(default);
            await drive.AppendAsync(bytes, position =>
            {
                position.Segment.AddDeletion(bytes.Length, record.Sequence);
                index.Leave(entry.Path, entry.Sequence, drive);
            });
            if (current.IsExternal) drive.DeleteExternal(project, current.ExternalId);
            return true;
        }
        catch (StorageException e)
        {
            _onProblem?.Invoke($"'{entry.Path}' in project {project} could not be taken off drive '{drive.Root}'.", e);
            return false;
        }
        finally
        {
            pathLock.Release();
        }
    }
}
