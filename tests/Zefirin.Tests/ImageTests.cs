using System.Buffers.Binary;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Zefirin.Contracts;
using Zefirin.Server;
using Zefirin.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace Zefirin.Tests;

public sealed class ImageTests : ApiTestBase
{
    private const string Files = "/v1/projects/shop/files/";

    // Left half red, right half blue, so that turning and cropping can be seen.
    internal static byte[] Png(int width, int height, byte alpha = 255, int? claimedWidth = null)
    {
        var rows = new byte[height * (1 + width * 4)];
        for (var y = 0; y < height; y++)
        for (var x = 0; x < width; x++)
        {
            var i = y * (1 + width * 4) + 1 + x * 4;
            rows[i + (x < width / 2 ? 0 : 2)] = 255;
            rows[i + 3] = alpha;
        }

        var packed = new MemoryStream();
        using (var zlib = new ZLibStream(packed, CompressionLevel.Fastest)) zlib.Write(rows);
        var header = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(header, claimedWidth ?? width);
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(4), height);
        (header[8], header[9]) = (8, 6);
        return [0x89, .. "PNG\r\n\x1a\n"u8, .. Chunk("IHDR"u8, header), .. Chunk("IDAT"u8, packed.ToArray()), .. Chunk("IEND"u8, [])];

