using System.Buffers;
using System.Diagnostics;
using System.Collections.Concurrent;
using System.IO.Compression;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace Zefirin.Storage;

/// <summary>
/// Stores files by project and path. Small files are packed into segments, large ones get their own file.
/// A write returns only once it is safely on a drive.
/// </summary>
public sealed partial class StorageEngine : IAsyncDisposable
{
    private const int CopyBufferSize = 256 * 1024;

    // Fewer and larger writes are faster. But there may be many slow uploads at once, so only fast ones get a large buffer.
    private const int SmallUploadBuffer = 128 * 1024;
    private const int LargeUploadBuffer = 512 * 1024;
    private const double FastBytesPerSecond = 5 * 1024 * 1024;

    private readonly StorageOptions _options;
    private readonly Drive[] _drives;
    private readonly ConcurrentDictionary<Guid, ProjectIndex> _projects = new();

    // Writes to the same path run one after another, so preconditions and log order agree.
    private readonly SemaphoreSlim[] _pathLocks = [.. Enumerable.Range(0, 1024).Select(_ => new SemaphoreSlim(1, 1))];
    private ulong _sequence;

    private StorageEngine(StorageOptions options, Drive[] drives, Action<string, Exception?>? onProblem) =>
        (_options, _drives, _onProblem) = (options, drives, onProblem);

    /// <summary>IDs of the drives, also of missing ones; the server remembers them to notice a missing one.</summary>
    public IReadOnlyList<Guid> DriveIds => [.. _drives.Select(d => d.Id), .. _missing.Select(d => d.Id)];

    /// <summary>Folders of the drives that are there.</summary>
    public IReadOnlyList<string> DrivePaths => [.. _drives.Select(d => d.Root)];

    public IReadOnlyCollection<Guid> Projects => [.. _projects.Where(p => !p.Value.Dropped).Select(p => p.Key)];

    /* ---- Opening ---- */

    /// <summary>Opens the drives and rebuilds the index from their logs.</summary>
    /// <param name="options">Where and how to store.</param>
    /// <param name="requiredDrives">Drives that belong to the storage. One may be missing only if all its files have copies elsewhere.</param>
    /// <param name="onProblem">Told about problems in the background, for the log.</param>
    public static async Task<StorageEngine> OpenAsync(StorageOptions options, IReadOnlyCollection<Guid>? requiredDrives = null, Action<string, Exception?>? onProblem = null)
    {
        if (options.Drives.Count == 0) throw new ArgumentException("At least one drive is needed.", nameof(options));
        if (options.Drives.Count > 64) throw new ArgumentException("At most 64 drives are supported.", nameof(options));
        if (options.CompressionLevel is < 0 or > 19) throw new ArgumentException("CompressionLevel must be between 0 and 19.", nameof(options));

        var (drives, missing, state) = OpenDrives(options, requiredDrives ?? []);
        try
        {
            var engine = new StorageEngine(options, [.. drives], onProblem) { _missing = missing, _state = state };
            foreach (var drive in missing.Where(d => !d.Replaced))
                onProblem?.Invoke($"Drive {drive.Id} ({drive.Path}) is missing. Its files are read from their other copies.", null);
            var forgotten = engine.Recover();
            engine.LoadDictionaries();
            engine.SaveState(state);
            foreach (var drive in drives) drive.UseNewestFormat(); // Now that all of them could be read.
            foreach (var drive in drives) drive.Start();
            foreach (var (drive, record) in forgotten)
            {
                var bytes = record.Encode(default);
                await drive.AppendAsync(bytes, position => position.Segment.AddDeletion(bytes.Length, record.Sequence));
            }

            engine.StartMaintenance();
            return engine;
        }
        catch
        {
            foreach (var drive in drives) await drive.DisposeAsync();
            throw;
        }
    }

    /// <summary>What is known about a path so far.</summary>
    private struct Found
    {
        public FileEntry[]? Entries; // Those that still count, in no order. Nearly always one.
        public ulong Floor; // What is older than this is gone,
        public DateTimeOffset FloorTime; // since then.
        public Dictionary<ulong, DateTimeOffset>? Purged; // Single versions that are gone.
        public ulong OlderOn; // One bit per drive that has a version that is gone.
        public Moves? Moves; // Only if a version was ever moved.
    }

    /// <summary>Generations of versions that were moved, each with the drive's number.</summary>
    private sealed class Moves
    {
        public Dictionary<(ulong Sequence, int Drive), ushort> Placed { get; } = [];

        public Dictionary<(ulong Sequence, int Drive), ushort> Left { get; } = [];

        /// <summary>For the next record of a version: one that no Leave concerns.</summary>
        public ushort Next(ulong sequence, ushort generation) => (ushort)Math.Max(generation, Math.Max(
            Placed.Where(p => p.Key.Sequence == sequence).Select(p => (int)p.Value).DefaultIfEmpty().Max(),
            Left.Where(p => p.Key.Sequence == sequence).Select(p => p.Value + 1).DefaultIfEmpty().Max()));
    }

