using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using Zefirin.Client;
using Zefirin.Contracts;
using Zefirin.Server;

namespace Zefirin.Tests;

public sealed class BatchTests : ApiTestBase
{
    private const string Shop = "/v1/projects/shop";

    private static async Task<IReadOnlyList<BatchResult>> Run(HttpClient client, params BatchOperation[] operations) =>
        (await (await client.PostAsync($"{Shop}/batch", JsonContent.Create(new BatchRequest(operations), ZefirinJson.Default.BatchRequest))).EnsureSuccessStatusCode()
            .Content.ReadFromJsonAsync(ZefirinJson.Default.BatchResponse))!.Results;

    private static BatchOperation Put(string path, string text, string? type = null, bool ifNew = false) => new(BatchAction.Put, path, Data: Encoding.UTF8.GetBytes(text), ContentType: type, IfNew: ifNew);

    private Task<HttpResponseMessage> SetRules(HttpClient client, params PathRule[] rules) =>
        client.PatchAsync(Shop, JsonContent.Create(new UpdateProject(Rules: rules), ZefirinJson.Default.UpdateProject));

    private static string Hash(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    [Fact]
    public async Task Each_operation_gets_its_own_result()
    {
        var stored = await Run(_admin, [.. Enumerable.Range(0, 500).Select(i => Put($"a/{i}", $"{i}", "text/plain"))]);
        Assert.All(stored, r => Assert.Equal(201, r.Status));
        Assert.Equal("499", await _admin.GetStringAsync($"{Shop}/files/a/499"));

        var results = await Run(_admin,
            new(BatchAction.Info, "a/1"), new(BatchAction.Info, "none"), new(BatchAction.Delete, "a/2"), new(BatchAction.Delete, "gone"), new(BatchAction.Delete, "a/3", IfSha256: Hash("x")),
            Put("a/4", "new", ifNew: true), Put("a/5", "new"), new(BatchAction.Copy, "a/6", "b/6"), new(BatchAction.Copy, "a/6", "b/6 again"), new(BatchAction.Move, "a/7", "b/7", IfSha256: Hash("7")),
            new(BatchAction.Move, "a/8", "a/9", IfNew: true), new(BatchAction.Copy, "a/10", "/bad"), new(BatchAction.Copy, "a/10"), new(BatchAction.Move, "none2", "b/none"));
        Assert.Equal([200, 404, 204, 404, 412, 412, 200, 201, 201, 200, 412, 400, 400, 404], results.Select(r => r.Status));
        Assert.Equal((Hash("1"), "text/plain"), (results[0].File!.Sha256, results[0].File!.ContentType));
        Assert.Equal("6", await _admin.GetStringAsync($"{Shop}/files/b/6"));
        Assert.Equal("7", await _admin.GetStringAsync($"{Shop}/files/b/7"));
        Assert.Equal([404, 200, 200], (await Run(_admin, new(BatchAction.Info, "a/7"), new(BatchAction.Info, "a/8"), new(BatchAction.Info, "a/3"))).Select(r => r.Status));

        var large = new byte[3_000_000];
        new Random(1).NextBytes(large);
        await _admin.PutAsync($"{Shop}/files/large", new ByteArrayContent(large));
        Assert.Equal(200, (await Run(_admin, new BatchOperation(BatchAction.Move, "large", "moved")))[0].Status);
        Assert.Equal(large, await _admin.GetByteArrayAsync($"{Shop}/files/moved"));

        foreach (var bad in new BatchOperation[][] { [], [Put("x", "1"), Put("x", "2")], [Put("x", "1"), new(BatchAction.Info, "x")], [new(BatchAction.Move, "x", "y"), new(BatchAction.Move, "y", "z")] })
            Assert.Equal(HttpStatusCode.BadRequest, await Status(_admin.PostAsync($"{Shop}/batch", JsonContent.Create(new BatchRequest(bad), ZefirinJson.Default.BatchRequest))));
    }

    [Fact]
    public async Task A_batch_allows_no_more_than_the_key()
    {
        await Run(_admin, Put("in/a", "1"), Put("out/a", "1"));
        var limited = await KeyClient(KeyScope.Write, "in/");
        Assert.Equal([200, 403, 403, 403, 403, 201], (await Run(limited,
            new(BatchAction.Info, "in/a"), new(BatchAction.Info, "out/a"), new(BatchAction.Copy, "out/a", "in/stolen"), new(BatchAction.Copy, "in/a", "out/b"), Put("out/c", "1"), Put("in/c", "1"))).Select(r => r.Status));
        var reader = await KeyClient(KeyScope.Read);
        Assert.Equal([200, 403, 403, 403], (await Run(reader, new(BatchAction.Info, "in/a"), new(BatchAction.Delete, "out/a"), new(BatchAction.Move, "in/c", "x"), new(BatchAction.Copy, "in/a", "y"))).Select(r => r.Status));
        Assert.Equal(HttpStatusCode.Unauthorized, await Status(Client().PostAsync($"{Shop}/batch", JsonContent.Create(new BatchRequest([Put("x", "1")]), ZefirinJson.Default.BatchRequest))));
        await _admin.PatchAsync(Shop, JsonContent.Create(new UpdateProject(Limits: new ProjectLimits(MaxFiles: 5)), ZefirinJson.Default.UpdateProject));
        Assert.Equal(2, (await Run(_admin, [.. Enumerable.Range(0, 10).Select(i => Put($"q/{i}", "1"))])).Count(r => r.Status == 201)); // Three are there.
    }

    [Fact]
    public async Task Rules_hold_for_every_way_to_upload()
    {
        var writer = await KeyClient(KeyScope.Write);
        Assert.Equal(HttpStatusCode.OK, await Status(SetRules(_admin,
            new PathRule("", MaxFileBytes: 100), new PathRule("img/", ContentTypes: ["image/*", "text/csv"]), new PathRule("log/", WriteOnce: true))));
        Task<HttpResponseMessage> Send(HttpClient client, string path, string text, string type = "text/plain") => client.PutAsync($"{Shop}/files/{path}", new StringContent(text, Encoding.UTF8, type));

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, await Status(Send(writer, "a", new string('x', 101))));
        Assert.Equal(HttpStatusCode.Created, await Status(Send(writer, "img/a", new string('x', 101), "image/png"))); // Only the longest prefix counts.
        Assert.Equal(HttpStatusCode.Created, await Status(Send(writer, "img/b", "x", "text/csv")));
        Assert.Equal(HttpStatusCode.UnsupportedMediaType, await Status(Send(writer, "img/c", "x")));
        Assert.Equal(HttpStatusCode.Created, await Status(Send(writer, "log/a", "1")));
        Assert.Equal(HttpStatusCode.Forbidden, await Status(Send(writer, "log/a", "2")));
        Assert.Equal(HttpStatusCode.Forbidden, await Status(writer.DeleteAsync($"{Shop}/files/log/a")));
        Assert.Equal([403, 403, 403, 413, 415], (await Run(writer,
            Put("log/a", "2"), new(BatchAction.Move, "log/b", "x"), new(BatchAction.Delete, "log/c"), Put("b", new string('x', 101)), Put("img/d", "x"))).Select(r => r.Status));

        Task<HttpResponseMessage> Begin(string path, long length, string type) => writer.PostAsync($"{Shop}/uploads", JsonContent.Create(new CreateUpload(path, type, length), ZefirinJson.Default.CreateUpload));
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, await Status(Begin("c", 101, "text/plain")));
        Assert.Equal(HttpStatusCode.UnsupportedMediaType, await Status(Begin("img/c", 5, "text/plain")));
        Assert.Equal(HttpStatusCode.Forbidden, await Status(Begin("log/a", 5, "text/plain")));
        var upload = (await (await Begin("log/b", 5, "text/plain")).Content.ReadFromJsonAsync(ZefirinJson.Default.UploadInfo))!;
        await writer.PutAsync($"{Shop}/uploads/{upload.Id}/parts/1", new StringContent("parts"));
        await Send(writer, "log/b", "first");
        Assert.Equal(HttpStatusCode.Forbidden, await Status(writer.PostAsync($"{Shop}/uploads/{upload.Id}/complete", null)));

