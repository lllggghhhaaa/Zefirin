using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Zefirin.Contracts;
using FileInfo = Zefirin.Contracts.FileInfo;

namespace Zefirin.Tests;

public sealed class LosslessImageTests : ApiTestBase
{
    private const string Files = "/v1/projects/shop/files/";
    private const string Converted = "image/jxl; original=png";

    private static readonly byte[] Png = ImageTests.Png(400, 200, alpha: 100);

    private async Task Upload(string path, byte[] data, string type = "image/png") =>
        (await _admin.PutAsync(Files + path, new ByteArrayContent(data) { Headers = { ContentType = new MediaTypeHeaderValue(type) } })).EnsureSuccessStatusCode();

    private async Task Change(UpdateProject change) =>
        (await _admin.PatchAsync("/v1/projects/shop", JsonContent.Create(change, ZefirinJson.Default.UpdateProject))).EnsureSuccessStatusCode();

    private async Task<FileInfo> Info(string path) =>
        (await _admin.GetFromJsonAsync("/v1/projects/shop/files?prefix=" + path, ZefirinJson.Default.FileList))!.Files.Single(f => f.Path == path);

    private async Task<FileInfo> Wait(string path)
    {
        for (var attempt = 0; attempt < 200; attempt++)
        {
            if (await Info(path) is { ContentType: Converted } file) return file;
            await Task.Delay(50);
        }

        throw new TimeoutException($"{path} was not converted.");
    }