    /// <summary>Returns deletions that a drive with an older version of the file has missed.</summary>
    private List<(Drive Drive, LogRecord Record)> Recover()
    {
        // The highest sequence number wins, whichever drive and order the records come in.
        var latest = new Dictionary<(Guid Project, string Path), Found>();
        var dropped = new Dictionary<Guid, (ulong Sequence, DateTimeOffset Time)>();
        var replaced = new List<(Drive Drive, Guid Project, Guid Id)>();
        var lostRecords = false;

        for (var number = 0; number < _drives.Length; number++)
        {
            var (drive, place) = (_drives[number], number);
            drive.Recover((record, position, size) =>
            {
                _sequence = Math.Max(_sequence, record.Sequence);
                if (record.Kind == RecordKind.Empty)
                {
                    position.Segment.AddErased(size);
                    return;
                }

                if (record.Kind == RecordKind.DropProject)
                {
                    // Kept forever, as it also stops the ID from being used again.
                    position.Segment.AddLive(size);
                    if (record.Sequence > dropped.GetValueOrDefault(record.Project).Sequence) dropped[record.Project] = (record.Sequence, record.Time);
                    return;
                }

                ref var found = ref CollectionsMarshal.GetValueRefOrAddDefault(latest, (record.Project, record.Path), out _);
                found.Entries ??= [];
                if (record.Kind is RecordKind.PurgeVersion or RecordKind.PurgeUpTo)
                {
                    position.Segment.AddDeletion(size, record.Sequence);
                    var version = (ulong)record.Length;
                    if (record.Kind == RecordKind.PurgeUpTo)
                    {
                        Raise(ref found, record.Project, version + 1, record.Time);
                    }
                    else
                    {
                        (found.Purged ??= [])[version] = record.Time;
                        Remove(ref found, record.Project, s => s == version, record.Time);
                    }

                    return;
                }

                if (record.Kind == RecordKind.Leave)
                {
                    position.Segment.AddDeletion(size, record.Sequence);
                    var version = (ulong)record.Length;
                    var moves = found.Moves ??= new Moves();
                    if (moves.Left.TryGetValue((version, place), out var earlier) && earlier >= record.Generation) return;
                    moves.Left[(version, place)] = record.Generation;

                    var at = Array.FindIndex(found.Entries, e => e.Sequence == version);
                    if (at < 0 || moves.Placed.GetValueOrDefault((version, place)) > record.Generation) return;
                    var moved = found.Entries[at];
                    if (moved.Locations.All(l => l.Drive != drive)) return;
                    Gone(ref found, record.Project, moved with { Locations = [.. moved.Locations.Where(l => l.Drive == drive)] }, record.Time);
                    Location[] rest = [.. moved.Locations.Where(l => l.Drive != drive)];
                    if (rest.Length > 0) found.Entries![at] = moved with { Locations = [.. rest] };
                    else found.Entries = [.. found.Entries!.Where((_, i) => i != at)];
                    return;
                }

                var entry = ToEntry(record, [LocationOf(record, position, size)], size);
                if (record.Sequence < found.Floor)
                {
                    Gone(ref found, record.Project, entry, found.FloorTime);
                    return;
                }

                if (found.Purged?.TryGetValue(record.Sequence, out var purged) == true)
                {
                    Gone(ref found, record.Project, entry, purged);
                    return;
                }

                var placed = found.Moves?.Placed.GetValueOrDefault((record.Sequence, place)) ?? 0;
                if (found.Moves is { } moved0 && ((moved0.Left.TryGetValue((record.Sequence, place), out var left) && left >= record.Generation) || placed > record.Generation))
                {
                    // It has moved to another drive.
                    Gone(ref found, record.Project, entry, record.Time);
                    Raise(ref found, record.Project, record.KeepFrom, record.Time);
                    return;
                }

                if (record.Generation > 0) (found.Moves ??= new Moves()).Placed[(record.Sequence, place)] = record.Generation;

                var known = Array.FindIndex(found.Entries, e => e.Sequence == entry.Sequence);
                if (known < 0)
                {
                    found.Entries = [.. found.Entries, entry];
                    Raise(ref found, record.Project, record.KeepFrom, record.Time);
                    return;
                }

                // What was there before it was stored in another way. The records may come in any order.
                var written = found.Entries[known];
                if (written.Rewrites != entry.Rewrites)
                {
                    Gone(ref found, record.Project, written.Rewrites > entry.Rewrites ? entry : written, record.Time);
                    if (entry.Rewrites > written.Rewrites) found.Entries![known] = entry;
                    return;
                }

                // The same on another drive is a copy. Twice on one drive is one that compaction made before a crash,
                // or one that took the place of a damaged one: the later one counts.
                Location[] locations = [.. written.Locations];
                var same = Array.FindIndex(locations, l => l.Drive == drive);
                if (same < 0)
                {
                    locations = [.. locations, entry.Locations[0]];
                }
                else
                {
                    if (entry.IsDeletion) locations[same].Segment.AddDeletion(size, record.Sequence);
                    else locations[same].Segment.MarkDead(record.Sequence, record.Time);
                    locations[same] = entry.Locations[0];
                }

                found.Entries[known] = written with { Locations = [.. locations] };
            }, (segment, offset, isNew) =>
            {
                segment.HasGap = true;
                if (!CanSkipDamage(drive))
                {
                    segment.Damaged = lostRecords = true; // It stays as it is, so that nothing more is lost.
                    if (isNew) _newlyDamaged++;
                }

                _onProblem?.Invoke($"'{segment.Path}' is damaged at offset {offset}. "
                    + (CanSkipDamage(drive) ? "What was there is copied from the other drives." : "Files stored there are lost, and files that were deleted or replaced there may be back in their older state. The segment is kept as it is."), null);
            }, (segment, offset) => _onProblem?.Invoke($"The last write before a crash was incomplete in '{segment.Path}' at offset {offset}. "
                + "It was not confirmed yet, unless the drive reports writes before they are safe. A copy of it is beside the segment.", null), CanSkipDamage(drive));
        }

        void Raise(ref Found found, Guid project, ulong floor, DateTimeOffset time)
        {
            if (floor <= found.Floor) return;
            (found.Floor, found.FloorTime) = (floor, time);
            Remove(ref found, project, s => s < floor, time);
        }

        void Remove(ref Found found, Guid project, Func<ulong, bool> matches, DateTimeOffset since)
        {
            if (!found.Entries!.Any(e => matches(e.Sequence))) return;
            foreach (var entry in found.Entries!) if (matches(entry.Sequence)) Gone(ref found, project, entry, since);
            found.Entries = [.. found.Entries!.Where(e => !matches(e.Sequence))];
        }

        void Gone(ref Found found, Guid project, FileEntry entry, DateTimeOffset since)
        {
            foreach (var location in entry.Locations)
            {
                if (entry.IsDeletion)
                {
                    location.Segment.AddDeletion(entry.RecordSize, entry.Sequence);
                    continue;
                }

                location.Segment.MarkDead(entry.Sequence, since);
                found.OlderOn |= 1UL << Array.IndexOf(_drives, location.Drive);
                if (entry.IsExternal) replaced.Add((location.Drive, project, entry.ExternalId));
            }
        }

        var incoming = FindIncoming();
        var forgotten = new List<(Drive, LogRecord)>();
        var used = new HashSet<(Drive, Guid)>(); // Large files that are still needed: a restored version shares its file with the old one.
        var expected = new Dictionary<Guid, int>();
        foreach (var (project, _) in latest.Keys) CollectionsMarshal.GetValueRefOrAddDefault(expected, project, out _)++;
        foreach (var ((project, path), value) in latest)
        {
            var found = value;
            if (dropped.TryGetValue(project, out var drop)) Remove(ref found, project, s => s < drop.Sequence, drop.Time);
            var entries = found.Entries!;
            if (entries.Length == 0) continue;
            if (entries.Length > 1) entries = [.. entries.OrderBy(e => e.Sequence)];

            // Restoring was interrupted before the old record was purged.
            foreach (var old in entries.Length > 1 ? entries.Where(e => entries.Any(n => n.RestoredFrom == e.Sequence)).ToArray() : [])
            {
                entries = [.. entries.Where(e => e != old)];
                Gone(ref found, project, old, old.Modified);
                foreach (var location in old.Locations) forgotten.Add((location.Drive, Purge(project, path, old.Sequence, false, ++_sequence)));
            }

            // If the drive with the deletion got lost, the file would come back from the other.
            if (_options.Copies > 1 && entries is [{ IsDeletion: true } deletion])
            {
                for (var number = 0; number < _drives.Length; number++)
                {
                    if ((found.OlderOn & (1UL << number)) != 0 && deletion.Locations.All(l => l.Drive != _drives[number]))
                        forgotten.Add((_drives[number], ToRecord(project, deletion)));
                }
            }

            var index = _projects.GetOrAdd(project, _ =>
            {
                var created = new ProjectIndex();
                created.BeginLoading(expected[project]);
                return created;
            });
            foreach (var stored in entries)
            {
                var entry = found.Moves is { } moves ? stored with { Generation = moves.Next(stored.Sequence, stored.Generation) } : stored;
                if (entry.IsExternal)
                {
                    foreach (var location in entry.Locations) used.Add((location.Drive, entry.ExternalId));
                    incoming.OnLive(project, entry);
                }

                index.Apply(entry, keepFrom: entries[0].Sequence); // Not changed in the entry: a copy must be the same record.
            }
        }

        Parallel.ForEach(_projects.Values, index => index.EndLoading());
        replaced.RemoveAll(r => used.Contains((r.Drive, r.Id)));

        // If records are lost, a large file that seems unused may belong to one of them.
        _usedFiles = lostRecords ? null : used;

        // Finish what a crash interrupted.
        foreach (var (drive, project, id) in replaced) drive.DeleteExternal(project, id);
        foreach (var project in dropped.Keys)
        {
            _projects[project] = new ProjectIndex { Dropped = true };
            foreach (var drive in _drives) drive.DeleteProjectFolder(project);
        }

        RecoverUploads(incoming);
        return forgotten;
    }

