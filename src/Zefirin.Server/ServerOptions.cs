using Zefirin.Storage;

namespace Zefirin.Server;

/// <summary>The "Zefirin" section of the configuration.</summary>
public sealed class ServerOptions
{
    /// <summary>Folders to store in, one per physical drive. Relative ones start at the content root.</summary>
    public List<string> Drives { get; set; } = [];

    /// <summary>Folder for projects and keys. Defaults to "meta" on the first drive.</summary>
    public string? MetadataPath { get; set; }

    /// <summary>Projects to create at the start if they are missing, by slug, and their keys.</summary>
    public Dictionary<string, ConfiguredProject> Projects { get; set; } = [];

    /// <summary>Address clients reach this server at, used in signed URLs. Defaults to the address of the request.</summary>
    public string? PublicUrl { get; set; }

    /// <summary>Largest file accepted.</summary>
    public long MaxFileBytes { get; set; } = 50L * 1024 * 1024 * 1024;

    /// <summary>Start of the addresses given to clients.</summary>
    public string AddressFor(HttpContext http) => (PublicUrl ?? $"{http.Request.Scheme}://{http.Request.Host}").TrimEnd('/');

    public StorageOptions Storage { get; set; } = new();

    public ImageOptions Images { get; set; } = new();

    /// <summary>If false, there is no dashboard and this server is only the API.</summary>
    public bool Dashboard { get; set; } = true;

    /// <summary>Folder with the dashboard's files. Defaults to "dashboard" beside the server.</summary>
    public string? DashboardPath { get; set; }

    /// <summary>Folder for files fetched from cold storage; it can be deleted while the server is stopped. Defaults to "cold-cache" on the first drive.</summary>
    public string? ColdCachePath { get; set; }

    /// <summary>When they take more than this, those not used for longest are deleted.</summary>
    public long ColdCacheBytes { get; set; } = 10L * 1024 * 1024 * 1024;

    /// <summary>
    /// libjxl as jxl.dll, libjxl.so or libjxl.dylib, or the folder it is in. With it, JPEGs are stored as JPEG XL, which
    /// takes about a fifth less space, and every download gets the exact original. Reading them then always needs it.
    /// </summary>
    public string? JxlLibrary { get; set; }

    /// <summary>If false, JPEGs that are stored as JPEG XL are stored as they were again. Afterwards JxlLibrary can be removed.</summary>
    public bool PackJpegs { get; set; } = true;

    public AlertOptions Alerts { get; set; } = new();

    public UpdateOptions Updates { get; set; } = new();

    /// <summary>Lets a monitoring system read /metrics, and nothing else. Without it, only the admin key does.</summary>
    public string? MetricsKey { get; set; }

    /// <summary>
    /// Encrypts the secrets of connections, webhooks, CDNs and signed addresses in the metadata folder. At least 32
    /// random characters, kept somewhere else: without it, those secrets are lost.
    /// </summary>
    public string? SecretsKey { get; set; }

    /// <summary>The key used until now, for one start with another one, or with none to stop encrypting.</summary>
    public string? OldSecretsKey { get; set; }

    /// <summary>The admin key, if it should not be read from the file admin.key. At least 32 characters.</summary>
    public string? AdminKey { get; set; }
}

/// <summary>Where new versions come from. Nothing asks for them until someone opens the page for it or runs "update".</summary>
public sealed class UpdateOptions
{
    /// <summary>If false, this server never asks for new versions.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>The newest release, as the API of GitHub describes it.</summary>
    public string Source { get; set; } = "https://api.github.com/repos/lllggghhhaaa/Zefirin/releases/latest";

    /// <summary>For your own releases: the public key they are signed with, as PEM. Defaults to the one built in.</summary>
    public string? PublicKey { get; set; }
}

/// <summary>Where to report problems with drives, files, backups, webhooks and CDNs.</summary>
public sealed class AlertOptions
{
    /// <summary>Gets the same kind of request as a webhook. Null for no alerts.</summary>
    public string? Url { get; set; }

    /// <summary>Signs what is sent.</summary>
    public string? Secret { get; set; }
}

public sealed class ImageOptions
{
    /// <summary>The worker program. Defaults to the one in "image-worker" beside the server.</summary>
    public string? WorkerPath { get; set; }

    /// <summary>Images processed at the same time, each by a process of its own. Defaults to half the processors.</summary>
    public int Workers { get; set; } = Math.Max(1, Environment.ProcessorCount / 2);

    /// <summary>Most that all workers together may use of the computer's processors, 1 to 100. Only on Windows; 100 is no limit.</summary>
    public int CpuPercent { get; set; } = 100;

    /// <summary>Requests that may wait for a worker. More are turned away.</summary>
    public int MaxWaiting { get; set; } = 256;

    /// <summary>Folder for processed images; it can be deleted at any time. Defaults to "image-cache" on the first drive.</summary>
    public string? CachePath { get; set; }

    /// <summary>When processed images take more than this, those not used for longest are deleted.</summary>
    public long CacheBytes { get; set; } = 10L * 1024 * 1024 * 1024;

    /// <summary>Larger files are not processed.</summary>
    public int MaxFileBytes { get; set; } = 64 * 1024 * 1024;

    /// <summary>Images with more pixels are not processed.</summary>
    public long MaxPixels { get; set; } = 80_000_000;

    /// <summary>A worker taking longer for one image is stopped.</summary>
    public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(30);
}
