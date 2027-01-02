using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Zefirin.Server.Videos;

/// <summary>What was found out about a video or audio file. Kept as JSON beside what is made from it.</summary>
/// <param name="Start">Where its time begins; most begin at 0.</param>
/// <param name="Width">As it is shown, so after turning it.</param>
/// <param name="Video">Null if there is only sound.</param>
/// <param name="VideoStart">When the first picture comes, on the time of the file.</param>
/// <param name="AudioStart">When the sound begins, on the same time.</param>
/// <param name="Others">What would be lost, such as subtitles, a second language or transparency.</param>
/// <param name="Container">As FFmpeg calls it, such as "mov,mp4,m4a,3gp,3g2,mj2".</param>
/// <param name="Interlaced">Each picture has the lines of two moments.</param>
internal sealed record MediaInfo(
    double Seconds, double Start, int Width, int Height, double FrameRate, string? Video, string? PixelFormat, bool Hdr, string? Audio, int AudioChannels,
    double VideoStart, double AudioStart, int VideoIndex, int AudioIndex, int Others, string Container, bool Interlaced = false, Dictionary<string, string>? Tags = null)
{
    /// <summary>The number in names such as 720p.</summary>
    [JsonIgnore]
    public int Size => Math.Min(Width, Height);

    /// <summary>No browser needs another version to play it.</summary>
    [JsonIgnore]
    public bool PlaysEverywhere => Audio is null or "aac" or "mp3" && (Video is null ? Audio is not null
        : Video == "h264" && PixelFormat is "yuv420p" or "yuvj420p" && !Interlaced && Container.Contains("mp4", StringComparison.Ordinal));
}

[JsonSerializable(typeof(MediaInfo))]
internal sealed partial class MediaJson : JsonSerializerContext;

/// <summary>A part of a video that is encoded by itself.</summary>
/// <param name="Length">Null for the last one, which goes to the end.</param>
internal readonly record struct Piece(double From, double? Length);

/// <summary>What FFmpeg is asked to do, and how to read its answers.</summary>
internal static class FFmpeg
{
    public const int Threads = 4;
    private const double PieceSeconds = 8;
    private const double BeforeFrame = 0.001; // Between a frame and the one before, however fast they are.

    // Only these, as some others contain addresses of more files. And only files, no networks.
    private const string Containers = "mov,mp4,matroska,webm,mpegts,mpeg,avi,flv,ogg,wav,mp3,flac,aac,aiff,asf,caf";
    private static readonly string[] Quiet = ["-v", "error", "-nostdin", "-y"];
    private static readonly string[] Safe = ["-protocol_whitelist", "file", "-format_whitelist", Containers];
    private static readonly string[] KeptTags = ["title", "artist", "album", "date", "creation_time", "comment"];

    /* ---- Asking ---- */

    public static string[] Probe(string input) =>
        ["-v", "error", .. Safe, "-show_format", "-show_streams", "-of", "json", input];

