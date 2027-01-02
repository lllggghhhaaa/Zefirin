using System.Text.Json.Serialization;

namespace Zefirin.Contracts;

/// <summary>What an API key may do; each scope includes the ones before it.</summary>
public enum KeyScope
{
    Read,
    Write,
    /// <summary>Also manages the project's keys and signs URLs.</summary>
    Admin,
}

public sealed record ApiError(string Error, string Message);

/// <param name="Admin">True for the server's admin key, which can do everything.</param>
public sealed record IdentityInfo(bool Admin, string? Project, KeyScope? Scope, string? Prefix);

public sealed record CreateProject(string Slug, string? Name);

/// <param name="StoredBytes">What the files take on the drives, after compression.</param>
/// <param name="UploadBytes">Parts of unfinished uploads. They count towards the storage limit.</param>
/// <param name="Versions">Null if replaced and deleted files are not kept.</param>
/// <param name="OldVersions">Replaced and deleted files that are kept. They are in none of the other numbers.</param>
/// <param name="OldVersionStoredBytes">What keeping them takes on the drives.</param>
/// <param name="Saved">Of the files and their old versions.</param>
/// <param name="StorePngAsJxl">See UpdateProject.</param>
/// <param name="PublicPaths">Files whose path starts with one of these can be read by anyone, at their PublicUrl.</param>
public sealed record ProjectInfo(
    Guid Id, string Slug, string Name, DateTimeOffset Created, int Files, long Bytes, long StoredBytes, long UploadBytes, ProjectLimits Limits, IReadOnlyList<string> PublicPaths,
    IReadOnlyDictionary<string, ImagePreset> Presets, VersionSettings? Versions = null, int OldVersions = 0, long OldVersionBytes = 0,
    OriginSettings? Origin = null, IReadOnlyList<PathRule>? Rules = null, ColdInfo? Cold = null, long OldVersionStoredBytes = 0, SavingsInfo? Saved = null, bool StorePngAsJxl = false,
    VideoSettings? Videos = null);

/// <summary>What saves space, for one copy of each file. Each byte is saved by only one of these.</summary>
/// <param name="Compression">Compressed with zstd.</param>
/// <param name="Jpegs">JPEGs stored as JPEG XL.</param>
/// <param name="Differences">Old versions stored as the difference to a newer one.</param>
/// <param name="Repeated">Large files with the same content as another one, which take no space again.</param>
public sealed record SavingsInfo(SavingInfo Compression, SavingInfo Jpegs, SavingInfo Differences, SavingInfo Repeated)
{
    [JsonIgnore] public long Bytes => Compression.Saved + Jpegs.Saved + Differences.Saved + Repeated.Saved;
}

/// <param name="Bytes">What the files would take otherwise.</param>
/// <param name="StoredBytes">What they take.</param>
public sealed record SavingInfo(long Files, long Bytes, long StoredBytes)
{
    [JsonIgnore] public long Saved => Bytes - StoredBytes;
}

/// <summary>How long replaced and deleted files can be restored.</summary>
/// <param name="KeepDays">0 turns it off, which also removes what is kept.</param>
/// <param name="MaxVersions">Of each file, besides the current one; null means no limit.</param>
public sealed record VersionSettings(int KeepDays, int? MaxVersions = null);

/// <param name="Version">Later versions of a file have higher numbers.</param>
/// <param name="Replaced">When it was replaced or deleted; null for the current file.</param>
/// <param name="Expires">When it will be removed at the latest.</param>
public sealed record FileVersionInfo(
    string Path, ulong Version, string ContentType, long Length, string Sha256, DateTimeOffset Modified, DateTimeOffset? Replaced, DateTimeOffset? Expires);

public sealed record FileVersionList(IReadOnlyList<FileVersionInfo> Files, string? Next = null);

/// <param name="Removed">Versions that are gone for good.</param>
public sealed record PurgeResult(int Removed);

/// <summary>Limits of a project; null means none. Only the server's admin key can change them.</summary>
/// <param name="MaxBytes">Size of all files before compression, with the parts of unfinished uploads.</param>
/// <param name="MaxMonthlyBytes">Downloads per calendar month in UTC. After that, they are refused until the next one.</param>
/// <param name="RequestsPerMinute">All requests with the project's keys, signed URLs and public addresses together.</param>
public sealed record ProjectLimits(long? MaxBytes = null, long? MaxFiles = null, int? RequestsPerMinute = null, long? MaxMonthlyBytes = null);

