using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using Zefirin.Contracts;
using Zefirin.Server;
using Zefirin.Server.Adapters;
using Zefirin.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace Zefirin.Tests;

public sealed class TransferTests : ApiTestBase
{
    private const string Shop = "/v1/projects/shop";
    private readonly FakeS3 _s3 = FakeS3.Start();

    public override async Task DisposeAsync()
    {
        await base.DisposeAsync();
        await _s3.DisposeAsync();
    }

    private Task<HttpResponseMessage> Connect(HttpClient client, S3Connection? connection = null) => client.PutAsync(
        $"{Shop}/connections/s3", JsonContent.Create(connection ?? new S3Connection(_s3.Url, FakeS3.Region, FakeS3.Bucket, FakeS3.KeyId, FakeS3.Secret), ZefirinJson.Default.Connection));

    private async Task<TransferInfo> Begin(TransferKind kind, string from = "", string to = "", ExistingFiles existing = ExistingFiles.Update)
    {
        Inside<Transfers>()?.RetryDelay = TimeSpan.FromMilliseconds(5);
        (await Connect(_admin)).EnsureSuccessStatusCode();
        var response = await _admin.PostAsync($"{Shop}/transfers", JsonContent.Create(new CreateTransfer(kind, "s3", from, to, existing), ZefirinJson.Default.CreateTransfer));
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync(ZefirinJson.Default.TransferInfo))!;
    }

    private async Task<TransferInfo> Wait(Guid id)
    {
        for (var i = 0; i < 1500; i++)
        {
            var transfer = (await _admin.GetFromJsonAsync($"{Shop}/transfers/{id}", ZefirinJson.Default.TransferInfo))!;
            if (transfer.Finished is not null) return transfer;
            await Task.Delay(20);
        }

        throw new TimeoutException($"The transfer did not end: {await _admin.GetStringAsync($"{Shop}/transfers/{id}")}. Requests: {_s3.Requests}. Still open: {_s3.Open}");
    }

    private async Task<TransferInfo> Run(TransferKind kind, string from = "", string to = "", ExistingFiles existing = ExistingFiles.Update) =>
        await Wait((await Begin(kind, from, to, existing)).Id);

    private Task<byte[]> Get(string path) => _admin.GetByteArrayAsync($"{Shop}/files/{path}");

    private static byte[] Data(int size, int seed = 1)
    {
        var data = new byte[size];
        new Random(seed).NextBytes(data);
        return data;
    }

    // From "Signature Calculations for the Authorization Header" in the Amazon S3 API reference.
    [Theory]
    [InlineData("GET", "test.txt", "Range", "bytes=0-9", "", "f0e8bdb87c964420e857bd35b5d6ed310bd44f0170aba48dd91039c6036bdb41")]
    [InlineData("GET", "?max-keys=2&prefix=J", null, null, "", "34b48302e7b5fa45bde8084f4b7868a86f0a534bc59db6670ed5711ef69dc6f7")]
    [InlineData("GET", "?lifecycle=", null, null, "", "fea454ca298b7da1c68078a5d1bdbfbbe0d65c699e0f91ac7a200a0136783543")]
    [InlineData("PUT", "test%24file.text", "x-amz-storage-class", "REDUCED_REDUNDANCY", "Welcome to Amazon S3.", "98ad721746da40c64f1a55b78f14c238d841ea1380cd77a1b5971af0ece108bd")]
    public void Signatures_match_the_examples_of_Amazon(string method, string target, string? header, string? value, string body, string expected)
    {
        var settings = new S3Connection("https://s3.amazonaws.com", "us-east-1", "examplebucket", "AKIAIOSFODNN7EXAMPLE", "wJalrXUtnFEMI/K7MDENG/bPxRfiCYEXAMPLEKEY", false);
        var request = new HttpRequestMessage(new HttpMethod(method), $"https://examplebucket.s3.amazonaws.com/{target}");
        if (header is not null) request.Headers.TryAddWithoutValidation(header, value);
        if (method == "PUT") request.Headers.TryAddWithoutValidation("Date", "Fri, 24 May 2013 00:00:00 GMT");
        S3Adapter.Sign(request, settings, Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(body))), new DateTimeOffset(2013, 5, 24, 0, 0, 0, TimeSpan.Zero));
        Assert.EndsWith($"Signature={expected}", request.Headers.NonValidated["Authorization"].ToString());
    }

    [Fact]
    public async Task Files_come_back_the_same_after_an_export_and_an_import()
    {
        var files = new Dictionary<string, byte[]>
        {
            ["docs/a b+c&d=e.txt"] = "hello"u8.ToArray(), ["docs/ünï/日本 (1)!*'.txt"] = "x"u8.ToArray(), ["docs/empty"] = [],
            ["docs/100%~#?.bin"] = Data(70_000), ["docs/large.bin"] = Data(40_000_000), ["docs/large.txt"] = Encoding.ASCII.GetBytes(CompressionTests.Text(18_000_000)),
        };
        foreach (var (path, data) in files)
            (await _admin.PutAsync($"{Shop}/files/{Uri.EscapeDataString(path).Replace("%2F", "/")}", new ByteArrayContent(data) { Headers = { { "Content-Type", "text/csv" } } })).EnsureSuccessStatusCode();
        await _admin.PutAsync($"{Shop}/files/other", Text("not this one"));

        var export = await Run(TransferKind.Export, "docs/", "backup/x-");
        Assert.Equal((TransferState.Completed, 6L, 0L, 0L, files.Values.Sum(f => (long)f.Length)), (export.State, export.Copied, export.Skipped, export.Failed, export.Bytes));
        Assert.Equal(6, _s3.Items.Count);
        Assert.Equal(0, _s3.Uploads);
        foreach (var (path, data) in files)
        {
            var item = _s3.Items["backup/x-" + path["docs/".Length..]];
            Assert.True(data.AsSpan().SequenceEqual(item.Data));
            Assert.Equal("text/csv", item.ContentType);
        }

        var again = await Run(TransferKind.Export, "docs/", "backup/x-");
        Assert.Equal((0L, 6L), (again.Copied, again.Skipped));

        var import = await Run(TransferKind.Import, "backup/x-", "restored/");
        Assert.Equal((TransferState.Completed, 6L, 0L), (import.State, import.Copied, import.Failed));
        var list = (await _admin.GetFromJsonAsync($"{Shop}/files?prefix=restored/", ZefirinJson.Default.FileList))!.Files;
        foreach (var file in list)
        {
            Assert.Equal(Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(files["docs/" + file.Path["restored/".Length..]])), file.Sha256);
            Assert.Equal("text/csv", file.ContentType);
        }

        Assert.Equal(6, list.Count);
    }

    [Theory]
    [InlineData(ExistingFiles.Update, 1, 2, "new")]
    [InlineData(ExistingFiles.Skip, 0, 3, "old")]
    [InlineData(ExistingFiles.Replace, 3, 0, "new")]
    public async Task Existing_files_are_treated_as_asked(ExistingFiles existing, int copied, int skipped, string changed)
    {
        foreach (var name in new[] { "a", "b", "c" }) _s3.Add(name, "old"u8.ToArray());
        await Run(TransferKind.Import);
        await Task.Delay(20);
        _s3.Add("a", "new"u8.ToArray()); // Same length, but later.
        var second = await Run(TransferKind.Import, existing: existing);
        Assert.Equal((copied, skipped), ((int)second.Copied, (int)second.Skipped));
        Assert.Equal(changed, Encoding.UTF8.GetString(await Get("a")));

        await _admin.PutAsync($"{Shop}/files/b", Text("xyz"));
        await Run(TransferKind.Export, existing: existing);
        Assert.Equal(existing == ExistingFiles.Skip ? "old" : "xyz", Encoding.UTF8.GetString(_s3.Items["b"].Data));
    }

    [Fact]
    public async Task Broken_connections_and_busy_services_are_survived()
    {
        _s3.PageSize = 30;
        for (var i = 0; i < 70; i++) _s3.Add($"many/{i:000}", Encoding.UTF8.GetBytes($"{i}"));
        var large = Data(3_000_000);
        _s3.Add("many/large", large);
        var count = 0;
        var refused = new ConcurrentDictionary<string, int>();
        _s3.Intercept = async (http, key) =>
        {
            var n = Interlocked.Increment(ref count);
            if (key == "many/large" && http.Request.Method == "GET" && (http.Request.Headers.Range.FirstOrDefault() is not { } range || int.Parse(range[6..^1]) < 2_000_000))
            {
                // A third of the file, then the connection breaks.
                var from = http.Request.Headers.Range.FirstOrDefault() is { } r ? int.Parse(r[6..^1]) : 0;
                http.Response.StatusCode = from > 0 ? 206 : 200;
                if (from > 0) http.Response.Headers.ContentRange = $"bytes {from}-{large.Length - 1}/{large.Length}";
                http.Response.ContentLength = large.Length - from;
                http.Response.Headers.ETag = _s3.Items[key].ETag;
                await http.Response.Body.WriteAsync(large.AsMemory(from, 900_000));
                await http.Response.Body.FlushAsync();
                http.Abort();
                return true;
            }

            // Not more often than the server tries again, or it rightly gives up.
            if (n % 7 != 0 || refused.AddOrUpdate(key, 1, (_, times) => times + 1) > 3) return false;
            await FakeS3.Error(http, 503, "SlowDown", "Reduce your request rate");
            return true;
        };
        var import = await Run(TransferKind.Import);
        Assert.Equal((TransferState.Completed, 71L, 0L), (import.State, import.Copied, import.Failed));
        var received = await Get("many/large");
        Assert.True(large.AsSpan().SequenceEqual(received));
        Assert.Equal("69", Encoding.UTF8.GetString(await Get("many/069")));
    }

    [Fact]
    public async Task A_lost_answer_does_not_make_a_finished_upload_fail()
    {
        var data = Data(3_000_000);
        using var http = new HttpClient();
        var adapter = new S3Adapter(new S3Connection(_s3.Url, FakeS3.Region, FakeS3.Bucket, FakeS3.KeyId, FakeS3.Secret), http) { RetryDelay = TimeSpan.FromMilliseconds(2) };
        _s3.LoseAnswer = 1;
        await adapter.PutAsync("large", new MemoryStream(data), data.Length, "a/b", BlobHash.Read(System.Security.Cryptography.SHA256.HashData(data)), CancellationToken.None);
        Assert.Equal((0, data.Length), (_s3.LoseAnswer, _s3.Items["large"].Data.Length));
    }

    [Fact]
    public async Task One_bad_file_does_not_stop_the_others()
    {
        _s3.Add("good", "1"u8.ToArray());
        _s3.Add("bad//path", "1"u8.ToArray());
        _s3.Add("folder/", []);
        _s3.Items["gzip"] = new FakeS3.Item("1"u8.ToArray(), "text/plain", DateTimeOffset.UtcNow, Encoding: "gzip");
        _s3.Items["wrong"] = new FakeS3.Item("1"u8.ToArray(), "text/plain", DateTimeOffset.UtcNow, Meta: new string('0', 64));
        var import = await Run(TransferKind.Import);
        Assert.Equal((TransferState.Completed, 1L, 3L), (import.State, import.Copied, import.Failed));
        Assert.Equal(["bad//path", "gzip", "wrong"], import.Failures.Select(f => f.Path).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task What_can_not_go_on_stops_with_a_reason()
    {
        for (var i = 0; i < 300; i++) _s3.Add($"{i:000}", Data(100));
        await _admin.PatchAsync(Shop, JsonContent.Create(new UpdateProject(Limits: new ProjectLimits(MaxBytes: 1000)), ZefirinJson.Default.UpdateProject));
        var full = await Run(TransferKind.Import);
        Assert.Equal(TransferState.Failed, full.State);
        Assert.Contains("storage limit", full.Error);
        Assert.Equal(10, full.Copied);

        _s3.Intercept = async (http, key) =>
        {
            if (key.Length == 0) return false;
            await FakeS3.Error(http, 403, "AccessDenied", "Access Denied");
            return true;
        };
        var denied = await Run(TransferKind.Import, existing: ExistingFiles.Replace);
        Assert.Equal(TransferState.Failed, denied.State);
        Assert.Contains("Access Denied", denied.Error);
        Assert.InRange(denied.Failed, 100, 110);

        await _s3.DisposeAsync();
        Assert.Contains("can't be reached", (await Run(TransferKind.Import)).Error);
    }

    [Fact]
    public async Task A_transfer_can_be_canceled_and_goes_on_after_a_restart()
    {
        _s3.PageSize = 30;
        for (var i = 0; i < 90; i++) _s3.Add($"{i:000}", [1]);
        var blocked = new TaskCompletionSource();
        _s3.Intercept = async (http, key) =>
        {
            if (key != "045") return false;
            blocked.TrySetResult();
            await Task.Delay(Timeout.Infinite, http.RequestAborted).ContinueWith(_ => { });
            return true;
        };
        var first = await Begin(TransferKind.Import, existing: ExistingFiles.Replace);
        await blocked.Task.WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Equal(HttpStatusCode.NoContent, await Status(_admin.DeleteAsync($"{Shop}/transfers/{first.Id}")));
        Assert.Equal(TransferState.Canceled, (await Wait(first.Id)).State);
        Assert.Equal(HttpStatusCode.Conflict, await Status(_admin.DeleteAsync($"{Shop}/transfers/{first.Id}")));

        blocked = new TaskCompletionSource();
        var second = await Begin(TransferKind.Import, existing: ExistingFiles.Replace);
        await blocked.Task.WaitAsync(TimeSpan.FromSeconds(20));
        await StopAsync();
        _s3.Intercept = null;
        _s3.Requests = 0;
        Start();
        var done = await Wait(second.Id);
        Assert.Equal((TransferState.Completed, 90L), (done.State, done.Copied));
        Assert.InRange(_s3.Requests, 60, 70); // The first page of 30 was not copied again.
        Assert.Equal(2, (await _admin.GetFromJsonAsync($"{Shop}/transfers", ZefirinJson.Default.IReadOnlyListTransferInfo))!.Count);

        await _admin.DeleteAsync(Shop);
        Assert.Empty(Query("d0", "SELECT id FROM transfers"));
    }

    [Fact]
    public async Task Connections_keep_their_secret_and_belong_to_the_admin()
    {
        var owner = await KeyClient(KeyScope.Admin);
        Assert.Equal(HttpStatusCode.Forbidden, await Status(Connect(owner)));
        var saved = await Connect(_admin);
        Assert.DoesNotContain(FakeS3.Secret, await saved.Content.ReadAsStringAsync());
        Assert.DoesNotContain("ecret", await owner.GetStringAsync($"{Shop}/connections"));
        Assert.Equal(HttpStatusCode.NoContent, await Status(owner.PostAsync($"{Shop}/connections/s3/test", null)));

        // Without a secret, the old one stays.
        var connection = new S3Connection(_s3.Url, FakeS3.Region, FakeS3.Bucket, FakeS3.KeyId);
        (await Connect(_admin, connection)).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.NoContent, await Status(owner.PostAsync($"{Shop}/connections/s3/test", null)));
        (await Connect(_admin, connection with { SecretAccessKey = "wrong" })).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.UnprocessableEntity, await Status(owner.PostAsync($"{Shop}/connections/s3/test", null)));

        foreach (var bad in new[] { connection with { Endpoint = "ftp://x" }, connection with { Endpoint = "http://x/path" }, connection with { Bucket = "a/b" }, connection with { Region = "" } })
            Assert.Equal(HttpStatusCode.BadRequest, await Status(Connect(_admin, bad)));
        foreach (var bad in new[] { "{}", "x", "null", "{\"type\":\"ftp9\"}", "{\"type\":\"s3\"}" })
            Assert.Equal(HttpStatusCode.BadRequest, await Status(_admin.PutAsync($"{Shop}/connections/s3", new StringContent(bad, Encoding.UTF8, "application/json"))));
        Assert.Equal(HttpStatusCode.Forbidden, await Status((await KeyClient(KeyScope.Write)).GetAsync($"{Shop}/transfers")));
        Assert.Equal(HttpStatusCode.NoContent, await Status(_admin.DeleteAsync($"{Shop}/connections/s3")));
        Assert.Equal(HttpStatusCode.NotFound, await Status(owner.PostAsync($"{Shop}/transfers", JsonContent.Create(new CreateTransfer(TransferKind.Import, "s3"), ZefirinJson.Default.CreateTransfer))));
    }

    [Fact]
    public async Task A_file_that_cannot_be_read_does_not_stop_an_export()
    {
        if (!OperatingSystem.IsWindows()) return; // Elsewhere a lock doesn't keep anyone from reading.
        foreach (var (path, i) in new[] { "a", "b", "c" }.Select((p, i) => (p, i))) await _admin.PutAsync($"{Shop}/files/{path}", new ByteArrayContent(Data(20_000_000, i)));
        var storage = _server.Services.GetRequiredService<StorageEngine>();
        var project = storage.Projects.Single();
        var entry = storage.Find(project, "a")!;

        // As with a bad sector, reading fails in the middle.
        using var locked = new FileStream(entry.Locations[0].Drive.ExternalPath(project, entry.ExternalId), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        locked.Lock(10_000_000, 4096);
        var transfer = await Run(TransferKind.Export);
        locked.Unlock(10_000_000, 4096);
        Assert.Equal((TransferState.Completed, 2, 1), (transfer.State, transfer.Copied, transfer.Failed));
        Assert.Equal("a", transfer.Failures.Single().Path);
        Assert.Equal(["b", "c"], _s3.Items.Keys.Order());
    }
}
