using System.Text;
using Zefirin.Contracts;
using Zefirin.Server;
using Zefirin.Server.Videos;
using Zefirin.Storage;

namespace Zefirin.Tests;

/// <summary>What can be tested of videos without FFmpeg.</summary>
public sealed class VideoTests : StorageTestBase
{
    private static MediaInfo Media(int width = 1920, int height = 1080, string? video = "h264", string? audio = "aac", double start = 0, double seconds = 60) =>
        new(seconds, start, width, height, 30, video, "yuv420p", false, audio, 2, start, start, 0, 1, 0, "mov,mp4,m4a,3gp,3g2,mj2");

    [Theory]
    [InlineData(0.5, 0.1, false, 0, 0.55)] // Up slowly.
    [InlineData(0.68, 0.1, false, 0, 0.7)] // Never over the target.
    [InlineData(0.7, 0.6, false, 0, 0.2)] // Down at once.
    [InlineData(0.3, 0.9, false, 0, 0)]
    [InlineData(0.3, 0.9, false, 0.04, 0.04)] // What has waited for too long goes on.
    [InlineData(0.6, 0.1, true, 0, 0.3)] // Requests take longer than usual.
    public void Encoders_get_what_is_left(double share, double others, bool slow, double least, double expected) =>
        Assert.Equal(expected, ProcessorShare.Next(share, others, 0.8, slow, least), 5);

    [Fact]
    public async Task Load_can_be_measured()
    {
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux())
        {
            Assert.Null(SystemLoad.Processors());
            return;
        }

