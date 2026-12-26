namespace Zefirin.Storage;

/// <summary>Background work: compaction and removing expired uploads.</summary>
public sealed partial class StorageEngine
{
    private const int CompactionBatchBytes = 1024 * 1024;
    private const double CompactAtWhenFull = 0.4;

    private readonly Action<string, Exception?>? _onProblem;
    private readonly CancellationTokenSource _stopping = new();
    private readonly SemaphoreSlim _maintaining = new(1, 1);
    private Task _maintenance = Task.CompletedTask;

    private void StartMaintenance()
    {
        if (_options.MaintenanceInterval > TimeSpan.Zero)
            _maintenance = Task.WhenAll(Task.Run(RemoveStrays), Task.Run(() => LoopAsync(MaintainAsync)), Task.Run(() => LoopAsync(RestoreCopiesAsync)), Task.Run(CheckLoopAsync), Task.Run(MoveLoopAsync),
                _options.SaveSpaceInterval > TimeSpan.Zero ? Task.Run(SaveSpaceLoopAsync) : Task.CompletedTask);
    }

    private HashSet<(Drive, Guid)>? _usedFiles; // Only until strays are removed.

    /// <summary>Deletes large files that a crash left without a record. Runs by itself, once after the start.</summary>
    public void RemoveStrays()
    {
        if (Interlocked.Exchange(ref _usedFiles, null) is not { } used) return;
        foreach (var drive in _drives)
        {
            try
            {
                drive.RemoveStrays(id => used.Contains((drive, id)), _stopping.Token);
            }
            catch (OperationCanceledException)
            {
                return; // The next start does it.
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                _onProblem?.Invoke($"Looking for unused files on drive '{drive.Root}' failed. The next start tries again.", e);
            }
        }
    }

    private async Task StopMaintenanceAsync()
    {
        await _stopping.CancelAsync();
        await _maintenance;
        foreach (var running in new[] { _maintaining, _copying, _checking, _moving, _deduplicating, _training, _packing, _differing })
        {
            await running.WaitAsync(); // A run that was started by hand.
            running.Release();
        }
    }

    // Both look at every file, so not often.
    private async Task SaveSpaceLoopAsync()
    {
        try
        {
            var first = TimeSpan.FromMinutes(5);
            for (var wait = first < _options.SaveSpaceInterval ? first : _options.SaveSpaceInterval; ; wait = _options.SaveSpaceInterval)
            {
                await Task.Delay(wait, _stopping.Token);
                await TryAsync(TrainAsync);
                await TryAsync(RecompressAsync);
                await TryAsync(StoreDifferencesAsync);
                if (_options.Deduplicate) await TryAsync(DeduplicateAsync);
                if (Jpegs is not null) await TryAsync(PackJpegsAsync);
            }
        }
        catch (OperationCanceledException)
        {
            // Shutting down.
        }

        // One that fails doesn't keep the others from running.
        async Task TryAsync(Func<Task> work)
        {
            try
            {
                await work();
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                _onProblem?.Invoke("Looking for a way to save space failed. It is tried again.", e);
            }
        }
    }

