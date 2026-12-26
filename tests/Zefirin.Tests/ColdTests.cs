using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using Zefirin.Contracts;
using Zefirin.Server;
using Zefirin.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace Zefirin.Tests;

public sealed class ColdTests : ApiTestBase
{
    private const string Shop = "/v1/projects/shop";
    private readonly FakeS3 _s3 = FakeS3.Start();

    public override async Task DisposeAsync()
    {
        await base.DisposeAsync();
        await _s3.DisposeAsync();
    }

    private ColdStorage Cold => _server.Services.GetRequiredService<ColdStorage>();

    private async Task Round(bool emptyCache = true)
    {
        Cold.KeepUnused = TimeSpan.FromSeconds(-10);
        Inside<Transfers>()?.RetryDelay = TimeSpan.FromMilliseconds(2);
        await Cold.RunAsync(CancellationToken.None);
        var cache = Path.Combine(_root, "d0", "cold-cache");
        if (!emptyCache || !Directory.Exists(cache)) return;
        // Changing the settings starts a round of its own, which may be fetching right now.
        foreach (var file in Directory.GetFiles(cache).Where(f => !f.EndsWith(".tmp", StringComparison.Ordinal))) File.Delete(file);
    }

    private async Task SetUp(int afterDays = 0, string prefix = "")
    {
        (await _admin.PutAsync($"{Shop}/connections/old", JsonContent.Create(new S3Connection(_s3.Url, FakeS3.Region, FakeS3.Bucket, FakeS3.KeyId, FakeS3.Secret), ZefirinJson.Default.Connection))).EnsureSuccessStatusCode();
        (await _admin.PutAsync($"{Shop}/cold", JsonContent.Create(new ColdSettings("old", afterDays, prefix, "cold/", 1000), ZefirinJson.Default.ColdSettings))).EnsureSuccessStatusCode();
    }

    private static byte[] Data(int length, int seed = 1)
    {
        var data = new byte[length];
        new Random(seed).NextBytes(data);
        return data;
    }

    private async Task Put(string path, byte[] data) => (await _admin.PutAsync($"{Shop}/files/{path}", new ByteArrayContent(data))).EnsureSuccessStatusCode();

    private async Task<ProjectInfo> Info() => (await _admin.GetFromJsonAsync(Shop, ZefirinJson.Default.ProjectInfo))!;

    private async Task<Dictionary<string, Contracts.FileInfo>> Files() => (await _admin.GetFromJsonAsync($"{Shop}/files", ZefirinJson.Default.FileList))!.Files.ToDictionary(f => f.Path);

    private int Local => Directory.GetFiles(Path.Combine(_root, "d0", "files"), "*", SearchOption.AllDirectories).Length + Directory.GetFiles(Path.Combine(_root, "d1", "files"), "*", SearchOption.AllDirectories).Length;

