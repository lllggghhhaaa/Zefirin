using System.Buffers;
using System.Collections;
using System.Runtime.CompilerServices;

namespace Zefirin.Storage;

/// <summary>
/// What is known about a stored file. Immutable: every upload creates a new one. There is one in memory for every
/// file, so what few files need is apart.
/// </summary>
public sealed record FileEntry
{
    private sealed record Rare(ulong KeepFrom, ulong RestoredFrom, ulong Rewrites, ushort Generation, Guid ExternalId, long StoredLength)
    {
        public static readonly Rare None = new(0, 0, 0, 0, Guid.Empty, 0);

        public Location[]? Others { get; init; }
        public bool IsDifference { get; init; }
        public BlobHash SentHash { get; init; }
    }

    private readonly object? _more; // The other locations if there is nothing else, or a Rare.
    private readonly Segment? _segment; // The first location. Most files have only this one.
    private readonly long _offset;
    private readonly long _modified;
    private readonly int _recordSize;
    private readonly int _storedLength; // -1 if it is too large for this.

    private Rare RareOnes
    {
        get => _more as Rare ?? (_more is Location[] others ? Rare.None with { Others = others } : Rare.None);
        init => _more = value with { Others = null } == Rare.None ? value.Others : value;
    }

    // Without making a Rare just to read it.
    private Rare Known => _more as Rare ?? Rare.None;

    public required string Path { get; init; }
    public required string ContentType { get; init; }
    public required long Length { get; init; }

    /// <summary>Bytes on the drive; less than Length if the file is compressed.</summary>
    public required long StoredLength
    {
        get => _storedLength >= 0 ? _storedLength : Known.StoredLength;
        init
        {
            var large = value > int.MaxValue;
            _storedLength = large ? -1 : (int)value;
            if (Known.StoredLength != (large ? value : 0)) RareOnes = RareOnes with { StoredLength = large ? value : 0 };
        }
    }

    public required bool IsCompressed { get; init; }

    /// <summary>Of the content, also when it is stored compressed.</summary>
    public required BlobHash Hash { get; init; }

    /// <summary>Of the content as it was sent. Another one than Hash if something was removed from it, such as where a photo was taken.</summary>
    public BlobHash SentHash
    {
        get => Known.SentHash is var sent && sent == default ? Hash : sent;
        init
        {
            if (value != Known.SentHash) RareOnes = RareOnes with { SentHash = value };
        }
    }

    /// <summary>What is stored is not exactly what was sent.</summary>
    public bool WasChanged => Known.SentHash != default;

    /// <summary>Ends the type of a file that was made from the one that was sent and took its place. As a part of the type it also survives backups.</summary>
    public const string ConvertedMark = "; converted=1";

    /// <summary>It was made from what was sent, with the same picture and sound but not the same quality.</summary>
    public bool IsConverted => ContentType.EndsWith(ConvertedMark, StringComparison.Ordinal);

    /// <summary>In whole milliseconds, as in the log.</summary>
    public required DateTimeOffset Modified
    {
        get => DateTimeOffset.FromUnixTimeMilliseconds(_modified);
        init => _modified = value.ToUnixTimeMilliseconds();
    }

    internal ulong Sequence { get; init; }

    /// <summary>Tells the versions of a path apart; later ones have higher numbers.</summary>
    public ulong Version => Sequence;

    /// <summary>The content is in cold storage. What is stored here is where.</summary>
    public bool IsCold { get; init; }

    /// <summary>It is stored as JPEG XL, from which the same bytes are made again. See JpegPacking.</summary>
    public bool IsJxl { get; init; }

    /// <summary>What is stored is only how it differs from a newer version of the same path.</summary>
    public bool IsDifference
    {
        get => Known.IsDifference;
        init
        {
            if (value != IsDifference) RareOnes = RareOnes with { IsDifference = value };
        }
    }

    /// <summary>Marks when the path was deleted, while older versions of it are kept.</summary>
    public bool IsDeletion { get; init; }

    /// <summary>How often it has left a drive for another. See LogRecord.Generation.</summary>
    internal ushort Generation
    {
        get => Known.Generation;
        init
        {
            if (value != Generation) RareOnes = RareOnes with { Generation = value };
        }
    }

    /// <summary>Versions of the path before this one were gone when it was written. Set it to 0 for this one itself.</summary>
    internal ulong KeepFrom
    {
        get => Known.KeepFrom is > 0 and var other ? other : Sequence;
        init
        {
            if (value != Known.KeepFrom) RareOnes = RareOnes with { KeepFrom = value };
        }
    }

    /// <summary>The version it was restored from and took the place of.</summary>
    internal ulong RestoredFrom
    {
        get => Known.RestoredFrom;
        init
        {
            if (value != RestoredFrom) RareOnes = RareOnes with { RestoredFrom = value };
        }
    }