    // Losing a part of a log is fine only if the other drives have all of it.
    private bool CanSkipDamage(Drive drive) => _options.Copies > 1 && _state.Drives.Any(d => d.Id == drive.Id && !d.Exclusive);

    private static LogRecord Deletion(Guid project, string path, ulong sequence, ulong keepFrom) => new()
    {
        Kind = RecordKind.Delete,
        Sequence = sequence,
        Project = project,
        Time = DateTimeOffset.UtcNow,
        Path = path,
        KeepFrom = keepFrom,
    };

    private static Location LocationOf(in LogRecord record, RecordPosition position, long recordSize) =>
        new(position.Segment, position.Offset + recordSize - record.InlineLength);

    private static LocationList LocationsOf(in LogRecord record, RecordPosition[] positions, long recordSize)
    {
        var others = positions.Length > 1 ? new Location[positions.Length - 1] : null;
        for (var i = 1; i < positions.Length; i++) others![i - 1] = LocationOf(record, positions[i], recordSize);
        return new LocationList(LocationOf(record, positions[0], recordSize), others);
    }

    /// <summary>The record a file was stored with.</summary>
    private static LogRecord ToRecord(Guid project, FileEntry entry) => new()
    {
        Kind = entry.IsDeletion ? RecordKind.Delete : entry.IsExternal ? RecordKind.PutExternal : RecordKind.PutInline,
        Sequence = entry.Sequence,
        Project = project,
        Time = entry.Modified,
        Path = entry.Path,
        ContentType = entry.ContentType,
        Length = entry.Length,
        CompressedLength = entry.IsCompressed || entry.IsCold || entry.IsJxl || entry.IsDifference ? entry.StoredLength : 0,
        IsCold = entry.IsCold,
        IsJxl = entry.IsJxl,
        IsDifference = entry.IsDifference,
        DataCrc = entry.DataCrc,
        KeepFrom = entry.KeepFrom,
        RestoredFrom = entry.RestoredFrom,
        Rewrites = entry.Rewrites,
        Generation = entry.Generation,
        ExternalId = entry.ExternalId,
        Hash = entry.Hash,
        SentHash = entry.WasChanged ? entry.SentHash : default,
    };

    private static readonly ConcurrentDictionary<string, string> SharedTypes = new(StringComparer.Ordinal);

    /// <summary>The same object for the same content type, instead of one for every file.</summary>
    private static string Shared(string type) => type is null ? ""
        : SharedTypes.TryGetValue(type, out var known) ? known : SharedTypes.Count < 1000 ? SharedTypes.GetOrAdd(type, type) : type;

