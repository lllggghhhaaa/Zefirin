using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Zefirin.Contracts;
using Zefirin.Storage;

namespace Zefirin.Server;

public sealed record Project(
    Guid Id, string Slug, string Name, DateTimeOffset Created, IReadOnlyList<ApiKey> Keys, IReadOnlyList<SigningKey> SigningKeys,
    IReadOnlyList<string>? PublicPaths = null, IReadOnlyDictionary<string, ImagePreset>? Presets = null,
    ProjectLimits? Limits = null, IReadOnlyDictionary<string, StoredConnection>? Connections = null, VersionSettings? Versions = null,
    IReadOnlyDictionary<string, BackupJob>? Backups = null,
    IReadOnlyDictionary<string, StoredWebhook>? Webhooks = null, CdnSettings? Cdn = null, OriginSettings? Origin = null,
    ImmutableDictionary<string, StoredFocus>? Focus = null, IReadOnlyList<PathRule>? Rules = null, ColdSettings? Cold = null, bool StorePngAsJxl = false,
    VideoSettings? Videos = null)
{
    /// <summary>Null if none is set for this content.</summary>
    public FocusPoint? FocusOf(Storage.FileEntry file) => Focus?.GetValueOrDefault(file.Path) is { } focus && focus.Sha256 == file.Hash.ToString() ? focus.Point : null;

    [JsonIgnore]
    public Storage.Quota? Quota => Limits is { MaxBytes: null, MaxFiles: null } or null ? null : new(Limits.MaxBytes, Limits.MaxFiles);

    [JsonIgnore]
    public Storage.KeepPolicy? KeepPolicy => Versions is null ? null : new(TimeSpan.FromDays(Versions.KeepDays), Versions.MaxVersions ?? int.MaxValue, Limits?.MaxBytes);

    /// <summary>What to do with videos and audio at this path; null for nothing.</summary>
    public VideoSettings? VideosAt(string path)
    {
        if (Videos is not { Rules: { } rules } settings) return Videos;
        if (rules.Where(r => path.StartsWith(r.Prefix, StringComparison.Ordinal)).MaxBy(r => r.Prefix.Length) is not { } rule) return settings;
        return rule.Enabled == false ? null : settings with
        {
            Replace = rule.Replace ?? settings.Replace, ReplaceHdr = rule.ReplaceHdr ?? settings.ReplaceHdr, Early = rule.Early ?? settings.Early, Av1Views = rule.Av1Views ?? settings.Av1Views,
        };
    }

    /// <summary>
    /// Whether an upload whose smaller video is known already may get that one at once. Not if it could be one of HDR
    /// from another path, and those stay here.
    /// </summary>
    public bool AcceptsConverted(string path) =>
        VideosAt(path) is { Replace: true } settings && (settings.ReplaceHdr || Videos is { ReplaceHdr: false } all && all.Rules?.Any(r => r.ReplaceHdr == true) != true);

    public bool IsPublic(string path) => PublicPaths?.Any(p => path.StartsWith(p, StringComparison.Ordinal)) == true;
}

/// <param name="Sha256">Of the image it was set for: in another one it would point anywhere.</param>
public sealed record StoredFocus(FocusPoint Point, string Sha256);

/// <param name="Secret">Signs what is sent.</param>
public sealed record StoredWebhook(WebhookSettings Settings, string Secret, DateTimeOffset Created);

/// <param name="Settings">With the secret.</param>
public sealed record StoredConnection(Connection Settings, DateTimeOffset Created);

/// <param name="LastStarted">Null if it never ran.</param>
/// <param name="LastTransfer">The transfer of that time.</param>
/// <param name="LastCompleted">When the last one began that copied everything.</param>
public sealed record BackupJob(
    BackupSettings Settings, DateTimeOffset Created, DateTimeOffset? LastStarted = null, Guid? LastTransfer = null, DateTimeOffset? LastCompleted = null);

/// <param name="Hash">SHA-256 of the secret; the secret itself is not kept.</param>
public sealed record ApiKey(string Id, string Name, string Hash, KeyScope Scope, string? Prefix, DateTimeOffset Created);

public sealed record SigningKey(string Id, string Secret, DateTimeOffset Created);

/// <summary>What catalog.json held before there was a database.</summary>
public sealed record CatalogData(IReadOnlyList<Guid> Drives, IReadOnlyList<Project> Projects, long Version = 0);