    /// <summary>It was an older version and was made the current one again.</summary>
    public bool IsRestored => RestoredFrom != 0;

    /// <summary>See LogRecord.Rewrites.</summary>
    internal ulong Rewrites
    {
        get => Known.Rewrites;
        init
        {
            if (value != Rewrites) RareOnes = RareOnes with { Rewrites = value };
        }
    }

    /// <summary>Where it is stored: one per copy, each on another drive. Never empty.</summary>
    internal LocationList Locations
    {
        get => new(new Location(_segment!, _offset), _more as Location[] ?? Known.Others);
        init
        {
            (_segment, _offset) = value.Length > 0 ? value[0] : default;
            if (value.Others != (_more as Location[] ?? Known.Others)) RareOnes = RareOnes with { Others = value.Others };
        }
    }

    /// <summary>Set for files with their own file on the drive; Guid.Empty when packed into a segment.</summary>
    internal Guid ExternalId
    {
        get => Known.ExternalId;
        init
        {
            if (value != ExternalId) RareOnes = RareOnes with { ExternalId = value };
        }
    }

    internal uint DataCrc { get; init; }

    /// <summary>Bytes the record takes in each segment, including the header.</summary>
    internal long RecordSize { get => _recordSize; init => _recordSize = checked((int)value); }

    internal bool IsExternal => ExternalId != Guid.Empty;
}

/// <param name="Offset">Where the file's data begins in the segment.</param>
internal readonly record struct Location(Segment Segment, long Offset)
{
    public Drive Drive => Segment.Drive;
}

/// <summary>The locations of a file. It is made when it is asked for, so that a file with one copy needs no array for it.</summary>
[CollectionBuilder(typeof(LocationList), nameof(Create))]
internal readonly struct LocationList(Location first, Location[]? others) : IReadOnlyList<Location>
{
    /// <summary>All but the first. Null if there are none.</summary>
    public Location[]? Others => others;

    public int Length => first.Segment is null ? 0 : 1 + (others?.Length ?? 0);

    int IReadOnlyCollection<Location>.Count => Length;

    public Location this[int i] => i == 0 && first.Segment is not null ? first : others![i - 1];

    public static LocationList Create(ReadOnlySpan<Location> all) => all.Length == 0 ? default : new(all[0], all.Length > 1 ? all[1..].ToArray() : null);

    public bool Contains(Location location) => first == location || (others is not null && Array.IndexOf(others, location) >= 0);

    public Enumerator GetEnumerator() => new(this);

    IEnumerator<Location> IEnumerable<Location>.GetEnumerator() => GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    public struct Enumerator(LocationList list) : IEnumerator<Location>
    {
        private int _at = -1;

        public readonly Location Current => list[_at];

        readonly object IEnumerator.Current => Current;

        public bool MoveNext() => ++_at < list.Length;

        public void Reset() => _at = -1;

        public readonly void Dispose()
        {
        }
    }
}

/// <summary>One page of a listing.</summary>
/// <param name="Files">Files in ordinal path order.</param>
/// <param name="Folders">With a delimiter: the common prefixes, each ending in "/".</param>
/// <param name="Next">Pass as cursor for the next page; null on the last one.</param>
public sealed record FilePage(IReadOnlyList<FileEntry> Files, IReadOnlyList<string> Folders, string? Next);

/// <summary>An opened file: Bytes for a packed one, otherwise a seekable Stream the caller disposes.</summary>
/// <param name="IsZstd">Bytes are still compressed: one zstd frame.</param>
public sealed record FileContent(FileEntry Entry, ReadOnlyMemory<byte> Bytes, Stream? Stream, bool IsZstd = false)
{
    private byte[]? _rented;

    /// <summary>The array of the shared pool that Bytes are in.</summary>
    internal byte[]? Rented { init => _rented = value; }

    /// <summary>
    /// Lets others use the memory of Bytes, which must not be touched from then on. Only if nothing can still be
    /// reading them; without this call they are left to the garbage collector.
    /// </summary>
    public void Release()
    {
        if (Interlocked.Exchange(ref _rented, null) is { } bytes) ArrayPool<byte>.Shared.Return(bytes);
    }
}

public sealed record PutOptions
{
    public long MaxLength { get; init; } = long.MaxValue;

    /// <summary>Rejects the upload if its content, as it is sent, has another hash.</summary>
    public BlobHash? ExpectedHash { get; init; }

    public Precondition Precondition { get; init; } = Precondition.None;

    /// <summary>Checked when the file is stored, together with all other uploads to the project.</summary>
    public Quota? Quota { get; init; }

    /// <summary>
    /// Writes nothing if the path has this content and type already: the file keeps its time, and no version is made.
    /// Large files need ExpectedHash for that.
    /// </summary>
    public bool SkipUnchanged { get; init; }

    /// <summary>What to remove from photos and videos.</summary>
    public MetadataRemoval Metadata { get; init; }