    private async Task LoopAsync(Func<Task> work)
    {
        using var timer = new PeriodicTimer(_options.MaintenanceInterval);
        try
        {
            while (await timer.WaitForNextTickAsync(_stopping.Token))
            {
                try
                {
                    await work();
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    _onProblem?.Invoke("Maintenance failed. It is tried again.", e);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Shutting down.
        }
    }

    /// <summary>Does the work that is due. Runs by itself every MaintenanceInterval.</summary>
    public async Task MaintainAsync()
    {
        await _maintaining.WaitAsync(_stopping.Token);
        try
        {
            _stopping.Token.ThrowIfCancellationRequested();
            foreach (var index in _projects.Values) index.ForgetSearches(TimeSpan.FromHours(1));
            foreach (var upload in _uploads.Values)
                if (DateTimeOffset.UtcNow - upload.Info.Created > _options.UploadLifetime) await RemoveUploadAsync(upload);

            try
            {
                await ExpireVersionsAsync();
            }
            catch (StorageException e)
            {
                _onProblem?.Invoke("Removing old versions failed. It is tried again.", e);
            }

            // Only one segment at a time in the whole engine: the rule for dropping deletions depends on it.
            foreach (var drive in _drives)
            {
                drive.DeleteRemaining();
                try
                {
                    await CompactAsync(drive);
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    _onProblem?.Invoke($"Compacting drive '{drive.Root}' failed.", e);
                }

                try
                {
                    drive.WriteIndexes(_stopping.Token);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    _onProblem?.Invoke($"The index of a segment on drive '{drive.Root}' could not be written. Without it, the next start takes longer.", e);
                }
            }
        }
        finally
        {
            _maintaining.Release();
        }
    }

    private async Task CompactAsync(Drive drive)
    {
        // The newest segment is never compacted, so with few writes deleted data would stay in it.
        if (drive.Healthy && IsOld(drive.Active)) await drive.StartNewSegmentAsync();

        // Each pass removes a segment, or what is dead in it, and creates no new garbage, so this ends.
        while (drive.Healthy && NextDue(drive) is { } segment)
        {
            Drive.FinishErasure(segment);
            if (IsBetterErased(segment, CompactAt(drive)))
            {
                if (!EraseDead(drive, segment)) return;
                continue;
            }

            if (drive.FreeBytes < segment.LiveBytes + 16 * 1024 * 1024) return;
            if (!await CompactAsync(drive, segment)) return;
        }
    }

    private long _compacted, _copiedBytes, _freedBytes, _erasedBytes;

    public MaintenanceStats Maintenance => new(Interlocked.Read(ref _compacted), Interlocked.Read(ref _copiedBytes), Interlocked.Read(ref _freedBytes), Interlocked.Read(ref _erasedBytes));

    private bool IsOld(Segment segment) => DateTimeOffset.UtcNow - segment.DeadSince > _options.MaxDeletedAge;

    /// <summary>The segment that is compacted with the least work, of those where it is worthwhile.</summary>
    private Segment? NextDue(Drive drive)
    {
        var (oldestDead, compactAt) = (new OldestDead(this), CompactAt(drive));
        Segment? next = null;
        long least = 0;
        foreach (var segment in drive.Segments)
        {
            if (!IsDue(drive, segment, oldestDead.Except(segment), compactAt)) continue;
            var live = segment.LiveBytes;
            if (next is null || live < least) (next, least) = (segment, live);
        }

        return next;
    }

    private bool IsDue(Drive drive, Segment segment, ulong oldestDeadElsewhere, double compactAt)
    {
        // Pending is looked at after the check for the newest segment: a sealed one gets no more records.
        if (segment.Damaged || segment == drive.Active || segment.Number > drive.Active.Number || segment.HasPending) return false;

        var garbage = segment.Garbage(oldestDeadElsewhere);
        return segment.Size == 0 || (garbage > 0 && (garbage >= segment.Size * compactAt || IsOld(segment)));
    }

    /// <summary>
    /// Whether to overwrite only what is dead: it has been for long, but is too little to compact the segment for the
    /// space. Small segments are compacted anyway, or there would be more and more of them.
    /// </summary>
    private bool IsBetterErased(Segment segment, double compactAt)
    {
        var dead = segment.Size - segment.LiveBytes;
        return dead < segment.Size * compactAt && dead - segment.ErasedBytes < segment.LiveBytes && !segment.HasGap && segment.Size >= _options.SegmentSize / 4;
    }

    private double CompactAt(Drive drive)
    {
        var (free, total) = drive.Space;
        return CompactAt(_options.CompactAt, total > 0 ? (double)(free - _options.MinFreeBytes) / total : 0);
    }

    /// <summary>As set while more than a fifth of the drive is free, then less and less.</summary>
    internal static double CompactAt(double wanted, double freeShare) =>
        wanted <= CompactAtWhenFull ? wanted : CompactAtWhenFull + (wanted - CompactAtWhenFull) * Math.Clamp((freeShare - 0.05) / 0.15, 0, 1);

    /// <summary>
    /// A deletion is needed as long as a record it hides is still on some drive, or the file would come back at
    /// the next start. A drive that failed or is missing may hold records that are not known about, so then all are kept.
    /// </summary>
    private readonly struct OldestDead
    {
        private readonly ulong _first, _second = ulong.MaxValue;
        private readonly Segment? _firstIn;

        /// <summary>Looks at all segments once.</summary>
        public OldestDead(StorageEngine engine)
        {
            if (engine._missing.Count > 0 || engine._drives.Any(d => !d.Healthy))
            {
                (_first, _second) = (0, 0);
                return;
            }

            _first = ulong.MaxValue;
            foreach (var drive in engine._drives)
            foreach (var segment in drive.Segments)
            {
                var dead = segment.OldestDead;
                if (dead < _first) (_first, _second, _firstIn) = (dead, _first, segment);
                else if (dead < _second) _second = dead;
            }
        }

        public ulong Except(Segment segment) => segment == _firstIn ? _second : _first;
    }

    /// <summary>The index of the record's project if it has a file or a deletion stored in just this record.</summary>
    private ProjectIndex? IndexWith(in LogRecord record, Location place) =>
        _projects.GetValueOrDefault(record.Project) is { } index && index.Find(record.Path, record.Sequence) is { } entry && entry.Locations.Contains(place) ? index : null;

    // As a deletion that is no longer in the index.
    private static bool IsNeeded(in LogRecord record, ulong oldestDead) =>
        record.Kind is RecordKind.Delete or RecordKind.PurgeVersion or RecordKind.PurgeUpTo or RecordKind.Leave && record.Sequence > oldestDead;

    /// <summary>Overwrites what is no longer needed, by the same rules as compaction. False if that is not possible.</summary>
    private bool EraseDead(Drive drive, Segment segment)
    {
        RepairHeaders(segment);
        var dead = segment.TakeDead(); // Before looking, so that what dies meanwhile is not forgotten.
        var done = false;
        try
        {
            var oldestDead = new OldestDead(this).Except(segment);
            var places = new List<Erasure.Place>();
            long end = 0, empty = 0, erased = 0, deletions = 0;
            foreach (var (record, offset, size) in Drive.Records(new Drive.Window(segment.Handle), segment.Size, checkData: false))
            {
                _stopping.Token.ThrowIfCancellationRequested();
                end = offset + size;
                if (record.Kind == RecordKind.Empty) empty += size;
                if (record.Kind is RecordKind.Empty or RecordKind.DropProject || IsNeeded(record, oldestDead) || IndexWith(record, LocationOf(record, new RecordPosition(segment, offset), size)) is not null) continue;
                places.Add(new Erasure.Place(offset, (int)size, record.Sequence));
                erased += size;
                if (record.Kind is not (RecordKind.PutInline or RecordKind.PutExternal)) deletions += size;
            }

            if (end < segment.Size)
            {
                if (_options.Copies == 1) return Damaged(segment, end);
                segment.HasGap = true; // Then it is compacted instead, which gets the missing files from the other drives.
                return true;
            }

            if (places.Count > 0 && !drive.Erase(segment, places)) return false;
            segment.AddErased(empty + erased - segment.ErasedBytes, deletions);
            Interlocked.Add(ref _erasedBytes, erased);
            return done = true;
        }
        finally
        {
            if (!done && dead.Since is { } since) segment.MarkDead(dead.Oldest, since);
        }
    }

    /// <summary>Copies what is still needed to the newest segment, then deletes this one. False if it is damaged.</summary>
    private async Task<bool> CompactAsync(Drive drive, Segment segment)
    {
        RepairHeaders(segment);
        var oldestDead = new OldestDead(this).Except(segment);
        var window = new Drive.Window(segment.Handle);
        var copies = new List<Task>();
        long copying = 0, copied = 0, end = 0;
        Action<long>? onGap = _options.Copies > 1 ? _ => segment.HasGap = true : null;
        try
        {
            foreach (var (record, offset, size) in Drive.Records(window, segment.Size, checkData: false, onGap))
            {
                end = offset + size;
                Action<RecordPosition>? apply = null;
                if (record.Kind == RecordKind.DropProject)
                {
                    apply = position => position.Segment.AddLive(size);
                }
                else if (LocationOf(record, new RecordPosition(segment, offset), size) is var old && IndexWith(record, old) is { } index)
                {
                    apply = position =>
                    {
                        // Replaced or deleted during the copy: then the copy is garbage already.
                        if (index.TryRelocate(record.Path, record.Sequence, old, LocationOf(record, position, size))) return;
                        if (record.Kind == RecordKind.Delete) position.Segment.AddDeletion(size, record.Sequence);
                        else position.Segment.MarkDead(record.Sequence, DateTimeOffset.UtcNow);
                    };
                }
                else if (IsNeeded(record, oldestDead))
                {
                    apply = position => position.Segment.AddDeletion(size, record.Sequence);
                }

                if (apply is null) continue;

                var bytes = window.Read(offset, (int)size).ToArray();
                if (!Drive.IsDataIntact(record, bytes))
                {
                    if (await ReplaceAsync(record.Project, record.Path, record.Sequence)) continue;
                    return Damaged(segment, offset);
                }

                copies.Add(drive.AppendAsync(bytes, apply));
                copied += size;
                if ((copying += size) < CompactionBatchBytes) continue;

                await Task.WhenAll(copies);
                copies.Clear();
                copying = 0;
                _stopping.Token.ThrowIfCancellationRequested();
            }
        }
        finally
        {
            await Task.WhenAll(copies);
        }

        if (onGap is null && end < segment.Size) return Damaged(segment, end);
        if (segment.HasGap && _options.Copies > 1)
        {
            // What the index still finds in here is what the unreadable part held.
            foreach (var (project, index) in _projects)
            {
                foreach (var file in index.Everything())
                    if (file.Locations.Any(l => l.Segment == segment) && !await ReplaceAsync(project, file.Path, file.Sequence)) return Damaged(segment, 0);
            }
        }

        await drive.RemoveSegmentAsync(segment);
        Interlocked.Increment(ref _compacted);
        Interlocked.Add(ref _copiedBytes, copied);
        Interlocked.Add(ref _freedBytes, segment.Size - copied);
        return true;

        async Task<bool> ReplaceAsync(Guid project, string path, ulong sequence)
        {
            if (_options.Copies == 1) return false;
            await RestoreAsync(project, path, sequence, verify: true, null);
            return _projects.GetValueOrDefault(project)?.Find(path, sequence)?.Locations.Any(l => l.Segment == segment) != true;
        }
    }

    private bool Damaged(Segment segment, long offset)
    {
        segment.Damaged = true;
        _onProblem?.Invoke($"'{segment.Path}' is damaged at offset {offset}. It is kept as it is.", null);
        return false;
    }
}
