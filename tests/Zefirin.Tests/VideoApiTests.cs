using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Zefirin.Client;
using Zefirin.Contracts;
using Zefirin.Server.Videos;
using FileInfo = Zefirin.Contracts.FileInfo;

namespace Zefirin.Tests;

/// <summary>Skips a test if ZEFIRIN_TEST_FFMPEG is not the path of FFmpeg.</summary>
public sealed class FfmpegFactAttribute : FactAttribute
{
    public static readonly string? Path = Environment.GetEnvironmentVariable("ZEFIRIN_TEST_FFMPEG") is { Length: > 0 } path ? path : null;

    public FfmpegFactAttribute()
    {
        if (Path is null) Skip = "Set ZEFIRIN_TEST_FFMPEG to the path of ffmpeg.";
    }
}

/// <inheritdoc cref="FfmpegFactAttribute"/>
public sealed class FfmpegTheoryAttribute : TheoryAttribute
{
    public FfmpegTheoryAttribute() => Skip = new FfmpegFactAttribute().Skip;
}

public sealed class VideoApiTests : ApiTestBase
{
    private const string Files = "/v1/projects/shop/files/", Videos = "/v1/projects/shop/videos";
    private const string Converted = "video/mp4; converted=1";
    private static readonly string Media = Directory.CreateTempSubdirectory("zefirin-media-").FullName;

    static VideoApiTests() => AppDomain.CurrentDomain.ProcessExit += (_, _) => Directory.Delete(Media, recursive: true);

    public VideoApiTests()
    {
        _settings["Zefirin:Videos:FfmpegPath"] = FfmpegFactAttribute.Path;
        _settings["Zefirin:Videos:CpuPercent"] = "100"; // Other tests run too.
        _settings["Zefirin:Videos:MinFreeBytes"] = "0";
        _settings["Zefirin:Videos:Av1Preset"] = "12"; // On ARM, older versions of SVT-AV1 take minutes with the usual one.
    }

    private static (int Code, string Output) Run(string program, params string[] arguments)
    {
        var path = VideoMaker.Programs(FfmpegFactAttribute.Path)!.Value;
        var start = new ProcessStartInfo(program == "ffmpeg" ? path.Ffmpeg : path.Ffprobe, arguments) { RedirectStandardOutput = true, RedirectStandardError = true };
        using var process = Process.Start(start)!;
        var error = process.StandardError.ReadToEndAsync();
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        return (process.ExitCode, process.ExitCode == 0 ? output : output + error.Result);
    }

    /// <summary>A film of its own for each test, or one test would find what is made for another.</summary>
    private static byte[] Film(string name, params string[] more)
    {
        var path = Path.Combine(Media, Guid.NewGuid().ToString("N") + Path.GetExtension(name));
        var (code, output) = Run("ffmpeg", ["-v", "error", "-f", "lavfi", "-i", "testsrc2=size=640x480:rate=25:duration=20", "-f", "lavfi", "-i", "sine=frequency=440:duration=20", .. more, path]);
        Assert.True(code == 0, output);
        return File.ReadAllBytes(path);
    }

    private static byte[] Large(string name = "a.mp4", params string[] more) => Film(name, ["-c:v", "libx264", "-preset", "ultrafast", "-crf", "8", "-g", "50", "-pix_fmt", "yuv420p", "-c:a", "aac", .. more]);

    private static byte[] Hdr() => Film("a.mp4", "-c:v", "libx265", "-x265-params", "log-level=error:colorprim=bt2020:transfer=arib-std-b67:colormatrix=bt2020nc", "-preset", "ultrafast", "-crf", "6", "-pix_fmt", "yuv420p10le",
        "-color_primaries", "bt2020", "-color_trc", "arib-std-b67", "-colorspace", "bt2020nc", "-c:a", "aac");

    private static MediaInfo Look(byte[] data)
    {
        var path = Path.Combine(Media, Guid.NewGuid().ToString("N"));
        File.WriteAllBytes(path, data);
        return FFmpeg.ReadProbe(Run("ffprobe", FFmpeg.Probe(path)).Output)!;
    }

    private async Task Set(VideoSettings settings, params string[] isPublic) =>
        (await _admin.PatchAsync("/v1/projects/shop", JsonContent.Create(new UpdateProject(Videos: settings, PublicPaths: isPublic), ZefirinJson.Default.UpdateProject))).EnsureSuccessStatusCode();