/// <summary>
/// Storage outside of Zefirin that a project can copy from and to. Each type has an adapter in the server.
/// In JSON, "type" says which one it is.
/// </summary>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "type")]
[JsonDerivedType(typeof(S3Connection), "s3")]
[JsonDerivedType(typeof(AzureConnection), "azure")]
[JsonDerivedType(typeof(SftpConnection), "sftp")]
public abstract record Connection
{
    /// <summary>The part of it that files go to, for people.</summary>
    [JsonIgnore]
    public abstract string Place { get; }

    [JsonIgnore]
    public abstract bool HasSecret { get; }

    public abstract Connection WithoutSecret();

    /// <summary>Takes over the secret of the old settings, if they are of the same type.</summary>
    public abstract Connection WithSecretOf(Connection old);
}

/// <summary>A bucket of Amazon S3 or a service that works like it.</summary>
/// <param name="Endpoint">E.g. https://s3.eu-central-1.amazonaws.com.</param>
/// <param name="SecretAccessKey">Null keeps the secret of an existing connection.</param>
/// <param name="PathStyle">The bucket's name goes in the path. Turn it off for services that want it in the host.</param>
public sealed record S3Connection(
    string Endpoint, string Region, string Bucket, string AccessKeyId, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? SecretAccessKey = null, bool PathStyle = true) : Connection
{
    [JsonIgnore]
    public override string Place => Bucket;

    [JsonIgnore]
    public override bool HasSecret => SecretAccessKey is not null;

    public override Connection WithoutSecret() => this with { SecretAccessKey = null };

    public override Connection WithSecretOf(Connection old) => old is S3Connection s3 ? this with { SecretAccessKey = s3.SecretAccessKey } : this;
}

/// <summary>A container of Azure Blob Storage.</summary>
/// <param name="AccountKey">One of the account's two access keys. Null keeps that of an existing connection.</param>
/// <param name="Endpoint">Only if it is not https://{account}.blob.core.windows.net.</param>
public sealed record AzureConnection(
    string Account, string Container, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? AccountKey = null, string? Endpoint = null) : Connection
{
    [JsonIgnore]
    public override string Place => $"{Account}/{Container}";

    [JsonIgnore]
    public override bool HasSecret => AccountKey is not null;

    public override Connection WithoutSecret() => this with { AccountKey = null };

    public override Connection WithSecretOf(Connection old) => old is AzureConnection azure ? this with { AccountKey = azure.AccountKey } : this;
}

/// <summary>A folder on a server with SFTP.</summary>
/// <param name="Fingerprint">SHA-256 of the server's key, as in "SHA256:…". Nothing is sent without it; testing the connection shows it.</param>
/// <param name="Folder">The user's own folder if it is left out.</param>
/// <param name="PrivateKey">In PEM or OpenSSH format, without a passphrase. Either this or the password is needed.</param>
public sealed record SftpConnection(
    string Host, string User, string? Fingerprint = null, string? Folder = null, int Port = 22,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Password = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? PrivateKey = null) : Connection
{
    [JsonIgnore]
    public override string Place => Folder is { Length: > 0 } ? $"{Host}:{Folder}" : Host;

    [JsonIgnore]
    public override bool HasSecret => Password is not null || PrivateKey is not null;

    public override Connection WithoutSecret() => this with { Password = null, PrivateKey = null };

    public override Connection WithSecretOf(Connection old) => old is SftpConnection sftp ? this with { Password = sftp.Password, PrivateKey = sftp.PrivateKey } : this;
}

/// <summary>Moves files that haven't changed for long to another storage. Everything works as before, but reading one takes longer.</summary>
/// <param name="Connection">Name of one of the project's connections. From then on it holds the only copy of these files.</param>
/// <param name="AfterDays">Days since the file was stored.</param>
/// <param name="Prefix">Only files whose path starts with this.</param>
/// <param name="To">Start of the paths there.</param>
/// <param name="MinBytes">Smaller files stay here.</param>
public sealed record ColdSettings(string Connection, int AfterDays = 90, string? Prefix = null, string? To = null, long MinBytes = 65536);