    [Fact]
    public async Task Cold_files_are_elsewhere_and_read_as_before()
    {
        await SetUp(prefix: "a/");
        var (large, small, text) = (Data(5_000_000), Data(2000, 2), Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("Compressible. ", 50_000))));
        (await _admin.PutAsync($"{Shop}/files/a/text", new ByteArrayContent(text) { Headers = { ContentType = new MediaTypeHeaderValue("text/plain") } })).EnsureSuccessStatusCode();
        await Put("a/large", large);
        await Put("a/small", small);
        await Put("a/same", small);
        await Put("a/tiny", Data(100));
        await Put("b/other", large);
        var before = await Files();
        await Round();
        var after = await Files();
        Assert.Equal(["a/large", "a/same", "a/small", "a/text"], after.Values.Where(f => f.Cold).Select(f => f.Path).Order());
        Assert.Equal(before.Values.Select(f => (f.Path, f.Sha256, f.Length, f.Modified, f.ContentType)), after.Values.Select(f => (f.Path, f.Sha256, f.Length, f.Modified, f.ContentType)));
        Assert.Equal(3, _s3.Items.Count); // The same content is there once.
        Assert.Equal(1, Local); // Of b/other.
        var info = await Info();
        Assert.Equal((4L, 6, before.Values.Sum(f => f.Length)), (info.Cold!.Files, info.Files, info.Bytes));
        Assert.Null(info.Cold.Problem);

        for (var round = 0; round < 2; round++)
        {
            _s3.Requests = 0;
            Assert.All(await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => _admin.GetByteArrayAsync($"{Shop}/files/a/large"))), d => Assert.Equal(large, d));
            Assert.Equal(1, _s3.Requests);
            Assert.Equal(text, await _admin.GetByteArrayAsync($"{Shop}/files/a/text"));
            var part = new HttpRequestMessage(HttpMethod.Get, $"{Shop}/files/a/large") { Headers = { Range = new RangeHeaderValue(4_000_000, 4_000_099) } };
            Assert.Equal(large[4_000_000..4_000_100], await (await _admin.SendAsync(part)).Content.ReadAsByteArrayAsync());
            await StopAsync();
            Directory.Delete(Path.Combine(_root, "d0", "cold-cache"), recursive: true);
            Start();
        }

        // Moved within the project, and brought back.
        await _admin.PostAsync($"{Shop}/batch", JsonContent.Create(new BatchRequest([new(BatchAction.Move, "a/small", "b/small")]), ZefirinJson.Default.BatchRequest));
        Assert.Equal(HttpStatusCode.Conflict, await Status(_admin.DeleteAsync($"{Shop}/connections/old")));
        Assert.Equal(HttpStatusCode.NoContent, await Status(_admin.DeleteAsync($"{Shop}/cold")));
        await Round();
        Assert.Null((await Info()).Cold);
        Assert.Equal(HttpStatusCode.NoContent, await Status(_admin.DeleteAsync($"{Shop}/connections/old")));
        _s3.Items.Clear();
        Assert.Equal(large, await _admin.GetByteArrayAsync($"{Shop}/files/a/large"));
        Assert.Equal(small, await _admin.GetByteArrayAsync($"{Shop}/files/b/small"));
        Assert.Equal(before["a/text"].Modified, (await Files())["a/text"].Modified);
    }

    [Fact]
    public async Task Only_what_is_no_longer_needed_is_deleted_there()
    {
        await _admin.PatchAsync(Shop, JsonContent.Create(new UpdateProject(Versions: new VersionSettings(30, 3)), ZefirinJson.Default.UpdateProject));
        await Put("a", Data(2000));
        await Put("b", Data(2000, 2));
        await Put("c", Data(2000, 3));
        await Put("c", Data(2000, 4));
        await SetUp();
        await Round();
        Assert.Equal(4, _s3.Items.Count); // The older version of c as well.
        Assert.Equal(1, (await Info()).OldVersions); // Moving away makes none.
        _s3.Add("cold/mine.txt", Data(10));
        _s3.Add(_s3.Items.Keys.First(k => k.Contains('/') && k != "cold/mine.txt")[..^64] + "notes.txt", Data(10));
        _s3.Add("cold/" + new string('a', 64), Data(10));

        await Put("a", Data(2000, 5)); // The old one is a version now, and still there.
        await _admin.DeleteAsync($"{Shop}/files/b");
        await StopAsync();
        Start();
        await Round();
        Assert.Equal(8, _s3.Items.Count); // Four, the new one and those that aren't from here.
        var old = (await _admin.GetFromJsonAsync($"{Shop}/versions/a", ZefirinJson.Default.FileVersionList))!.Files.Last();
        Assert.Equal(Data(2000), await _admin.GetByteArrayAsync($"{Shop}/files/a?version={old.Version}"));
        await _admin.PostAsync($"{Shop}/restore/b", null);
        Assert.Equal(Data(2000, 2), await _admin.GetByteArrayAsync($"{Shop}/files/b"));

        await _admin.PatchAsync(Shop, JsonContent.Create(new UpdateProject(Versions: new VersionSettings(0)), ZefirinJson.Default.UpdateProject));
        await _server.Services.GetRequiredService<StorageEngine>().MaintainAsync();
        await _admin.DeleteAsync($"{Shop}/files/b");
        await StopAsync();
        Start();
        await Round();
        var kept = new[] { 5, 4 }.Select(seed => Convert.ToHexStringLower(SHA256.HashData(Data(2000, seed)))).Append("notes.txt").Append("mine.txt").Append(new string('a', 64)).Order();
        Assert.Equal(kept, _s3.Items.Keys.Select(k => k.Split('/')[^1]).Order());
        Assert.Equal(Data(2000, 5), await _admin.GetByteArrayAsync($"{Shop}/files/a"));
    }

    [Fact]
    public async Task Older_versions_move_away_and_come_back()
    {
        await _admin.PatchAsync(Shop, JsonContent.Create(new UpdateProject(Versions: new VersionSettings(30)), ZefirinJson.Default.UpdateProject));
        async Task Check(bool cold)
        {
            foreach (var (path, seeds) in new[] { ("a", new[] { 3, 2, 1 }), ("gone", [5, 4]) })
            {
                var versions = (await _admin.GetFromJsonAsync($"{Shop}/versions/{path}", ZefirinJson.Default.FileVersionList))!.Files;
                Assert.Equal(seeds.Length, versions.Count);
                for (var i = 0; i < seeds.Length; i++) Assert.Equal(Data(100_000, seeds[i]), await _admin.GetByteArrayAsync($"{Shop}/files/{path}?version={versions[i].Version}"));
            }

            Assert.Equal(cold ? 0 : 5, Local);
            Assert.Null((await Info()).Cold?.Problem);
        }

        foreach (var seed in new[] { 1, 2, 3 }) await Put("a", Data(100_000, seed));
        foreach (var seed in new[] { 4, 5 }) await Put("gone", Data(100_000, seed));
        await _admin.DeleteAsync($"{Shop}/files/gone");
        await SetUp();
        await Round();
        Assert.Equal(5, _s3.Items.Count);
        await Check(cold: true);
        await StopAsync();
        Start();
        await Round();
        await Check(cold: true);

        await _admin.DeleteAsync($"{Shop}/cold");
        await Round();
        _s3.Items.Clear();
        await Check(cold: false);
        await StopAsync();
        Start();
        await Check(cold: false);
        Assert.Equal(HttpStatusCode.NoContent, await Status(_admin.DeleteAsync($"{Shop}/connections/old")));
        await _admin.PostAsync($"{Shop}/restore/gone", null);
        Assert.Equal(Data(100_000, 5), await _admin.GetByteArrayAsync($"{Shop}/files/gone"));
    }

    [Fact]
    public async Task Why_fetching_failed_is_known_even_if_the_cache_is_gone()
    {
        await SetUp();
        await Put("f", Data(2000));
        await Round();
        _s3.Intercept = async (http, _) =>
        {
            if (http.Request.Method != "GET" || http.Request.Query.Count > 0) return false;
            Directory.Delete(Path.Combine(_root, "d0", "cold-cache"), recursive: true);
            http.Response.StatusCode = 404;
            await http.Response.CompleteAsync();
            return true;
        };
        Assert.Equal(HttpStatusCode.BadGateway, await Status(_admin.GetAsync($"{Shop}/files/f")));
        await _admin.DeleteAsync($"{Shop}/cold");
        await Round();
        Assert.StartsWith("1 files", (await Info()).Cold!.Problem);
    }

    [Fact]
    public async Task One_that_is_gone_does_not_hold_up_the_others_and_nothing_stays_there()
    {
        await SetUp();
        for (var i = 0; i < 4; i++) await Put($"f{i}", Data(2000, i));
        await Round();
        var key = _s3.Items.Keys.Single(k => k.EndsWith(Convert.ToHexStringLower(SHA256.HashData(Data(2000, 0)))));
        _s3.Items.TryRemove(key, out var item);
        _s3.Add("cold/mine.txt", Data(10));

        var batch = await _admin.PostAsync($"{Shop}/batch", JsonContent.Create(new BatchRequest([new(BatchAction.Copy, "f0", "c0"), new(BatchAction.Copy, "f1", "c1")]), ZefirinJson.Default.BatchRequest));
        Assert.Equal([502, 201], (await batch.Content.ReadFromJsonAsync(ZefirinJson.Default.BatchResponse))!.Results.Select(r => r.Status));

        await _admin.DeleteAsync($"{Shop}/cold");
        await Round();
        Assert.Equal(["f0"], (await Files()).Values.Where(f => f.Cold).Select(f => f.Path));
        Assert.StartsWith("1 files", (await Info()).Cold!.Problem);
        Assert.Equal(4, _s3.Items.Count); // Nothing is deleted there before all is here.
        _s3.Items[key] = item!;
        await Round();
        Assert.Null((await Info()).Cold);
        Assert.Equal(["cold/mine.txt"], _s3.Items.Keys);
        for (var i = 0; i < 4; i++) Assert.Equal(Data(2000, i), await _admin.GetByteArrayAsync($"{Shop}/files/f{i}"));

        // With the project goes what it has there.
        await SetUp();
        await Round();
        Assert.Equal(5, _s3.Items.Count);
        Assert.Equal(HttpStatusCode.NoContent, await Status(_admin.DeleteAsync(Shop)));
        await Round();
        Assert.Equal(["cold/mine.txt"], _s3.Items.Keys);
    }

    [Fact]
    public async Task Nothing_is_removed_here_before_it_is_safe_there()
    {
        await SetUp(afterDays: 30);
        await Put("a", Data(200_000));
        await Round();
        Assert.Empty(_s3.Items); // Too young.
        _s3.Intercept = async (http, _) =>
        {
            if (http.Request.Method != "PUT") return false;
            http.Response.StatusCode = 200; // Claims to have it.
            http.Response.Headers.ETag = "\"1\"";
            await http.Request.Body.CopyToAsync(Stream.Null);
            return true;
        };
        await SetUp();
        await Round();
        Assert.False((await Files())["a"].Cold);
        Assert.NotNull((await Info()).Cold!.Problem);
        Assert.Contains(_server.Services.GetRequiredService<Events>().Problems(), p => p.Key.StartsWith("cold:"));
        _s3.Intercept = null;
        await Round();
        Assert.True((await Files())["a"].Cold);

        // One that fails doesn't hold up the others.
        await Put("0", Data(2000, 7));
        await Put("b", Data(2000, 8));
        var refused = Convert.ToHexStringLower(SHA256.HashData(Data(2000, 7)));
        _s3.Intercept = (http, key) =>
        {
            if (http.Request.Method != "PUT" || !key.EndsWith(refused)) return Task.FromResult(false);
            http.Response.StatusCode = 403;
            return Task.FromResult(true);
        };
        await Round();
        Assert.Equal((false, true), ((await Files())["0"].Cold, (await Files())["b"].Cold));
        Assert.StartsWith("1 files", (await Info()).Cold!.Problem);
        _s3.Intercept = null;
        await _admin.DeleteAsync($"{Shop}/files/0");
        await _admin.DeleteAsync($"{Shop}/files/b");
        _s3.Items.TryRemove(_s3.Items.Keys.Single(k => k.EndsWith(Convert.ToHexStringLower(SHA256.HashData(Data(2000, 8))))), out _);

        // Damaged or gone there: an error, never wrong content.
        var (key, item) = _s3.Items.Single();
        _s3.Items[key] = item with { Data = Data(200_000, 2) };
        Assert.Equal(HttpStatusCode.BadGateway, await Status(_admin.GetAsync($"{Shop}/files/a")));
        _s3.Items.Clear();
        Assert.Equal(HttpStatusCode.BadGateway, await Status(_admin.GetAsync($"{Shop}/files/a")));
        _s3.Items[key] = item;
        Assert.Equal(Data(200_000), await _admin.GetByteArrayAsync($"{Shop}/files/a"));
        await Put("a", Data(3000, 9)); // Replacing needs nothing from there.
        Assert.Equal(Data(3000, 9), await _admin.GetByteArrayAsync($"{Shop}/files/a"));
    }

    [Fact]
    public async Task Files_come_back_even_if_the_cache_is_damaged()
    {
        await SetUp();
        for (var i = 0; i < 3; i++) await Put($"f{i}", Data(100_000, i));
        await Round();
        for (var i = 0; i < 3; i++) await _admin.GetByteArrayAsync($"{Shop}/files/f{i}");
        var cached = Directory.GetFiles(Path.Combine(_root, "d0", "cold-cache"));
        Assert.Equal(3, cached.Length);
        foreach (var file in cached) File.WriteAllBytes(file, new byte[100_000]); // The right length, but nothing in it.

        await _admin.DeleteAsync($"{Shop}/cold");
        await Round();
        Assert.Null((await Info()).Cold);
        for (var i = 0; i < 3; i++) Assert.Equal(Data(100_000, i), await _admin.GetByteArrayAsync($"{Shop}/files/f{i}"));
    }
}