    /// <summary>Null if there is nothing in it that can be used.</summary>
    public static MediaInfo? ReadProbe(string json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if (!root.TryGetProperty("format", out var format) || !root.TryGetProperty("streams", out var streams)) return null;
        JsonElement? video = null, audio = null;
        var others = 0;
        foreach (var stream in streams.EnumerateArray())
        {
            var kind = Text(stream, "codec_type");
            var known = Text(stream, "codec_name") is { } name && name is not ("none" or "unknown");
            var isCover = stream.TryGetProperty("disposition", out var disposition) && disposition.TryGetProperty("attached_pic", out var cover) && cover.GetInt32() == 1;
            if (kind == "video" && known && !isCover)
            {
                if (video is null) video = stream;
                else others++;
            }
            else if (kind == "audio" && known)
            {
                if (audio is null) audio = stream;
                else others++;
            }
            else if (kind == "subtitle")
            {
                others++;
            }
        }

        if (video is null && audio is null) return null;
        var (width, height, turned, hdr, interlaced) = (0, 0, false, false, false);
        if (video is { } picture)
        {
            (width, height) = ((int)Number(picture, "width"), (int)Number(picture, "height"));
            // Where the points of a picture are not square, it is shown wider.
            if (Text(picture, "sample_aspect_ratio")?.Split(':') is [var a, var b] && double.TryParse(a, CultureInfo.InvariantCulture, out var x) && double.TryParse(b, CultureInfo.InvariantCulture, out var y) && x > 0 && y > 0) width = (int)Math.Round(width * x / y);
            hdr = Text(picture, "color_transfer") is "smpte2084" or "arib-std-b67";
            if (picture.TryGetProperty("side_data_list", out var sides))
                foreach (var side in sides.EnumerateArray())
                {
                    if (side.TryGetProperty("rotation", out var rotation)) turned = Math.Abs(rotation.GetDouble()) % 180 is > 45 and < 135;
                    hdr |= side.TryGetProperty("dv_profile", out _); // Dolby Vision, which doesn't always say so elsewhere.
                }

            if (width <= 0 || height <= 0) return null;
            interlaced = Text(picture, "field_order") is "tt" or "bb" or "tb" or "bt";
            if (Text(picture, "pix_fmt") is { } points && (points.StartsWith("yuva", StringComparison.Ordinal) || points.Contains("rgba", StringComparison.Ordinal) || points.Contains("bgra", StringComparison.Ordinal) || points.Contains("argb", StringComparison.Ordinal) || points.Contains("abgr", StringComparison.Ordinal) || points.StartsWith("gbrap", StringComparison.Ordinal))
                || picture.TryGetProperty("tags", out var marks) && Text(marks, "alpha_mode") == "1") others++;
        }

        var tags = new Dictionary<string, string>();
        if (format.TryGetProperty("tags", out var all))
            foreach (var tag in all.EnumerateObject())
                if (KeptTags.Contains(tag.Name.ToLowerInvariant()) && tag.Value.GetString() is { Length: > 0 and < 1000 } value && !string.IsNullOrWhiteSpace(value)) tags[tag.Name.ToLowerInvariant()] = value;
        var start = Number(format, "start_time");
        return new MediaInfo(
            Number(format, "duration"), start, turned ? height : width, turned ? width : height, video is { } v ? Rate(Text(v, "avg_frame_rate")) : 0,
            video is { } c ? Text(c, "codec_name") : null, video is { } p ? Text(p, "pix_fmt") : null, hdr, audio is { } s ? Text(s, "codec_name") : null, audio is { } n ? (int)Number(n, "channels") : 0,
            video is { } f && Text(f, "start_time") is not null ? Number(f, "start_time") : start, audio is { } g && Text(g, "start_time") is not null ? Number(g, "start_time") : start, video is { } i ? (int)Number(i, "index") : -1, audio is { } j ? (int)Number(j, "index") : -1, others, Text(format, "format_name") ?? "", interlaced,
            tags.Count > 0 ? tags : null);
    }

    private static string? Text(JsonElement element, string name) => element.TryGetProperty(name, out var value) ? value.ToString() : null;

    private static double Number(JsonElement element, string name) =>
        double.TryParse(Text(element, name), CultureInfo.InvariantCulture, out var number) && double.IsFinite(number) ? number : 0;

    private static double Rate(string? text) =>
        text?.Split('/') is [var a, var b] && double.TryParse(a, CultureInfo.InvariantCulture, out var x) && double.TryParse(b, CultureInfo.InvariantCulture, out var y) && y > 0 ? x / y : 0;

    /// <summary>The time of each picture and whether another one is needed to show it. Without a picture, of the sound.</summary>
    public static string[] ListFrames(string input, MediaInfo info) =>
        ["-v", "error", .. Safe, "-select_streams", $"{(info.Video is null ? info.AudioIndex : info.VideoIndex)}", "-show_entries", "packet=pts_time,flags", "-of", "csv=p=0", input];

    /// <summary>Cuts a video where pictures stand for themselves.</summary>
    /// <returns>Also how many pictures there are, and when the last one comes.</returns>
    public static (List<Piece> Pieces, int Frames, double Last) ReadFrames(string list, MediaInfo info)
    {
        var keys = new List<double>();
        var (frames, last) = (0, info.Start);
        foreach (var line in list.AsSpan().EnumerateLines())
        {
            var comma = line.IndexOf(',');
            if (comma < 0) continue;
            if (line[(comma + 1)..].Contains('D')) continue; // Not shown.
            frames++;
            if (!double.TryParse(line[..comma], CultureInfo.InvariantCulture, out var time)) continue;
            last = Math.Max(last, time);
            if (line[comma + 1] == 'K') keys.Add(time);
        }

        keys.Sort();
        var cuts = new List<double> { 0 };
        foreach (var key in keys)
            if (key - info.Start - BeforeFrame is var at && at - Math.Max(cuts[^1], PictureDelay(info)) >= PieceSeconds) cuts.Add(at);
        return ([.. cuts.Select((from, i) => new Piece(from, i + 1 < cuts.Count ? cuts[i + 1] - from : null))], frames, last - info.Start);
    }

    /* ---- Making ---- */

    /// <summary>How long there is only sound at the beginning.</summary>
    private static double PictureDelay(MediaInfo info) => info.VideoStart - info.Start is > BeforeFrame and var delay ? delay : 0;