[JsonSourceGenerationOptions(UseStringEnumConverter = true, AllowOutOfOrderMetadataProperties = true)]
[JsonSerializable(typeof(CatalogData))]
[JsonSerializable(typeof(Project))]
[JsonSerializable(typeof(ApiKey))]
internal sealed partial class CatalogJson : JsonSerializerContext;

/// <summary>
/// Projects and keys. All of them are in memory too, and requests read only that, so checking a key or signature never
/// waits. A change writes only what is different to the database.
/// </summary>
public sealed class Catalog : IDisposable
{
    private readonly string _adminKey;
    private readonly BlobHash _adminHash;
    private readonly ILogger _logger;
    private readonly SecretBox _secrets;
    private readonly bool _ownAdminKey;
    private readonly Lock _lock = new(); // For changes.
    private readonly ConcurrentDictionary<Guid, Project> _byId = new();
    private readonly ConcurrentDictionary<string, Guid> _bySlug = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<BlobHash, (Guid Project, ApiKey Key)> _byKeyHash = new();
    private volatile IReadOnlyList<Project>? _projects;

    private Catalog(Database database, string adminKey, bool ownAdminKey, SecretBox secrets, ILogger logger)
    {
        (Database, _ownAdminKey, _secrets, _logger) = (database, ownAdminKey, secrets, logger);
        (_adminKey, _adminHash) = (adminKey, HashSecret(adminKey));
        Drives = [.. (database.Setting("drives") ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries).Select(Guid.Parse)];

        var keys = database.Read("SELECT project, data FROM keys", r => (Project: Guid.Parse(r.GetString(0)), Key: JsonSerializer.Deserialize(r.GetString(1), CatalogJson.Default.ApiKey)!))
            .ToLookup(k => k.Project, k => k.Key);
        var focus = database.Read("SELECT project, path, x, y, sha256 FROM focus", r => (Project: Guid.Parse(r.GetString(0)), Path: r.GetString(1), Focus: new StoredFocus(new FocusPoint(r.GetDouble(2), r.GetDouble(3)), r.GetString(4))))
            .ToLookup(f => f.Project);
        foreach (var data in database.Read("SELECT data FROM projects", r => r.GetString(0)))
        {
            var project = secrets.Unlock(JsonNode.Parse(data)!).Deserialize(CatalogJson.Default.Project)!;
            Show(null, project with
            {
                Keys = [.. keys[project.Id].OrderBy(k => k.Created)],
                Focus = focus.Contains(project.Id) ? focus[project.Id].ToImmutableDictionary(f => f.Path, f => f.Focus, StringComparer.Ordinal) : null,
            });
        }
    }

    /// <summary>For other data about projects.</summary>
    internal Database Database { get; }

    /// <summary>Oldest first.</summary>
    public IReadOnlyList<Project> Projects => _projects ?? Sort();

    /// <summary>The drives that belong to this server.</summary>
    public IReadOnlyList<Guid> Drives { get; private set; }

    private IReadOnlyList<Project> Sort()
    {
        lock (_lock) return _projects = [.. _byId.Values.OrderBy(p => p.Created).ThenBy(p => p.Id)];
    }

    /// <summary>Reads the newest catalog in these folders, or begins a new one. Nothing is written before UseFolders, except a new admin key.</summary>
    /// <param name="adminKey">Null for the one in the file admin.key, which is created if there is none.</param>
    internal static Catalog Open(IReadOnlyList<string> folders, ILogger logger, SecretBox? secrets = null, string? adminKey = null, IReadOnlyList<Action<Database.Change>>? steps = null)
    {
        secrets ??= new SecretBox(null);
        var database = Database.Open(folders, logger, steps);
        try
        {
            if (database is null)
            {
                database = Database.Create(logger);
                if (OldFiles.Read(folders, secrets, database, logger) is { } old)
                {
                    database.Write(change =>
                    {
                        WriteDrives(change, old.Drives);
                        change.Run("INSERT INTO meta VALUES('secrets', $key)", ("$key", secrets.KeyId));
                        foreach (var project in old.Projects) Write(change, secrets, null, project);
                    });
                }
            }

            if (adminKey is not null) return new Catalog(database, adminKey, true, secrets, logger);

            var adminPath = folders.Select(f => Path.Combine(f, "admin.key")).FirstOrDefault(File.Exists);
            if (adminPath is null)
            {
                Directory.CreateDirectory(folders[0]);
                adminPath = Path.Combine(folders[0], "admin.key");
                WriteDurably(adminPath, Encoding.UTF8.GetBytes(NewSecret("cba")));
                // The path only: logs end up in places keys must not.
                logger.LogInformation("Created the admin key in {Path}", adminPath);
            }

            return new Catalog(database, File.ReadAllText(adminPath).Trim(), false, secrets, logger);
        }
        catch
        {
            database?.Dispose();
            throw;
        }
    }