        var before = SystemLoad.Processors()!.Value;
        await Task.Delay(300);
        var after = SystemLoad.Processors()!.Value;
        Assert.InRange(after.Possible - before.Possible, 0.1, 2.0 * Environment.ProcessorCount);
        Assert.InRange(after.Busy - before.Busy, 0, after.Possible - before.Possible + 0.1);
        Assert.InRange(SystemLoad.FreeMemory(), 1024 * 1024, long.MaxValue - 1);
        Assert.InRange(SystemLoad.Count, 0.01, Environment.ProcessorCount);
    }

    [Theory]
    [InlineData("1080p", 1280, 720, "720p")] // Never larger than the original.
    [InlineData("1080p-hls", 1280, 720, "720p-hls")]
    [InlineData("720p", 3840, 2160, "720p")]
    [InlineData("720p", 1080, 1920, "720p")] // Upright.
    [InlineData("1080p", 400, 300, "360p")]
    [InlineData("av1", 400, 300, "av1")]
    public void Sizes_fit_the_video(string name, int width, int height, string expected) => Assert.Equal(expected, Recipe().Fitting(name, Media(width, height)));

    private static VideoRecipe Recipe(VideoSettings? settings = null, VideoOptions? options = null) => VideoRecipe.For(Guid.Empty, settings, options ?? new VideoOptions());

    [Fact]
    public void Only_known_versions_can_be_asked_for()
    {
        Assert.All(new[] { "poster", "360p", "1080p", "720p-hls", "720p-parts", "av1", "opus", "aac", "hls" }, n => Assert.True(Recipe().IsKnown(n)));
        Assert.All(new[] { "replace", "", "719p", "p", "-hls", "poster-hls", "av1-parts", "+720p", "0720p", "../x" }, n => Assert.False(Recipe().IsKnown(n)));
        Assert.Equal(["360p", "720p"], Recipe().ForHls(Media(1280, 720)));
        Assert.Equal((406, 720), FFmpeg.SizeFor(Media(1080, 1920) with { Width = 1080, Height = 1916 }, 406) is var (w, h) ? (w, h) : default);
    }

    [Fact]
    public void Videos_are_cut_where_pictures_stand_for_themselves()
    {
        // A key picture every 3 seconds, on a time that begins at 5.
        var list = new StringBuilder();
        for (var i = 0; i < 300; i++) list.Append(System.Globalization.CultureInfo.InvariantCulture, $"{5 + i / 10.0:0.000000},{(i % 30 == 0 ? "K__" : "___")}\n");
        list.Append("4.900000,KD_\nN/A,___\n");
        var (pieces, frames, last) = FFmpeg.ReadFrames(list.ToString(), Media(start: 5, seconds: 30));
        Assert.Equal(301, frames);
        Assert.Equal(29.9, last, 5);
        Assert.Equal([0, 9, 18, 27], pieces.Select(p => Math.Round(p.From, 2)));
        Assert.Null(pieces[^1].Length);
        Assert.Equal(27, pieces[..^1].Sum(p => p.Length!.Value), 0.01);
    }

    [Fact]
    public void The_first_piece_is_shorter_if_the_picture_begins_after_the_sound()
    {
        var info = Media() with { VideoStart = 9 };
        var (pieces, _, _) = FFmpeg.ReadFrames("9.000000,K__\n14.000000,K__\n18.000000,K__\n22.000000,K__\n", info);
        Assert.Equal([new Piece(0, 17.999), new Piece(17.999, null)], pieces.Select(p => new Piece(Math.Round(p.From, 6), p.Length is { } l ? Math.Round(l, 6) : null)));
        Assert.Equal("ffconcat version 1.0\nfile '0'\nduration 9\nfile '1'\n", FFmpeg.JoinList(pieces, info, i => $"{i}"));
        var arguments = FFmpeg.EncodePiece("in", [(1080, "a")], info, pieces[0], false, Recipe(), slowly: false);
        Assert.Contains(arguments, a => a.EndsWith(",trim=end=17.999", StringComparison.Ordinal));
        Assert.DoesNotContain("-t", arguments);
    }

    [Fact]
    public void All_sizes_are_made_from_one_reading()
    {
        Assert.Equal([4, 2, 1], FFmpeg.ThreadsFor([1080, 720, 360]));
        Assert.Equal([4], FFmpeg.ThreadsFor([360]));
        var arguments = FFmpeg.EncodePiece("in", [(1080, "a"), (360, "b")], Media(3840, 2160), new Piece(8, 8), false, Recipe(), slowly: false);
        Assert.Single(arguments, "-i");
        Assert.Contains("[0:0]scale=1920:1080:flags=lanczos,setsar=1,format=yuv420p,trim=end=8,split=2[v0][s1];[s1]scale=640:360:flags=lanczos,setsar=1[v1]", arguments);
        Assert.Equal(["sizes", "sizes", "av1", "poster"], new[] { "720p", "360p-parts", "av1", "poster" }.Select(VideoVersions.GroupOf));
    }

    [Fact]
    public void The_false_error_of_FFmpeg_8_is_not_taken_for_one()
    {
        const string no = "[opus @ 0x5621f37f5700] Error parsing Opus packet header.";
        Assert.Equal("", FFmpeg.PlayErrors(no));
        Assert.Equal("", FFmpeg.PlayErrors(""));
        Assert.Equal("[opus @ 0x1] Error decoding", FFmpeg.PlayErrors($"{no}\n[opus @ 0x1] Error decoding\n"));
    }

    [Fact]
    public void Dolby_Vision_is_HDR() => Assert.True(FFmpeg.ReadProbe(
        """{"streams":[{"index":0,"codec_type":"video","codec_name":"hevc","width":10,"height":10,"side_data_list":[{"side_data_type":"DOVI configuration record","dv_profile":5}]}],"format":{"duration":"1"}}""")!.Hdr);

    [Fact]
    public void Turned_videos_have_their_sides_swapped()
    {
        var info = FFmpeg.ReadProbe("""
            {"streams":[
              {"index":0,"codec_type":"audio","codec_name":"aac","channels":1,"start_time":"0.05"},
              {"index":1,"codec_type":"video","codec_name":"hevc","width":1920,"height":1080,"pix_fmt":"yuv420p10le","color_transfer":"arib-std-b67","avg_frame_rate":"30000/1001","start_time":"0.0","side_data_list":[{"rotation":-90}]},
              {"index":2,"codec_type":"data"},
              {"index":3,"codec_type":"video","codec_name":"mjpeg","disposition":{"attached_pic":1}}],
             "format":{"format_name":"mov,mp4","duration":"12.5","start_time":"0.0","tags":{"title":"A","location":"+48+011/","TITLE2":"x"}}}
            """)!;
        Assert.Equal((1080, 1920, 1080), (info.Width, info.Height, info.Size));
        Assert.True(info.Hdr);
        Assert.Equal((1, 0, 0, 0.05), (info.VideoIndex, info.AudioIndex, info.Others, info.AudioStart));
        Assert.Equal(29.97, info.FrameRate, 2);
        Assert.False(info.PlaysEverywhere);
        Assert.Equal("title", Assert.Single(info.Tags!).Key);
        Assert.Null(FFmpeg.ReadProbe("""{"streams":[{"codec_type":"data"}],"format":{}}"""));
        Assert.Equal(1, FFmpeg.ReadProbe("""{"streams":[{"index":0,"codec_type":"video","codec_name":"vp9","width":10,"height":10,"tags":{"alpha_mode":"1"}}],"format":{"duration":"1"}}""")!.Others);
    }

    [Fact]
    public void Lists_for_HLS_have_all_parts()
    {
        var path = Path.Combine(_root, "parts.mp4");
        byte[] index =
        [
            0, 0, 0, 56, .. "sidx"u8, 0, 0, 0, 0, 0, 0, 0, 1, 0, 0, 3, 232, 0, 0, 0, 0, 0, 0, 0, 4, 0, 0, 0, 2,
            0, 0, 0, 100, 0, 0, 15, 160, 0x90, 0, 0, 0, 0, 0, 0, 50, 0, 0, 7, 208, 0x90, 0, 0, 0,
        ];
        Directory.CreateDirectory(_root);
        File.WriteAllBytes(path, [0, 0, 0, 12, .. "ftypabcd"u8, .. index, 1, 2, 3, 4, .. new byte[150]]);
        var list = HlsList.Read(path)!;
        Assert.Equal(72, list.Start);
        Assert.Equal([(100L, 4.0), (50L, 2.0)], list.Parts);
        Assert.Equal((200, 200), list.Bandwidth);
        Assert.Equal("""
            #EXTM3U
            #EXT-X-VERSION:7
            #EXT-X-PLAYLIST-TYPE:VOD
            #EXT-X-INDEPENDENT-SEGMENTS
            #EXT-X-TARGETDURATION:4
            #EXT-X-MAP:URI="?as=360p-parts",BYTERANGE="72@0"
            #EXTINF:4,
            #EXT-X-BYTERANGE:100@72
            ?as=360p-parts
            #EXTINF:2,
            #EXT-X-BYTERANGE:50@172
            ?as=360p-parts
            #EXT-X-ENDLIST

            """.ReplaceLineEndings("\n"), list.ToText("?as=360p-parts"));

        File.WriteAllBytes(path, [0, 0, 0, 12, .. "ftypabcd"u8, .. index, 1, 2, 3, 4, .. new byte[100]]); // Cut off.
        Assert.Null(HlsList.Read(path));
    }

    [Fact]
    public void Projects_can_have_their_own_sizes_and_quality()
    {
        var own = Recipe(new VideoSettings(Sizes: [720, 240, 1440], H264Quality: 20));
        Assert.Equal([240, 720, 1440], own.HlsSizes);
        Assert.Equal(["poster", "240p", "720p", "1440p", "av1", "hls"], own.Of(Media()));
        Assert.True(own.IsKnown("1440p-hls"));
        Assert.False(own.IsKnown("360p"));
        Assert.Contains("20", FFmpeg.EncodePiece("in", [(720, "a")], Media(), new Piece(0, null), false, own, slowly: false));

        // Another address and place in the cache for all that gives another result, and only for that.
        var usual = Recipe();
        Assert.Equal(usual.Version, Recipe(new VideoSettings(Sizes: [144], MinSaving: 15)).Version);
        VideoRecipe[] others =
        [
            own, Recipe(new VideoSettings(MaxHeight: 720)), Recipe(new VideoSettings(Av1Quality: 30)), Recipe(new VideoSettings(MinSaving: 30)), Recipe(new VideoSettings(OpusKilobits: 64)),
            Recipe(new VideoSettings(AacKilobits: 96)), Recipe(options: new VideoOptions { H264Preset = "slow" }), Recipe(options: new VideoOptions { Av1Preset = 4 }),
        ];
        Assert.Equal(others.Length + 1, others.Append(usual).Select(r => r.Version).Distinct().Count());
        Assert.True(Recipe(new VideoSettings(MinSaving: 30)).IsWorthIt(70, 100));
        Assert.False(Recipe(new VideoSettings(MinSaving: 30)).IsWorthIt(71, 100));
    }

    [Fact]
    public void Paths_can_have_their_own_rules()
    {
        var project = new Project(Guid.Empty, "a", "A", default, [], [], Videos: new VideoSettings(Replace: true, Early: ["poster"], Rules:
            [new("raw/", Enabled: false), new("raw/web/", Replace: false, Early: []), new("hdr/", ReplaceHdr: true)]));
        Assert.True(project.VideosAt("a.mp4") is { Replace: true, Early: ["poster"], Av1Views: 100 });
        Assert.Null(project.VideosAt("raw/a.mp4"));
        Assert.True(project.VideosAt("raw/web/a.mp4") is { Replace: false, Early: [], Av1Views: 100 });
        Assert.False(project.AcceptsConverted("a.mp4")); // It could be HDR that was replaced elsewhere.
        Assert.True(project.AcceptsConverted("hdr/a.mp4"));
        Assert.True((project with { Videos = new VideoSettings(Replace: true) }).AcceptsConverted("a.mp4"));
    }

    [Theory]
    [InlineData(21, 80)]
    [InlineData(22, 95)] // Over midnight.
    [InlineData(6, 95)]
    [InlineData(7, 80)]
    [InlineData(18, 0)]
    [InlineData(20, 80)]
    public void The_processor_limit_can_depend_on_the_hour(int hour, int expected) =>
        Assert.Equal(expected, new VideoOptions { CpuHours = { ["22-7"] = 95, ["18-20"] = 0 } }.CpuPercentAt(new TimeOnly(hour, 30)));

    [Fact]
    public void Wrong_settings_are_refused()
    {
        Assert.Null(new VideoOptions { CpuHours = { ["22-7"] = 95, ["7-22"] = 50 } }.Check());
        VideoOptions[] wrong =
        [
            new() { CpuHours = { ["22"] = 95 } }, new() { CpuHours = { ["7-7"] = 95 } }, new() { CpuHours = { ["7-25"] = 95 } }, new() { CpuHours = { ["7-9"] = 101 } }, new() { CpuHours = { ["22-7"] = 95, ["6-8"] = 50 } },
            new() { H264Preset = "best" }, new() { Av1Preset = 14 }, new() { MinSaving = 91 }, new() { MaxHeight = 10 }, new() { CpuPercent = 0 },
        ];
        Assert.All(wrong, o => Assert.NotNull(o.Check()));
        VideoSettings[] projects =
        [
            new(Sizes: []), new(Sizes: [720, 720]), new(Sizes: [100]), new(Sizes: [720], HlsSizes: [360]), new(Sizes: [240], Early: ["360p"]), new(H264Quality: 5), new(Av1Quality: 70), new(OpusKilobits: 1), new(AacKilobits: 999),
            new(Rules: [new("", Replace: true)]), new(Rules: [new("a/"), new("a/")]), new(Rules: [new("a/", Av1Views: -1)]), new(Rules: [new("a/", Early: ["9p"])]),
        ];
        Assert.All(projects, s => Assert.NotNull(VideosApi.Check(s)));
        Assert.Null(VideosApi.Check(new VideoSettings(Sizes: [240, 1440], HlsSizes: [240], Early: ["1440p", "hls"], Rules: [new("a/", Early: ["240p"])])));
    }

    /* ---- The sandbox, on Linux. On Windows, the tests with FFmpeg show that it works. ---- */

    private Task<MediaResult> RunScript(MediaRunner runner, string script, MediaPriority priority, CancellationToken cancellationToken = default)
    {
        var folder = Path.Combine(_root, "work");
        Directory.CreateDirectory(folder);
        return runner.RunAsync("/bin/bash", ["-c", script], folder, 1, priority, cancellationToken);
    }

    private static MediaRunner Runner(int cpuPercent) => new(new ServerOptions
    {
        Images = { WorkerPath = Path.Combine(AppContext.BaseDirectory.Replace(Path.Combine("tests", "Zefirin.Tests"), Path.Combine("src", "Zefirin.ImageWorker")), "Zefirin.ImageWorker") },
        Videos = { CpuPercent = cpuPercent, MemoryMegabytes = 512, Pieces = 4 },
    }, new Traffic(), Microsoft.Extensions.Logging.Abstractions.NullLogger<MediaRunner>.Instance);

    [Fact]
    public async Task Programs_can_only_use_their_folder()
    {
        if (!OperatingSystem.IsLinux()) return;
        await using var runner = Runner(80);
        File.WriteAllText(Path.Combine(_root, "secret"), "secret");
        Assert.Equal("made", (await RunScript(runner, "echo made > a; read x < a; echo $x", MediaPriority.Urgent)).Output.Trim());
        foreach (var forbidden in new[] { "read x < ../secret; echo $x", "read x < /etc/passwd; echo $x", "echo a > ../new", "(echo a)", "exec 3<>/dev/tcp/127.0.0.1/80 && echo a" })
        {
            var result = await RunScript(runner, forbidden, MediaPriority.Urgent);
            Assert.Equal("", result.Output.Trim());
            Assert.NotEqual("", result.Error);
        }

        Assert.False(File.Exists(Path.Combine(_root, "new")));
        Assert.Equal(3, (await RunScript(runner, "exit 3", MediaPriority.Urgent)).ExitCode);
    }

    [Fact]
    public async Task Programs_get_only_their_share_and_can_be_stopped()
    {
        if (!OperatingSystem.IsLinux()) return;
        await using var runner = Runner(cpuPercent: 100);
        using var stop = new CancellationTokenSource();
        var endless = RunScript(runner, "while :; do :; done", new MediaPriority(DateTimeOffset.UtcNow.AddDays(1)), stop.Token);
        for (var i = 0; i < 100 && runner.Count == 0; i++) await Task.Delay(100);
        Assert.Equal(1, runner.Count);
        Assert.InRange(runner.Share, 0.01, 1);
        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => endless.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(0, runner.Count);

        await using var none = Runner(cpuPercent: 0); // Nothing is ever left, but what is overdue goes on.
        using var soon = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => RunScript(none, "echo a", new MediaPriority(DateTimeOffset.UtcNow.AddDays(1)), soon.Token));
        Assert.Equal("a", (await RunScript(none, "echo a", new MediaPriority(DateTimeOffset.UtcNow.AddDays(-1)))).Output.Trim());
    }

    /* ---- In the storage ---- */

    private const string Mp4 = "video/mp4", Converted = Mp4 + FileEntry.ConvertedMark;

    private static async Task<byte[]?> Read(StorageEngine engine, Guid project, ulong? version = null)
    {
        if (await engine.OpenAsync(project, "a.mp4", version: version) is not { Stream: { } stream }) return null;
        await using var _ = stream;
        var copy = new MemoryStream();
        await stream.CopyToAsync(copy);
        return copy.ToArray();
    }

    private static async Task<FileEntry> Convert(StorageEngine engine, Guid project, string path, byte[] made)
    {
        var original = engine.Find(project, path)!;
        return (await engine.PutAsync(project, path, Converted, new MemoryStream(made),
            new PutOptions { SentHash = original.SentHash, KeepOriginal = true, Precondition = new Precondition(false, [original.Hash]) })).Entry;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)] // The project keeps versions too.
    public async Task Originals_stay_for_a_while(bool versions)
    {
        var project = Guid.NewGuid();
        var (sent, made) = (Data(300_000), Data(100_000, 2));
        ulong first;
        await using (var engine = await StorageEngine.OpenAsync(Options()))
        {
            engine.KeepPolicy = _ => versions ? new KeepPolicy(TimeSpan.FromDays(1)) : null;
            engine.KeepOriginals = TimeSpan.FromHours(1);
            var original = (await engine.PutAsync(project, "a.mp4", Mp4, new MemoryStream(sent))).Entry;
            first = original.Version;
            var now = await Convert(engine, project, "a.mp4", made);
            Assert.True(now.IsConverted);
            Assert.Equal(original.Hash, now.SentHash);
            Assert.Equal(first, engine.OriginalOf(project, now)!.Version);
            await engine.MaintainAsync();
            Assert.Equal(sent, await Read(engine, project, first));
        }

        await using (var engine = await StorageEngine.OpenAsync(Options()))
        {
            engine.KeepPolicy = _ => versions ? new KeepPolicy(TimeSpan.FromDays(1)) : null;
            engine.KeepOriginals = TimeSpan.FromHours(1);
            Assert.Equal(sent, await Read(engine, project, first)); // Also after a restart.
            await engine.MaintainAsync();
            Assert.NotNull(engine.OriginalOf(project, engine.Find(project, "a.mp4")!));

            engine.KeepOriginals = TimeSpan.Zero;
            await Task.Delay(20);
            await engine.MaintainAsync();
            Assert.Equal(versions, engine.OriginalOf(project, engine.Find(project, "a.mp4")!) is not null); // Otherwise the server deletes it.
            Assert.Equal(made, await Read(engine, project));
        }
    }

    [Fact]
    public async Task Deleting_a_converted_file_deletes_its_original()
    {
        var project = Guid.NewGuid();
        await using var engine = await StorageEngine.OpenAsync(Options());
        engine.KeepPolicy = _ => null;
        engine.KeepOriginals = TimeSpan.FromHours(1);
        await engine.PutAsync(project, "a.mp4", Mp4, new MemoryStream(Data(300_000)));
        await Convert(engine, project, "a.mp4", Data(100_000, 2));
        Assert.Equal(2, ExternalFiles());
        await engine.DeleteAsync(project, "a.mp4");
        await DeleteRemaining(engine, 0);
    }

    [Fact]
    public async Task Sending_an_original_again_gives_what_was_made_from_it()
    {
        var project = Guid.NewGuid();
        await using var engine = await StorageEngine.OpenAsync(Options());
        var (sent, made) = (Data(300_000), Data(100_000, 2));
        var original = (await engine.PutAsync(project, "a.mp4", Mp4, new MemoryStream(sent))).Entry;
        var converted = await Convert(engine, project, "a.mp4", made);

        // Only for those who accept that, as it is not what they have.
        Assert.Null(await engine.PutKnownAsync(project, "b.mp4", Mp4, original.Hash));
        var known = (await engine.PutKnownAsync(project, "b.mp4", Mp4, original.Hash, new PutOptions { AcceptConverted = true }))!.Value.Entry;
        Assert.Equal((converted.Hash, original.Hash, Converted), (known.Hash, known.SentHash, known.ContentType));

        var options = new PutOptions { SkipUnchanged = true, ExpectedHash = original.Hash };
        var same = (await engine.PutAsync(project, "a.mp4", Mp4, new MemoryStream(sent), options with { AcceptConverted = true })).Entry;
        Assert.Equal(converted.Version, same.Version);
        var again = (await engine.PutAsync(project, "a.mp4", Mp4, new MemoryStream(sent), options)).Entry;
        Assert.Equal((original.Hash, Mp4), (again.Hash, again.ContentType));
    }
}
