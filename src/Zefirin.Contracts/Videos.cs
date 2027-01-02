using System.Text.Json.Serialization;

namespace Zefirin.Contracts;

/// <summary>
/// What the server makes from a project's videos and audio files, in the background. It needs FFmpeg. Everything can
/// be watched as it was uploaded until then.
/// </summary>
/// <param name="Enabled">False removes the settings.</param>
/// <param name="Replace">
/// A smaller H.264 video takes the place of each upload, if it is at least 15% smaller. That changes hash, length and
/// type, and the original can't be made again: it is deleted a day later. Not for paths whose metadata is kept.
/// </param>
/// <param name="ReplaceHdr">Also replaces HDR videos, such as those of many phones. They get normal colors for good.</param>
/// <param name="Early">What to make from each new file before anyone asks for it, such as "poster", "720p" or "opus".</param>
/// <param name="Av1Views">A video watched this often also gets an even smaller version in AV1. 0 for never.</param>
/// <param name="Sizes">Shorter sides of the versions that can be asked for, such as 720 for "720p". 360, 480, 720 and 1080 if null.</param>
/// <param name="HlsSizes">Those of the sizes that HLS has. All of them if null, or 360, 720 and 1080 if Sizes is null too.</param>
/// <param name="MaxHeight">Shorter side of the videos that replace larger ones, and of AV1. The server's setting if null, as all that follow.</param>
/// <param name="H264Quality">10 to 40; lower is better and larger.</param>
/// <param name="Av1Quality">15 to 60; lower is better and larger.</param>
/// <param name="MinSaving">In percent: what would not get smaller by this much stays as it is. 0 to 90.</param>
/// <param name="OpusKilobits">Per second, 16 to 510.</param>
/// <param name="AacKilobits">Per second, 32 to 320. Also of the sound in videos.</param>
/// <param name="Rules">Other settings for some paths.</param>
public sealed record VideoSettings(
    bool Enabled = true, bool Replace = false, IReadOnlyList<string>? Early = null, int Av1Views = 100, bool ReplaceHdr = false,
    IReadOnlyList<int>? Sizes = null, IReadOnlyList<int>? HlsSizes = null, int? MaxHeight = null, int? H264Quality = null, int? Av1Quality = null, int? MinSaving = null,
    int? OpusKilobits = null, int? AacKilobits = null, IReadOnlyList<VideoRule>? Rules = null);

/// <summary>Other settings for videos and audio under a path. What is null is as in the project. Of several that fit, only the one with the longest prefix counts.</summary>
/// <param name="Prefix">For files whose path starts with this.</param>
/// <param name="Enabled">With false, nothing is made there.</param>
public sealed record VideoRule(string Prefix, bool? Enabled = null, bool? Replace = null, bool? ReplaceHdr = null, IReadOnlyList<string>? Early = null, int? Av1Views = null);

public enum VideoVersionState
{
    /// <summary>Nobody has asked for it yet.</summary>
    None,
    /// <summary>It is being made or waits for that. Until then, its address gives the original.</summary>
    Waiting,
    Ready,
    /// <summary>It would not be smaller or can't be made, so its address gives the original for good.</summary>
    Original,
}

/// <param name="Length">In bytes, once it is ready.</param>
/// <param name="Url">For public files.</param>
public sealed record VideoVersion(VideoVersionState State, long? Length = null, string? Url = null);

/// <summary>A video or audio file.</summary>
/// <param name="Seconds">How long it plays.</param>
/// <param name="Width">As it is shown; 0 without a picture.</param>
/// <param name="VideoCodec">Such as "h264"; null without a picture.</param>
/// <param name="AudioCodec">Null without sound.</param>
/// <param name="Hdr">It has more colors than most screens show.</param>
/// <param name="Views">Counted from when the project's videos are processed.</param>
/// <param name="Versions">By name, as in ?as=.</param>
public sealed record VideoInfo(
    string Path, double Seconds, int Width, int Height, double FrameRate, string? VideoCodec, string? AudioCodec, bool Hdr, long Views,
    IReadOnlyDictionary<string, VideoVersion> Versions);

/// <summary>What the server does with a project's videos.</summary>
/// <param name="Available">False if the server has no FFmpeg.</param>
/// <param name="Next">The next ones, in order. Those that are being made come first.</param>
/// <param name="Replaced">Since the server's start, as all of these.</param>
/// <param name="ReplacedBytes">Size of the originals that were replaced.</param>
/// <param name="StoredBytes">Size of what took their place.</param>
/// <param name="ProcessorPercent">Part of the whole computer that encoding may use now, for all projects.</param>
/// <param name="Problem">Why nothing is made at the moment, though something waits.</param>
public sealed record VideoQueue(
    bool Available, long Waiting, IReadOnlyList<VideoJob> Next, long Replaced, long ReplacedBytes, long StoredBytes, int ProcessorPercent, string? Problem = null);

/// <param name="Version">"replace", or the name of a version.</param>
/// <param name="Progress">From 0 to 1; null while it waits.</param>
public sealed record VideoJob(string Path, string Version, DateTimeOffset Added, double? Progress = null);