/// <param name="Settings">Null if it was turned off and files are still coming back.</param>
public sealed record ColdInfo(ColdSettings? Settings, long Files, long Bytes, string? Problem = null);

/// <summary>Where a project gets files it doesn't have. They are stored in the project the first time someone asks for them.</summary>
/// <param name="Connection">Name of one of the project's connections.</param>
/// <param name="Prefix">Only for paths that start with this; for all if empty.</param>
/// <param name="From">Takes the place of Prefix at the start of the path there.</param>
public sealed record OriginSettings(string Connection, string? Prefix = null, string? From = null);

/// <summary>A connection as it is shown: never with its secret.</summary>
public sealed record ProjectConnection(string Name, Connection Settings, DateTimeOffset Created);

public enum TransferKind
{
    /// <summary>From the connection to the project.</summary>
    Import,
    /// <summary>From the project to the connection.</summary>
    Export,
}

/// <summary>What to do with files that the target already has.</summary>
public enum ExistingFiles
{
    /// <summary>Copy those that changed.</summary>
    Update,
    Skip,
    Replace,
}

public enum TransferState
{
    Waiting,
    Running,
    Completed,
    /// <summary>It stopped before the end; Error says why.</summary>
    Failed,
    Canceled,
}

/// <param name="Connection">Name of the connection.</param>
/// <param name="From">Copies what starts with this; everything if empty.</param>
/// <param name="To">Takes the place of From at the start of each path.</param>
public sealed record CreateTransfer(
    TransferKind Kind, string Connection, string? From = null, string? To = null, ExistingFiles Existing = ExistingFiles.Update);

/// <param name="Backup">Name of the backup that started it.</param>
/// <param name="Bytes">Size of the copied files.</param>
/// <param name="Skipped">Files the target already had.</param>
/// <param name="Failures">The first of the files that could not be copied, with the reasons.</param>
public sealed record TransferInfo(
    Guid Id, TransferKind Kind, string Connection, string From, string To, ExistingFiles Existing, TransferState State,
    DateTimeOffset Created, DateTimeOffset? Finished, long Copied, long Bytes, long Skipped, long Failed, string? Error, IReadOnlyList<TransferFailure> Failures,
    string? Backup = null);

public enum BackupInterval
{
    Hourly,
    Daily,
    Weekly,
}

/// <summary>An export that runs by itself. It copies what is new or changed and never deletes anything.</summary>
/// <param name="Connection">Name of the connection.</param>
/// <param name="From">Only files that start with this; everything if empty.</param>
/// <param name="To">Takes the place of From at the start of each path.</param>
/// <param name="Hour">For Daily and Weekly, in UTC: 0 to 23.</param>
/// <param name="Day">For Weekly.</param>
public sealed record BackupSettings(
    string Connection, BackupInterval Interval, string? From = null, string? To = null, int Hour = 0, DayOfWeek Day = DayOfWeek.Sunday);

/// <param name="LastCompleted">When the last one began that copied everything.</param>
/// <param name="Next">Null while one is running.</param>
/// <param name="Last">The last one or the one that is running, as long as it is in the list of transfers.</param>
public sealed record BackupInfo(
    string Name, BackupSettings Settings, DateTimeOffset Created, DateTimeOffset? LastCompleted, DateTimeOffset? Next, TransferInfo? Last);

/// <param name="Problem">Why the last backup is not complete.</param>
public sealed record BackupProblem(string Project, string Backup, string Problem, DateTimeOffset? LastCompleted);

public sealed record TransferFailure(string Path, string Reason);

/// <summary>Changes to a project; what is null stays as it is.</summary>
/// <param name="PublicPaths">Replaces the list. An empty path makes everything public.</param>
/// <param name="Limits">Replaces all limits.</param>
/// <param name="Rules">Replaces the list.</param>
/// <param name="StorePngAsJxl">
/// PNGs are stored as JPEG XL without loss. That changes their hash, length and type. Who doesn't accept JPEG XL still
/// gets a PNG with the same pixels, but not the same bytes. Turning it off leaves the files as they are.
/// </param>
/// <param name="Videos">Replaces the settings. With Enabled false, videos are not processed any more.</param>
public sealed record UpdateProject(string? Name = null, IReadOnlyList<string>? PublicPaths = null, ProjectLimits? Limits = null, VersionSettings? Versions = null,
    IReadOnlyList<PathRule>? Rules = null, bool? StorePngAsJxl = null, VideoSettings? Videos = null);

