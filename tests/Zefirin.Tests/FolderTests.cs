using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using Zefirin.Client;
using Zefirin.Contracts;

namespace Zefirin.Tests;

public sealed class FolderTests : ApiTestBase
{
    private const string Shop = "/v1/projects/shop";

    private static Task<HttpResponseMessage> Send(HttpClient client, FolderRequest request) => client.PostAsync($"{Shop}/folders", JsonContent.Create(request, ZefirinJson.Default.FolderRequest));

    private static async Task<FolderResult> Run(HttpClient client, FolderRequest request) =>
        (await (await Send(client, request)).EnsureSuccessStatusCode().Content.ReadFromJsonAsync(ZefirinJson.Default.FolderResult))!;

    private async Task Fill(params string[] paths)
    {
        foreach (var part in paths.Chunk(1000))
            (await _admin.PostAsync($"{Shop}/batch", JsonContent.Create(new BatchRequest([.. part.Select(p => new BatchOperation(BatchAction.Put, p, Data: "12345"u8.ToArray()))]), ZefirinJson.Default.BatchRequest))).EnsureSuccessStatusCode();
    }

    private async Task<IEnumerable<string>> Paths(string prefix = "") => (await _admin.GetFromJsonAsync($"{Shop}/files?prefix={prefix}", ZefirinJson.Default.FileList))!.Files.Select(f => f.Path);

    [Fact]
    public async Task Whole_folders_are_copied_moved_and_deleted()
    {
        await Fill([.. Enumerable.Range(0, 600).Select(i => $"a/{i % 7}/{i}"), "a-b/1", "b/0/0"]);
        Assert.Equal((600, 3000, 0), Numbers(await Run(_admin, new FolderRequest(BatchAction.Delete, "a/", DryRun: true))));
        Assert.Equal((600, 3000, 0), Numbers(await Run(_admin, new FolderRequest(BatchAction.Copy, "a/", "c/d/"))));
        Assert.Equal(600, (await Paths("a/")).Count());

        var moved = await Run(_admin, new FolderRequest(BatchAction.Move, "a/", "b/", IfNew: true));
        Assert.Equal((599, 2995, 1), Numbers(moved));
        Assert.Equal(("a/0/0", 412), (moved.Problems.Single().Path, moved.Problems.Single().Status));
        Assert.Equal(["a-b/1", "a/0/0"], (await Paths("a")));
        Assert.Equal(600, (await Paths("b/")).Count());

        Assert.Equal((600, 3000, 0), Numbers(await Run(_admin, new FolderRequest(BatchAction.Move, "c/d/", ""))));
        Assert.Empty(await Paths("c/"));
        Assert.Equal((600, 3000, 0), Numbers(await Run(_admin, new FolderRequest(BatchAction.Delete, "b/"))));
        Assert.Equal((0, 0, 0), Numbers(await Run(_admin, new FolderRequest(BatchAction.Delete, "b/"))));
        Assert.Contains("a-b/1", await Paths("a"));

        // It goes on after the cursor.
        Assert.Equal(1, (await Run(_admin, new FolderRequest(BatchAction.Delete, "0/", DryRun: true, Cursor: "0/91"))).Files);

        static (long, long, long) Numbers(FolderResult r) => (r.Files, r.Bytes, r.Failed);
    }

