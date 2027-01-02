using System.Collections.Frozen;
using Microsoft.Extensions.Configuration.Json;
using Microsoft.Extensions.Primitives;
using Zefirin.Server.Videos;
using Zefirin.Storage;

namespace Zefirin.Server;

/// <summary>
/// Applies changes of the settings files while the server runs, for all settings that are only looked at when they are
/// needed. Of the others, it tells that they need a restart. A file with a mistake changes nothing.
/// </summary>
internal sealed class LiveSettings(IConfigurationBuilder configuration, ServerOptions options, StorageEngine storage, VideoJobs videos, ILogger<LiveSettings> logger) : IHostedService, IDisposable
{
    private const string Section = "Zefirin";
    private static readonly TimeSpan Settle = TimeSpan.FromMilliseconds(500); // Editors write a file in several steps.

    private static readonly FrozenDictionary<string, Action<ServerOptions, ServerOptions>> Live = new Dictionary<string, Action<ServerOptions, ServerOptions>>
    {
        ["MaxFileBytes"] = (to, from) => to.MaxFileBytes = from.MaxFileBytes,
        ["PublicUrl"] = (to, from) => to.PublicUrl = from.PublicUrl,
        ["ColdCacheBytes"] = (to, from) => to.ColdCacheBytes = from.ColdCacheBytes,
        ["Alerts:Url"] = (to, from) => to.Alerts.Url = from.Alerts.Url,
        ["Alerts:Secret"] = (to, from) => to.Alerts.Secret = from.Alerts.Secret,
        ["Transfers:FilesAtOnce"] = (to, from) => to.Transfers.FilesAtOnce = from.Transfers.FilesAtOnce,
        ["Webhooks:GiveUpAfter"] = (to, from) => to.Webhooks.GiveUpAfter = from.Webhooks.GiveUpAfter,
        ["Storage:CopyAgainAfter"] = (to, from) => to.Storage.CopyAgainAfter = from.Storage.CopyAgainAfter,
        ["Storage:CheckInterval"] = (to, from) => to.Storage.CheckInterval = from.Storage.CheckInterval,
        ["Storage:CheckBytesPerSecond"] = (to, from) => to.Storage.CheckBytesPerSecond = from.Storage.CheckBytesPerSecond,
        ["Storage:MoveBytesPerSecond"] = (to, from) => to.Storage.MoveBytesPerSecond = from.Storage.MoveBytesPerSecond,
        ["Storage:MinFreeBytes"] = (to, from) => to.Storage.MinFreeBytes = from.Storage.MinFreeBytes,
        ["Storage:CompactAt"] = (to, from) => to.Storage.CompactAt = from.Storage.CompactAt,
        ["Storage:MaxDeletedAge"] = (to, from) => to.Storage.MaxDeletedAge = from.Storage.MaxDeletedAge,
        ["Storage:UploadLifetime"] = (to, from) => to.Storage.UploadLifetime = from.Storage.UploadLifetime,
        ["Images:MaxWaiting"] = (to, from) => to.Images.MaxWaiting = from.Images.MaxWaiting,
        ["Images:CacheBytes"] = (to, from) => to.Images.CacheBytes = from.Images.CacheBytes,
        ["Images:MaxFileBytes"] = (to, from) => to.Images.MaxFileBytes = from.Images.MaxFileBytes,
        ["Images:MaxPixels"] = (to, from) => to.Images.MaxPixels = from.Images.MaxPixels,
        ["Images:Timeout"] = (to, from) => to.Images.Timeout = from.Images.Timeout,
        ["Videos:CpuPercent"] = (to, from) => to.Videos.CpuPercent = from.Videos.CpuPercent,
        ["Videos:CpuHours"] = (to, from) => to.Videos.CpuHours = from.Videos.CpuHours,
        ["Videos:Pieces"] = (to, from) => to.Videos.Pieces = from.Videos.Pieces,
        ["Videos:Files"] = (to, from) => to.Videos.Files = from.Videos.Files,
        ["Videos:MemoryMegabytes"] = (to, from) => to.Videos.MemoryMegabytes = from.Videos.MemoryMegabytes,
        ["Videos:CacheBytes"] = (to, from) => to.Videos.CacheBytes = from.Videos.CacheBytes,
        ["Videos:MaxFileBytes"] = (to, from) => to.Videos.MaxFileBytes = from.Videos.MaxFileBytes,
        ["Videos:MaxDuration"] = (to, from) => to.Videos.MaxDuration = from.Videos.MaxDuration,
        ["Videos:MaxHeight"] = (to, from) => to.Videos.MaxHeight = from.Videos.MaxHeight,
        ["Videos:H264Quality"] = (to, from) => to.Videos.H264Quality = from.Videos.H264Quality,
        ["Videos:Av1Quality"] = (to, from) => to.Videos.Av1Quality = from.Videos.Av1Quality,
        ["Videos:H264Preset"] = (to, from) => to.Videos.H264Preset = from.Videos.H264Preset,
        ["Videos:Av1Preset"] = (to, from) => to.Videos.Av1Preset = from.Videos.Av1Preset,
        ["Videos:OpusKilobits"] = (to, from) => to.Videos.OpusKilobits = from.Videos.OpusKilobits,
        ["Videos:AacKilobits"] = (to, from) => to.Videos.AacKilobits = from.Videos.AacKilobits,
        ["Videos:MinSaving"] = (to, from) => to.Videos.MinSaving = from.Videos.MinSaving,
        ["Videos:KeepOriginal"] = (to, from) => to.Videos.KeepOriginal = from.Videos.KeepOriginal,
        ["Videos:MaxWait"] = (to, from) => to.Videos.MaxWait = from.Videos.MaxWait,
        ["Videos:MinFreeBytes"] = (to, from) => to.Videos.MinFreeBytes = from.Videos.MinFreeBytes,
    }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

