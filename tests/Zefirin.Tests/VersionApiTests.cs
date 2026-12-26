using System.Net;
using System.Net.Http.Json;
using Zefirin.Contracts;
using Zefirin.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace Zefirin.Tests;

public sealed class VersionApiTests : ApiTestBase
{
    private const string Shop = "/v1/projects/shop";

    private async Task Keep(int days, int? max = null) =>
        (await _admin.PatchAsync(Shop, JsonContent.Create(new UpdateProject(Versions: new VersionSettings(days, max)), ZefirinJson.Default.UpdateProject))).EnsureSuccessStatusCode();

    private Task<FileVersionList?> Versions(string path) => _admin.GetFromJsonAsync($"{Shop}/versions/{path}", ZefirinJson.Default.FileVersionList);

    [Fact]
    public async Task Files_come_back_from_the_trash()
    {
        await Keep(30);
        await _admin.PutAsync($"{Shop}/files/a/b.txt", Text("one"));
        await _admin.PutAsync($"{Shop}/files/a/b.txt", Text("two"));
        Assert.Equal(HttpStatusCode.NoContent, await Status(_admin.DeleteAsync($"{Shop}/files/a/b.txt")));

        // The settings are still there after a restart.
        await StopAsync();
        Start();
        var trash = await _admin.GetFromJsonAsync($"{Shop}/trash", ZefirinJson.Default.FileVersionList);
        var deleted = Assert.Single(trash!.Files);
        Assert.Equal("a/b.txt", deleted.Path);
        Assert.Equal(30, (deleted.Expires - deleted.Replaced)!.Value.TotalDays);

        var versions = (await Versions("a/b.txt"))!.Files;
        Assert.Equal("one", await _admin.GetStringAsync($"{Shop}/files/a/b.txt?version={versions[1].Version}"));
        Assert.Equal(HttpStatusCode.BadRequest, await Status(_admin.GetAsync($"{Shop}/files/a/b.txt?version=x")));
        Assert.Equal(HttpStatusCode.NotFound, await Status(_admin.GetAsync($"{Shop}/files/a/b.txt?version=99999")));

        Assert.Equal(HttpStatusCode.OK, await Status(_admin.PostAsync($"{Shop}/restore/a/b.txt", null)));
        Assert.Equal("two", await _admin.GetStringAsync($"{Shop}/files/a/b.txt"));
        Assert.Equal(HttpStatusCode.OK, await Status(_admin.PostAsync($"{Shop}/restore/a/b.txt?version={versions[1].Version}", null)));
        Assert.Equal("one", await _admin.GetStringAsync($"{Shop}/files/a/b.txt"));

        var project = await _admin.GetFromJsonAsync(Shop, ZefirinJson.Default.ProjectInfo);
        Assert.Equal((1, 1, 3L), (project!.Files, project.OldVersions, project.OldVersionBytes));
        Assert.Equal(HttpStatusCode.OK, await Status(_admin.DeleteAsync($"{Shop}/versions/a/b.txt")));
        Assert.Equal(HttpStatusCode.NotFound, await Status(_admin.DeleteAsync($"{Shop}/versions/a/b.txt")));
        Assert.Single((await Versions("a/b.txt"))!.Files);
    }

    [Theory]
    [InlineData(5000)]
    [InlineData(300_000)]
    public async Task Versions_stored_as_differences_are_downloaded_like_others(int size)
    {
        await Keep(30);
        var one = new byte[size];
        new Random(1).NextBytes(one);
        var two = one.ToArray();
        two[size / 2] ^= 1;
        foreach (var data in new[] { one, two }) await _admin.PutAsync($"{Shop}/files/f", new ByteArrayContent(data));
        var storage = _server.Services.GetRequiredService<StorageEngine>();
        Assert.True(await storage.StoreDifferencesAsync() > size / 2);

        var url = $"{Shop}/files/f?version={(await Versions("f"))!.Files[1].Version}";
        Assert.Equal(one, await _admin.GetByteArrayAsync(url));
        using var part = new HttpRequestMessage(HttpMethod.Get, url) { Headers = { Range = new(size / 2 - 1, size / 2 + 1) } };
        using var answer = await _admin.SendAsync(part);
        Assert.Equal(HttpStatusCode.PartialContent, answer.StatusCode);
        Assert.Equal(one[(size / 2 - 1)..(size / 2 + 2)], await answer.Content.ReadAsByteArrayAsync());
        using var zstd = new HttpRequestMessage(HttpMethod.Get, url) { Headers = { { "Accept-Encoding", "zstd" } } };
        using var whole = await _admin.SendAsync(zstd);
        Assert.Empty(whole.Content.Headers.ContentEncoding);
        Assert.Equal(one, await whole.Content.ReadAsByteArrayAsync());
    }