    /// <summary>For what isn't an upload itself: the hash its content was once sent with.</summary>
    public BlobHash? SentHash { get; init; }

    /// <summary>A file made from the same upload is as good as the upload itself. See FileEntry.IsConverted.</summary>
    public bool AcceptConverted { get; init; }

    /// <summary>The file that this one was made from stays as an older version for StorageEngine.KeepOriginals, even if none are kept.</summary>
    public bool KeepOriginal { get; init; }

    /// <summary>Only the way this version is stored changes. It must still be there as it is.</summary>
    internal FileEntry? InPlaceOf { get; init; }
}

/// <summary>What must hold for a write to go through; checked atomically with it.</summary>
/// <param name="MustNotExist">Create only.</param>
/// <param name="Hashes">The current content must be one of these; empty accepts any existing file.</param>
public sealed record Precondition(bool MustNotExist, IReadOnlyList<BlobHash>? Hashes)
{
    public static readonly Precondition None = new(false, null);

    internal void Check(FileEntry? current)
    {
        var ok = MustNotExist ? current is null
            : Hashes is null || (current is not null && (Hashes.Count == 0 || Hashes.Contains(current.Hash)));
        if (!ok) throw new StorageException(StorageError.PreconditionFailed, "The file is not in the state the request requires.");
    }
}

/// <param name="Files">Files and older versions that have a copy here.</param>
/// <param name="Uploads">Unfinished uploads. A drive can't be removed before they are completed, canceled or expired.</param>
/// <param name="Removable">It was emptied and can be taken out while the server is stopped.</param>
public sealed record DriveStats(
    Guid Id, string Path, bool Healthy, string? Error, long TotalBytes, long FreeBytes,
    int Segments, long SegmentBytes, long DeadBytes, long LargeFileBytes, bool Missing = false,
    long Files = 0, int Uploads = 0, bool Emptying = false, bool Removable = false, string? EmptyingProblem = null);

/// <param name="Copies">How many each file should have.</param>
/// <param name="MissingCopies">Files with fewer than that on working drives.</param>
/// <param name="CheckedFiles">In the check that is running, or else in the last one.</param>
/// <param name="Damaged">Files without any good copy.</param>
/// <param name="LostParts">Damaged places in the logs that this start was the first to find, and that no other drive can make up for.</param>
public sealed record StorageHealth(
    int Copies, long MissingCopies, DateTimeOffset? CheckStarted, DateTimeOffset? CheckFinished, bool Checking, long CheckedFiles, long RepairedCopies,
    IReadOnlyList<DamagedFile> Damaged, bool Balancing = false, long BalancedFiles = 0, int LostParts = 0);

public sealed record DamagedFile(Guid Project, string Path);

/// <param name="StoredBytes">What the files take on the drives, after compression.</param>
/// <param name="UploadBytes">Parts of unfinished uploads.</param>
/// <param name="Versions">Older versions and deleted files that are kept. They are in none of the other numbers but Saved.</param>
/// <param name="VersionStoredBytes">What keeping them takes on the drives.</param>
public sealed record ProjectStats(int Files, long Bytes, long StoredBytes, long UploadBytes = 0, int Versions = 0, long VersionBytes = 0, long ColdFiles = 0, long ColdBytes = 0,
    long VersionStoredBytes = 0, Savings Saved = default);

/// <summary>Files and versions that take less space than their content, one copy of each.</summary>
/// <param name="Bytes">What they would take otherwise.</param>
public readonly record struct Saving(long Files, long Bytes, long StoredBytes)
{
    public static Saving operator +(Saving a, Saving b) => new(a.Files + b.Files, a.Bytes + b.Bytes, a.StoredBytes + b.StoredBytes);
}

/// <summary>What saves space in a project, its older versions included. Each byte is saved by only one of these.</summary>
/// <param name="Compression">With zstd.</param>
/// <param name="Jpegs">Stored as JPEG XL.</param>
/// <param name="Differences">Older versions stored as the difference to a newer one.</param>
/// <param name="Repeated">Files that use the large file of another one with the same content. It takes no space again.</param>
public readonly record struct Savings(Saving Compression, Saving Jpegs, Saving Differences, Saving Repeated)
{
    public static Savings operator +(Savings a, Savings b) => new(a.Compression + b.Compression, a.Jpegs + b.Jpegs, a.Differences + b.Differences, a.Repeated + b.Repeated);
}

/// <summary>What was done in the background since the start.</summary>
/// <param name="Compacted">Segments that were freed.</param>
/// <param name="CopiedBytes">Written again for that, because it was still needed.</param>
/// <param name="FreedBytes">Space that this brought.</param>
/// <param name="ErasedBytes">Deleted data that was overwritten where it was.</param>
public sealed record MaintenanceStats(long Compacted, long CopiedBytes, long FreedBytes, long ErasedBytes);