        static byte[] Chunk(ReadOnlySpan<byte> type, byte[] data)
        {
            byte[] body = [.. type, .. data];
            var crc = ~0u;
            foreach (var b in body)
            {
                crc ^= b;
                for (var k = 0; k < 8; k++) crc = (crc >> 1) ^ (0xEDB88320 & (0 - (crc & 1)));
            }

            var (length, sum) = (new byte[4], new byte[4]);
            BinaryPrimitives.WriteInt32BigEndian(length, data.Length);
            BinaryPrimitives.WriteUInt32BigEndian(sum, ~crc);
            return [.. length, .. body, .. sum];
        }
    }

    private async Task Upload(string path, byte[] data, string type = "image/png") =>
        (await _admin.PutAsync(Files + path, new ByteArrayContent(data) { Headers = { ContentType = new MediaTypeHeaderValue(type) } })).EnsureSuccessStatusCode();

    private async Task Preset(string name, ImagePreset preset) =>
        (await _admin.PutAsync($"/v1/projects/shop/presets/{name}", JsonContent.Create(preset, ZefirinJson.Default.ImagePreset))).EnsureSuccessStatusCode();

    private static Task<HttpResponseMessage> Get(HttpClient client, string url, string accept = "*/*")
    {
        var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.TryAddWithoutValidation("Accept", accept);
        return client.SendAsync(request);
    }

    private async Task<ImageInfo> Info(string path) => (await _admin.GetFromJsonAsync($"/v1/projects/shop/images/{path}", ZefirinJson.Default.ImageInfo))!;

    // Reads the size of a processed image by uploading it as a new one.
    private async Task<(int, int)> Size(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        await Upload("probe", await response.Content.ReadAsByteArrayAsync());
        var info = await Info("probe");
        return (info.Width, info.Height);
    }

    [Fact]
    public async Task Browsers_get_the_best_format_they_can_show()
    {
        await Upload("a.png", Png(400, 200));
        await Preset("small", new ImagePreset(Width: 100));
        const string url = Files + "a.png?preset=small";
        foreach (var (accept, type) in new[]
        {
            ("image/avif,image/webp,image/jxl,*/*", "image/jxl"), ("image/avif,image/webp,*/*;q=0.8", "image/avif"), ("image/webp,*/*", "image/webp"),
            ("image/jxl;q=0,image/webp", "image/webp"), ("*/*", "image/jpeg"),
        })
        {
            var response = await Get(_admin, url, accept);
            Assert.Equal(type, response.Content.Headers.ContentType?.MediaType);
            Assert.Equal(["Accept"], response.Headers.Vary);
            Assert.Equal((100, 50), await Size(response));
        }

        var asked = await Get(_admin, url + "&format=webp");
        Assert.Equal("image/webp", asked.Content.Headers.ContentType?.MediaType);
        Assert.Empty(asked.Headers.Vary);
        Assert.Equal(HttpStatusCode.BadRequest, (await Get(_admin, url + "&format=exe")).StatusCode);

        var again = new HttpRequestMessage(HttpMethod.Get, url + "&format=webp");
        again.Headers.IfNoneMatch.Add(asked.Headers.ETag!);
        Assert.Equal(HttpStatusCode.NotModified, await Status(_admin.SendAsync(again)));

        await Upload("clear.png", Png(40, 40, alpha: 100));
        Assert.Equal("image/png", (await Get(_admin, Files + "clear.png?preset=small")).Content.Headers.ContentType?.MediaType);
    }

    [Theory]
    [InlineData(100, 100, ImageFit.Inside, 100, 50)]
    [InlineData(null, 50, ImageFit.Inside, 100, 50)]
    [InlineData(100, 100, ImageFit.Cover, 100, 100)]
    [InlineData(1000, 1000, ImageFit.Inside, 400, 200)] // Never enlarged.
    [InlineData(1000, 1000, ImageFit.Cover, 200, 200)] // The shape is kept, though.
    [InlineData(null, null, ImageFit.Inside, 400, 200)]
    public async Task Presets_give_the_expected_size(int? width, int? height, ImageFit fit, int expectedWidth, int expectedHeight)
    {
        await Upload("a.png", Png(400, 200));
        await Preset("p", new ImagePreset(width, height, fit));
        Assert.Equal((expectedWidth, expectedHeight), await Size(await Get(_admin, Files + "a.png?preset=p")));
    }

    [Fact]
    public async Task Public_images_have_an_address_that_changes_with_content_and_preset()
    {
        await Upload("img/a b.png", Png(400, 200));
        await Preset("card", new ImagePreset(100, 100, ImageFit.Cover, ImagePosition.Left));
        var visitor = Client();
        Assert.Null((await Info("img/a b.png")).Urls);
        Assert.Equal(HttpStatusCode.NotFound, (await Get(visitor, "/i/shop/latest/card/img/a%20b.png")).StatusCode);

        await _admin.PatchAsync("/v1/projects/shop", JsonContent.Create(new UpdateProject(PublicPaths: ["img/"]), ZefirinJson.Default.UpdateProject));
        var url = (await Info("img/a b.png")).Urls!["card"];
        var response = await Get(visitor, url);
        Assert.True(response.Headers.CacheControl is { Public: true, MaxAge.TotalDays: > 300 });
        Assert.Equal((100, 100), await Size(response));
        var file = (await _admin.GetFromJsonAsync("/v1/projects/shop/files?prefix=img/", ZefirinJson.Default.FileList))!.Files.Single();
        Assert.Equal(TimeSpan.FromMinutes(1), (await Get(visitor, file.PublicUrl + "?preset=card")).Headers.CacheControl!.MaxAge); // Its address stays when the preset changes.
        Assert.Equal(new Uri(url).AbsolutePath, (await Get(visitor, "/i/shop/latest/card/img/a%20b.png")).RequestMessage!.RequestUri!.AbsolutePath);
        Assert.Equal(HttpStatusCode.NotFound, (await Get(visitor, "/i/shop/latest/other/img/a%20b.png")).StatusCode);

        await Preset("card", new ImagePreset(50, 50, ImageFit.Cover));
        var changed = (await Info("img/a b.png")).Urls!["card"];
        Assert.NotEqual(url, changed);
        Assert.Equal((50, 50), await Size(await Get(visitor, url))); // Redirected to the current one.

        await Upload("img/a b.png", Png(300, 200));
        Assert.NotEqual(changed, (await Info("img/a b.png")).Urls!["card"]);
        Assert.Equal(HttpStatusCode.NoContent, await Status(_admin.DeleteAsync("/v1/projects/shop/presets/card")));
        Assert.Equal(HttpStatusCode.NotFound, (await Get(visitor, changed)).StatusCode);
    }

    [Fact]
    public async Task A_signed_address_also_gives_the_presets()
    {
        await Upload("a.png", Png(400, 200));
        await Preset("small", new ImagePreset(Width: 100));
        var signed = await (await _admin.PostAsJsonAsync("/v1/projects/shop/sign", new SignRequest("GET", "a.png", 60))).Content.ReadFromJsonAsync(ZefirinJson.Default.SignedUrl);
        Assert.Equal((100, 50), await Size(await Get(Client(), signed!.Url + "&preset=small")));
        Assert.Equal(HttpStatusCode.NotFound, (await Get(Client(), signed.Url + "&preset=other")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Get(Client(), Files + "a.png?preset=small")).StatusCode);
    }

    [Fact]
    public async Task Photos_are_turned_upright_and_lose_their_metadata()
    {
        await Upload("a.png", Png(400, 200));
        await Preset("full", new ImagePreset());
        var jpeg = await (await Get(_admin, Files + "a.png?preset=full")).Content.ReadAsByteArrayAsync();
        // EXIF with one entry: orientation 6, to be turned clockwise.
        byte[] exif = [0xFF, 0xE1, 0, 34, .. "Exif\0\0"u8, .. "MM\0*"u8, 0, 0, 0, 8, 0, 1, 1, 0x12, 0, 3, 0, 0, 0, 1, 0, 6, 0, 0, 0, 0, 0, 0];
        await Upload("turned.jpg", [.. jpeg[..2], .. exif, .. jpeg[2..]], "image/jpeg");
        var info = await Info("turned.jpg");
        Assert.Equal((200, 400), (info.Width, info.Height));
        Assert.InRange(Convert.FromBase64String(info.ThumbHash).Length, 15, 30);

        var response = await Get(_admin, Files + "turned.jpg?preset=full");
        Assert.True((await response.Content.ReadAsByteArrayAsync()).AsSpan().IndexOf("Exif"u8) < 0);
        Assert.Equal((200, 400), await Size(response));
    }

    [Fact]
    public async Task Bad_images_are_refused_and_do_no_harm()
    {
        await Preset("small", new ImagePreset(Width: 100));
        await Upload("text.png", "<svg xmlns='http://www.w3.org/2000/svg'/>"u8.ToArray());
        await Upload("cut.png", Png(300, 300)[..60]);
        await Upload("bomb.png", Png(10, 20_000, claimedWidth: 20_000));
        await Upload("empty.png", []);
        foreach (var name in new[] { "text", "cut", "bomb", "empty" })
            for (var i = 0; i < 2; i++)
                Assert.Equal(HttpStatusCode.UnprocessableEntity, (await Get(_admin, $"{Files}{name}.png?preset=small")).StatusCode);

        await Upload("good.png", Png(400, 200));
        Assert.Equal((100, 50), await Size(await Get(_admin, Files + "good.png?preset=small")));
    }

    [Fact]
    public async Task Work_is_shared_cached_and_cleaned_up()
    {
        await Upload("a.png", Png(1500, 1000));
        await Preset("small", new ImagePreset(Width: 100));
        var bodies = await Task.WhenAll(Enumerable.Range(0, 30).Select(async _ => await (await Get(_admin, Files + "a.png?preset=small")).Content.ReadAsByteArrayAsync()));
        Assert.All(bodies, b => Assert.Equal(bodies[0], b));
        var cache = Path.Combine(_root, "d0", "image-cache");
        string[] Cached() => Directory.GetFiles(cache, "*", SearchOption.AllDirectories);
        var file = Assert.Single(Cached());

        await File.WriteAllBytesAsync(file, new byte[100]); // As after a failing drive.
        Assert.Equal(bodies[0], await (await Get(_admin, Files + "a.png?preset=small")).Content.ReadAsByteArrayAsync());

        var images = _server.Services.GetRequiredService<ImageService>();
        var projects = _server.Services.GetRequiredService<Catalog>().Projects.Select(p => p.Id).ToHashSet();
        images.Clean(projects);
        Assert.Single(Cached());
        await _admin.DeleteAsync(Files + "a.png");
        images.Clean(projects);
        Assert.Empty(Cached());
    }

    [Fact]
    public async Task Images_that_were_too_large_are_processed_once_the_limit_is_raised()
    {
        var limits = _server.Services.GetRequiredService<ServerOptions>().Images;
        await Upload("a.png", Png(400, 200));
        await Preset("small", new ImagePreset(Width: 100));
        Task<HttpResponseMessage> Small() => Get(_admin, Files + "a.png?preset=small");
        limits.MaxPixels = 1000;
        for (var i = 0; i < 2; i++) Assert.Equal(HttpStatusCode.UnprocessableEntity, (await Small()).StatusCode);
        (limits.MaxPixels, limits.MaxFileBytes) = (80_000, 10);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await Small()).StatusCode);
        limits.MaxFileBytes = 1_000_000;
        Assert.Equal((100, 50), await Size(await Small()));
    }

    [Theory]
    [InlineData(0, null, ImageFit.Inside, null)]
    [InlineData(null, 9000, ImageFit.Inside, null)]
    [InlineData(100, null, ImageFit.Cover, null)]
    [InlineData(100, null, ImageFit.Inside, 101)]
    public async Task Wrong_presets_are_refused(int? width, int? height, ImageFit fit, int? quality) =>
        Assert.Equal(HttpStatusCode.BadRequest, await Status(_admin.PutAsync(
            "/v1/projects/shop/presets/p", JsonContent.Create(new ImagePreset(width, height, fit, Quality: quality), ZefirinJson.Default.ImagePreset))));

    // Each frame has one color. All codes have 8 bits as long as the table is cleared often enough.
    private static byte[] Gif(int size, int frames)
    {
        var data = new List<byte>([.. "GIF89a"u8, (byte)size, (byte)(size >> 8), (byte)size, (byte)(size >> 8), 0xF6, 0, 0]);
        for (var i = 0; i < 128; i++) data.AddRange([(byte)(i * 2), (byte)(255 - (i * 2)), 0]);
        data.AddRange([0x21, 0xFF, 11, .. "NETSCAPE2.0"u8, 3, 1, 0, 0, 0]);
        for (var f = 0; f < frames; f++)
        {
            data.AddRange([0x21, 0xF9, 4, 0, 10, 0, 0, 0, 0x2C, 0, 0, 0, 0, (byte)size, (byte)(size >> 8), (byte)size, (byte)(size >> 8), 0, 7]);
            var codes = new List<byte>();
            for (var i = 0; i < size * size; i++)
            {
                if (i % 100 == 0) codes.Add(128);
                codes.Add((byte)(f * 10));
            }

            codes.Add(129);
            foreach (var block in codes.Chunk(255)) data.AddRange([(byte)block.Length, .. block]);
            data.Add(0);
        }

        data.Add(0x3B);
        return [.. data];
    }

    private static int Count(byte[] data, byte[] part)
    {
        var count = 0;
        for (var rest = data.AsSpan(); rest.IndexOf(part) is >= 0 and var at; rest = rest[(at + part.Length)..]) count++;
        return count;
    }

    [Fact]
    public async Task Animations_stay_only_where_wanted()
    {
        await Upload("a.gif", Gif(200, 5), "image/gif");
        await Preset("moving", new ImagePreset(100, 50, ImageFit.Cover, Animated: true));
        await Preset("still", new ImagePreset(100, 50, ImageFit.Cover));
        var webp = await Get(_admin, Files + "a.gif?preset=moving", "image/avif,image/webp");
        Assert.Equal("image/webp", webp.Content.Headers.ContentType?.MediaType);
        Assert.Equal(5, Count(await webp.Content.ReadAsByteArrayAsync(), "ANMF"u8.ToArray()));
        Assert.Equal((100, 50), await Size(webp));
        var gif = await Get(_admin, Files + "a.gif?preset=moving");
        Assert.Equal("image/gif", gif.Content.Headers.ContentType?.MediaType);
        Assert.Equal(5, Count(await gif.Content.ReadAsByteArrayAsync(), [0x21, 0xF9, 4]));
        Assert.Equal((100, 50), await Size(gif));
        Assert.Equal("image/jpeg", (await Get(_admin, Files + "a.gif?preset=still")).Content.Headers.ContentType?.MediaType);

        // One image, and not an animation at all.
        await Upload("one.gif", Gif(200, 1), "image/gif");
        await Upload("a.png", Png(400, 200));
        foreach (var name in new[] { "one.gif", "a.png" }) Assert.Equal("image/avif", (await Get(_admin, $"{Files}{name}?preset=moving", "image/avif")).Content.Headers.ContentType?.MediaType);
        // Too many pixels in all, but not in each.
        _server.Services.GetRequiredService<ServerOptions>().Images.MaxPixels = 100_000;
        await Upload("long.gif", Gif(210, 5), "image/gif");
        Assert.Equal("image/avif", (await Get(_admin, Files + "long.gif?preset=moving", "image/avif")).Content.Headers.ContentType?.MediaType);
    }

    [Fact]
    public async Task Cropping_follows_the_focus_point()
    {
        const string focus = "/v1/projects/shop/images/a.png";
        Task<HttpResponseMessage> Set(HttpClient client, double x) => client.PutAsync(focus, JsonContent.Create(new FocusPoint(x, 0.5), ZefirinJson.Default.FocusPoint));
        async Task<byte[]> Card() => await (await Get(_admin, Files + "a.png?preset=card&format=basic")).Content.ReadAsByteArrayAsync();
        await Upload("a.png", Png(400, 200, alpha: 254)); // Red on the left, blue on the right, as PNG.
        await Preset("card", new ImagePreset(50, 50, ImageFit.Cover));
        await Preset("wide", new ImagePreset(100));
        await _admin.PatchAsync("/v1/projects/shop", JsonContent.Create(new UpdateProject(PublicPaths: [""]), ZefirinJson.Default.UpdateProject));
        var before = await Info("a.png");
        var middle = await Card();
        Assert.Equal(HttpStatusCode.NoContent, await Status(Set(_admin, 0.1)));
        var left = await Card();
        await Set(_admin, 0.9);
        var right = await Card();
        await Preset("left", new ImagePreset(50, 50, ImageFit.Cover, ImagePosition.Left));
        await Preset("right", new ImagePreset(50, 50, ImageFit.Cover, ImagePosition.Right));
        Assert.Equal(3, new[] { middle, left, right }.Select(Convert.ToHexString).Distinct().Count());
        var after = await Info("a.png");
        Assert.Equal(new FocusPoint(0.9, 0.5), after.Focus);
        Assert.NotEqual(before.Urls!["card"], after.Urls!["card"]);
        Assert.Equal(before.Urls!["wide"], after.Urls!["wide"]);

        // Without it, the edges give the same images.
        Assert.Equal(HttpStatusCode.NoContent, await Status(_admin.DeleteAsync(focus)));
        Assert.Equal(before.Urls!["card"], (await Info("a.png")).Urls!["card"]);
        Assert.Equal(left, await (await Get(_admin, Files + "a.png?preset=left&format=basic")).Content.ReadAsByteArrayAsync());
        Assert.Equal(right, await (await Get(_admin, Files + "a.png?preset=right&format=basic")).Content.ReadAsByteArrayAsync());

        // Another image under this path needs a point of its own.
        await Set(_admin, 0.1);
        await Upload("a.png", Png(300, 200));
        Assert.Null((await Info("a.png")).Focus);
        Assert.Equal(HttpStatusCode.BadRequest, await Status(Set(_admin, 1.1)));
        Assert.Equal(HttpStatusCode.Forbidden, await Status(Set(await KeyClient(KeyScope.Read), 0.1)));
        Assert.Equal(HttpStatusCode.Forbidden, await Status(Set(await KeyClient(KeyScope.Write, "other/"), 0.1)));
    }

    [Fact]
    public async Task New_images_are_processed_early_where_wanted()
    {
        await Preset("early", new ImagePreset(100, Formats: [ImageFormat.WebP], Early: true));
        await Preset("later", new ImagePreset(50));
        await Upload("text", "not an image"u8.ToArray(), "text/plain");
        await Upload("bad.png", "not an image"u8.ToArray());
        await Upload("a.png", Png(400, 200));
        var cache = Path.Combine(_root, "d0", "image-cache");
        var hash = _server.Services.GetRequiredService<StorageEngine>().Find(_server.Services.GetRequiredService<Catalog>().Find("shop")!.Id, "a.png")!.Hash.ToString();
        string[] Cached() => Directory.Exists(cache) ? Directory.GetFiles(cache, hash + "*", SearchOption.AllDirectories).Where(f => !f.EndsWith(".tmp")).ToArray() : [];
        for (var i = 0; i < 1000 && Cached().Length < 2; i++) await Task.Delay(20);
        Assert.Equal(["basic", "webp"], Cached().Select(f => f.Split('-')[^1]).Order());
        Assert.Equal((100, 50), await Size(await Get(_admin, Files + "a.png?preset=early", "image/webp")));
    }

    [Fact]
    public async Task A_preset_can_be_for_some_paths_only()
    {
        await Preset("avatar", new ImagePreset(50, 50, ImageFit.Cover, Early: true, Prefix: "avatars/"));
        await Preset("all", new ImagePreset(60, Prefix: ""));
        (await _admin.PatchAsync("/v1/projects/shop", JsonContent.Create(new UpdateProject(PublicPaths: [""]), ZefirinJson.Default.UpdateProject))).EnsureSuccessStatusCode();
        await Upload("photos/a.png", Png(400, 200)); // First, so it would be processed first.
        await Upload("avatars/b.png", Png(200, 400));

        var cache = Path.Combine(_root, "d0", "image-cache");
        var project = _server.Services.GetRequiredService<Catalog>().Find("shop")!;
        string[] Cached(string path) => Directory.Exists(cache)
            ? Directory.GetFiles(cache, _server.Services.GetRequiredService<StorageEngine>().Find(project.Id, path)!.Hash + "*", SearchOption.AllDirectories).Where(f => !f.EndsWith(".tmp")).ToArray() : [];
        for (var i = 0; i < 1000 && Cached("avatars/b.png").Length < 4; i++) await Task.Delay(20);
        Assert.Equal(4, Cached("avatars/b.png").Length);
        Assert.Empty(Cached("photos/a.png"));

        Assert.Equal((50, 50), await Size(await Get(_admin, Files + "avatars/b.png?preset=avatar")));
        Assert.Equal(HttpStatusCode.NotFound, await Status(Get(_admin, Files + "photos/a.png?preset=avatar")));
        Assert.Equal((60, 30), await Size(await Get(_admin, Files + "photos/a.png?preset=all")));
        Assert.Equal(["all", "avatar"], (await Info("avatars/b.png")).Urls!.Keys.Order());
        Assert.Equal(["all"], (await Info("photos/a.png")).Urls!.Keys);
        Assert.Equal(HttpStatusCode.OK, await Status(Get(Client(), "/i/shop/latest/avatar/avatars/b.png")));
        Assert.Equal(HttpStatusCode.NotFound, await Status(Get(Client(), "/i/shop/latest/avatar/photos/a.png")));
        Assert.Equal(HttpStatusCode.BadRequest, await Status(_admin.PutAsync(
            "/v1/projects/shop/presets/p", JsonContent.Create(new ImagePreset(50, Prefix: "/avatars"), ZefirinJson.Default.ImagePreset))));
    }

    [Fact]
    public async Task A_worker_that_hangs_or_dies_is_replaced()
    {
        var options = new ServerOptions { Images = { Workers = 1, Timeout = TimeSpan.FromMilliseconds(1), WorkerPath = _server.Services.GetRequiredService<ServerOptions>().Images.WorkerPath } };
        await using var workers = new ImageWorkers(options, Microsoft.Extensions.Logging.Abstractions.NullLogger<ImageWorkers>.Instance);
        var job = new Imaging.ImageJob("jpeg", 50, null, false, "center", null, 1_000_000);
        await Assert.ThrowsAsync<ImageWorkerException>(() => workers.RunAsync(job, Png(400, 200)));
        options.Images.Timeout = TimeSpan.FromSeconds(30);
        Assert.Equal(50, (await workers.RunAsync(job, Png(400, 200))).Result.Width);
    }

    [Fact]
    public async Task Workers_can_reach_nothing_but_their_own_folder()
    {
        var options = new ServerOptions { Images = { Workers = 1, WorkerPath = _server.Services.GetRequiredService<ServerOptions>().Images.WorkerPath } };
        await using var workers = new ImageWorkers(options, Microsoft.Extensions.Logging.Abstractions.NullLogger<ImageWorkers>.Instance);
        var file = Path.Combine(_root, "secret");
        await File.WriteAllTextAsync(file, "secret");
        var (result, _) = await workers.RunAsync(new Imaging.ImageJob(Imaging.ImageJob.SandboxTest, null, null, false, file, null, 0), default);
        string[] prevented = OperatingSystem.IsWindows() ? ["write", "create", "delete"] : OperatingSystem.IsLinux() ? ["read", "write", "create", "delete", "list", "network", "start", "rights", "others"] : [];
        Assert.Empty(result.ContentType.Split(' ').Intersect(prevented));
        if (prevented.Length > 0) Assert.Equal("secret", await File.ReadAllTextAsync(file));
    }

    [Fact]
    public async Task Visitors_get_a_worker_before_work_in_the_background()
    {
        var options = new ServerOptions { Images = { Workers = 1, MaxWaiting = 1, WorkerPath = _server.Services.GetRequiredService<ServerOptions>().Images.WorkerPath } };
        await using var workers = new ImageWorkers(options, Microsoft.Extensions.Logging.Abstractions.NullLogger<ImageWorkers>.Instance);
        var job = new Imaging.ImageJob("jpeg", 50, null, false, "center", null, 10_000_000);
        var image = Png(1000, 1000);
        var order = new List<string>();
        async Task Run(string name, ImageTurn? turn)
        {
            await workers.RunAsync(job, image, turn);
            lock (order) order.Add(name);
        }

        // The first starts at once, and the others queue up while it runs. Those in the background don't count as waiting.
        var hurried = new ImageTurn(background: true);
        Task[] all = [Run("first", null), Run("background", new ImageTurn(background: true)), Run("hurried", hurried), Run("visitor", null)];
        Assert.True((await Assert.ThrowsAsync<ImageWorkerException>(() => workers.RunAsync(job, image))).Busy);
        workers.Hurry(hurried);
        await Task.WhenAll(all);
        Assert.Equal(["first", "hurried", "visitor", "background"], order);
        Assert.Equal(0, workers.Waiting);
    }

    [Fact]
    public async Task Work_in_the_background_leaves_a_worker_for_visitors()
    {
        var options = new ServerOptions { Images = { Workers = 2, WorkerPath = _server.Services.GetRequiredService<ServerOptions>().Images.WorkerPath } };
        await using var workers = new ImageWorkers(options, Microsoft.Extensions.Logging.Abstractions.NullLogger<ImageWorkers>.Instance);
        var job = new Imaging.ImageJob("jpeg", 50, null, false, "center", null, 10_000_000);
        var background = Enumerable.Range(0, 6).Select(_ => workers.RunAsync(job, Png(2000, 2000), new ImageTurn(background: true))).ToArray();
        await workers.RunAsync(job, Png(100, 100));
        Assert.Contains(background, b => !b.IsCompleted);
        await Task.WhenAll(background);
    }

    [Fact]
    public async Task Redirects_to_the_current_file_keep_the_preset()
    {
        await Upload("a.png", Png(400, 200));
        await Preset("card", new ImagePreset(100, 100, ImageFit.Cover));
        await _admin.PatchAsync("/v1/projects/shop", JsonContent.Create(new UpdateProject(PublicPaths: [""]), ZefirinJson.Default.UpdateProject));
        var response = await Client(redirect: false).GetAsync("/f/shop/latest/a.png?download&format=webp&preset=card");
        Assert.EndsWith("/a.png?preset=card&format=webp&download", response.Headers.Location!.OriginalString);
        Assert.Equal((100, 100), await Size(await Get(Client(), "/f/shop/latest/a.png?preset=card")));
        Assert.EndsWith("/a.png", (await Client(redirect: false).GetAsync("/f/shop/latest/a.png")).Headers.Location!.OriginalString);
        Assert.EndsWith("/a.png?download", (await Client(redirect: false).GetAsync("/f/shop/latest/a.png?download")).Headers.Location!.OriginalString);
    }

    [Fact]
    public async Task Who_has_the_image_already_does_not_make_the_server_process_it_again()
    {
        await Upload("a.png", Png(400, 200));
        await Preset("small", new ImagePreset(Width: 100));
        const string url = Files + "a.png?preset=small&format=webp";
        var first = await Get(_admin, url);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        string[] Cached() => Directory.GetFiles(_root, "*-webp", SearchOption.AllDirectories);
        File.Delete(Assert.Single(Cached()));

        async Task<HttpResponseMessage> Ask(string known)
        {
            var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.TryAddWithoutValidation("If-None-Match", known);
            return await _admin.SendAsync(request);
        }

        foreach (var known in new[] { $"{first.Headers.ETag}", $"W/{first.Headers.ETag}", $"\"other\", {first.Headers.ETag}" })
        {
            var again = await Ask(known);
            Assert.Equal(HttpStatusCode.NotModified, again.StatusCode);
            Assert.Equal(first.Headers.ETag, again.Headers.ETag);
            Assert.Equal($"{first.Headers.CacheControl}", $"{again.Headers.CacheControl}");
            Assert.Empty(await again.Content.ReadAsByteArrayAsync());
        }

        Assert.Empty(Cached());
        Assert.Equal(HttpStatusCode.OK, (await Ask("\"other\"")).StatusCode);
        Assert.Single(Cached());
        await Upload("a.png", Png(400, 100));
        Assert.Equal(HttpStatusCode.OK, (await Ask($"{first.Headers.ETag}")).StatusCode);
        await _admin.DeleteAsync(Files + "a.png");
        Assert.Equal(HttpStatusCode.NotFound, (await Ask($"{first.Headers.ETag}")).StatusCode);
    }
}