/// <summary>
/// All settings of a project but those with secrets: keys, connections, webhooks and the CDN. What is missing is
/// turned off when it is applied; only a missing name stays as it is.
/// </summary>
/// <param name="Limits">Only the server's admin key can change them.</param>
/// <param name="Backups">By name. Their connections must exist already, as those of origin and cold.</param>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)] // A typing error must not turn something off.
public sealed record ProjectConfig(
    string? Name = null, IReadOnlyList<string>? PublicPaths = null, VersionSettings? Versions = null, ProjectLimits? Limits = null, IReadOnlyList<PathRule>? Rules = null,
    IReadOnlyDictionary<string, ImagePreset>? Presets = null, OriginSettings? Origin = null, ColdSettings? Cold = null, IReadOnlyDictionary<string, BackupSettings>? Backups = null,
    bool? StorePngAsJxl = null, VideoSettings? Videos = null);

/// <param name="Changes">The parts that are different now, or would be with dryRun, such as "presets".</param>
public sealed record ConfigResult(IReadOnlyList<string> Changes, ProjectConfig Config);

/// <param name="Sha256">Hash of the content; also the ETag.</param>
/// <param name="StoredLength">Bytes on the drive; less than Length if the file is compressed.</param>
/// <param name="Cold">In cold storage: reading it takes longer the first time.</param>
/// <param name="PublicUrl">For public files: an address that always shows this content, so caches can keep it forever.</param>
/// <param name="SentSha256">Hash of what was uploaded, if that is not what is stored: private data was removed from it. Null if it is.</param>
public sealed record FileInfo(
    string Path, string ContentType, long Length, long StoredLength, string Sha256, DateTimeOffset Modified, string? PublicUrl = null, bool Cold = false,
    string? SentSha256 = null);

public enum ImageFit
{
    /// <summary>The whole image, as large as it fits.</summary>
    Inside,
    /// <summary>Exactly Width × Height; what sticks out is cropped.</summary>
    Cover,
}

/// <summary>Which part of the image cropping keeps.</summary>
public enum ImagePosition
{
    Center,
    Top,
    Bottom,
    Left,
    Right,
}

public enum ImageFormat
{
    Jxl,
    Avif,
    WebP,
}

/// <summary>A version of images that can be requested by name. Images are never enlarged.</summary>
/// <param name="Quality">1 to 100; about 78 if null.</param>
/// <param name="Formats">
/// Formats to send to browsers that accept them, best first; all if null. Others get JPEG, or PNG for images with transparency.
/// </param>
/// <param name="Animated">Keeps animations, as WebP or GIF whatever the formats are. Otherwise only their first image is used.</param>
/// <param name="Early">Processes new images right after the upload instead of on the first request.</param>
/// <param name="Prefix">Only for images whose path starts with this, for example "avatars/"; for all if null.</param>
public sealed record ImagePreset(
    int? Width = null, int? Height = null, ImageFit Fit = ImageFit.Inside, ImagePosition Position = ImagePosition.Center,
    int? Quality = null, IReadOnlyList<ImageFormat>? Formats = null, bool Animated = false, bool Early = false, string? Prefix = null)
{
    public bool IsFor(string path) => Prefix is null || path.StartsWith(Prefix, StringComparison.Ordinal);
}

/// <summary>What cropping keeps in view, from 0 to 1 of the width and height of the upright image.</summary>
public sealed record FocusPoint(double X, double Y);

/// <param name="Width">Size when shown upright.</param>
/// <param name="ThumbHash">A tiny blurred version in Base64, to show while the image loads; see evanw.github.io/thumbhash.</param>
/// <param name="Focus">Takes the place of the position in presets that crop.</param>
/// <param name="Urls">For public files: the address for each preset. Safe to cache forever.</param>
public sealed record ImageInfo(string Path, int Width, int Height, string ThumbHash, IReadOnlyDictionary<string, string>? Urls = null, FocusPoint? Focus = null);

/// <param name="Length">Size of the whole file, if known. Used to pick a drive and the part size.</param>
/// <param name="PartSize">Bytes per part; chosen by the server if null.</param>
public sealed record CreateUpload(string Path, string? ContentType = null, long? Length = null, long? PartSize = null);