    private static string Time(double seconds) => seconds.ToString("0.######", CultureInfo.InvariantCulture);

    /// <summary>What a video has if its shorter side has this many points. It never gets larger.</summary>
    public static (int Width, int Height) SizeFor(MediaInfo info, int size)
    {
        var factor = Math.Min(1, (double)size / info.Size);
        return (Even(info.Width * factor), Even(info.Height * factor));

        static int Even(double value) => Math.Max(2, (int)Math.Round(value / 2) * 2);
    }

    private static string Filter(MediaInfo info, int size)
    {
        var (width, height) = SizeFor(info, size);
        var scale = $"{(info.Interlaced ? "bwdif=mode=send_frame," : "")}scale={width}:{height}:flags=lanczos,setsar=1";
        // To the colors every screen shows.
        return info.Hdr ? $"{scale},zscale=t=linear:npl=100,format=gbrpf32le,zscale=p=bt709,tonemap=hable:desat=0,zscale=t=bt709:m=bt709:r=tv,format=yuv420p" : $"{scale},format=yuv420p";
    }

    /// <summary>For each size that is made at the same time, how many threads its encoder gets. The largest first, which has the most to do.</summary>
    public static int[] ThreadsFor(IReadOnlyList<int> sizes) => [.. sizes.Select(s => Math.Max(1, (int)Math.Round(Threads * ((double)s / sizes[0]) * s / sizes[0])))];

    private static string[] Encoder(MediaInfo info, bool av1, VideoRecipe recipe)
    {
        var distance = $"{(int)Math.Clamp(Math.Round((info.FrameRate is > 1 and < 300 ? info.FrameRate : 30) * (av1 ? 5 : 2)), 24, 600)}";
        return av1
            ? ["-c:v", "libsvtav1", "-preset", $"{recipe.Av1Preset}", "-crf", $"{recipe.Av1Quality}", "-g", distance, "-svtav1-params", $"lp={Threads}"]
            : ["-c:v", "libx264", "-preset", recipe.H264Preset, "-profile:v", "high", "-crf", $"{recipe.H264Quality}", "-g", distance];
    }

    /// <summary>Reads the piece once, however many sizes are made from it.</summary>
    /// <param name="outputs">The largest first, as the others are made from it.</param>
    public static string[] EncodePiece(string input, IReadOnlyList<(int Size, string Path)> outputs, MediaInfo info, Piece piece, bool av1, VideoRecipe recipe, bool slowly)
    {
        var threads = ThreadsFor([.. outputs.Select(o => o.Size)]);
        var most = $"{(slowly ? 1 : Threads)}";
        // Not -t, which counts from the first picture: if that comes late, the piece would reach into the next one.
        var first = Filter(info, outputs[0].Size) + (piece.Length is { } length ? $",trim=end={Time(length)}" : "");
        string[] arguments = [.. Quiet, "-threads", most, .. piece.From > 0 ? ["-ss", Time(piece.From)] : Array.Empty<string>(), .. Safe, "-i", input, "-filter_threads", most, "-filter_complex_threads", most];
        if (outputs.Count > 1)
        {
            var graph = $"[0:{info.VideoIndex}]{first},split={outputs.Count}" + string.Concat(outputs.Select((_, i) => i == 0 ? "[v0]" : $"[s{i}]"));
            for (var i = 1; i < outputs.Count; i++)
            {
                var (width, height) = SizeFor(info, outputs[i].Size);
                graph += $";[s{i}]scale={width}:{height}:flags=lanczos,setsar=1[v{i}]";
            }

            arguments = [.. arguments, "-filter_complex", graph];
        }

        return
        [
            .. arguments, .. outputs.SelectMany((output, i) => (string[])
            [
                "-map", outputs.Count > 1 ? $"[v{i}]" : $"0:{info.VideoIndex}", "-map_metadata", "-1", "-map_chapters", "-1",
                .. outputs.Count > 1 ? [] : (string[])["-vf", first], "-fps_mode", "passthrough", .. Encoder(info, av1, recipe), "-threads", $"{(slowly ? 1 : threads[i])}",
                "-video_track_timescale", "90000", "-f", "mp4", output.Path,
            ]),
        ];
    }

    /// <summary>The same video with the title and others of the original.</summary>
    public static string[] AddTags(string input, string output, MediaInfo info) =>
        [.. Quiet, .. Safe, "-i", input, "-map", "0", "-c", "copy", "-map_metadata", "-1", .. Tags(info), "-movflags", "+faststart", "-video_track_timescale", "90000", "-f", "mp4", output];