    /// <summary>From now on everything is kept in all these folders. Call it once the drives are locked.</summary>
    public void UseFolders(IReadOnlyList<string> folders)
    {
        lock (_lock)
        {
            // Copies cost space, so there is one only for those who have backups.
            var hasBackups = _byId.Values.Any(p => p.Backups is { Count: > 0 });
            if (Database.UpgradedFrom is { } format && !hasBackups)
                _logger.LogWarning("The database is upgraded from format {Old} to {New}. No project has a backup, so no copy is kept, and earlier versions of Zefirin can't be used any more", format, Database.NewestFormat);
            var usable = Database.UseFolders(folders, keepOlder: hasBackups);
            foreach (var folder in usable)
            {
                try
                {
                    var path = Path.Combine(folder, "admin.key");
                    if (!_ownAdminKey && (!File.Exists(path) || File.ReadAllText(path).Trim() != _adminKey)) WriteDurably(path, Encoding.UTF8.GetBytes(_adminKey));
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    _logger.LogError(e, "The admin key can't be kept in {Folder}", folder);
                }
            }

            OldFiles.PutAside(usable, _logger);
            if (Database.Setting("secrets") == _secrets.KeyId) return;

            // Encrypted with another key until now, or not at all.
            Database.Write(change =>
            {
                foreach (var project in _byId.Values) WriteProject(change, _secrets, project);
                change.Run("INSERT OR REPLACE INTO meta VALUES('secrets', $key)", ("$key", _secrets.KeyId));
            });
            Database.Compact();
        }
    }

    public Project? Find(string slug) => _bySlug.TryGetValue(slug, out var id) ? Find(id) : null;

    public Project? Find(Guid id) => _byId.GetValueOrDefault(id);

    /// <param name="hash">Of the secret, from HashSecret.</param>
    public bool IsAdmin(BlobHash hash) => CryptographicOperations.FixedTimeEquals(
        MemoryMarshal.AsBytes(new ReadOnlySpan<BlobHash>(in hash)), MemoryMarshal.AsBytes(new ReadOnlySpan<BlobHash>(in _adminHash)));

    /// <param name="hash">Of the secret, from HashSecret.</param>
    public (Project Project, ApiKey Key)? FindKey(BlobHash hash) => _byKeyHash.TryGetValue(hash, out var found) && Find(found.Project) is { } project ? (project, found.Key) : null;

    public void SetDrives(IReadOnlyList<Guid> drives)
    {
        lock (_lock)
        {
            if (Drives.Order().SequenceEqual(drives.Order())) return;
            Database.Write(change => WriteDrives(change, drives));
            Drives = drives;
        }
    }

    /// <summary>Null if the slug is taken.</summary>
    public Project? Create(string slug, string name)
    {
        lock (_lock)
        {
            if (Find(slug) is not null) return null;
            var project = new Project(Guid.CreateVersion7(), slug, name, DateTimeOffset.UtcNow, [], [NewSigningKey()]);
            Save(null, project);
            return project;
        }
    }

    public void Remove(Guid id)
    {
        lock (_lock)
        {
            Database.Write(change =>
            {
                change.Run("DELETE FROM projects WHERE id = $id", ("$id", id.ToString()));
                foreach (var table in new[] { "keys", "focus", "usage", "days", "sizes", "transfers", "videos", "views" }) change.Run($"DELETE FROM {table} WHERE project = $id", ("$id", id.ToString()));
            });
            if (!_byId.TryRemove(id, out var project)) return;
            _bySlug.TryRemove(project.Slug, out _);
            foreach (var key in project.Keys) Hide(key);
            _projects = null;
        }
    }

    /// <summary>Applies a change to the current version of a project; false if it is gone or the change returns null.</summary>
    public bool Update(Guid id, Func<Project, Project?> change)
    {
        lock (_lock)
        {
            if (Find(id) is not { } current || change(current) is not { } changed) return false;
            Save(current, changed);
            return true;
        }
    }

    private void Save(Project? current, Project changed)
    {
        Database.Write(change => Write(change, _secrets, current, changed));
        Show(current, changed);
    }

