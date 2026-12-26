using System.Collections.Concurrent;
using System.Globalization;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;
using Zefirin.Contracts;
using Zefirin.Server;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Zefirin.Tests;

/// <summary>Against a stand-in for Azure that checks each signature on its own, after the description of the REST API.</summary>
public sealed class AzureTests : ApiTestBase
{
    private const string Shop = "/v1/projects/shop", Account = "testaccount", Container = "files";
    private static readonly string Key = Convert.ToBase64String(SHA256.HashData("key"u8));

    private sealed record Blob(byte[] Data, string Type, string? Hash, DateTimeOffset Modified);

    private readonly ConcurrentDictionary<string, Blob> _blobs = new();
    private readonly ConcurrentDictionary<string, byte[]> _blocks = new();
    private readonly ConcurrentQueue<string> _problems = new();
    private readonly WebApplication _azure;
    private readonly string _url;
    private int _pages;

    public AzureTests()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0").ConfigureKestrel(k => k.Limits.MaxRequestBodySize = null);
        _azure = builder.Build();
        _azure.Run(HandleAsync);
        _azure.StartAsync().GetAwaiter().GetResult();
        _url = _azure.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
    }

    public override async Task DisposeAsync()
    {
        await base.DisposeAsync();
        await _azure.DisposeAsync();
    }

    private async Task HandleAsync(HttpContext http)
    {
        var body = new MemoryStream();
        await http.Request.Body.CopyToAsync(body);
        var (request, data) = (http.Request, body.ToArray());
        var raw = http.Features.Get<IHttpRequestFeature>()!.RawTarget.Split('?')[0];
        string H(string name) => request.Headers[name].ToString();

        // VERB, Content-Encoding, Content-Language, Content-Length, Content-MD5, Content-Type, Date, If-*, Range
        var lines = new List<string>
        {
            request.Method, "", "", data.Length == 0 ? "" : data.Length.ToString(CultureInfo.InvariantCulture), H("Content-MD5"), H("Content-Type"), "", "", H("If-Match"), "", "", H("Range"),
        };
        lines.AddRange(request.Headers.Where(h => h.Key.StartsWith("x-ms-", StringComparison.OrdinalIgnoreCase)).OrderBy(h => h.Key.ToLowerInvariant(), StringComparer.Ordinal).Select(h => $"{h.Key.ToLowerInvariant()}:{h.Value}"));
        lines.Add($"/{Account}{raw}");
        lines.AddRange(request.Query.OrderBy(q => q.Key, StringComparer.Ordinal).Select(q => $"{q.Key}:{q.Value}"));
        var signature = Convert.ToBase64String(HMACSHA256.HashData(Convert.FromBase64String(Key), Encoding.UTF8.GetBytes(string.Join('\n', lines))));
        if (H("Authorization") != $"SharedKey {Account}:{signature}" || (data.Length > 0 && H("Content-MD5") != Convert.ToBase64String(MD5.HashData(data))))
        {
            _problems.Enqueue($"{request.Method} {raw}");
            http.Response.StatusCode = 403;
            await http.Response.WriteAsync("<Error><Code>AuthenticationFailed</Code><Message>No</Message></Error>");
            return;
        }

        var name = Uri.UnescapeDataString(raw[(Container.Length + 1)..].TrimStart('/'));
        switch (request.Method, request.Query["comp"].ToString())
        {
            case ("GET", "list"):
                Interlocked.Increment(ref _pages);
                var start = request.Query["marker"] is [{ } marker] ? Encoding.UTF8.GetString(Convert.FromHexString(marker)) : "";
                var found = _blobs.Where(b => b.Key.StartsWith(request.Query["prefix"].ToString(), StringComparison.Ordinal) && string.CompareOrdinal(b.Key, start) >= 0).OrderBy(b => b.Key, StringComparer.Ordinal).ToList();
                await http.Response.WriteAsync(new XElement("EnumerationResults", new XElement("Blobs", found.Take(100).Select(b => new XElement("Blob", new XElement("Name", b.Key),
                    new XElement("Properties", new XElement("Last-Modified", b.Value.Modified.ToString("R", CultureInfo.InvariantCulture)), new XElement("Content-Length", b.Value.Data.Length))))),
                    new XElement("NextMarker", found.Count > 100 ? Convert.ToHexString(Encoding.UTF8.GetBytes(found[100].Key)) : "")).ToString());
                break;
            case ("PUT", "block"):
                _blocks[request.Query["blockid"].ToString()] = data;
                http.Response.StatusCode = 201;
                break;
            case ("PUT", "blocklist"):
                Store([.. XElement.Parse(Encoding.UTF8.GetString(data)).Elements("Latest").SelectMany(e => _blocks[e.Value])]);
                break;
            case ("PUT", "") when H("x-ms-blob-type") == "BlockBlob":
                Store(data);
                break;
            case ("GET" or "HEAD", "") when _blobs.TryGetValue(name, out var blob):
                http.Response.ContentType = blob.Type;
                http.Response.ContentLength = blob.Data.Length;
                http.Response.Headers.ETag = "\"1\"";
                if (blob.Hash is not null) http.Response.Headers["x-ms-meta-zefirinsha256"] = blob.Hash;
                if (request.Method == "GET") await http.Response.Body.WriteAsync(blob.Data);
                break;
            default:
                http.Response.StatusCode = 404;
                http.Response.Headers["x-ms-error-code"] = "BlobNotFound";
                if (request.Method != "HEAD") await http.Response.WriteAsync("<Error><Code>BlobNotFound</Code><Message>No</Message></Error>");
                break;
        }

        void Store(byte[] content)
        {
            _blobs[name] = new Blob(content, H("x-ms-blob-content-type"), H("x-ms-meta-zefirinsha256"), DateTimeOffset.UtcNow);
            http.Response.StatusCode = 201;
        }
    }

    private async Task<TransferInfo> Run(TransferKind kind, string from, string to)
    {
        var response = await _admin.PostAsync($"{Shop}/transfers", JsonContent.Create(new CreateTransfer(kind, "azure", from, to), ZefirinJson.Default.CreateTransfer));
        var transfer = (await response.EnsureSuccessStatusCode().Content.ReadFromJsonAsync(ZefirinJson.Default.TransferInfo))!;
        for (var i = 0; i < 1000 && transfer.Finished is null; i++)
        {
            await Task.Delay(20);
            transfer = (await _admin.GetFromJsonAsync($"{Shop}/transfers/{transfer.Id}", ZefirinJson.Default.TransferInfo))!;
        }

        return transfer;
    }

    [Fact]
    public async Task Files_come_back_the_same_from_azure()
    {
        var set = await _admin.PutAsync($"{Shop}/connections/azure", JsonContent.Create(new AzureConnection(Account, Container, Key, _url), ZefirinJson.Default.Connection));
        Assert.DoesNotContain(Key, await set.EnsureSuccessStatusCode().Content.ReadAsStringAsync());
        Assert.Equal(System.Net.HttpStatusCode.NoContent, await Status(_admin.PostAsync($"{Shop}/connections/azure/test", null)));
        var large = new byte[40_000_000];
        new Random(1).NextBytes(large);
        var files = Enumerable.Range(0, 450).ToDictionary(i => $"docs/{i:000}", i => Encoding.UTF8.GetBytes($"{i}"));
        (files["docs/ü b+c&d=e (1)!.txt"], files["docs/empty"], files["docs/large"]) = ("x"u8.ToArray(), [], large);
        await Parallel.ForEachAsync(files, async (f, _) =>
            (await _admin.PutAsync($"{Shop}/files/{Uri.EscapeDataString(f.Key).Replace("%2F", "/")}", new ByteArrayContent(f.Value) { Headers = { { "Content-Type", "text/csv" } } })).EnsureSuccessStatusCode());

        var export = await Run(TransferKind.Export, "docs/", "backup/");
        Assert.Empty(_problems);
        Assert.Equal((TransferState.Completed, 453L, 0L), (export.State, export.Copied, export.Failed));
        Assert.True(large.AsSpan().SequenceEqual(_blobs["backup/large"].Data));
        Assert.Equal("text/csv", _blobs["backup/001"].Type);
        Assert.Equal((0L, 453L), ((await Run(TransferKind.Export, "docs/", "backup/")) is var again ? again.Copied : -1, again.Skipped));

        _pages = 0;
        var import = await Run(TransferKind.Import, "backup/", "restored/");
        Assert.Equal((TransferState.Completed, 453L, 0L), (import.State, import.Copied, import.Failed));
        Assert.Equal(5, _pages); // From page to page, not from the start each time.
        foreach (var file in (await _admin.GetFromJsonAsync($"{Shop}/files?prefix=restored/", ZefirinJson.Default.FileList))!.Files)
            Assert.Equal((Convert.ToHexStringLower(SHA256.HashData(files["docs/" + file.Path["restored/".Length..]])), "text/csv"), (file.Sha256, file.ContentType));

        _blobs["site/a"] = new Blob("from azure"u8.ToArray(), "text/plain", null, DateTimeOffset.UtcNow);
        await _admin.PutAsync($"{Shop}/origin", JsonContent.Create(new OriginSettings("azure", "new/", "site/"), ZefirinJson.Default.OriginSettings));
        Assert.Equal("from azure", await _admin.GetStringAsync($"{Shop}/files/new/a"));
        Assert.Equal(System.Net.HttpStatusCode.NotFound, await Status(_admin.GetAsync($"{Shop}/files/new/b")));
    }
}