    private readonly Lock _lock = new();
    private readonly List<IDisposable> _watched = [];
    private Dictionary<string, string?> _known = [];
    private Timer? _timer;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _known = Values(Read());
        _timer = new Timer(_ => Apply());
        try
        {
            foreach (var file in configuration.Sources.OfType<JsonConfigurationSource>())
                if (file is { FileProvider: { } folder, Path: { } path }) _watched.Add(ChangeToken.OnChange(() => folder.Watch(path), ApplySoon));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(e, "The settings files can't be watched, so changes of them need a restart");
        }

        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        Dispose();
        return Task.CompletedTask;
    }

    // Called twice when the server stops, maybe at the same time.
    public void Dispose()
    {
        List<IDisposable> watched;
        lock (_lock)
        {
            watched = [.. _watched];
            _watched.Clear();
            _timer?.Dispose();
            _timer = null;
        }

        // Without the lock: this waits for a change that is being told, which needs it.
        foreach (var one in watched) one.Dispose();
    }

    private void ApplySoon()
    {
        lock (_lock) _timer?.Change(Settle, Timeout.InfiniteTimeSpan);
    }

    /// <summary>Reads the files again. The configuration that the server started with stays: one that reloads itself is empty after a mistake.</summary>
    private IConfigurationSection Read()
    {
        var again = new ConfigurationBuilder();
        foreach (var source in configuration.Sources)
            again.Add(source is JsonConfigurationSource file ? new JsonConfigurationSource { FileProvider = file.FileProvider, Path = file.Path!, Optional = file.Optional } : source);
        return again.Build().GetSection(Section);
    }

    private static Dictionary<string, string?> Values(IConfigurationSection section) =>
        section.AsEnumerable(makePathsRelative: true).Where(v => v.Value is not null).ToDictionary(v => v.Key, v => v.Value, StringComparer.OrdinalIgnoreCase);

    internal void Apply()
    {
        lock (_lock)
        {
            try
            {
                var section = Read();
                var next = new ServerOptions();
                section.Bind(next);
                if ((next.Drives.Count == 0 ? "There are no drives." : next.Check()) is { } problem)
                {
                    logger.LogError("The changed settings are not used: {Problem}", problem);
                    return;
                }

                var now = Values(section);
                var changed = now.Keys.Union(_known.Keys, StringComparer.OrdinalIgnoreCase).Where(k => now.GetValueOrDefault(k) != _known.GetValueOrDefault(k)).ToList();
                var applied = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
                var later = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var key in changed)
                {
                    // Lists have a key for each value.
                    if (Live.Keys.FirstOrDefault(name => key.Equals(name, StringComparison.OrdinalIgnoreCase) || key.StartsWith(name + ":", StringComparison.OrdinalIgnoreCase)) is not { } setting)
                    {
                        later.Add(key); // Still compared with what the server started with.
                        continue;
                    }

                    if (applied.Add(setting)) Live[setting](options, next);
                    if (now.TryGetValue(key, out var value)) _known[key] = value;
                    else _known.Remove(key);
                }

                storage.KeepOriginals = options.Videos.KeepOriginal;
                if (applied.Any(s => s.StartsWith("Videos:", StringComparison.OrdinalIgnoreCase))) videos.RunSoon();
                // Only the names, as some of them are secrets.
                if (applied.Count > 0) logger.LogInformation("Changed settings are used from now on: {Names}", string.Join(", ", applied));
                if (later.Count > 0) logger.LogWarning("These changed settings need a restart: {Names}", string.Join(", ", later));
            }
            catch (Exception e) // On a thread of its own: whatever it is would stop the server.
            {
                logger.LogError("The changed settings can't be read, so nothing changes: {Problem}", e.InnerException?.Message ?? e.Message);
            }
        }
    }
}
