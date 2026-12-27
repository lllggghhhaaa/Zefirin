namespace Zefirin.Storage;

public sealed class StorageOptions
{
    /// <summary>
    /// The format this version writes. Raise it when an earlier version would misread what is new: it would take it for
    /// damage. Whatever has been written since format 1 must stay readable, as files are not rewritten for it.
    /// </summary>
    public const int NewestFormat = 1;

    /// <summary>Another one only for tests.</summary>
    internal int Format { get; init; } = NewestFormat;

    /// <summary>One folder per physical drive. New files go to a drive picked by free space.</summary>
    public List<string> Drives { get; set; } = [];

    /// <summary>On how many drives each file is kept. With 2 or more, a drive can fail without losing anything.</summary>
    public int Copies { get; set; } = 1;

    /// <summary>When a drive has failed or is missing for this long, its files are copied again to other drives.</summary>
    public TimeSpan CopyAgainAfter { get; set; } = TimeSpan.FromMinutes(10);

    /// <summary>IDs of drives that are gone for good. Files that only they hold are given up.</summary>
    public List<Guid> AbandonDrives { get; set; } = [];

    /// <summary>How often all files are read to find damage. Zero turns it off.</summary>
    public TimeSpan CheckInterval { get; set; } = TimeSpan.FromDays(30);

    /// <summary>How fast that check may read. 0 is no limit.</summary>
    public long CheckBytesPerSecond { get; set; } = 32L * 1024 * 1024;

    /// <summary>How fast files are moved between drives. 0 is no limit.</summary>
    public long MoveBytesPerSecond { get; set; } = 100L * 1024 * 1024;

    /// <summary>
    /// Files up to this many bytes are packed into segments; larger ones get their own file. For files smaller than 1 MB,
    /// the size after compression counts.
    /// </summary>
    public int InlineLimit { get; set; } = 64 * 1024;

    /// <summary>
    /// zstd level, 1 to 19; higher is smaller but slower to write. 0 turns compression off. Files that would hardly
    /// get smaller are stored as they are.
    /// </summary>
    public int CompressionLevel { get; set; } = 3;

    /// <summary>Large files of a project with the same content take space only once. They are found within about an hour.</summary>
    public bool Deduplicate { get; set; } = true;

    /// <summary>
    /// Older versions are stored as their difference to the next newer one, if that takes at most half the space. This
    /// happens within about an hour. Reading them takes longer then. Off without compression.
    /// </summary>
    public bool VersionDifferences { get; set; } = true;

    /// <summary>A segment is sealed, and a new one started, once it reaches this size.</summary>
    public long SegmentSize { get; set; } = 256L * 1024 * 1024;

    /// <summary>
    /// Makes small uploads faster: each write goes through the drive's cache by itself, instead of the whole cache being
    /// flushed. Only for drives that really do that; with others, a power cut can lose uploads that were confirmed.
    /// </summary>
    public bool WriteThrough { get; set; }

    /// <summary>Drives with less free space than this get no new files.</summary>
    public long MinFreeBytes { get; set; } = 1024L * 1024 * 1024;

    /// <summary>
    /// A segment is compacted once this share of it belongs to deleted or replaced files. That writes its other files
    /// again, so later is less work, but takes more space. When a drive gets full, it is done at 0.4 at the latest.
    /// </summary>
    public double CompactAt { get; set; } = 0.7;

    /// <summary>Deleted and replaced files are gone from the drives after about this time, however little space they take.</summary>
    public TimeSpan MaxDeletedAge { get; set; } = TimeSpan.FromDays(7);

    /// <summary>Uploads in parts that are not completed within this time are removed.</summary>
    public TimeSpan UploadLifetime { get; set; } = TimeSpan.FromDays(7);

    /// <summary>How often to look for large files with the same content, and for a better dictionary. Zero turns both off.</summary>
    public TimeSpan SaveSpaceInterval { get; set; } = TimeSpan.FromHours(1);

    /// <summary>How often to look for work such as compaction. Zero turns it off.</summary>
    public TimeSpan MaintenanceInterval { get; set; } = TimeSpan.FromMinutes(1);
}
