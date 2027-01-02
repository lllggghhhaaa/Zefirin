using System.Globalization;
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

    public VideoOptions Videos { get; set; } = new();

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

    public TransferOptions Transfers { get; set; } = new();

    public WebhookOptions Webhooks { get; set; } = new();

    /// <summary>Lets a monitoring system read /metrics, and nothing else. Without it, only the admin key does.</summary>
    public string? MetricsKey { get; set; }

    /// <summary>
    /// Encrypts the secrets of connections, webhooks, CDNs and signed addresses in the metadata folder. At least 32
    /// random characters, kept somewhere else: without it, those secrets are lost.
    /// </summary>
    public string? SecretsKey { get; set; }

    /// <summary>The key used until now, for one start with another one, or with none to stop encrypting.</summary>
    public string? OldSecretsKey { get; set; }

    /// <summary>What is wrong with these settings; null if nothing. Not all of them are checked here.</summary>
    internal string? Check() =>
        Transfers.FilesAtOnce is < 1 or > 256 ? "Transfers: FilesAtOnce must be between 1 and 256."
        : Webhooks.GiveUpAfter <= TimeSpan.Zero ? "Webhooks: GiveUpAfter must be more than 0."
        : Videos.Check() is { } problem ? $"Videos: {problem}" : null;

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

/// <summary>Imports, exports and backups.</summary>
public sealed class TransferOptions
{
    /// <summary>How many files each one copies at the same time.</summary>
    public int FilesAtOnce { get; set; } = 8;
}

/// <summary>What is sent to webhooks, CDNs and the address for alerts.</summary>
public sealed class WebhookOptions
{
    /// <summary>What could not be delivered for this long is given up.</summary>
    public TimeSpan GiveUpAfter { get; set; } = TimeSpan.FromDays(1);
}

/// <summary>Processing videos and audio. Nothing of it runs without FFmpeg, or before a project asks for it.</summary>
public sealed class VideoOptions
{
    /// <summary>ffmpeg, with ffprobe beside it, or the folder both are in.</summary>
    public string? FfmpegPath { get; set; }

    /// <summary>How busy the whole computer is kept, 1 to 100. Encoders get what everything else leaves of it.</summary>
    public int CpuPercent { get; set; } = 80;

    /// <summary>
    /// Another percentage for some hours of the day, such as "22-7" for the night. In the time of this computer. With 0,
    /// only what has waited for longer than MaxWait goes on.
    /// </summary>
    public Dictionary<string, int> CpuHours { get; set; } = [];

    /// <summary>Pieces of videos encoded at the same time, at most. Defaults to a quarter of the processors, for each has 4 threads.</summary>
    public int Pieces { get; set; } = Math.Max(1, Environment.ProcessorCount / 4);

    /// <summary>How many files are worked on at the same time, at most. Each can have several pieces.</summary>
    public int Files { get; set; } = 3;

    /// <summary>Memory one encoder may use, in MB.</summary>
    public int MemoryMegabytes { get; set; } = 4096;

    /// <summary>Folder for videos being encoded. Defaults to "video-work" on the first drive.</summary>
    public string? WorkPath { get; set; }

    /// <summary>Folder for what is made from videos and audio; it can be deleted at any time. Defaults to "video-cache" on the first drive.</summary>
    public string? CachePath { get; set; }

    /// <summary>When that takes more than this, what was not used for longest is deleted.</summary>
    public long CacheBytes { get; set; } = 50L * 1024 * 1024 * 1024;

    /// <summary>Larger files are not processed.</summary>
    public long MaxFileBytes { get; set; } = 10L * 1024 * 1024 * 1024;

    /// <summary>Longer ones are not processed.</summary>
    public TimeSpan MaxDuration { get; set; } = TimeSpan.FromHours(4);

    /// <summary>The shorter side of a video that takes the place of a larger one.</summary>
    public int MaxHeight { get; set; } = 1080;

    /// <summary>Of H.264, as x264 counts: lower is better and larger.</summary>
    public int H264Quality { get; set; } = 23;

    /// <summary>Of AV1, as SVT-AV1 counts: lower is better and larger.</summary>
    public int Av1Quality { get; set; } = 35;

    /// <summary>How long x264 looks for a smaller result: from "ultrafast" to "veryslow".</summary>
    public string H264Preset { get; set; } = "medium";

    /// <summary>The same for SVT-AV1: from 13, the fastest, to 0.</summary>
    public int Av1Preset { get; set; } = 6;

    /// <summary>Of sound as Opus, per second.</summary>
    public int OpusKilobits { get; set; } = 96;

    /// <summary>Of sound as AAC, per second. Also of the sound in videos.</summary>
    public int AacKilobits { get; set; } = 160;

    /// <summary>In percent: what would not get smaller by this much stays as it is.</summary>
    public int MinSaving { get; set; } = 15;

    /// <summary>How long an original stays after a smaller video took its place.</summary>
    public TimeSpan KeepOriginal { get; set; } = TimeSpan.FromHours(24);

    /// <summary>What has waited for longer runs with one thread, however busy the computer is.</summary>
    public TimeSpan MaxWait { get; set; } = TimeSpan.FromDays(3);

    /// <summary>Nothing is encoded while the drive with the work folder has less free space.</summary>
    public long MinFreeBytes { get; set; } = 5L * 1024 * 1024 * 1024;

    /// <summary>The percentage at this time.</summary>
    internal int CpuPercentAt(TimeOnly time)
    {
        foreach (var (hours, percent) in CpuHours)
            if (HoursOf(hours) is var (from, to) && (from < to ? time.Hour >= from && time.Hour < to : time.Hour >= from || time.Hour < to)) return percent;
        return CpuPercent;
    }

    /// <summary>Null if it is not like "22-7".</summary>
    private static (int From, int To)? HoursOf(string hours) =>
        hours.Split('-') is [var a, var b] && int.TryParse(a, NumberStyles.None, CultureInfo.InvariantCulture, out var from) && int.TryParse(b, NumberStyles.None, CultureInfo.InvariantCulture, out var to)
        && from is >= 0 and < 24 && to is >= 0 and <= 24 && from != to % 24 ? (from, to % 24) : null;

    /// <summary>What is wrong with these settings; null if nothing.</summary>
    internal string? Check()
    {
        if (this is not { CpuPercent: >= 1 and <= 100, Pieces: >= 1, Files: >= 1, MemoryMegabytes: >= 256 }) return "CpuPercent must be between 1 and 100, Pieces and Files at least 1, and MemoryMegabytes at least 256.";
        var taken = new bool[24];
        foreach (var (hours, percent) in CpuHours)
        {
            if (HoursOf(hours) is not var (from, to)) return $"CpuHours: '{hours}' must be two hours of the day, such as '22-7'.";
            if (percent is < 0 or > 100) return "CpuHours must have percentages from 0 to 100.";
            for (var hour = from; ;)
            {
                if (taken[hour]) return $"CpuHours has two values for {hour}:00.";
                taken[hour] = true;
                if ((hour = (hour + 1) % 24) == to) break;
            }
        }

        if (!Presets.Contains(H264Preset)) return $"H264Preset must be one of {string.Join(", ", Presets)}.";
        return Av1Preset is < 0 or > 13 ? "Av1Preset must be between 0 and 13." : Videos.VideoRecipe.Check(MaxHeight, H264Quality, Av1Quality, MinSaving, OpusKilobits, AacKilobits);
    }

    private static readonly string[] Presets = ["ultrafast", "superfast", "veryfast", "faster", "fast", "medium", "slow", "slower", "veryslow"];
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
