using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Zefirin.Contracts;
using Zefirin.Server;
using Zefirin.Server.Adapters;
using Microsoft.Extensions.DependencyInjection;

namespace Zefirin.Tests;

/// <summary>Skipped unless ZEFIRIN_TEST_CONNECTIONS names a JSON file such as {"rustfs": {"type": "s3", …}}.</summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class RealServiceTheoryAttribute : TheoryAttribute
{
    public RealServiceTheoryAttribute()
    {
        if (RealServiceTests.File is null) Skip = "Set ZEFIRIN_TEST_CONNECTIONS to test with real services.";
    }
}

/// <summary>Everything a project does with a connection, against services that run elsewhere. They need an empty bucket, container or folder.</summary>
public sealed class RealServiceTests : ApiTestBase
{
    private const string Shop = "/v1/projects/shop";
    private const int Many = 1_100; // More than fit on one page of a list.
    private readonly string _prefix = $"test-{Guid.NewGuid():N}/";

    public static string? File => Environment.GetEnvironmentVariable("ZEFIRIN_TEST_CONNECTIONS");

    private static Dictionary<string, Connection> All => JsonDocument.Parse(System.IO.File.ReadAllBytes(File!)).RootElement.EnumerateObject()
        .ToDictionary(c => c.Name, c => c.Value.Deserialize(ZefirinJson.Default.Connection)!);

    public static TheoryData<string> Names => File is null ? new("none") : new(All.Keys);

    private IAdapter Adapter(string name) => AdapterFactory.Create(All[name], AdapterFactory.CreateHttp(), TimeSpan.FromMilliseconds(100));

    private static byte[] Data(int length, int seed)
    {
        var data = new byte[length];
        new Random(seed).NextBytes(data);
        return data;
    }

    private async Task Connect(string project, Connection connection) =>
        (await _admin.PutAsync($"/v1/projects/{project}/connections/real", JsonContent.Create(connection, ZefirinJson.Default.Connection))).EnsureSuccessStatusCode();

    private async Task Put(string path, byte[] data, string type = "application/octet-stream") =>
        (await _admin.PutAsync($"{Shop}/files/{Escape(path)}", new ByteArrayContent(data) { Headers = { ContentType = new(type) } })).EnsureSuccessStatusCode();

    private static string Escape(string path) => string.Join('/', path.Split('/').Select(Uri.EscapeDataString));

    private async Task<Dictionary<string, Contracts.FileInfo>> Files(string project)
    {
        var files = new Dictionary<string, Contracts.FileInfo>();
        for (string? cursor = ""; cursor is not null;)
        {
            var page = (await _admin.GetFromJsonAsync($"/v1/projects/{project}/files?limit=1000&cursor={Uri.EscapeDataString(cursor)}", ZefirinJson.Default.FileList))!;
            foreach (var file in page.Files) files[file.Path] = file;
            cursor = page.Next;
        }

        return files;
    }

    private async Task<TransferInfo> Run(string project, TransferKind kind, string from, string to)
    {
        var started = await _admin.PostAsync($"/v1/projects/{project}/transfers", JsonContent.Create(new CreateTransfer(kind, "real", from, to), ZefirinJson.Default.CreateTransfer));
        started.EnsureSuccessStatusCode();
        var id = (await started.Content.ReadFromJsonAsync(ZefirinJson.Default.TransferInfo))!.Id;
        for (var i = 0; i < 1_200; i++)
        {
            var transfer = (await _admin.GetFromJsonAsync($"/v1/projects/{project}/transfers/{id}", ZefirinJson.Default.TransferInfo))!;
            if (transfer.Finished is not null) return transfer;
            await Task.Delay(100);
        }

        throw new TimeoutException("The transfer did not end.");
    }

    private async Task CleanUp(string name)
    {
        var adapter = Adapter(name);
        string? after = null;
        for (var more = true; more;)
        {
            (var files, more) = await adapter.ListAsync(_prefix, after, 1000, default);
            after = files.Count > 0 ? files[^1].Path : after;
            await Parallel.ForEachAsync(files, new ParallelOptions { MaxDegreeOfParallelism = 8 }, async (file, stop) => await adapter.DeleteAsync(file.Path, stop));
        }
    }