/// <summary>An upload in parts. Send part 1, 2, … with exactly PartSize bytes each, except for the last.</summary>
/// <param name="Parts">The parts that have arrived. After an interruption, send only the others.</param>
public sealed record UploadInfo(
    Guid Id, string Path, string ContentType, long PartSize, DateTimeOffset Expires, IReadOnlyList<UploadPartInfo> Parts);

public sealed record UploadPartInfo(int Number, long Length);

/// <param name="Sha256">If given, the finished file must have this hash.</param>
public sealed record CompleteUpload(string? Sha256 = null);

/// <param name="ExpiresIn">Lifetime in seconds.</param>
public sealed record SignParts(int ExpiresIn);

/// <param name="Url">Replace "{part}" with the part's number.</param>
public sealed record SignedPartsUrl(string Url, DateTimeOffset Expires);

/// <param name="Files">Files in path order.</param>
/// <param name="Folders">With delimiter=/: the folders on this level, each ending in "/".</param>
/// <param name="Next">Cursor of the next page; null on the last one.</param>
public sealed record FileList(IReadOnlyList<FileInfo> Files, IReadOnlyList<string> Folders, string? Next);

/// <param name="Prefix">Limits the key to paths starting with this.</param>
public sealed record CreateKey(string Name, KeyScope Scope, string? Prefix);

public sealed record KeyInfo(string Id, string Name, KeyScope Scope, string? Prefix, DateTimeOffset Created);

/// <param name="Secret">Shown only once.</param>
public sealed record CreatedKey(KeyInfo Key, string Secret);

public sealed record SigningKeyInfo(string Id, DateTimeOffset Created);

/// <param name="Secret">For signing URLs in your own backend. Shown only once.</param>
public sealed record CreatedSigningKey(SigningKeyInfo Key, string Secret);

/// <param name="Method">GET (includes HEAD) or PUT.</param>
/// <param name="Path">The file, or with IsPrefix the start of the paths the signature covers.</param>
/// <param name="ExpiresIn">Lifetime in seconds.</param>
/// <param name="MaxLength">PUT only: largest upload in bytes.</param>
/// <param name="ContentType">PUT only: the Content-Type the upload must have.</param>
/// <param name="Version">GET of a single file only: an older version instead of the current file.</param>
/// <param name="IfNew">PUT only: the upload fails with status 412 if there is a file already. So the URL can't replace what was uploaded with it.</param>
public sealed record SignRequest(
    string Method, string Path, int ExpiresIn, bool IsPrefix = false, long? MaxLength = null, string? ContentType = null, ulong? Version = null, bool IfNew = false);

public sealed record SignedUrl(string Url, DateTimeOffset Expires);

public sealed record ServerStats(
    DateTimeOffset Started, IReadOnlyList<DriveInfo> Drives, IReadOnlyList<TrafficMinute> Traffic, int Projects, long Files, long Bytes, long StoredBytes,
    StorageCare Care, IReadOnlyList<BackupProblem>? BackupProblems = null, IReadOnlyList<OperationStats>? Operations = null,
    IReadOnlyList<ServerProblem>? Problems = null, ServerLoad? Load = null,
    SavingsInfo? Saved = null, long OldVersions = 0, long OldVersionBytes = 0, long OldVersionStoredBytes = 0, BackgroundWork? Work = null);

/// <summary>Since the start.</summary>
/// <param name="TrafficSavedBytes">Files that were sent compressed, as they are stored, would have been this much larger.</param>
/// <param name="Compacted">Segments that were freed because most in them was deleted.</param>
/// <param name="CopiedBytes">Written again for that, because it was still needed.</param>
/// <param name="FreedBytes">Space that this brought.</param>
/// <param name="ErasedBytes">Old deleted data that was overwritten where it was.</param>
public sealed record BackgroundWork(long TrafficSavedBytes, long Compacted, long CopiedBytes, long FreedBytes, long ErasedBytes);

/// <summary>Something that someone should look after.</summary>
/// <param name="Kind">missing, failed or full (a drive), damaged, backup, cold, webhook, cdn, limit (90% of it used) or secrets (not encrypted).</param>
/// <param name="Project">Slug of the project it belongs to, if any.</param>
public sealed record ServerProblem(string Kind, string Text, string? Project = null);