    private void Show(Project? current, Project changed)
    {
        _byId[changed.Id] = changed;
        _bySlug[changed.Slug] = changed.Id;
        foreach (var key in current?.Keys.Except(changed.Keys) ?? []) Hide(key);
        foreach (var key in changed.Keys.Except(current?.Keys ?? []))
            if (BlobHash.TryParse(key.Hash, out var hash)) _byKeyHash[hash] = (changed.Id, key);
        _projects = null;
    }

    private void Hide(ApiKey key)
    {
        if (BlobHash.TryParse(key.Hash, out var hash)) _byKeyHash.TryRemove(hash, out _);
    }

    /* ---- In the database ---- */

    private static void WriteDrives(Database.Change change, IReadOnlyList<Guid> drives) =>
        change.Run("INSERT OR REPLACE INTO meta VALUES('drives', $drives)", ("$drives", string.Join(',', drives)));

    /// <summary>Only what is different.</summary>
    private static void Write(Database.Change change, SecretBox secrets, Project? current, Project changed)
    {
        var id = changed.Id.ToString();
        if (current is null || current with { Keys = changed.Keys, Focus = changed.Focus } != changed) WriteProject(change, secrets, changed);

        foreach (var key in current?.Keys.Except(changed.Keys) ?? [])
            change.Run("DELETE FROM keys WHERE project = $project AND id = $id", ("$project", id), ("$id", key.Id));
        foreach (var key in changed.Keys.Except(current?.Keys ?? []))
            change.Run("INSERT OR REPLACE INTO keys VALUES($project, $id, $data)", ("$project", id), ("$id", key.Id), ("$data", JsonSerializer.Serialize(key, CatalogJson.Default.ApiKey)));

        if (ReferenceEquals(current?.Focus, changed.Focus)) return;
        var (before, after) = (current?.Focus ?? NoFocus, changed.Focus ?? NoFocus);
        foreach (var path in before.Keys.Where(p => !after.ContainsKey(p)))
            change.Run("DELETE FROM focus WHERE project = $project AND path = $path", ("$project", id), ("$path", path));
        foreach (var (path, focus) in after.Where(f => before.GetValueOrDefault(f.Key) != f.Value))
            change.Run("INSERT OR REPLACE INTO focus VALUES($project, $path, $x, $y, $sha256)", ("$project", id), ("$path", path), ("$x", focus.Point.X), ("$y", focus.Point.Y), ("$sha256", focus.Sha256));
    }

    private static readonly ImmutableDictionary<string, StoredFocus> NoFocus = ImmutableDictionary.Create<string, StoredFocus>(StringComparer.Ordinal);

    // Keys and focus points have tables of their own, so that one more doesn't write all others again.
    private static void WriteProject(Database.Change change, SecretBox secrets, Project project) => change.Run(
        "INSERT OR REPLACE INTO projects VALUES($id, $data)", ("$id", project.Id.ToString()),
        ("$data", secrets.Lock(JsonSerializer.SerializeToNode(project with { Keys = [], Focus = null }, CatalogJson.Default.Project)!).ToJsonString()));

    public void Dispose() => Database.Dispose();

    public static (ApiKey Key, string Secret) NewKey(CreateKey request)
    {
        var secret = NewSecret("cb");
        return (new ApiKey(NewId(), request.Name, HashSecret(secret).ToString(), request.Scope, request.Prefix, DateTimeOffset.UtcNow), secret);
    }

    public static SigningKey NewSigningKey() => new(NewId(), NewSecret("cbs"), DateTimeOffset.UtcNow);

    // Written beside the old file and then swapped, so a crash leaves one of the two complete.
    internal static void WriteDurably(string path, byte[] bytes)
    {
        var options = new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        using (var file = new FileStream(path + ".tmp", options))
        {
            file.Write(bytes);
            file.Flush(flushToDisk: true);
        }

        File.Move(path + ".tmp", path, overwrite: true);
        Storage.Folders.Flush(Path.GetDirectoryName(path)!);
    }

    private static string NewId() => RandomNumberGenerator.GetHexString(12, lowercase: true);

    private static string NewSecret(string kind) => $"{kind}_{RandomNumberGenerator.GetHexString(64, lowercase: true)}";

    public static BlobHash HashSecret(ReadOnlySpan<char> secret)
    {
        // Ours are much shorter, but anything may be sent as one.
        var size = Encoding.UTF8.GetMaxByteCount(secret.Length);
        var bytes = size <= 512 ? stackalloc byte[512] : new byte[size];
        Span<byte> hash = stackalloc byte[BlobHash.Size];
        SHA256.HashData(bytes[..Encoding.UTF8.GetBytes(secret, bytes)], hash);
        return BlobHash.Read(hash);
    }
}