        await _admin.PostAsync($"{Shop}/signing-keys", null);
        var signed = await _admin.PostAsync($"{Shop}/sign", JsonContent.Create(new SignRequest("PUT", "log/a", 60), ZefirinJson.Default.SignRequest));
        var url = (await signed.Content.ReadFromJsonAsync(ZefirinJson.Default.SignedUrl))!.Url;
        Assert.Equal(HttpStatusCode.Forbidden, await Status(Client().PutAsync(url, Text("3"))));
        Assert.Equal("1", await _admin.GetStringAsync($"{Shop}/files/log/a"));

        // An admin key of the project may, but the other rules hold for it too.
        var owner = await KeyClient(KeyScope.Admin);
        Assert.Equal(HttpStatusCode.OK, await Status(Send(owner, "log/a", "2")));
        Assert.Equal(HttpStatusCode.NoContent, await Status(owner.DeleteAsync($"{Shop}/files/log/a")));
        Assert.Equal(HttpStatusCode.UnsupportedMediaType, await Status(Send(owner, "img/c", "x")));

        foreach (var bad in new[] { new PathRule("/x"), new PathRule("x", -1), new PathRule("x", ContentTypes: ["png"]), new PathRule(null!) }) Assert.Equal(HttpStatusCode.BadRequest, await Status(SetRules(_admin, bad)));
        Assert.Equal(HttpStatusCode.BadRequest, await Status(SetRules(_admin, new PathRule("x"), new PathRule("x", 1))));
        await SetRules(_admin);
        Assert.Equal(HttpStatusCode.Created, await Status(Send(writer, "img/c", new string('x', 101))));
    }

    private sealed class Flaky(HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        public Func<HttpRequestMessage, HttpResponseMessage?>? Instead { get; set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Instead?.Invoke(request) is { } response ? Task.FromResult(response) : base.SendAsync(request, cancellationToken);
    }

    [Fact]
    public async Task The_client_library_covers_the_files_of_a_project()
    {
        var flaky = new Flaky(_server.Server.CreateHandler());
        using var http = new HttpClient(flaky) { BaseAddress = new Uri("http://localhost") };
        var secret = (await KeyClient(KeyScope.Write)).DefaultRequestHeaders.Authorization!.Parameter!;
        var shop = new ZefirinProject(http, "shop", secret) { RetryDelay = TimeSpan.FromMilliseconds(1) };

        var file = await shop.PutAsync("a/ü 1+.txt", "hello"u8.ToArray(), "text/plain");
        Assert.Equal(Hash("hello"), file.Sha256);
        Assert.Equal("hello"u8.ToArray(), await shop.GetAsync("a/ü 1+.txt"));
        await using (var part = await shop.OpenAsync("a/ü 1+.txt", 1, 2))
        {
            Assert.Equal((5L, "text/plain", file.Sha256), (part!.Length, part.ContentType, part.Sha256));
            Assert.Equal("el", await new StreamReader(part.Content).ReadToEndAsync());
        }

        Assert.Null(await shop.GetAsync("none"));
        Assert.Null(await shop.InfoAsync("none"));
        Assert.Equal(file.Sha256, (await shop.InfoAsync("a/ü 1+.txt"))!.Sha256);
        Assert.Equal(HttpStatusCode.PreconditionFailed, (await Assert.ThrowsAsync<ZefirinException>(() => shop.PutAsync("a/ü 1+.txt", "x"u8.ToArray(), ifNew: true))).Status);
        Assert.Equal("precondition_failed", (await Assert.ThrowsAsync<ZefirinException>(() => shop.DeleteAsync("a/ü 1+.txt", Hash("x")))).Code);
        await shop.CopyAsync("a/ü 1+.txt", "b/1");
        await shop.MoveAsync("a/ü 1+.txt", "b/2");
        Assert.Equal(["b/1", "b/2"], await shop.ListAsync().Select(f => f.Path).ToListAsync());
        Assert.Equal(["b/"], (await shop.ListPageAsync(folders: true)).Folders);
        Assert.Equal(["b/2"], await shop.SearchAsync("/2").Select(f => f.Path).ToListAsync());
        Assert.True((await shop.UsageAsync()).Requests > 0);
        Assert.Equal(3, (await shop.UsageDaysAsync(3)).Count);
        Assert.True(await shop.DeleteAsync("b/1"));
        Assert.False(await shop.DeleteAsync("b/1"));

        // Large, while the connection fails now and then.
        var large = new byte[70_000_000];
        new Random(1).NextBytes(large);
        var requests = 0;
        flaky.Instead = r => r.RequestUri!.AbsolutePath.Contains("/parts/") && Interlocked.Increment(ref requests) % 3 == 1
            ? requests % 2 == 0 ? throw new HttpRequestException("Lost") : new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) : null;
        var stored = await shop.PutLargeAsync("large", new MemoryStream(large), connections: 3);
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(large)), stored.Sha256);
        Assert.Equal(large, await shop.GetAsync("large"));

        flaky.Instead = _ => throw new HttpRequestException("Down");
        await Assert.ThrowsAsync<HttpRequestException>(() => shop.GetAsync("large"));
        flaky.Instead = r => r.RequestUri!.AbsolutePath.Contains("/parts/") ? throw new HttpRequestException("Down") : null;
        await Assert.ThrowsAsync<HttpRequestException>(() => shop.PutLargeAsync("large2", new MemoryStream(large)));
        Assert.Equal("[]", await _admin.GetStringAsync($"{Shop}/uploads")); // Nothing is left behind.
    }

    [Fact]
    public void The_client_library_checks_webhooks()
    {
        var body = "{}"u8.ToArray();
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        Assert.True(ZefirinProject.IsWebhookValid("s", Outbox.Sign("s", now, body), body));
        Assert.False(ZefirinProject.IsWebhookValid("s", Outbox.Sign("other", now, body), body));
        Assert.False(ZefirinProject.IsWebhookValid("s", Outbox.Sign("s", now, body), "{ }"u8));
        Assert.False(ZefirinProject.IsWebhookValid("s", Outbox.Sign("s", now - 400, body), body));
        foreach (var bad in new[] { null, "", "t=1", "v1=", $"t={now},v1=" }) Assert.False(ZefirinProject.IsWebhookValid("s", bad, body));
    }

    [Fact]
    public async Task The_order_does_not_matter_for_a_key_with_a_prefix()
    {
        await Run(_admin, Put("in/a", "1"), Put("out/a", "1"));
        var key = await KeyClient(KeyScope.Read, "in/");
        Assert.Equal([200, 403], (await Run(key, new(BatchAction.Info, "in/a"), new(BatchAction.Info, "out/a"))).Select(r => r.Status));
        Assert.Equal([403, 200], (await Run(key, new(BatchAction.Info, "out/a"), new(BatchAction.Info, "in/a"))).Select(r => r.Status));
        Assert.Equal(HttpStatusCode.Forbidden, await Status(key.PostAsync("/v1/projects/other/batch", JsonContent.Create(new BatchRequest([new(BatchAction.Info, "in/a")]), ZefirinJson.Default.BatchRequest))));
    }
}