    [RealServiceTheory, MemberData(nameof(Names))]
    public async Task Files_go_there_and_come_back_the_same(string name)
    {
        await Connect("shop", All[name]);
        var test = await _admin.PostAsync($"{Shop}/connections/real/test", null);
        Assert.True(test.IsSuccessStatusCode, await test.Content.ReadAsStringAsync());
        try
        {
            string[] odd = ["ü ñ/日本.txt", "a+b&c=d.txt", "per%20cent.txt", "a/b", "a-b", "a.b/c", "(x)'!~$,;@.txt", "UPPER", "upper2", "emoji 😀.txt"];
            foreach (var (path, i) in odd.Select((p, i) => (p, i))) await Put(path, Data(100 + i, i), "text/plain");
            await Put("empty", []);
            await Put("large", Data(40_000_000, 99), "video/mp4");
            await Parallel.ForEachAsync(Enumerable.Range(0, Many), async (i, _) => await Put($"many/{i}", Encoding.UTF8.GetBytes($"file {i}")));
            var sent = await Files("shop");
            var there = await Run("shop", TransferKind.Export, "", _prefix);
            Assert.True(there is { State: TransferState.Completed, Failed: 0 }, $"{there.Error} {string.Join("; ", there.Failures.Take(5))}");
            Assert.Equal(sent.Count, there.Copied);

            // Nothing has changed, so nothing is sent again. SFTP has no place for hashes; only large files get one.
            var again = await Run("shop", TransferKind.Export, "", _prefix);
            var known = All[name] is SftpConnection ? sent.Values.Count(f => f.Length >= 1024 * 1024) : sent.Count;
            Assert.Equal((sent.Count - (long)known, (long)known), (again.Copied, again.Skipped));

            (await _admin.PostAsJsonAsync("/v1/projects", new CreateProject("copy", "Copy"))).EnsureSuccessStatusCode();
            await Connect("copy", All[name]);
            var back = await Run("copy", TransferKind.Import, _prefix, "");
            Assert.True(back is { State: TransferState.Completed, Failed: 0 }, $"{back.Error} {string.Join("; ", back.Failures.Take(5))}");
            Assert.Equal(sent.Values.Select(f => (f.Path, f.Sha256)).Order(), (await Files("copy")).Values.Select(f => (f.Path, f.Sha256)).Order());
            if (All[name] is not SftpConnection) Assert.Equal("video/mp4", (await Files("copy"))["large"].ContentType);

            // An origin.
            (await _admin.PostAsJsonAsync("/v1/projects", new CreateProject("site", "Site"))).EnsureSuccessStatusCode();
            await Connect("site", All[name]);
            (await _admin.PutAsync("/v1/projects/site/origin", JsonContent.Create(new OriginSettings("real", null, _prefix), ZefirinJson.Default.OriginSettings))).EnsureSuccessStatusCode();
            Assert.Equal(Data(100, 0), await _admin.GetByteArrayAsync($"/v1/projects/site/files/{Escape(odd[0])}"));
            Assert.Equal(HttpStatusCode.NotFound, await Status(_admin.GetAsync("/v1/projects/site/files/none")));
        }
        finally
        {
            await CleanUp(name);
        }
    }

    [RealServiceTheory, MemberData(nameof(Names))]
    public async Task Cold_files_are_only_there_until_it_is_turned_off(string name)
    {
        await Connect("shop", All[name]);
        try
        {
            var files = Enumerable.Range(0, 20).ToDictionary(i => $"f/{i}", i => Data(i == 0 ? 20_000_000 : 5_000 + i, i));
            foreach (var (path, data) in files) await Put(path, data);
            var cold = _server.Services.GetRequiredService<ColdStorage>();
            (await _admin.PutAsync($"{Shop}/cold", JsonContent.Create(new ColdSettings("real", 0, null, _prefix, 1000), ZefirinJson.Default.ColdSettings))).EnsureSuccessStatusCode();
            await cold.RunAsync(CancellationToken.None);
            var info = (await _admin.GetFromJsonAsync(Shop, ZefirinJson.Default.ProjectInfo))!.Cold!;
            Assert.Equal((20L, (string?)null), (info.Files, info.Problem));
            foreach (var (path, data) in files) Assert.Equal(SHA256.HashData(data), SHA256.HashData(await _admin.GetByteArrayAsync($"{Shop}/files/{path}")));

            (await _admin.DeleteAsync($"{Shop}/cold")).EnsureSuccessStatusCode();
            await cold.RunAsync(CancellationToken.None);
            Assert.DoesNotContain((await Files("shop")).Values, f => f.Cold);
            await CleanUp(name);
            foreach (var (path, data) in files) Assert.Equal(SHA256.HashData(data), SHA256.HashData(await _admin.GetByteArrayAsync($"{Shop}/files/{path}")));
        }
        finally
        {
            await CleanUp(name);
        }
    }

    [RealServiceTheory, MemberData(nameof(Names))]
    public async Task Wrong_keys_and_missing_places_are_explained(string name)
    {
        Connection[] wrong = All[name] switch
        {
            S3Connection s3 => [s3 with { SecretAccessKey = "wrong" }, s3 with { Bucket = "no-such-bucket-here" }],
            AzureConnection azure => [azure with { AccountKey = Convert.ToBase64String(new byte[64]) }, azure with { Container = "no-such-container-here" }],
            SftpConnection sftp => [sftp with { User = "nobody-here" }, sftp with { Fingerprint = "SHA256:" + Convert.ToBase64String(new byte[32]).TrimEnd('=') }],
            var other => throw new NotSupportedException(other.GetType().Name),
        };
        foreach (var connection in wrong)
        {
            await Connect("shop", connection);
            var response = await _admin.PostAsync($"{Shop}/connections/real/test", null);
            var text = await response.Content.ReadAsStringAsync();
            Assert.False(response.IsSuccessStatusCode, text);
            Assert.True((int)response.StatusCode < 500 || response.StatusCode == HttpStatusCode.BadGateway, text);
            Assert.Contains("\"message\"", text);
        }
    }
}
