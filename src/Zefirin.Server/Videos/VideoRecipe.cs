using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Zefirin.Contracts;
using Zefirin.Storage;

namespace Zefirin.Server.Videos;

/// <summary>
/// How the versions of a project's videos and audio are made: by its own settings, else by those of the server. A job
/// keeps the one it began with, so a change of the settings in between doesn't mix two of them.
/// </summary>
/// <param name="Sizes">The smallest first, as in HlsSizes.</param>
internal sealed record VideoRecipe(
    Guid Project, IReadOnlyList<int> Sizes, IReadOnlyList<int> HlsSizes, int MaxHeight, int H264Quality, int Av1Quality, string H264Preset, int Av1Preset, int OpusKilobits, int AacKilobits, int MinSaving)
{
    // Part of every version: raise it when the same settings start to give a different result.
    private const string ProcessorVersion = "1";
    private const int MinSize = 144, MaxSize = 4320, MaxSizes = 10;

    private static readonly int[] UsualSizes = [360, 480, 720, 1080], UsualHlsSizes = [360, 720, 1080];
    private static readonly VideoOptions Usual = new();

    public static VideoRecipe For(Project project, ServerOptions options) => For(project.Id, project.Videos, options.Videos);

    public static VideoRecipe For(Guid project, VideoSettings? settings, VideoOptions options) => new(
        project, Sorted(settings?.Sizes) ?? UsualSizes, Sorted(settings?.HlsSizes) ?? Sorted(settings?.Sizes) ?? UsualHlsSizes,
        settings?.MaxHeight ?? options.MaxHeight, settings?.H264Quality ?? options.H264Quality, settings?.Av1Quality ?? options.Av1Quality, options.H264Preset, options.Av1Preset,
        settings?.OpusKilobits ?? options.OpusKilobits, settings?.AacKilobits ?? options.AacKilobits, settings?.MinSaving ?? options.MinSaving);

    private static int[]? Sorted(IReadOnlyList<int>? sizes) => sizes is null ? null : [.. sizes.Order()];

    /// <summary>Changes with all settings that give another result. The sizes don't: each has its own name.</summary>
    public string Version => field ??= MakeVersion();

    /// <summary>The same for the database.</summary>
    public long Number => long.Parse(Version, NumberStyles.HexNumber, CultureInfo.InvariantCulture);

    /// <summary>For addresses: with it, one always shows the same.</summary>
    public string VersionOf(FileEntry file) => file.SentHash.ToString()[..12] + Version;

    /// <summary>Whether a new file is enough smaller than the original.</summary>
    public bool IsWorthIt(long length, long original) => length <= original * (100 - MinSaving) / 100.0;

    private string MakeVersion()
    {
        var text = $"{ProcessorVersion}|{H264Quality}|{Av1Quality}|{MaxHeight}";
        // Added only if they are not as usual, so that one more setting doesn't make everything again.
        if (H264Preset != Usual.H264Preset) text += $"|h264={H264Preset}";
        if (Av1Preset != Usual.Av1Preset) text += $"|av1={Av1Preset}";
        if (OpusKilobits != Usual.OpusKilobits) text += $"|opus={OpusKilobits}";
        if (AacKilobits != Usual.AacKilobits) text += $"|aac={AacKilobits}";
        if (MinSaving != Usual.MinSaving) text += $"|saving={MinSaving}";
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..8];
    }

    /// <summary>What is wrong with the settings of a project; null if nothing.</summary>
    public static string? Check(VideoSettings settings)
    {
        if (settings.Sizes is { } sizes && Check(sizes, "sizes") is { } wrong) return wrong;
        if (settings.HlsSizes is { } hls)
        {
            if (Check(hls, "hlsSizes") is { } problem) return problem;
            if (hls.Except(settings.Sizes ?? UsualSizes).FirstOrDefault() is > 0 and var other) return $"hlsSizes has {other}, which is not one of the sizes.";
        }

        return Check(settings.MaxHeight, settings.H264Quality, settings.Av1Quality, settings.MinSaving, settings.OpusKilobits, settings.AacKilobits);
    }

    private static string? Check(IReadOnlyList<int> sizes, string name) =>
        sizes.Count is 0 or > MaxSizes || sizes.Distinct().Count() != sizes.Count || sizes.Any(s => s is < MinSize or > MaxSize)
            ? $"{name} must have 1 to {MaxSizes} different numbers from {MinSize} to {MaxSize}." : null;

    /// <summary>For the server and projects alike.</summary>
    public static string? Check(int? maxHeight, int? h264Quality, int? av1Quality, int? minSaving, int? opusKilobits, int? aacKilobits) =>
        maxHeight is < MinSize or > MaxSize ? $"maxHeight must be between {MinSize} and {MaxSize}."
        : h264Quality is < 10 or > 40 ? "h264Quality must be between 10 and 40."
        : av1Quality is < 15 or > 60 ? "av1Quality must be between 15 and 60."
        : minSaving is < 0 or > 90 ? "minSaving must be between 0 and 90."
        : opusKilobits is < 16 or > 510 ? "opusKilobits must be between 16 and 510."
        : aacKilobits is < 32 or > 320 ? "aacKilobits must be between 32 and 320." : null;

    /* ---- Names of versions ---- */

    /// <summary>Whether it can be asked for.</summary>
    public bool IsKnown(string name) => name is VideoVersions.Poster or VideoVersions.Av1 or VideoVersions.Opus or VideoVersions.Aac or VideoVersions.Hls
        || VideoVersions.SizeOf(VideoVersions.WithoutEnd(name)) is { } size && Sizes.Contains(size);

    /// <summary>Whether it can be made without being asked for.</summary>
    public bool CanBeEarly(string name) => IsKnown(name) && VideoVersions.WithoutEnd(name) == name;

    /// <summary>Videos don't get larger, so of all sizes from its own on only the first one is made.</summary>
    public string Fitting(string name, MediaInfo info)
    {
        var plain = VideoVersions.WithoutEnd(name);
        if (VideoVersions.SizeOf(plain) is not { } size) return name;
        foreach (var other in Sizes)
            if (other >= info.Size && other < size) return $"{other}p{name[plain.Length..]}";
        return name;
    }

    /// <summary>All that this file can have, without what only HLS needs.</summary>
    public IEnumerable<string> Of(MediaInfo info) =>
        info.Video is null ? [VideoVersions.Opus, VideoVersions.Aac] : [VideoVersions.Poster, .. Sizes.Select(s => Fitting($"{s}p", info)).Distinct(), VideoVersions.Av1, VideoVersions.Hls];

    /// <summary>What a name stands for as long as the size of the video isn't known.</summary>
    public IEnumerable<string> JobsFor(string name) => name == VideoVersions.Hls ? HlsSizes.Select(s => $"{s}p{VideoVersions.Parts}") : [name];

    /// <summary>All names that give this version of the video.</summary>
    public IEnumerable<string> NamesOf(string name, MediaInfo info)
    {
        var plain = VideoVersions.WithoutEnd(name);
        return VideoVersions.SizeOf(plain) is null ? [name] : Sizes.Select(s => $"{s}p{name[plain.Length..]}").Where(n => Fitting(n, info) == name);
    }

    public IReadOnlyList<string> ForHls(MediaInfo info) => [.. HlsSizes.Select(s => Fitting($"{s}p", info)).Distinct()];
}