    private async Task<FileInfo> Upload(string path, byte[] data, string type = "video/mp4")
    {
        var response = await _admin.PutAsync(Files + path, new ByteArrayContent(data) { Headers = { ContentType = new MediaTypeHeaderValue(type) } });
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync(ZefirinJson.Default.FileInfo))!;
    }

    private async Task<FileInfo> Info(string path) =>
        (await _admin.GetFromJsonAsync("/v1/projects/shop/files?prefix=" + path, ZefirinJson.Default.FileList))!.Files.Single(f => f.Path == path);

    private async Task<VideoInfo> Video(string path) => (await _admin.GetFromJsonAsync($"{Videos}/{path}", ZefirinJson.Default.VideoInfo))!;

    private async Task<T> Wait<T>(Func<Task<T?>> look, string what) where T : class
    {
        for (var time = Stopwatch.StartNew(); time.Elapsed < TimeSpan.FromMinutes(3); await Task.Delay(100)) // Small computers are slow, and other tests come first.
            if (await look() is { } found) return found;
        throw new TimeoutException($"{what}: {await _admin.GetStringAsync(Videos)}");
    }

    private Task<FileInfo> WaitConverted(string path) => Wait(async () => await Info(path) is { ContentType: Converted } file ? file : null, path + " was not converted");

    private Task<VideoVersion> WaitReady(string path, string version, VideoVersionState state = VideoVersionState.Ready) =>
        Wait(async () => (await Video(path)).Versions[version] is var v && v.State == state ? v : null, $"{version} of {path} did not become {state}");

    private static void SameTimes(byte[] before, byte[] after)
    {
        double[] Times(byte[] data, string stream)
        {
            var path = Path.Combine(Media, Guid.NewGuid().ToString("N"));
            File.WriteAllBytes(path, data);
            return [.. Run("ffprobe", "-v", "error", "-select_streams", stream, "-show_entries", "frame=pts_time", "-of", "csv=p=0", path).Output.Split(['\n', '\r', ','], StringSplitOptions.RemoveEmptyEntries)
                .Select(t => double.Parse(t, CultureInfo.InvariantCulture))];
        }

        var (a, b) = (Times(before, "v:0"), Times(after, "v:0"));
        Assert.Equal(a.Length, b.Length);
        for (var i = 0; i < a.Length; i++) Assert.Equal(a[i] - a[0], b[i] - b[0], 0.005);
    }

    [FfmpegFact]
    public async Task Smaller_videos_take_the_place_of_originals()
    {
        await Set(new VideoSettings(Replace: true), "");
        var film = Large("a.mp4", "-metadata", "title=Holiday", "-metadata", "location=+48.1+011.5/");
        var original = await Upload("a.mp4", film);
        Assert.NotNull(original.SentSha256); // The place was removed.
        var made = await WaitConverted("a.mp4");
        Assert.True(made.Length < original.Length * 0.85);
        Assert.Equal(original.SentSha256, made.SentSha256);

        var response = await _admin.GetAsync(Files + "a.mp4");
        Assert.Equal("video/mp4", response.Content.Headers.ContentType!.ToString());
        var data = await response.Content.ReadAsByteArrayAsync();
        var info = Look(data);
        Assert.Equal(("h264", "aac", 640, 480), (info.Video, info.Audio, info.Width, info.Height));
        Assert.Equal(20, info.Seconds, 0.2);
        Assert.Equal("Holiday", info.Tags!["title"]);
        SameTimes(film, data);

        // Who watches the original goes on with it.
        var visitor = Client(redirect: false);
        var old = await visitor.GetAsync(new Uri(original.PublicUrl!).PathAndQuery);
        Assert.Equal(HttpStatusCode.OK, old.StatusCode);
        Assert.Equal(original.Sha256, Convert.ToHexStringLower(SHA256.HashData(await old.Content.ReadAsByteArrayAsync())));
        var part = new HttpRequestMessage(HttpMethod.Get, Files + "a.mp4") { Headers = { { "Range", "bytes=1000-1999" }, { "If-Range", $"\"{original.Sha256}\"" } } };
        var rest = await _admin.SendAsync(part);
        Assert.Equal(HttpStatusCode.PartialContent, rest.StatusCode);
        Assert.Equal($"\"{original.Sha256}\"", rest.Headers.ETag!.Tag);

        // The same video again needs no encoding, neither here nor there.
        Assert.Equal(made.Sha256, (await WaitConverted("a.mp4")).Sha256);
        await Upload("b.mp4", film);
        Assert.Equal(made.Sha256, (await WaitConverted("b.mp4")).Sha256);
        var known = await _admin.PostAsync("/v1/projects/shop/batch", new StringContent($$"""{"operations":[{"action":"Put","path":"c.mp4","contentType":"video/mp4","sha256":"{{original.SentSha256}}"}]}""", new MediaTypeHeaderValue("application/json")));
        Assert.True(known.IsSuccessStatusCode, await known.Content.ReadAsStringAsync());
        Assert.Equal(made.Sha256, (await Info("c.mp4")).Sha256);

        var queue = (await _admin.GetFromJsonAsync(Videos, ZefirinJson.Default.VideoQueue))!;
        Assert.True(queue is { Available: true, Waiting: 0, Replaced: 2, Problem: null }, queue.ToString());
        Assert.Contains("zefirin_videos_replaced_total 2", await _admin.GetStringAsync("/metrics"));
        Assert.Empty(Directory.EnumerateFileSystemEntries(Path.Combine(_root, "d0", "video-work")));

        // An original that was restored stays.
        var versions = await _admin.GetFromJsonAsync("/v1/projects/shop/versions/a.mp4", ZefirinJson.Default.FileVersionList);
        Assert.Equal([made.Sha256, original.Sha256], versions!.Files.Select(f => f.Sha256));
        (await _admin.PostAsync($"/v1/projects/shop/restore/a.mp4?version={versions.Files[1].Version}", null)).EnsureSuccessStatusCode();
        await Task.Delay(1500);
        Assert.Equal(original.Sha256, (await Info("a.mp4")).Sha256);
        Assert.Equal(0, (await _admin.GetFromJsonAsync(Videos, ZefirinJson.Default.VideoQueue))!.Waiting);
    }

    [FfmpegFact]
    public async Task Originals_are_deleted_after_their_time_also_with_versions()
    {
        await StopAsync();
        _settings["Zefirin:Videos:KeepOriginal"] = "00:00:01";
        Start();
        (await _admin.PatchAsync("/v1/projects/shop", JsonContent.Create(new UpdateProject(Versions: new VersionSettings(30)), ZefirinJson.Default.UpdateProject))).EnsureSuccessStatusCode();
        await Upload("a.mp4", [1, 2, 3], "text/plain");
        await Set(new VideoSettings(Replace: true));
        var original = await Upload("a.mp4", Large());
        var made = await WaitConverted("a.mp4");
        async Task<string[]> Kept() => [.. (await _admin.GetFromJsonAsync("/v1/projects/shop/versions/a.mp4", ZefirinJson.Default.FileVersionList))!.Files.Select(f => f.Sha256)];
        Assert.Equal(original.Sha256, (await Kept())[1]);
        await Task.Delay(2500);
        Inside<VideoJobs>()!.LookSoon();
        var left = await Wait(async () => await Kept() is var kept && !kept.Contains(original.Sha256) ? kept : null, "The original was not deleted");
        Assert.Equal(2, left.Length); // The text from before is a version like any other.
        Assert.Equal(made.Sha256, left[0]);
    }

    [FfmpegFact]
    public async Task What_is_small_or_would_lose_something_stays()
    {
        await Set(new VideoSettings(Replace: true));
        (await _admin.PatchAsync("/v1/projects/shop", JsonContent.Create(new UpdateProject(Rules: [new PathRule("raw/", Metadata: MetadataHandling.Keep)]), ZefirinJson.Default.UpdateProject))).EnsureSuccessStatusCode();
        var small = Film("a.mp4", "-c:v", "libx264", "-crf", "34", "-pix_fmt", "yuv420p", "-c:a", "aac", "-b:a", "48k");
        var two = Large("a.mkv", "-map", "0:v", "-map", "1:a", "-map", "1:a");
        var files = new[]
        {
            await Upload("small.mp4", small), await Upload("two.mkv", two, "video/x-matroska"), await Upload("raw/a.mp4", Large()),
            await Upload("broken.mp4", RandomNumberGenerator.GetBytes(200_000)), await Upload("cut.mp4", Large("a.mp4")[..200_000]),
        };
        await Wait(async () => (await _admin.GetFromJsonAsync(Videos, ZefirinJson.Default.VideoQueue))!.Waiting == 0 && Query("d0", "SELECT path FROM videos WHERE state = 1").Count == 4 ? "" : null, "Not everything was looked at");
        foreach (var file in files) Assert.Equal(file.Sha256, (await Info(file.Path)).Sha256);
        Assert.Equal(["broken.mp4 It can't be read.", "cut.mp4 It can't be read.", "small.mp4 It would not get much smaller.", "two.mkv It has more than one picture and one sound, which would be lost."],
            Query("d0", "SELECT path || ' ' || problem FROM videos ORDER BY path"));

        // Not tried again after a restart.
        await StopAsync();
        Start();
        await Task.Delay(1500);
        Assert.Equal(0, (await _admin.GetFromJsonAsync(Videos, ZefirinJson.Default.VideoQueue))!.Waiting);
    }

    [FfmpegFact]
    public async Task Sizes_are_made_when_somebody_asks()
    {
        await Set(new VideoSettings(), "");
        var original = await Upload("a.mov", Large("a.mov", "-vf", "drawbox=color=red:t=3"), "video/quicktime");
        var video = await Video("a.mov");
        Assert.Equal((640, 480, "h264", "aac", 20.0), (video.Width, video.Height, video.VideoCodec, video.AudioCodec, Math.Round(video.Seconds)));
        Assert.Equal(["360p", "480p", "av1", "hls", "poster"], video.Versions.Keys.Order());
        Assert.Equal(VideoVersionState.Ready, video.Versions["poster"].State);

        var visitor = Client(redirect: false);
        var address = new Uri(video.Versions["360p"].Url!).PathAndQuery;
        var first = await visitor.GetAsync(address);
        Assert.Equal(HttpStatusCode.Redirect, first.StatusCode);
        Assert.Equal(new Uri(original.PublicUrl!).PathAndQuery, first.Headers.Location!.ToString());
        Assert.True(first.Headers.CacheControl!.MaxAge <= TimeSpan.FromMinutes(1));

        await WaitReady("a.mov", "360p");
        var second = await visitor.GetAsync(address);
        Assert.Equal((HttpStatusCode.OK, "video/mp4"), (second.StatusCode, second.Content.Headers.ContentType!.ToString()));
        Assert.Contains("immutable", second.Headers.CacheControl!.ToString());
        var small = await second.Content.ReadAsByteArrayAsync();
        Assert.Equal((480, 360, "h264"), Look(small) is var made ? (made.Width, made.Height, made.Video) : default);
        Assert.Null(Look(small).Tags);
        var range = await visitor.SendAsync(new HttpRequestMessage(HttpMethod.Get, address) { Headers = { { "Range", "bytes=10-19" } } });
        Assert.Equal(small[10..20], await range.Content.ReadAsByteArrayAsync());

        var client = new ZefirinProject(_admin, "shop", _admin.DefaultRequestHeaders.Authorization!.Parameter!);
        await using (var download = await client.OpenAsync("a.mov", version: "360p"))
            Assert.Equal((small.Length, null), (download!.Length, download.Sha256));
        Assert.Equal(VideoVersionState.Ready, (await client.VideoAsync("a.mov")).Versions["360p"].State);
        Assert.True((await client.VideosAsync()).Available);

        // Without public paths, a key or a signature does the same.
        Assert.Equal(small, await _admin.GetByteArrayAsync(Files + "a.mov?as=360p"));
        var signed = await (await _admin.PostAsync("/v1/projects/shop/sign", JsonContent.Create(new SignRequest("GET", "a.mov", 600), ZefirinJson.Default.SignRequest))).Content.ReadFromJsonAsync(ZefirinJson.Default.SignedUrl);
        var path = new Uri(signed!.Url).PathAndQuery;
        Assert.Equal(small, await visitor.GetByteArrayAsync(path + "&as=360p"));
        var later = await visitor.GetAsync(path + "&as=480p");
        Assert.Equal(HttpStatusCode.Redirect, later.StatusCode);
        Assert.Equal(original.Length, (await visitor.GetByteArrayAsync(later.Headers.Location!.ToString())).Length);

        var poster = await visitor.GetAsync(new Uri(video.Versions["poster"].Url!).PathAndQuery);
        Assert.Equal("image/jpeg", poster.Content.Headers.ContentType!.ToString());
        var picture = Path.Combine(Media, "poster.jpg");
        await File.WriteAllBytesAsync(picture, await poster.Content.ReadAsByteArrayAsync());
        Assert.Equal("640,480", Run("ffprobe", "-v", "error", "-show_entries", "stream=width,height", "-of", "csv=p=0", picture).Output.Trim());

        Assert.Equal(HttpStatusCode.BadRequest, (await _admin.GetAsync(Files + "a.mov?as=700p")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await visitor.GetAsync(address.Replace("360p", "700p"))).StatusCode);
        Assert.Equal(HttpStatusCode.Redirect, (await visitor.GetAsync(Regex.Replace(address, "/v/shop/[^/]+/", "/v/shop/0/"))).StatusCode);
    }

    [FfmpegFact]
    public async Task HLS_uses_parts_of_one_file()
    {
        await Set(new VideoSettings(Early: ["hls"]), "");
        await Upload("a.mp4", Large());
        await WaitReady("a.mp4", "360p");
        var visitor = Client(redirect: false);
        var master = new Uri((await WaitReady("a.mp4", "hls")).Url!).PathAndQuery;
        await Wait(async () => Regex.Count(await visitor.GetStringAsync(master), "RESOLUTION") == 2 ? "" : null, "Both sizes");
        var lines = (await visitor.GetStringAsync(master)).Split('\n');
        Assert.Contains(lines, l => l.EndsWith("RESOLUTION=480x360"));
        var list = (await visitor.GetStringAsync(lines.First(l => l.StartsWith("/v/")))).Split('\n');

        // Put together from its ranges, it is a whole video.
        var whole = new MemoryStream();
        var parts = list.Zip(list.Skip(1)).Where(p => p.First.StartsWith("#EXT-X-BYTERANGE:")).Select(p => (p.First[17..].Split('@'), p.Second)).ToList();
        Assert.InRange(parts.Count, 3, 5);
        var start = Regex.Match(string.Join('\n', list), "URI=\"(.+)\",BYTERANGE=\"([0-9]+)@0\"");
        foreach (var (length, from, uri) in parts.Select(p => (long.Parse(p.Item1[0]), long.Parse(p.Item1[1]), p.Second)).Prepend((long.Parse(start.Groups[2].Value), 0, start.Groups[1].Value)))
        {
            var response = await visitor.SendAsync(new HttpRequestMessage(HttpMethod.Get, uri) { Headers = { { "Range", $"bytes={from}-{from + length - 1}" } } });
            Assert.Equal(HttpStatusCode.PartialContent, response.StatusCode);
            await response.Content.CopyToAsync(whole);
        }

        SameTimes(await visitor.GetByteArrayAsync(master.Replace("/hls/", "/360p/")), whole.ToArray());
        Assert.Equal(20, list.Where(l => l.StartsWith("#EXTINF:")).Sum(l => double.Parse(l[8..^1], CultureInfo.InvariantCulture)), 0.2);

        // The addresses of private ones keep what gives access.
        Assert.Contains($"\n{Files}a.mp4?as=360p-hls\n", await _admin.GetStringAsync(Files + "a.mp4?as=hls"));
    }

    [FfmpegFact]
    public async Task Sound_is_made_smaller()
    {
        await Set(new VideoSettings(Early: ["opus", "aac"]));
        await Upload("a.wav", Film("a.wav", "-map", "1:a"), "audio/wav");
        await WaitReady("a.wav", "opus");
        await WaitReady("a.wav", "aac");
        var opus = await _admin.GetAsync(Files + "a.wav?as=opus");
        Assert.Equal("audio/webm", opus.Content.Headers.ContentType!.ToString());
        Assert.Equal(("opus", null), Look(await opus.Content.ReadAsByteArrayAsync()) is var info ? (info.Audio, info.Video) : default);
        Assert.Equal("aac", Look(await _admin.GetByteArrayAsync(Files + "a.wav?as=aac")).Audio);
        Assert.Equal(["aac", "opus"], (await Video("a.wav")).Versions.Keys.Order());
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await _admin.GetAsync(Files + "a.wav?as=poster")).StatusCode);
    }

    [FfmpegFact]
    public async Task What_is_watched_a_lot_gets_AV1()
    {
        await Set(new VideoSettings(Av1Views: 3));
        await Upload("a.mp4", Large());
        for (var i = 0; i < 3; i++) await _admin.GetByteArrayAsync(Files + "a.mp4");
        await _admin.SendAsync(new HttpRequestMessage(HttpMethod.Get, Files + "a.mp4") { Headers = { { "Range", "bytes=5000-" } } }); // Not one more.
        Assert.Equal(3, (await Video("a.mp4")).Views);
        Inside<VideoJobs>()?.LookSoon(); // Instead of once a minute.
        await WaitReady("a.mp4", "av1");
        Assert.Equal("av1", Look(await _admin.GetByteArrayAsync(Files + "a.mp4?as=av1")).Video);
        Assert.Equal(["3"], Query("d0", "SELECT CAST(count AS TEXT) FROM views"));
    }

    [FfmpegFact]
    public async Task Reposts_share_their_views_and_the_work()
    {
        await Set(new VideoSettings(Av1Views: 3));
        var film = Large();
        string[] paths = [.. Enumerable.Range(0, 4).Select(i => $"{i}.mp4")];
        foreach (var path in paths) await Upload(path, film);
        for (var i = 0; i < 3; i++) await _admin.GetByteArrayAsync(Files + paths[i]); // Once each.
        Inside<VideoJobs>()!.LookSoon();
        foreach (var path in paths) await WaitReady(path, "av1");
        Assert.Contains("zefirin_videos_made_total 1\n", await _admin.GetStringAsync("/metrics"));

        await Set(new VideoSettings(Replace: true, Av1Views: 0));
        var made = new HashSet<string>();
        foreach (var path in paths) made.Add((await WaitConverted(path)).Sha256);
        Assert.Single(made); // Encoded once.
    }

    [FfmpegFact]
    public async Task All_sizes_are_made_together_and_used_again()
    {
        await Set(new VideoSettings(Replace: true, Early: ["hls", "480p", "360p"]));
        var film = Large("a.mp4", "-metadata", "title=Holiday");
        await Upload("a.mp4", film);
        await WaitConverted("a.mp4");
        await WaitReady("a.mp4", "360p");
        await WaitReady("a.mp4", "480p");
        var (large, small, now) = (await _admin.GetByteArrayAsync(Files + "a.mp4?as=480p"), await _admin.GetByteArrayAsync(Files + "a.mp4?as=360p"), await _admin.GetByteArrayAsync(Files + "a.mp4"));
        Assert.Equal((480, 360), (Look(large).Size, Look(small).Size));
        SameTimes(film, large);
        SameTimes(film, small);
        Assert.Equal("Holiday", Look(now).Tags!["title"]);
        Assert.Equal(Pictures(large), Pictures(now)); // Not encoded a second time.

        static string Pictures(byte[] data)
        {
            var path = Path.Combine(Media, Guid.NewGuid().ToString("N"));
            File.WriteAllBytes(path, data);
            return Run("ffmpeg", "-v", "error", "-i", path, "-map", "0:v", "-f", "md5", "-").Output.Trim();
        }
    }

    [FfmpegFact]
    public async Task HDR_stays_unless_the_project_wants_otherwise()
    {
        await Set(new VideoSettings(Replace: true));
        var original = await Upload("a.mp4", Hdr());
        await Wait(async () => (await _admin.GetFromJsonAsync(Videos, ZefirinJson.Default.VideoQueue))!.Waiting == 0 && Query("d0", "SELECT problem FROM videos WHERE state = 1") is [VideoMaker.IsHdr] ? "" : null, "It was not looked at");
        Assert.Equal(original.Sha256, (await Info("a.mp4")).Sha256);
        await Set(new VideoSettings(Replace: true, ReplaceHdr: true));
        await WaitConverted("a.mp4");
    }

    [FfmpegFact]
    public async Task Paths_and_sizes_are_as_the_project_wants()
    {
        await Set(new VideoSettings(Replace: true, MinSaving: 30, Sizes: [240, 480], Early: ["240p"], Rules: [new("raw/", Enabled: false), new("keep/", Replace: false)]), "");
        var film = Large();
        var raw = await Upload("raw/a.mp4", film);
        var kept = await Upload("keep/a.mp4", film);
        await Upload("a.mp4", film);
        await WaitReady("a.mp4", "240p");
        await WaitConverted("a.mp4");
        Assert.Equal(raw.Sha256, (await Info("raw/a.mp4")).Sha256);
        Assert.Equal(kept.Sha256, (await Info("keep/a.mp4")).Sha256);
        Assert.Equal(["240p", "480p", "av1", "hls", "poster"], (await Video("keep/a.mp4")).Versions.Keys.Order());
        Assert.Equal(240, Look(await _admin.GetByteArrayAsync(Files + "keep/a.mp4?as=240p")).Size); // Made from the same content.
        Assert.Equal(HttpStatusCode.Conflict, (await _admin.GetAsync(Files + "raw/a.mp4?as=240p")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await _admin.GetAsync(Files + "a.mp4?as=360p")).StatusCode);

        // Another quality has another address, and is made again.
        var before = (await Video("keep/a.mp4")).Versions["240p"];
        await Set(new VideoSettings(Sizes: [240, 480], H264Quality: 35), "");
        var after = (await Video("keep/a.mp4")).Versions["240p"];
        Assert.NotEqual(before.Url, after.Url);
        Assert.Equal(VideoVersionState.None, after.State);
        await _admin.GetAsync(Files + "keep/a.mp4?as=240p");
        Assert.True((await WaitReady("keep/a.mp4", "240p")).Length < before.Length);
    }

    [FfmpegFact]
    public async Task What_saved_too_little_is_looked_at_again_with_other_settings()
    {
        await Set(new VideoSettings(Replace: true, MinSaving: 90, H264Quality: 10));
        await Upload("a.mp4", Film("a.mp4", "-c:v", "libx264", "-preset", "ultrafast", "-crf", "20", "-pix_fmt", "yuv420p", "-c:a", "aac"));
        await Wait(async () => (await _admin.GetFromJsonAsync(Videos, ZefirinJson.Default.VideoQueue))!.Waiting == 0 && Query("d0", "SELECT problem FROM videos WHERE state = 1") is [VideoMaker.IsTooLittle] ? "" : null, "It was not looked at");
        await Set(new VideoSettings(Replace: true, MinSaving: 5, H264Quality: 32));
        await WaitConverted("a.mp4");
    }

    [FfmpegFact]
    public async Task Without_a_preview_image_nobody_tries_again_and_again()
    {
        await Set(new VideoSettings());
        var film = Large("a.mp4", "-movflags", "+faststart");
        film.AsSpan(film.AsSpan().IndexOf("mdat"u8) + 4).Fill(0xFF);
        await Upload("a.mp4", film);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await _admin.GetAsync(Files + "a.mp4?as=poster")).StatusCode);
        var time = Stopwatch.StartNew();
        for (var i = 0; i < 20; i++) Assert.Equal(HttpStatusCode.UnprocessableEntity, (await _admin.GetAsync(Files + "a.mp4?as=poster")).StatusCode);
        Assert.True(time.ElapsedMilliseconds < 1000, $"{time.Elapsed}");
        Assert.Equal(VideoVersionState.Original, (await Video("a.mp4")).Versions["poster"].State);
    }

    [FfmpegFact]
    public async Task Turned_shifted_and_colorful_videos_are_right()
    {
        await Set(new VideoSettings(Replace: true, ReplaceHdr: true));
        var turned = Path.Combine(Media, "turned.mov");
        File.WriteAllBytes(turned, Large("a.mov"));
        var output = Path.Combine(Media, "turned2.mov");
        Assert.Equal(0, Run("ffmpeg", "-v", "error", "-y", "-display_rotation", "90", "-i", turned, "-c", "copy", output).Code);
        await Upload("turned.mov", await File.ReadAllBytesAsync(output), "video/quicktime");
        await Upload("hdr.mp4", Hdr());
        // Without a length in it, as from a browser, and with sound that begins later.
        await Upload("live.webm", Film("a.webm", "-af", "adelay=0", "-c:v", "libvpx-vp9", "-deadline", "realtime", "-cpu-used", "8", "-crf", "4", "-b:v", "0", "-c:a", "libopus", "-live", "1"), "video/webm");

        await WaitConverted("turned.mov");
        Assert.Equal((480, 640), Look(await _admin.GetByteArrayAsync(Files + "turned.mov")) is var a ? (a.Width, a.Height) : default);
        await WaitConverted("hdr.mp4");
        Assert.Equal((false, "yuv420p", "h264"), Look(await _admin.GetByteArrayAsync(Files + "hdr.mp4")) is var b ? (b.Hdr, b.PixelFormat, b.Video) : default);
        await WaitConverted("live.webm");
        Assert.Equal(20, Look(await _admin.GetByteArrayAsync(Files + "live.webm")).Seconds, 0.3);
    }

    [FfmpegTheory]
    [InlineData("0.007")]
    [InlineData("0.5")]
    [InlineData("9")]
    public async Task Pictures_that_begin_after_the_sound_stay_in_time(string delay)
    {
        await Set(new VideoSettings(Replace: true, Early: ["480p", "360p"]), "");
        var (plain, late) = (Path.Combine(Media, $"plain{delay}.mp4"), Path.Combine(Media, $"late{delay}.mp4"));
        await File.WriteAllBytesAsync(plain, Large());
        var (code, output) = Run("ffmpeg", "-v", "error", "-y", "-itsoffset", delay, "-i", plain, "-i", plain, "-map", "0:v", "-map", "1:a", "-c", "copy", late);
        Assert.True(code == 0, output);
        var film = await File.ReadAllBytesAsync(late);
        await Upload("a.mp4", film);
        await WaitConverted("a.mp4");
        await WaitReady("a.mp4", "360p");
        foreach (var address in new[] { "a.mp4", "a.mp4?as=360p" })
        {
            var made = await _admin.GetByteArrayAsync(Files + address);
            SameTimes(film, made);
            var (before, after) = (Look(film), Look(made));
            Assert.Equal(before.VideoStart - before.AudioStart, after.VideoStart - after.AudioStart, 0.03);
        }
    }

    [FfmpegFact]
    public async Task Many_can_need_FFmpeg_right_after_the_start()
    {
        if (Inside<VideoMaker>() is not { } maker) return;
        var checks = await Task.WhenAll(Enumerable.Range(0, 20).Select(i => Task.Run(async () =>
        {
            await Task.Delay(i * 20);
            return await maker.CheckAsync(CancellationToken.None);
        })));
        Assert.DoesNotContain(false, checks);
        Assert.Null(maker.Problem);
    }

    [FfmpegFact]
    public async Task Work_goes_on_after_a_restart()
    {
        await Set(new VideoSettings(Replace: true));
        await Upload("a.mp4", Large());
        await StopAsync();
        Start();
        await WaitConverted("a.mp4");
    }

    [Fact]
    public async Task Without_FFmpeg_originals_are_sent()
    {
        await StopAsync();
        _settings["Zefirin:Videos:FfmpegPath"] = null;
        Start();
        Assert.Equal(HttpStatusCode.NotFound, (await _admin.GetAsync(Files + "a.mp4?as=720p")).StatusCode);
        await Set(new VideoSettings(Replace: true, Early: ["720p"]));
        var data = RandomNumberGenerator.GetBytes(100_000);
        await Upload("a.mp4", data);
        Assert.Equal(data, await _admin.GetByteArrayAsync(Files + "a.mp4?as=720p"));
        Assert.Equal(HttpStatusCode.Conflict, (await _admin.GetAsync(Videos + "/a.mp4")).StatusCode);
        Assert.False((await _admin.GetFromJsonAsync(Videos, ZefirinJson.Default.VideoQueue))!.Available);
    }

    [Fact]
    public async Task Settings_are_checked_and_can_be_turned_off()
    {
        foreach (var wrong in new[] { new VideoSettings(Early: ["replace"]), new VideoSettings(Early: ["9p"]), new VideoSettings(Av1Views: -1), new VideoSettings(Sizes: [720], Early: ["360p"]), new VideoSettings(Rules: [new("", Replace: true)]) })
            Assert.Equal(HttpStatusCode.BadRequest, (await _admin.PatchAsync("/v1/projects/shop", JsonContent.Create(new UpdateProject(Videos: wrong), ZefirinJson.Default.UpdateProject))).StatusCode);
        await Set(new VideoSettings(Replace: true, Early: ["poster", "720p"], Av1Views: 5, Sizes: [240, 720], Rules: [new("b/", Enabled: false), new("a/", Early: [])]));
        var config = (await _admin.GetFromJsonAsync("/v1/projects/shop/config", ZefirinJson.Default.ProjectConfig))!;
        Assert.True(config.Videos is { Replace: true, Early: ["poster", "720p"], Av1Views: 5, Sizes: [240, 720], Rules: [{ Prefix: "a/", Early: [] }, { Prefix: "b/", Enabled: false }] });
        var same = await _admin.PutAsync("/v1/projects/shop/config", JsonContent.Create(config, ZefirinJson.Default.ProjectConfig));
        Assert.Empty((await same.Content.ReadFromJsonAsync(ZefirinJson.Default.ConfigResult))!.Changes);
        var response = await _admin.PutAsync("/v1/projects/shop/config", JsonContent.Create(config with { Videos = null }, ZefirinJson.Default.ProjectConfig));
        Assert.Equal(["videos"], (await response.Content.ReadFromJsonAsync(ZefirinJson.Default.ConfigResult))!.Changes);
        await Set(new VideoSettings());
        await Set(new VideoSettings(Enabled: false));
        Assert.Null((await _admin.GetFromJsonAsync("/v1/projects/shop", ZefirinJson.Default.ProjectInfo))!.Videos);
    }
}