    [Fact]
    public async Task What_makes_no_sense_or_is_not_allowed_is_refused()
    {
        await Fill("a/b/b/x", "a/y", "out/1", "log/1", "log/x/2");
        FolderRequest[] wrong =
        [
            new(BatchAction.Delete, ""), new(BatchAction.Delete, "/"), new(BatchAction.Delete, "a"), new(BatchAction.Delete, "a//"), new(BatchAction.Delete, "a/../"), new(BatchAction.Delete, "a/", "b/"), new(BatchAction.Delete, null!),
            new(BatchAction.Move, "a/"), new(BatchAction.Move, "a/", "b"), new(BatchAction.Move, "a/", "a/"), new(BatchAction.Copy, "a/", "a/c/"), new(BatchAction.Move, "a/b/", "a/"), new(BatchAction.Info, "a/"), new(BatchAction.Put, "a/"),
        ];
        foreach (var request in wrong) Assert.Equal(HttpStatusCode.BadRequest, await Status(Send(_admin, request)));

        var (reader, inside) = (await KeyClient(KeyScope.Read), await KeyClient(KeyScope.Write, "a/"));
        foreach (var (client, request) in new[]
        {
            (reader, new FolderRequest(BatchAction.Delete, "a/")), (reader, new(BatchAction.Copy, "a/", "c/")), (reader, new(BatchAction.Move, "a/", "c/")),
            (inside, new(BatchAction.Delete, "out/")), (inside, new(BatchAction.Copy, "out/", "a/")), (inside, new(BatchAction.Copy, "a/b/", "out/")), (inside, new(BatchAction.Move, "a/b/", "")),
        }) Assert.Equal(HttpStatusCode.Forbidden, await Status(Send(client, request)));
        Assert.Equal(HttpStatusCode.Unauthorized, await Status(Send(Client(), new FolderRequest(BatchAction.Delete, "a/"))));
        Assert.Equal(5, (await Paths()).Count());
        Assert.Equal(1, (await Run(inside, new FolderRequest(BatchAction.Move, "a/b/", "a/c/"))).Files);

        // The project's rules hold for each file.
        await _admin.PatchAsync(Shop, JsonContent.Create(new UpdateProject(Rules: [new PathRule("log/x/"), new PathRule("log/", WriteOnce: true)]), ZefirinJson.Default.UpdateProject));
        var result = await Run(await KeyClient(KeyScope.Write), new FolderRequest(BatchAction.Delete, "log/"));
        Assert.Equal((1, 1, "log/1", "write_once"), (result.Files, result.Failed, result.Problems.Single().Path, result.Problems.Single().Error));
        Assert.Equal(1, (await Run(await KeyClient(KeyScope.Admin), new FolderRequest(BatchAction.Delete, "log/"))).Files);
    }

    [Fact]
    public async Task Content_that_is_there_already_is_not_sent_again()
    {
        var (inside, outside) = (await KeyClient(KeyScope.Write, "in/"), await KeyClient(KeyScope.Write, "out/"));
        var data = new byte[2_000_000];
        new Random(1).NextBytes(data);
        var hash = Convert.ToHexStringLower(SHA256.HashData(data));
        ZefirinProject Shop(HttpClient client) => new(client, "shop", client.DefaultRequestHeaders.Authorization!.Parameter!);
        await Shop(inside).PutAsync("in/a", data);

        async Task<long> Received() => (await Shop(_admin).UsageAsync()).BytesReceived;
        var before = await Received();
        Assert.Equal(hash, (await Shop(inside).PutAsync("in/b", data, "video/mp4")).Sha256);
        Assert.Equal("video/mp4", (await Shop(inside).PutLargeAsync("in/c", new MemoryStream(data), "video/mp4", sha256: hash)).ContentType);
        Assert.Equal(before, await Received());
        Assert.Equal(data, await Shop(inside).GetAsync("in/c"));

        // Who knows only the hash gets nothing they may not read.
        Assert.Null(await Shop(outside).PutKnownAsync("out/a", hash));
        Assert.Equal(HttpStatusCode.Forbidden, (await Assert.ThrowsAsync<ZefirinException>(() => Shop(outside).PutKnownAsync("in/d", hash))).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await Assert.ThrowsAsync<ZefirinException>(async () => await Shop(await KeyClient(KeyScope.Read)).PutKnownAsync("in/d", hash))).Status);
        await Shop(outside).PutAsync("out/a", data);
        Assert.Equal(before + data.Length, await Received());