    private static FileEntry ToEntry(in LogRecord record, LocationList locations, long recordSize) => new()
    {
        Path = record.Path,
        ContentType = Shared(record.ContentType),
        Length = record.Length,
        StoredLength = record.StoredLength,
        IsCompressed = record.CompressedLength > 0 && !record.IsCold && !record.IsJxl && !record.IsDifference,
        IsCold = record.IsCold,
        IsJxl = record.IsJxl,
        IsDifference = record.IsDifference,
        IsDeletion = record.Kind == RecordKind.Delete,
        KeepFrom = record.KeepFrom == record.Sequence ? 0 : record.KeepFrom,
        RestoredFrom = record.RestoredFrom,
        Rewrites = record.Rewrites,
        Generation = record.Generation,
        Hash = record.Hash,
        SentHash = record.SentHash,
        Modified = record.Time,
        Sequence = record.Sequence,
        Locations = locations,
        ExternalId = record.ExternalId,
        DataCrc = record.DataCrc,
        RecordSize = recordSize,
    };

    /* ---- Reading ---- */

    /// <summary>
    /// Called after a file was stored, restored or deleted, with the file it replaces, if any. The path is still
    /// locked then, so it must be quick.
    /// </summary>
    public Action<Guid, FileEntry, FileEntry?>? Changed { get; set; }

    public FileEntry? Find(Guid project, string path) => _projects.GetValueOrDefault(project)?.Find(path);

    public ProjectStats Stats(Guid project) => _projects.GetValueOrDefault(project)?.Stats ?? new ProjectStats(0, 0, 0);

    public IReadOnlyList<DriveStats> DriveStats() =>
        [.. _drives.Select(d => d.Stats() with { Uploads = _uploads.Values.Count(u => u.Drive == d) }), .. _missing.Select(d => new DriveStats(d.Id, d.Path, false, null, 0, 0, 0, 0, 0, 0, Missing: true))];