    private Task<HttpResponseMessage> Get(string path, string? accept = null, Action<HttpRequestMessage>? more = null, HttpClient? client = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, path.StartsWith('/') || path.StartsWith("http") ? path : Files + path);
        if (accept is not null) request.Headers.TryAddWithoutValidation("Accept", accept);
        more?.Invoke(request);
        return (client ?? _admin).SendAsync(request);
    }

    private static async Task<byte[]> Check(HttpResponseMessage response, string type)
    {
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(type, response.Content.Headers.ContentType?.ToString());
        Assert.Equal(["Accept"], response.Headers.Vary);
        return await response.Content.ReadAsByteArrayAsync();
    }

    [Fact]
    public async Task Each_client_gets_what_it_can_show()
    {
        await Upload("a.png", Png);
        var before = await _admin.GetStringAsync("/v1/projects/shop/images/a.png");
        await Change(new UpdateProject(StorePngAsJxl: true)); // It is there already.
        var file = await Wait("a.png");
        Assert.True(file.Length < Png.Length);

        var response = await Get("a.png", "image/avif,image/jxl,*/*");
        var jxl = await Check(response, "image/jxl");
        Assert.Equal(file.Length, jxl.Length);
        Assert.Equal($"\"{file.Sha256}\"", response.Headers.ETag!.Tag);

        response = await Get("a.png", "image/avif,image/webp,*/*");
        var png = await Check(response, "image/png");
        Assert.True(png.AsSpan().StartsWith((ReadOnlySpan<byte>)[0x89, .. "PNG"u8]));
        var tag = response.Headers.ETag!;
        Assert.NotEqual(file.Sha256, tag.Tag.Trim('"'));
        foreach (var (path, accept) in new[] { ("a.png", null), ("a.png", "image/jxl;q=0"), ("a.png?download", "image/jxl"), ("a.png?format=png", "image/jxl") })
            Assert.Equal(png, await Check(await Get(path, accept), "image/png"));
        Assert.Equal(jxl, await Check(await Get("a.png?format=jxl"), "image/jxl"));

        // The saved file is named like what is in it, whatever the path ends in.
        await Upload("b.jxl", Png);
        await Wait("b.jxl");
        foreach (var (path, name) in new[] { ("a.png?download", "a.png"), ("b.jxl?download", "b.png"), ("b.jxl?download&format=jxl", "b.jxl"), ("a.png?download&format=jxl", "a.jxl") })
            Assert.Equal(name, (await Get(path, "image/jxl")).Content.Headers.ContentDisposition!.FileNameStar);

        var part = await Get("a.png", null, r => (r.Headers.Range, r.Headers.IfRange) = (new RangeHeaderValue(10, 19), new RangeConditionHeaderValue(tag)));
        Assert.Equal(HttpStatusCode.PartialContent, part.StatusCode);
        Assert.Equal(png[10..20], await part.Content.ReadAsByteArrayAsync());
        Assert.Equal(HttpStatusCode.NotModified, (await Get("a.png", null, r => r.Headers.IfNoneMatch.Add(tag))).StatusCode);

        // The same picture, also after going there and back.
        Assert.Equal(before, await _admin.GetStringAsync("/v1/projects/shop/images/a.png"));
        await Change(new UpdateProject(StorePngAsJxl: false));
        await Upload("back.png", png);
        Assert.Equal(before.Replace("a.png", "back.png"), await _admin.GetStringAsync("/v1/projects/shop/images/back.png"));
        Assert.Equal(png, await Check(await Get("a.png"), "image/png")); // Still, now that it is off.

        await using (var opened = await new Zefirin.Client.ZefirinProject(_admin, "shop", _admin.DefaultRequestHeaders.Authorization!.Parameter!).OpenAsync("a.png"))
            Assert.Equal((file.Sha256, (long?)png.Length), (opened!.Sha256, opened.Length));

        // Whoever got the PNG can replace the file with its tag.
        var replace = new HttpRequestMessage(HttpMethod.Put, Files + "a.png") { Content = Text("new") };
        replace.Headers.IfMatch.Add(tag);
        Assert.Equal(HttpStatusCode.OK, (await _admin.SendAsync(replace)).StatusCode);
    }

    [Fact]
    public async Task What_would_change_or_not_shrink_stays_as_it_is()
    {
        await Change(new UpdateProject(StorePngAsJxl: true));
        byte[] With(string type, params byte[] data) => [.. Png[..33], 0, 0, 0, (byte)data.Length, .. System.Text.Encoding.ASCII.GetBytes(type), .. data, 0, 0, 0, 0, .. Png[33..]];
        var deep = Png.ToArray();
        deep[24] = 16;
        var files = new Dictionary<string, byte[]>
        {
            ["moving.png"] = With("acTL", 0, 0, 0, 2, 0, 0, 0, 0), ["gamma.png"] = With("gAMA", 0, 1, 0, 0), ["deep.png"] = deep, ["cut.png"] = Png[..^20], ["text.png"] = "hello"u8.ToArray(), ["empty.png"] = [],
        };
        foreach (var (path, data) in files) await Upload(path, data);
        await Upload("other.jpg", Png, "image/jpeg");
        await Upload("last.png", Png);
        await Wait("last.png"); // They are done one after the other.
        foreach (var (path, data) in files)
        {
            var response = await Get(path, "image/jxl");
            Assert.Equal("image/png", response.Content.Headers.ContentType?.MediaType);
            Assert.Equal(data, await response.Content.ReadAsByteArrayAsync());
        }

        Assert.Equal("image/jpeg", (await Info("other.jpg")).ContentType);
    }

    [Fact]
    public async Task No_version_is_kept_and_the_rest_goes_on()
    {
        await Change(new UpdateProject(Versions: new VersionSettings(30), PublicPaths: ["img/"], Rules: [new PathRule("img/", ContentTypes: ["image/png"])]));
        await Upload("img/a.png", ImageTests.Png(300, 100));
        await Upload("img/a.png", Png);
        var old = await Info("img/a.png");
        (await _admin.PutAsJsonAsync("/v1/projects/shop/images/img/a.png", new FocusPoint(0.25, 0.5))).EnsureSuccessStatusCode();
        (await _admin.PutAsync("/v1/projects/shop/presets/small", JsonContent.Create(new ImagePreset(Width: 100, Early: true), ZefirinJson.Default.ImagePreset))).EnsureSuccessStatusCode();

        // As a part of all settings.
        var config = (await _admin.GetFromJsonAsync("/v1/projects/shop/config", ZefirinJson.Default.ProjectConfig))!;
        Assert.Null(config.StorePngAsJxl);
        var changed = await _admin.PutAsync("/v1/projects/shop/config", JsonContent.Create(config with { StorePngAsJxl = true }, ZefirinJson.Default.ProjectConfig));
        Assert.Equal(["storePngAsJxl"], (await changed.Content.ReadFromJsonAsync(ZefirinJson.Default.ConfigResult))!.Changes);
        var file = await Wait("img/a.png");

        var versions = new FileVersionList([]);
        for (var attempt = 0; attempt < 100 && versions.Files.Count != 2; attempt++) // The PNG goes right after.
        {
            await Task.Delay(20);
            versions = (await _admin.GetFromJsonAsync("/v1/projects/shop/versions/img/a.png", ZefirinJson.Default.FileVersionList))!;
        }

        Assert.Equal([file.Sha256, versions.Files[1].Sha256], versions.Files.Select(v => v.Sha256));
        Assert.NotEqual(old.Sha256, versions.Files[1].Sha256);
        Assert.Equal(0.25, (await _admin.GetFromJsonAsync("/v1/projects/shop/images/img/a.png", ZefirinJson.Default.ImageInfo))!.Focus!.X);
        Assert.Equal("image/png", (await Get("img/a.png?preset=small&format=basic")).Content.Headers.ContentType?.MediaType);

        // The old public address leads to the new one, and copies follow the rule for PNGs.
        var response = await Get(old.PublicUrl!, "*/*", client: Client());
        await Check(response, "image/png");
        Assert.True(response.Headers.CacheControl is { Public: true, MaxAge.TotalDays: > 300 });
        var copy = await _admin.PostAsync("/v1/projects/shop/batch", JsonContent.Create(new BatchRequest([new BatchOperation(BatchAction.Copy, "img/a.png", "img/b.png")]), ZefirinJson.Default.BatchRequest));
        Assert.InRange((await copy.Content.ReadFromJsonAsync(ZefirinJson.Default.BatchResponse))!.Results[0].Status, 200, 201);

        // An older version can be read as PNG too, once it is not the current one any more.
        await Upload("img/a.png", ImageTests.Png(200, 200));
        await Check(await Get($"img/a.png?version={versions.Files[0].Version}"), "image/png");
    }
}