        Assert.Equal(HttpStatusCode.PreconditionFailed, (await Assert.ThrowsAsync<ZefirinException>(() => Shop(inside).PutKnownAsync("in/b", hash, ifNew: true))).Status);
        await _admin.PatchAsync("/v1/projects/shop", JsonContent.Create(new UpdateProject(Rules: [new PathRule("in/", MaxFileBytes: 1_000_000)]), ZefirinJson.Default.UpdateProject));
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, (await Assert.ThrowsAsync<ZefirinException>(() => Shop(inside).PutKnownAsync("in/e", hash))).Status);
        // Together with the content, the hash is checked.
        var both = await Shop(_admin).BatchAsync([new BatchOperation(BatchAction.Put, "x", Data: [1], Sha256: hash), new BatchOperation(BatchAction.Put, "y"), new BatchOperation(BatchAction.Put, "z", Sha256: "zz")]);
        Assert.Equal([422, 400, 400], both.Select(r => r.Status));
    }

    [Fact]
    public async Task The_client_library_does_folders()
    {
        await Fill("a/1", "a/2", "b/2");
        var shop = new ZefirinProject(_admin, "shop", _admin.DefaultRequestHeaders.Authorization!.Parameter!);
        Assert.Equal(2, (await shop.DeleteFolderAsync("a/", dryRun: true)).Files);
        var copy = await shop.CopyFolderAsync("a/", "b/", ifNew: true);
        Assert.Equal((1, 1, "a/2"), (copy.Files, copy.Failed, copy.Problems.Single().Path));
        Assert.Equal(2, (await shop.MoveFolderAsync("a/", "c/")).Files);
        Assert.Equal(2, (await shop.DeleteFolderAsync("b/")).Files);
        Assert.Equal(["c/1", "c/2"], await Paths());
    }

    [Fact]
    public async Task Keys_sign_what_they_may_do_themselves_but_not_for_long()
    {
        await Fill("in/a", "out/a");
        await _admin.PostAsync($"{Shop}/signing-keys", null);
        async Task<HttpStatusCode> Sign(HttpClient client, SignRequest request) => await Status(client.PostAsync($"{Shop}/sign", JsonContent.Create(request, ZefirinJson.Default.SignRequest)));
        var (reader, writer, owner) = (await KeyClient(KeyScope.Read, "in/"), await KeyClient(KeyScope.Write, "in/"), await KeyClient(KeyScope.Admin));
        SignRequest get = new("GET", "in/a", 3600), put = new("PUT", "in/b", 3600), folder = new("GET", "in/", 3600, IsPrefix: true);

        foreach (var allowed in new[] { (reader, get), (reader, folder), (writer, get), (writer, put), (writer, get with { Version = 1 }), (owner, put with { ExpiresIn = 3601 }), (_admin, folder with { Path = "", ExpiresIn = 30 * 24 * 3600 }) })
            Assert.Equal(HttpStatusCode.OK, await Sign(allowed.Item1, allowed.Item2));
        foreach (var refused in new[]
        {
            (reader, put), (reader, get with { Version = 1 }), (reader, get with { ExpiresIn = 3601 }), (writer, put with { ExpiresIn = 3601 }), (reader, get with { Path = "out/a" }), (writer, put with { Path = "out/a" }),
            (reader, folder with { Path = "" }), (reader, folder with { Path = "i" }), (writer, new SignRequest("PUT", "", 60, IsPrefix: true)),
        }) Assert.Equal(HttpStatusCode.Forbidden, await Sign(refused.Item1, refused.Item2));
        Assert.Equal(HttpStatusCode.Unauthorized, await Sign(Client(), get));
        Assert.Equal(HttpStatusCode.BadRequest, await Sign(_admin, get with { ExpiresIn = 30 * 24 * 3600 + 1 }));
        Assert.Equal(HttpStatusCode.BadRequest, await Sign(_admin, folder with { Path = null! }));

        var signed = (await new ZefirinProject(writer, "shop", writer.DefaultRequestHeaders.Authorization!.Parameter!).SignAsync(put)).Url;
        Assert.Equal(HttpStatusCode.Created, await Status(Client().PutAsync(new Uri(signed).PathAndQuery, Text("1"))));

        // The parts of an upload, for who may write its path.
        var upload = await (await writer.PostAsync($"{Shop}/uploads", JsonContent.Create(new CreateUpload("in/c", null, 5), ZefirinJson.Default.CreateUpload))).Content.ReadFromJsonAsync(ZefirinJson.Default.UploadInfo);
        async Task<HttpStatusCode> SignParts(HttpClient client, int seconds) => await Status(client.PostAsync($"{Shop}/uploads/{upload!.Id}/sign", JsonContent.Create(new SignParts(seconds), ZefirinJson.Default.SignParts)));
        Assert.Equal([HttpStatusCode.OK, HttpStatusCode.Forbidden, HttpStatusCode.Forbidden, HttpStatusCode.Forbidden, HttpStatusCode.OK],
            [await SignParts(writer, 3600), await SignParts(writer, 3601), await SignParts(reader, 60), await SignParts(await KeyClient(KeyScope.Write, "out/"), 60), await SignParts(owner, 3601)]);
    }
}