    /// <summary>Sound that is AAC already stays as it is.</summary>
    public static string[] TakeSound(string input, string output, MediaInfo info, int kilobits) =>
    [
        .. Quiet, .. Safe, "-i", input, "-map", $"0:{info.AudioIndex}", "-map_metadata", "-1", "-map_chapters", "-1",
        .. info.Audio == "aac" && info.AudioChannels <= 2 ? ["-c:a", "copy"] : (string[])["-c:a", "aac", "-b:a", $"{kilobits}k", "-ac", $"{Math.Clamp(info.AudioChannels, 1, 2)}"], "-f", "mp4", output,
    ];

    /// <summary>Each file counts from its first picture. What comes before that of the first one is added by <see cref="Join"/>.</summary>
    public static string JoinList(IReadOnlyList<Piece> pieces, MediaInfo info, Func<int, string> name) =>
        "ffconcat version 1.0\n" + string.Concat(pieces.Select((p, i) => $"file '{name(i)}'\n" + (p.Length is { } length ? $"duration {Time(i == 0 ? length + BeforeFrame - PictureDelay(info) : length)}\n" : "")));

    public static string[] Join(string list, string? sound, string output, MediaInfo info, bool keepTags) =>
    [
        .. Quiet, .. PictureDelay(info) is > 0 and var later ? ["-itsoffset", Time(later)] : Array.Empty<string>(), "-protocol_whitelist", "file", "-f", "concat", "-safe", "0", "-i", list,
        .. sound is null ? [] : (string[])[.. info.AudioStart - info.Start is > BeforeFrame and var silent ? ["-itsoffset", Time(silent)] : Array.Empty<string>(), .. Safe, "-i", sound], "-map", "0:v:0", .. sound is null ? Array.Empty<string>() : ["-map", "1:a:0"], "-c", "copy", "-map_metadata", "-1",
        .. keepTags ? Tags(info) : [], "-movflags", "+faststart", "-video_track_timescale", "90000", "-f", "mp4", output,
    ];

    private static IEnumerable<string> Tags(MediaInfo info) => (info.Tags ?? []).SelectMany(t => new[] { "-metadata", $"{t.Key}={t.Value}" });

    public static string[] EncodeSound(string input, string output, MediaInfo info, bool opus, int kilobits) =>
    [
        .. Quiet, .. Safe, "-i", input, "-map", $"0:{info.AudioIndex}", "-map_metadata", "-1", "-map_chapters", "-1", "-ac", $"{Math.Clamp(info.AudioChannels, 1, 2)}",
        .. opus ? (string[])["-c:a", "libopus", "-b:a", $"{kilobits}k", "-f", "webm"] : ["-c:a", "aac", "-b:a", $"{kilobits}k", "-movflags", "+faststart", "-f", "mp4"], output,
    ];

    /// <summary>One of the first pictures that shows more than others, as many videos begin with a black one.</summary>
    public static string[] Poster(string input, string output, MediaInfo info) =>
    [
        .. Quiet, "-threads", "2", "-ss", Time(Math.Min(info.Seconds * 0.1, 3)), .. Safe, "-i", input, "-map", $"0:{info.VideoIndex}", "-map_metadata", "-1",
        "-vf", "thumbnail=30," + Filter(info, 1080), "-frames:v", "1", "-c:v", "mjpeg", "-pix_fmt", "yuvj420p", "-strict", "unofficial", "-q:v", "2", "-f", "image2", "-update", "1", output,
    ];

    /// <summary>Plays all of it without showing it. With exact times: rounded to the usual distance, two pictures could get the same one, which FFmpeg takes for an error.</summary>
    public static string[] Play(string input) => [.. Quiet, "-xerror", "-threads", "2", .. Safe, "-i", input, "-map", "0", "-enc_time_base:v", "1:90000", "-f", "null", "-"];

    /// <summary>What was wrong while playing; empty if nothing.</summary>
    public static string PlayErrors(string output) =>
        // FFmpeg 8.0 says this at the end of each file with Opus. If a packet really is broken, the decoder complains too.
        string.Join('\n', output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Where(l => !l.EndsWith("Error parsing Opus packet header.", StringComparison.Ordinal)));

    /// <summary>The same pictures and sound in small parts, for HLS.</summary>
    public static string[] Fragment(string input, string output) =>
        [.. Quiet, .. Safe, "-i", input, "-map", "0:v:0", "-map", "0:a:0?", "-c", "copy", "-map_metadata", "-1", "-movflags", "+frag_keyframe+empty_moov+default_base_moof+global_sidx", "-min_frag_duration", "4000000", "-f", "mp4", output];
}