    [Fact]
    public async Task Each_scope_can_do_only_its_part()
    {
        await Keep(30);
        await _admin.PutAsync($"{Shop}/files/a/f", Text("one"));
        await _admin.PutAsync($"{Shop}/files/a/f", Text("two"));
        var old = (await Versions("a/f"))!.Files[1].Version;

        using var read = await KeyClient(KeyScope.Read);
        foreach (var url in new[] { $"files/a/f?version={old}", "trash", "versions/a/f" }) Assert.Equal(HttpStatusCode.Forbidden, await Status(read.GetAsync($"{Shop}/{url}")));

        using var write = await KeyClient(KeyScope.Write, "a/");
        Assert.Equal("one", await write.GetStringAsync($"{Shop}/files/a/f?version={old}"));
        Assert.Equal(HttpStatusCode.OK, await Status(write.GetAsync($"{Shop}/trash?prefix=a/")));
        Assert.Equal(HttpStatusCode.Forbidden, await Status(write.GetAsync($"{Shop}/trash")));
        Assert.Equal(HttpStatusCode.Forbidden, await Status(write.DeleteAsync($"{Shop}/versions/a/f")));
        Assert.Equal(HttpStatusCode.Forbidden, await Status(write.DeleteAsync($"{Shop}/trash?prefix=a/")));
        Assert.Equal(HttpStatusCode.OK, await Status(write.PostAsync($"{Shop}/restore/a/f?version={old}", null)));
        Assert.Equal(HttpStatusCode.Forbidden, await Status(write.PostAsync($"{Shop}/restore/b", null)));
    }

    [Fact]
    public async Task Links_and_public_addresses_do_not_open_other_versions()
    {
        await Keep(30);
        await _admin.PatchAsync(Shop, JsonContent.Create(new UpdateProject(PublicPaths: [""]), ZefirinJson.Default.UpdateProject));
        await _admin.PutAsync($"{Shop}/files/f", Text("one"));
        await _admin.PutAsync($"{Shop}/files/f", Text("two"));
        var versions = (await Versions("f"))!.Files;

        async Task<string> Sign(SignRequest request)
        {
            var response = await _admin.PostAsync($"{Shop}/sign", JsonContent.Create(request, ZefirinJson.Default.SignRequest));
            return new Uri((await response.Content.ReadFromJsonAsync(ZefirinJson.Default.SignedUrl))!.Url).PathAndQuery;
        }

        using var anyone = Client();
        var current = await Sign(new SignRequest("GET", "f", 60));
        Assert.Equal("two", await anyone.GetStringAsync(current));
        Assert.Equal(HttpStatusCode.Forbidden, await Status(anyone.GetAsync($"{current}&version={versions[1].Version}")));

        var old = await Sign(new SignRequest("GET", "f", 60, Version: versions[1].Version));
        Assert.Equal("one", await anyone.GetStringAsync(old));
        Assert.Equal(HttpStatusCode.Forbidden, await Status(anyone.GetAsync(old.Replace($"&version={versions[1].Version}", $"&version={versions[0].Version}"))));
        Assert.Equal(HttpStatusCode.Forbidden, await Status(anyone.GetAsync(old.Replace($"&version={versions[1].Version}", ""))));

        var file = await _admin.GetFromJsonAsync($"{Shop}/files", ZefirinJson.Default.FileList);
        var address = new Uri(file!.Files[0].PublicUrl!).PathAndQuery;
        Assert.Equal("two", await anyone.GetStringAsync(address));
        Assert.Equal(HttpStatusCode.NotFound, await Status(anyone.GetAsync($"{address}?version={versions[1].Version}")));
    }

    [Fact]
    public async Task Settings_are_checked()
    {
        foreach (var settings in new VersionSettings[] { new(-1), new(40_000), new(10, 0) })
            Assert.Equal(HttpStatusCode.BadRequest, await Status(_admin.PatchAsync(Shop, JsonContent.Create(new UpdateProject(Versions: settings), ZefirinJson.Default.UpdateProject))));
        await Keep(5, 2);
        Assert.Equal(new VersionSettings(5, 2), (await _admin.GetFromJsonAsync(Shop, ZefirinJson.Default.ProjectInfo))!.Versions);
        await Keep(0);
        Assert.Null((await _admin.GetFromJsonAsync(Shop, ZefirinJson.Default.ProjectInfo))!.Versions);
    }
}