/// <param name="Time">When this was measured, to compare it with an earlier answer.</param>
/// <param name="CpuSeconds">Processor time used since the start, without the image workers.</param>
/// <param name="MemoryBytes">Without the image workers.</param>
/// <param name="Running">Requests for files that are being answered.</param>
/// <param name="ImagesCached">Since the start: answered from the cache.</param>
/// <param name="ImagesWaiting">Being processed or waiting for a worker.</param>
public sealed record ServerLoad(
    DateTimeOffset Time, double CpuSeconds, int Processors, long MemoryBytes, long Running, long ImagesCached, long ImagesProcessed, long ImagesFailed, int ImagesWaiting);

/// <summary>One day (UTC) of a project or of the whole server. Only the latter has errors and response times.</summary>
/// <param name="Files">At the end of the day; null if not known.</param>
/// <param name="Bytes">Their size before compression, at the end of the day; null if not known.</param>
/// <param name="StoredBytes">The same after compression.</param>
public sealed record UsageDay(DateOnly Day, long Requests, long BytesReceived, long BytesSent, long? Files, long? Bytes,
    long? Errors = null, double? Median = null, double? P95 = null, long? StoredBytes = null);

/// <param name="Days">Of the whole server, today last. With projects that are deleted by now.</param>
/// <param name="Projects">Each project over the same days, the one that sent most first.</param>
public sealed record ServerUsage(IReadOnlyList<UsageDay> Days, IReadOnlyList<ProjectUsage> Projects);

public sealed record ProjectUsage(string Project, string Name, long Requests, long BytesReceived, long BytesSent);

/// <param name="Copies">On how many drives each file should be.</param>
/// <param name="MissingCopies">Files that are on fewer working drives than that.</param>
/// <param name="CheckedFiles">In the check that is running, or else in the last one.</param>
/// <param name="Damaged">Files without any good copy.</param>
public sealed record StorageCare(
    int Copies, long MissingCopies, DateTimeOffset? CheckStarted, DateTimeOffset? CheckFinished, bool Checking, long CheckedFiles, long RepairedCopies,
    IReadOnlyList<DamagedFileInfo> Damaged, bool Balancing = false, long BalancedFiles = 0);

public sealed record DamagedFileInfo(string Project, string Path);

/// <param name="DeadBytes">Bytes in segments that belong to deleted or replaced files.</param>
/// <param name="Files">Files and older versions with a copy here.</param>
/// <param name="Uploads">Unfinished uploads here; a drive can't be removed before they end.</param>
/// <param name="Removable">It is empty and can be taken out while the server is stopped.</param>
public sealed record DriveInfo(
    Guid Id, string Path, bool Healthy, string? Error, long TotalBytes, long FreeBytes,
    int Segments, long SegmentBytes, long DeadBytes, long LargeFileBytes, bool Missing = false,
    long Files = 0, int Uploads = 0, bool Emptying = false, bool Removable = false, string? EmptyingProblem = null);

/// <param name="Emptying">Move its files to the other drives and store nothing new on it.</param>
public sealed record UpdateDrive(bool Emptying);

/// <param name="Errors">Those the server is to blame for.</param>
/// <param name="Median">Half of the requests took no longer than this, in milliseconds. Null without requests.</param>
/// <param name="P95">The same for 95% of them.</param>
// Hours come in the same form.
public sealed record TrafficMinute(DateTimeOffset Time, long Requests, long Errors, long BytesIn, long BytesOut, double? Median = null, double? P95 = null);

/// <summary>Requests for files in the last hour.</summary>
/// <param name="Name">Read, Write, Delete, Image or Batch.</param>
/// <param name="Refused">Answered with 4xx, or given up by the client.</param>
/// <param name="Errors">Answered with 5xx.</param>
/// <param name="Median">In milliseconds, until all of the content was sent; so it depends on the client's connection too.</param>
public sealed record OperationStats(string Name, long Requests, long Refused, long Errors, double? Median, double? P95);

public enum UpdateState
{
    /// <summary>Asked for, but the updater has not started yet.</summary>
    Waiting,
    Downloading,
    /// <summary>The server stops, and the new version starts.</summary>
    Installing,
    Completed,
    /// <summary>The version from before runs, unless Error says otherwise.</summary>
    Failed,
}