    /// <summary>Files under a prefix whose path has this text anywhere after it, in upper or lower case. In path order.</summary>
    public FilePage Search(Guid project, string prefix, string text, string? cursor = null, int limit = 1000)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        return _projects.GetValueOrDefault(project)?.Search(prefix, text, cursor, limit) ?? new FilePage([], [], null);
    }

    /// <summary>Lists files under a prefix in path order; with folders, only one level deep.</summary>
    public FilePage List(Guid project, string prefix = "", string? cursor = null, int limit = 1000, bool folders = false)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        return _projects.GetValueOrDefault(project)?.List(prefix, cursor, limit, folders) ?? new FilePage([], [], null);
    }

    /// <param name="acceptZstd">Compressed files of up to 1 MB are returned as they are, which saves the work of decompressing.</param>
    /// <param name="version">Null for the current file.</param>
    /// <param name="rent">Bytes are in memory of a pool: call Release on the content once they have been used.</param>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    public async ValueTask<FileContent?> OpenAsync(
        Guid project, string path, bool acceptZstd = false, CancellationToken cancellationToken = default, ulong? version = null, bool rent = false)
    {
        for (var attempt = 0; ; attempt++)
        {
            var found = version is { } number ? _projects.GetValueOrDefault(project)?.Find(path, number) : Find(project, path);
            if (found is not { IsDeletion: false } entry) return null;

            if (entry.IsCold)
            {
                try
                {
                    return await OpenColdAsync(project, entry, cancellationToken);
                }
                catch (StorageException) when (attempt < 3 && !IsKnown(project, entry))
                {
                    continue; // Changed, or not cold any more.
                }
            }

            // Null means that compaction has just moved it, and the index already knows where to.
            var (content, problem) = await TryOpenAsync(project, entry, 0, acceptZstd, cancellationToken, rent);
            if (content is not null) return content;
            if (problem is null) continue;

            // Replaced or deleted between the lookup and here: look again. While downloads of a deleted file
            // finish, Windows answers "access denied" instead of "not found".
            if (attempt < 3 && !IsKnown(project, entry)) continue;
            throw problem;
        }
    }

    private bool IsKnown(Guid project, FileEntry entry) => ReferenceEquals(_projects.GetValueOrDefault(project)?.Find(entry.Path, entry.Sequence), entry);

    /// <summary>Opens the first copy that can be read. Those that can't are looked at in the background.</summary>
    /// <param name="skip">How many copies failed before.</param>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private async ValueTask<(FileContent? Content, StorageException? Problem)> TryOpenAsync(
        Guid project, FileEntry entry, int skip, bool acceptZstd, CancellationToken cancellationToken, bool rent = false)
    {
        StorageException? problem = null;
        for (var i = skip; i < entry.Locations.Length; i++)
        {
            var location = InReadingOrder(entry, i);
            try
            {
                if (!entry.IsExternal)
                {
                    if (await location.Drive.ReadInlineAsync(entry, location, cancellationToken, rent) is not { } bytes) return (null, null);
                    var stored = bytes.AsMemory(0, (int)entry.StoredLength);
                    if (entry.IsJxl)
                    {
                        var packed = new MemoryStream(stored.ToArray(), writable: false);
                        if (rent) ArrayPool<byte>.Shared.Return(bytes);
                        return (OpenJpeg(entry, packed), null);
                    }

                    if (entry.IsDifference)
                    {
                        var difference = stored.ToArray();
                        if (rent) ArrayPool<byte>.Shared.Return(bytes);
                        return (await OpenDifferenceAsync(project, entry, difference, cancellationToken), null);
                    }

                    if (!entry.IsCompressed || (acceptZstd && Compression.DictionaryOf(stored.Span) == 0))
                        return (new FileContent(entry, stored, null, entry.IsCompressed) { Rented = rent ? bytes : null }, null);

                    var length = (int)entry.Length;
                    var content = rent ? ArrayPool<byte>.Shared.Rent(length) : GC.AllocateUninitializedArray<byte>(length);
                    var intact = TryDecompress(project, entry, stored.Span, content.AsSpan(0, length));
                    if (rent) ArrayPool<byte>.Shared.Return(bytes);
                    if (intact) return (new FileContent(entry, content.AsMemory(0, length), null) { Rented = rent ? content : null }, null);
                    throw new StorageException(StorageError.Corrupt, $"'{entry.Path}' is damaged on drive '{location.Drive.Root}'.");
                }

                // Sharing deletion lets a replaced file be removed while downloads of it finish.
                var file = new FileStream(location.Drive.ExternalPath(project, entry.ExternalId), new FileStreamOptions
                {
                    Share = FileShare.Read | FileShare.Delete,
                    Options = FileOptions.Asynchronous | FileOptions.SequentialScan,
                    BufferSize = 0,
                });
                if (file.Length != entry.StoredLength)
                {
                    await file.DisposeAsync();
                    throw new StorageException(StorageError.Corrupt, $"'{entry.Path}' is cut off on drive '{location.Drive.Root}'.");
                }

                if (entry.IsDifference)
                {
                    var difference = new byte[(int)entry.StoredLength];
                    await using (file) await file.ReadExactlyAsync(difference, cancellationToken);
                    return (await OpenDifferenceAsync(project, entry, difference, cancellationToken), null);
                }

                var opened = await OpenLargeAsync(entry, file, acceptZstd, cancellationToken);
                var next = i + 1;
                if (opened.Stream is null) return (opened, null);
                return (opened with { Stream = new FailoverStream(opened.Stream, async e =>
                {
                    _suspects[(project, entry.Path, entry.Sequence)] = true;
                    if (next == entry.Locations.Length)
                        throw e as StorageException ?? new StorageException(StorageError.Corrupt, $"'{entry.Path}' can't be read on drive '{location.Drive.Root}'.", e);
                    var (other, failed) = await TryOpenAsync(project, entry, next, false, cancellationToken);
                    return other?.Stream ?? throw failed ?? e;
                }) }, null);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or StorageException { Error: StorageError.Corrupt })
            {
                if (IsKnown(project, entry)) _suspects[(project, entry.Path, entry.Sequence)] = true;
                problem = e as StorageException
                    ?? new StorageException(StorageError.Corrupt, $"'{entry.Path}' is missing or can't be read on drive '{location.Drive.Root}'.", e);
            }
        }

        return (null, problem ?? new StorageException(StorageError.Corrupt, $"'{entry.Path}' has no other copy."));
    }

    /// <summary>Copies on working drives first; otherwise always the same one, as the system may have it in memory.</summary>
    private static Location InReadingOrder(FileEntry entry, int position)
    {
        if (entry.Locations.Length == 1) return entry.Locations[0];
        foreach (var healthy in (ReadOnlySpan<bool>)[true, false])
        {
            foreach (var location in entry.Locations)
                if (location.Drive.Healthy == healthy && position-- == 0) return location;
        }

        return entry.Locations[^1];
    }

    private async Task<FileContent> OpenLargeAsync(FileEntry entry, FileStream file, bool acceptZstd, CancellationToken cancellationToken)
    {
        if (entry.IsJxl) return OpenJpeg(entry, file);
        if (!entry.IsCompressed) return new FileContent(entry, default, file);

        var stream = await ChunkedStream.OpenAsync(file, entry.Length, cancellationToken);
        // Several frames in a row are valid too, but not every client reads past the first.
        if (!acceptZstd || entry.Length > ChunkedFile.ChunkSize || !stream.IsCompressed(0)) return new FileContent(entry, default, stream);
        await using (stream) return new FileContent(entry, await stream.ReadFrameAsync(0, cancellationToken), null, true);
    }

    /* ---- Writing ---- */

    /// <summary>Stores a file, replacing an existing one. Returns the new entry and whether the path was new.</summary>
    public async Task<(FileEntry Entry, bool Created)> PutAsync(
        Guid project, string path, string contentType, Stream content, PutOptions? options = null, CancellationToken cancellationToken = default)
    {
        options ??= new PutOptions();
        var index = Index(project);
        options.Precondition.Check(index.Find(path)); // Fails early; checked again before the write.

        // One byte more than fits shows whether the file is large.
        var buffer = ArrayPool<byte>.Shared.Rent(_options.InlineLimit + 1);
        try
        {
            var read = await content.ReadAtLeastAsync(buffer.AsMemory(0, _options.InlineLimit + 1), _options.InlineLimit + 1, throwOnEndOfStream: false, cancellationToken);
            if (read > options.MaxLength) throw TooLarge(options);
            return read <= _options.InlineLimit
                ? await PutInlineAsync(index, project, path, contentType, buffer.AsMemory(0, read), Clean(buffer.AsSpan(0, read), options))
                : await PutExternalAsync(index, project, path, contentType, buffer.AsMemory(0, read), content, options, cancellationToken);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <param name="frame">The data compressed, if the caller has done that already.</param>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private async ValueTask<(FileEntry, bool)> PutInlineAsync(
        ProjectIndex index, Guid project, string path, string contentType, ReadOnlyMemory<byte> data, PutOptions options, ReadOnlyMemory<byte> frame = default)
    {
        var hash = Hash(data.Span);
        CheckHash(hash, options);
        if (options.SkipUnchanged && IsSame(index.Find(path), hash, contentType) && await KeepUnchangedAsync(index, project, path, contentType, hash, options) is { } same) return (same, false);
        var compressedLength = frame.Length;
        var compressed = frame.IsEmpty ? Compress(project, contentType, data.Span, out compressedLength) : null;
        var stored = compressed is not null ? compressed.AsMemory(0, compressedLength) : frame.IsEmpty ? data : frame;
        try
        {
            return await CommitAsync(index, PickDrives(stored.Length), options, new LogRecord
            {
                Kind = RecordKind.PutInline,
                Sequence = 0,
                Project = project,
                Time = DateTimeOffset.UtcNow,
                Path = path,
                ContentType = contentType,
                Length = data.Length,
                CompressedLength = compressedLength,
                DataCrc = Crc32C.Compute(stored.Span),
                Hash = hash,
                SentHash = OtherThan(hash, options.SentHash),
            }, stored);
        }
        finally
        {
            if (compressed is not null) ArrayPool<byte>.Shared.Return(compressed);
        }
    }

    private async Task<(FileEntry, bool)> PutExternalAsync(
        ProjectIndex index, Guid project, string path, string contentType, ReadOnlyMemory<byte> start, Stream content,
        PutOptions options, CancellationToken cancellationToken)
    {
        if (options is { SkipUnchanged: true, ExpectedHash: { } expected } && await PutUnchangedAsync(index, project, path, contentType, start, content, options, expected, cancellationToken) is { } unchanged) return unchanged;

        var id = Guid.CreateVersion7();
        IReadOnlyList<Drive> drives = PickDrives(start.Length);

        // What compresses well is read up to a whole chunk, as it may then fit into a segment.
        var compress = Compression.IsWorthwhile(contentType, start.Span, _options.CompressionLevel);
        var buffer = ArrayPool<byte>.Shared.Rent(Math.Max(start.Length, compress ? ChunkedFile.ChunkSize : SmallUploadBuffer));
        using var cleaning = MetadataCleaner.For(start.Span, options.Metadata) is { } cleaner ? new CleaningStream(cleaner, start, content) : null;
        if (cleaning is not null) (start, content) = (default, cleaning);
        byte[]? frame = null;
        var frameLength = 0;
        var fast = false;
        var committed = false;
        using var reservation = new Reservation(index);
        try
        {
            start.CopyTo(buffer);
            var read = await FillAsync(start.Length);
            if (fast && read == buffer.Length && read < LargeUploadBuffer)
            {
                var larger = ArrayPool<byte>.Shared.Rent(LargeUploadBuffer);
                buffer.CopyTo(larger, 0);
                ArrayPool<byte>.Shared.Return(buffer);
                buffer = larger;
                read = await FillAsync(read);
            }

            if (compress && read < ChunkedFile.ChunkSize)
            {
                if (read > options.MaxLength) throw TooLarge(options);
                frame = ArrayPool<byte>.Shared.Rent((int)ZstandardEncoder.GetMaxCompressedLength(read));
                if (!Compression.TryCompressChunk(buffer.AsSpan(0, read), frame, out frameLength, _options.CompressionLevel, slowClient: !fast)) throw new InvalidOperationException("Compressing a file failed.");
                if (frameLength <= _options.InlineLimit && cleaning is not null)
                {
                    var sent = cleaning.SentHash();
                    CheckHash(sent, options);
                    Count(cleaning.Cleaner.Changed, cleaning.Cleaner.Incomplete);
                    options = options with { ExpectedHash = null, SentHash = options.SentHash ?? sent };
                }

                if (frameLength <= _options.InlineLimit) return await PutInlineAsync(index, project, path, contentType, buffer.AsMemory(0, read), options, frame.AsMemory(0, frameLength));
            }

            BlobHash hash;
            long length, storedLength;
            using (var writer = new LargeFileWriter(drives, project, id, compress, _options.CompressionLevel))
            {
                while (read > 0)
                {
                    if (writer.Length + read > options.MaxLength) throw TooLarge(options);
                    reservation.Resize(options.Quota, writer.Length + read, index.Find(path));
                    writer.SlowClient = !fast;
                    if (frame is null) await writer.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                    else await writer.WriteOnlyChunkAsync(buffer.AsMemory(0, read), frame.AsMemory(0, frameLength), cancellationToken);
                    var size = fast ? LargeUploadBuffer : SmallUploadBuffer;
                    if (buffer.Length != size)
                    {
                        ArrayPool<byte>.Shared.Return(buffer);
                        buffer = ArrayPool<byte>.Shared.Rent(size);
                    }

                    read = await FillAsync(0);
                }

                hash = await writer.FinishAsync(cancellationToken);
                (length, storedLength) = (writer.Length, writer.StoredLength);
                drives = writer.Drives;
            }

            var sentHash = cleaning?.SentHash() ?? hash;
            CheckHash(sentHash, options);
            if (cleaning is not null) Count(cleaning.Cleaner.Changed, cleaning.Cleaner.Incomplete);

            // The file counts only from the moment its record is in the log.
            var result = await CommitAsync(index, drives, options, new LogRecord
            {
                Kind = RecordKind.PutExternal,
                Sequence = 0,
                Project = project,
                Time = DateTimeOffset.UtcNow,
                Path = path,
                ContentType = contentType,
                Length = length,
                CompressedLength = compress ? storedLength : 0,
                ExternalId = id,
                Hash = hash,
                SentHash = OtherThan(hash, options.SentHash ?? sentHash),
            }, default, reservation);
            committed = true;
            return result;
        }
        catch (StorageException e) when (e.Error == StorageError.Unavailable)
        {
            // The record may or may not have reached the drive, so keep the file it would point to.
            committed = true;
            throw;
        }
        catch (IOException) when (index.Dropped)
        {
            // Its folder was deleted during the upload, and on Unix a folder that is gone can't be flushed.
            throw ProjectDeleted();
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
            if (frame is not null) ArrayPool<byte>.Shared.Return(frame);
            if (!committed)
                foreach (var drive in drives) drive.DeleteExternal(project, id);
        }

        // Returns how much is in the buffer then; less than fits only at the end.
        async ValueTask<int> FillAsync(int filled)
        {
            var started = Stopwatch.GetTimestamp();
            var target = buffer.AsMemory(filled);
            var read = await content.ReadAtLeastAsync(target, target.Length, throwOnEndOfStream: false, cancellationToken);
            fast = read > FastBytesPerSecond * Stopwatch.GetElapsedTime(started).TotalSeconds;
            return filled + read;
        }
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private async ValueTask<(FileEntry, bool)> CommitAsync(
        ProjectIndex index, IReadOnlyList<Drive> drives, PutOptions options, LogRecord record, ReadOnlyMemory<byte> data, Reservation? reserved = null)
    {
        var pathLock = PathLock(record.Project, record.Path);
        await pathLock.WaitAsync();
        var reservation = reserved ?? new Reservation(index);
        try
        {
            if (index.Dropped) throw ProjectDeleted();
            var current = index.Find(record.Path);
            options.Precondition.Check(current);
            reservation.Resize(options.Quota, record.Length, current);

            var sequence = Interlocked.Increment(ref _sequence);
            record = record with { Sequence = sequence, KeepFrom = KeepFrom(index, record.Project, record.Path, sequence), Rewrites = 0 };
            if (options.KeepOriginal && current is not null) record = record with { KeepFrom = Math.Min(record.KeepFrom, current.Sequence) };
            if (options.InPlaceOf is { WasChanged: true } changed) record = record with { SentHash = changed.SentHash };
            if (options.InPlaceOf is not { } same) return await ApplyAsync(index, drives, record, data, reservation);
            if (current?.Sequence != same.Sequence) return (await RewriteAsync(index, drives, same, record, data), false);

            // Older versions stay as they are: this is none of them.
            var versions = index.Versions(record.Path);
            var result = await ApplyAsync(index, drives, record with
            {
                Time = same.Modified, RestoredFrom = same.Sequence, KeepFrom = versions.Count > 1 ? versions[0].Sequence : sequence,
            }, data, reservation);
            // If this gets lost in a crash, the next start does it.
            await PurgeLockedAsync(index, record.Project, record.Path, same.Sequence, upTo: false);
            return result;
        }
        finally
        {
            if (reserved is null) reservation.Dispose();
            pathLock.Release();
        }
    }

    /// <summary>Stores an older version in another way. Needs the path's lock.</summary>
    private async Task<FileEntry> RewriteAsync(ProjectIndex index, IReadOnlyList<Drive> drives, FileEntry old, LogRecord record, ReadOnlyMemory<byte> data)
    {
        if (index.Find(record.Path, old.Sequence) is not { IsDeletion: false } now || now.Rewrites != old.Rewrites)
            throw new StorageException(StorageError.PreconditionFailed, "The file was changed in the meantime.");

        record = record with
        {
            Sequence = now.Sequence, Time = now.Modified, KeepFrom = now.KeepFrom, RestoredFrom = now.RestoredFrom, Generation = now.Generation, Rewrites = now.Rewrites + 1,
        };
        var bytes = record.Encode(data.Span);
        FileEntry entry = null!;
        await AppendAsync(drives, bytes, positions =>
        {
            entry = ToEntry(record, LocationsOf(record, positions, bytes.Length), bytes.Length);
            index.Rewrite(entry);
        });
        DeleteExternals(index, record.Project, record.Path, [now]);
        return entry;
    }

    /// <summary>Writes a file or deletion and makes it the newest of its path. Needs the path's lock.</summary>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private async ValueTask<(FileEntry Entry, bool Created)> ApplyAsync(
        ProjectIndex index, IReadOnlyList<Drive> drives, LogRecord record, ReadOnlyMemory<byte> data, Reservation? reservation)
    {
        var bytes = record.EncodeRented(data.Span);
        FileEntry entry;
        (FileEntry? Previous, IReadOnlyList<FileEntry> Removed) result;
        try
        {
            // As in AppendAsync, without the function for what is to be done in between.
            var positions = await WriteAsync(drives, bytes, oneIsEnough: false);
            try
            {
                entry = ToEntry(record, LocationsOf(record, positions, bytes.Count), bytes.Count);
                result = index.Apply(entry, reservation);
            }
            finally
            {
                RemovePending(positions);
            }

            NoteWritten(positions);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(bytes.Array!); // No drive uses it any more, whether it worked or not.
        }

        DeleteExternals(index, record.Project, record.Path, result.Removed);
        try
        {
            if (entry.RestoredFrom == 0 || entry.RestoredFrom != result.Previous?.Sequence) Changed?.Invoke(record.Project, entry, result.Previous);
        }
        catch (Exception e)
        {
            _onProblem?.Invoke($"Reporting the change of '{record.Path}' failed.", e); // The file itself is safe.
        }

        return (entry, result.Previous is null);
    }

    /// <summary>
    /// The drives of the files, so they and the deletion can't get separated. If one of them has failed, another too.
    /// </summary>
    private List<Drive> DrivesForDeletion(IEnumerable<FileEntry> files)
    {
        var drives = files.SelectMany(f => f.Locations).Select(l => l.Drive).Distinct().ToList();
        if (_options.Copies == 1) return drives;
        drives.RemoveAll(d => !d.Healthy);
        while (drives.Count < _options.Copies && PickDrive(0, drives) is { } other) drives.Add(other);
        return drives;
    }

    /// <summary>
    /// Appends a record to several drives at once. With copies, it is enough if one of them takes it: the others
    /// are brought up to date later. No drive uses the record any more afterwards, even if this fails.
    /// </summary>
    private async ValueTask AppendAsync(IReadOnlyList<Drive> drives, ReadOnlyMemory<byte> record, Action<RecordPosition[]> apply, bool oneIsEnough = false)
    {
        var positions = await WriteAsync(drives, record, oneIsEnough);
        try
        {
            apply(positions);
        }
        finally
        {
            RemovePending(positions);
        }

        NoteWritten(positions);
    }

    /// <summary>The first part of AppendAsync. Call RemovePending once the index knows the record, and then NoteWritten.</summary>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private async ValueTask<RecordPosition[]> WriteAsync(IReadOnlyList<Drive> drives, ReadOnlyMemory<byte> record, bool oneIsEnough)
    {
        if (drives.Count == 0) throw NoRoom();
        if (drives.Count == 1) return [await drives[0].WriteAsync(record)];

        var writes = drives.Select(d => d.WriteAsync(record)).ToList();
        try
        {
            await Task.WhenAll(writes);
        }
        catch (StorageException) when ((_options.Copies > 1 || oneIsEnough) && writes.Any(w => w.IsCompletedSuccessfully))
        {
            // That drive counts as failed from now on.
        }
        catch
        {
            foreach (var write in writes.Where(w => w.IsCompletedSuccessfully)) write.Result.Segment.RemovePending();
            throw;
        }

        return [.. writes.Where(w => w.IsCompletedSuccessfully).Select(w => w.Result)];
    }

    private static void RemovePending(RecordPosition[] positions)
    {
        foreach (var position in positions) position.Segment.RemovePending();
    }

    private void NoteWritten(RecordPosition[] positions)
    {
        if (_options.Copies > 1 && positions.Length == 1) NoteExclusive(positions[0].Segment.Drive);
        foreach (var position in positions) NoteInUse(position.Segment.Drive);
    }

    private static void DeleteExternal(Guid project, FileEntry entry)
    {
        foreach (var location in entry.Locations) location.Drive.DeleteExternal(project, entry.ExternalId);
    }

    /// <summary>Deletes a file; false if there was none.</summary>
    public async Task<bool> DeleteAsync(Guid project, string path, Precondition? precondition = null)
    {
        var index = Index(project);
        var pathLock = PathLock(project, path);
        await pathLock.WaitAsync();
        try
        {
            var current = index.Find(path);
            if (precondition is not null) precondition.Check(current);
            if (current is null) return false;

            var sequence = Interlocked.Increment(ref _sequence);
            await ApplyAsync(index, DrivesForDeletion([current]), Deletion(project, path, sequence, KeepFrom(index, project, path, sequence)), default, null);
            return true;
        }
        finally
        {
            pathLock.Release();
        }
    }

    /// <summary>Deletes a project's files for good. Its ID can't be used again.</summary>
    public async Task DropProjectAsync(Guid project)
    {
        var index = _projects.GetOrAdd(project, _ => new ProjectIndex());
        index.Dropped = true;

        // Taking every lock once waits for the writes that started before.
        foreach (var pathLock in _pathLocks)
        {
            await pathLock.WaitAsync();
            pathLock.Release();
        }

        var record = new LogRecord
        {
            Kind = RecordKind.DropProject,
            Sequence = Interlocked.Increment(ref _sequence),
            Project = project,
            Time = DateTimeOffset.UtcNow,
        }.Encode(default);
        // A failed drive must not keep the project: at the next start, the record of any other counts for it too.
        await AppendAsync([.. _drives.Where(d => d.Healthy)], record, positions =>
        {
            foreach (var position in positions) position.Segment.AddLive(record.Length);
        }, oneIsEnough: true);

        index.Clear();
        foreach (var upload in _uploads.Values.Where(u => u.Project == project)) await RemoveUploadAsync(upload);
        foreach (var drive in _drives) drive.DeleteProjectFolder(project);
        DeleteDictionaries(project);
    }

    /* ---- Helpers ---- */

    private ProjectIndex Index(Guid project)
    {
        var index = _projects.GetOrAdd(project, _ => new ProjectIndex());
        return index.Dropped ? throw ProjectDeleted() : index;
    }

    private SemaphoreSlim PathLock(Guid project, string path) =>
        _pathLocks[(uint)HashCode.Combine(project, path) % (uint)_pathLocks.Length];

    private static readonly List<Drive> None = [];

    /// <summary>Drives for a new file, one per copy. Fewer if there is no room for more: the rest follows later.</summary>
    private List<Drive> PickDrives(long size, Drive? first = null)
    {
        var picked = new List<Drive>(_options.Copies) { first ?? PickDrive(size, None) ?? throw NoRoom() };
        while (picked.Count < _options.Copies && PickDrive(size, picked) is { } next) picked.Add(next);
        return picked;
    }

    /// <summary>Random, weighted by free space, so a new empty drive fills up faster without any moving.</summary>
    private Drive? PickDrive(long size, List<Drive> except)
    {
        double total = 0;
        foreach (var drive in _drives) total += drive.Available >= size && !except.Contains(drive) ? drive.Available : 0;

        var point = Random.Shared.NextDouble() * total;
        Drive? picked = null;
        foreach (var drive in _drives)
        {
            if (drive.Available is var free && (free == 0 || free < size) || except.Contains(drive)) continue;
            picked = drive;
            if ((point -= free) <= 0) break;
        }

        return picked;
    }

    private static StorageException NoRoom() => new(StorageError.Unavailable, "No drive has room for new files.");

    private static BlobHash Hash(ReadOnlySpan<byte> data)
    {
        Span<byte> bytes = stackalloc byte[BlobHash.Size];
        SHA256.HashData(data, bytes);
        return BlobHash.Read(bytes);
    }

    private static void CheckHash(BlobHash hash, PutOptions options)
    {
        if (options.ExpectedHash is { } expected && expected != hash)
            throw new StorageException(StorageError.HashMismatch, $"The content's SHA-256 is {hash}, not {expected}.");
    }

    private static StorageException TooLarge(PutOptions options) =>
        new(StorageError.TooLarge, $"The file is larger than the allowed {options.MaxLength} bytes.");

    private static StorageException ProjectDeleted() => new(StorageError.ProjectDeleted, "The project was deleted.");

    public async ValueTask DisposeAsync()
    {
        await StopMaintenanceAsync();
        foreach (var upload in _uploads.Values) upload.Close();
        foreach (var drive in _drives) await drive.DisposeAsync();
    }
}