/// <param name="From">The version from before.</param>
public sealed record UpdateStatus(string Version, string? From, UpdateState State, DateTimeOffset Changed, string? Error = null);

/// <param name="Notes">As GitHub has them, in Markdown. They are not signed, so show them as text only.</param>
/// <param name="ChangesData">It stores something in another way, so the version from before can't be used again.</param>
public sealed record ReleaseInfo(string Version, DateTimeOffset Published, string Notes, string Url, bool ChangesData);

/// <param name="Version">The one that runs.</param>
/// <param name="Newer">Only if it was asked to check, and there is one.</param>
/// <param name="Obstacle">Why the server can't install it by itself, and what to do instead. Null if it can.</param>
/// <param name="Warnings">What to know before the update. It then has to be confirmed.</param>
/// <param name="Status">Of the last update; null if there was none.</param>
public sealed record UpdateInfo(string Version, ReleaseInfo? Newer, string? Obstacle, IReadOnlyList<string> Warnings, UpdateStatus? Status);

/// <param name="Confirmed">The warnings were read.</param>
public sealed record StartUpdate(string Version, bool Confirmed = false);

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UseStringEnumConverter = true,
    AllowOutOfOrderMetadataProperties = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(ApiError))]
[JsonSerializable(typeof(IdentityInfo))]
[JsonSerializable(typeof(CreateProject))]
[JsonSerializable(typeof(IReadOnlyList<ProjectInfo>))]
[JsonSerializable(typeof(UpdateProject))]
[JsonSerializable(typeof(ImagePreset))]
[JsonSerializable(typeof(ImageInfo))]
[JsonSerializable(typeof(FocusPoint))]
[JsonSerializable(typeof(BatchRequest))]
[JsonSerializable(typeof(BatchResponse))]
[JsonSerializable(typeof(FolderRequest))]
[JsonSerializable(typeof(FolderResult))]
[JsonSerializable(typeof(Connection))]
[JsonSerializable(typeof(IReadOnlyList<ProjectConnection>))]
[JsonSerializable(typeof(CreateTransfer))]
[JsonSerializable(typeof(IReadOnlyList<TransferInfo>))]
[JsonSerializable(typeof(FileList))]
[JsonSerializable(typeof(FileVersionList))]
[JsonSerializable(typeof(PurgeResult))]
[JsonSerializable(typeof(BackupSettings))]
[JsonSerializable(typeof(IReadOnlyList<BackupInfo>))]
[JsonSerializable(typeof(UpdateDrive))]
[JsonSerializable(typeof(OriginSettings))]
[JsonSerializable(typeof(ColdSettings))]
[JsonSerializable(typeof(EventBatch))]
[JsonSerializable(typeof(IReadOnlyList<WebhookInfo>))]
[JsonSerializable(typeof(CdnInfo))]
[JsonSerializable(typeof(CdnTest))]
[JsonSerializable(typeof(UsageInfo))]
[JsonSerializable(typeof(IReadOnlyList<UsageDay>))]
[JsonSerializable(typeof(ServerUsage))]
[JsonSerializable(typeof(ProjectConfig))]
[JsonSerializable(typeof(ConfigResult))]
[JsonSerializable(typeof(IReadOnlyList<TrafficMinute>))]
[JsonSerializable(typeof(CreateUpload))]
[JsonSerializable(typeof(IReadOnlyList<UploadInfo>))]
[JsonSerializable(typeof(CompleteUpload))]
[JsonSerializable(typeof(SignParts))]
[JsonSerializable(typeof(SignedPartsUrl))]
[JsonSerializable(typeof(CreateKey))]
[JsonSerializable(typeof(IReadOnlyList<KeyInfo>))]
[JsonSerializable(typeof(CreatedKey))]
[JsonSerializable(typeof(IReadOnlyList<SigningKeyInfo>))]
[JsonSerializable(typeof(CreatedSigningKey))]
[JsonSerializable(typeof(SignRequest))]
[JsonSerializable(typeof(SignedUrl))]
[JsonSerializable(typeof(VideoInfo))]
[JsonSerializable(typeof(VideoQueue))]
[JsonSerializable(typeof(ServerStats))]
[JsonSerializable(typeof(UpdateInfo))]
[JsonSerializable(typeof(StartUpdate))]
public sealed partial class ZefirinJson : JsonSerializerContext;
