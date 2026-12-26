using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Zefirin.Contracts;
using Zefirin.Server;
using Zefirin.Storage;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Extensions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Zefirin.Tests;

public sealed class EventTests : ApiTestBase
{
    private const string Shop = "/v1/projects/shop";
    private readonly ConcurrentQueue<(string Method, string Url, IHeaderDictionary Headers, string Body)> _received = new();
    private readonly WebApplication _receiver;
    private readonly string _url;
    private volatile int _status = 200;
    private volatile int _tried;

    public EventTests()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        _receiver = builder.Build();
        _receiver.Run(async http =>
        {
            using var reader = new StreamReader(http.Request.Body);
            var body = await reader.ReadToEndAsync();
            _tried++;
            http.Response.StatusCode = _status;
            if (_status == 200) _received.Enqueue((http.Request.Method, http.Request.GetEncodedUrl(), new HeaderDictionary(http.Request.Headers.ToDictionary()), body));
        });
        _receiver.StartAsync().GetAwaiter().GetResult();
        _url = _receiver.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
    }

    public override async Task DisposeAsync()
    {
        await base.DisposeAsync();
        await _receiver.DisposeAsync();
    }

    private static Task<HttpResponseMessage> Hook(HttpClient client, WebhookSettings settings, string name = "app") =>
        client.PutAsync($"{Shop}/webhooks/{name}", JsonContent.Create(settings, ZefirinJson.Default.WebhookSettings));

    private static async Task<WebhookInfo> Read(Task<HttpResponseMessage> response) => (await (await response).EnsureSuccessStatusCode().Content.ReadFromJsonAsync(ZefirinJson.Default.WebhookInfo))!;

    private async Task<WebhookInfo> Hook() => (await _admin.GetFromJsonAsync($"{Shop}/webhooks", ZefirinJson.Default.IReadOnlyListWebhookInfo))!.Single();

    private Task<HttpResponseMessage> Cdn(CdnSettings settings) => _admin.PutAsync($"{Shop}/cdn", JsonContent.Create(settings, ZefirinJson.Default.CdnSettings));

    private Task<HttpResponseMessage> Patch(UpdateProject change) => _admin.PatchAsync(Shop, JsonContent.Create(change, ZefirinJson.Default.UpdateProject));

    private List<ServerEvent> Events() => [.. _received.SelectMany(r => JsonSerializer.Deserialize(r.Body, ZefirinJson.Default.EventBatch)!.Events)];

    private static async Task Until(Func<bool> done)
    {
        for (var i = 0; i < 500 && !done(); i++) await Task.Delay(20);
        Assert.True(done(), "It took too long.");
    }

    private Task Put(string path, string text) => _admin.PutAsync($"{Shop}/files/{path}", Text(text));

    [Fact]
    public async Task Webhooks_get_what_happens_signed_and_in_order()
    {
        var created = await Read(Hook(_admin, new WebhookSettings(_url + "/hook", [EventType.FileStored, EventType.FileDeleted], "img/")));
        Assert.StartsWith("cbw_", created.Secret);
        Assert.Null((await Read(Hook(_admin, created.Settings))).Secret); // Only the first time.
        await Put("other", "not this");
        for (var i = 0; i < 30; i++) await Put("img/a", $"{i}");
        await _admin.DeleteAsync($"{Shop}/files/img/a");
        await Until(() => Events().Count == 31);
        var events = Events();
        Assert.All(events, e => Assert.Equal(("shop", "img/a"), (e.Project, e.Path)));
        Assert.Equal(Enumerable.Range(0, 30).Select(i => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{i}")))), events.Take(30).Select(e => e.Sha256));
        Assert.Equal(EventType.FileDeleted, events[^1].Type);
        Assert.Equal(31, events.Select(e => e.Id).Distinct().Count());

        var (_, url, headers, body) = _received.First();
        Assert.EndsWith("/hook", url);
        var signature = headers["Zefirin-Signature"].ToString();
        var time = signature[2..signature.IndexOf(',')];
        Assert.Equal($"t={time},v1={Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(created.Secret!), Encoding.UTF8.GetBytes($"{time}.{body}")))}", signature);
        Assert.Equal(HttpStatusCode.NoContent, await Status(_admin.PostAsync($"{Shop}/webhooks/app/test", null)));
        Assert.Equal(EventType.Test, Events()[^1].Type);
    }

    [Fact]
    public async Task What_could_not_be_sent_is_sent_later_also_after_a_restart()
    {
        Inside<Outbox>()?.RetryDelay = TimeSpan.FromMilliseconds(5);
        _status = 500;
        await Read(Hook(_admin, new WebhookSettings(_url)));
        await Put("a", "1");
        await Until(() => Hook().Result.Status.Problem is not null);
        await Put("b", "1");
        Assert.Equal(2, (await Hook()).Status.Waiting);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, await Status(_admin.PostAsync($"{Shop}/webhooks/app/test", null)));
        Assert.Contains(_server.Services.GetRequiredService<Events>().Problems(), p => p.Value.Contains("webhook 'app'"));
        await StopAsync();
        _status = 200;
        Start();
        await Until(() => Events().Count == 2);
        Assert.Equal(["a", "b"], Events().Select(e => e.Path));
        await Until(() => Hook().Result.Status is { Waiting: 0, Problem: null });
        await Until(() => Query("d0", "SELECT id FROM deliveries").Count == 0);

        _status = 500;
        var tried = _tried;
        await Put("c", "1");
        await Until(() => _tried > tried); // Refused, so that no request is on its way any more.
        Assert.Equal(HttpStatusCode.NoContent, await Status(_admin.DeleteAsync($"{Shop}/webhooks/app")));
        _status = 200;
        await Put("d", "1");
        await Task.Delay(200);
        Assert.Equal(2, Events().Count);
    }

    [Theory]
    [InlineData(CdnType.Cloudflare)]
    [InlineData(CdnType.Bunny)]
    [InlineData(CdnType.Purge)]
    public async Task What_is_gone_leaves_the_cdn(CdnType type)
    {
        await Patch(new UpdateProject(PublicPaths: ["pub/"]));
        var set = await Cdn(new CdnSettings(type, "https://cdn.test/", type == CdnType.Cloudflare ? "zone1" : null, "secret-token", _url));
        Assert.DoesNotContain("secret-token", await set.EnsureSuccessStatusCode().Content.ReadAsStringAsync());
        await Put("pub/a b", "one");
        await Put("private", "one");
        var file = (await _admin.GetFromJsonAsync($"{Shop}/files?prefix=pub/", ZefirinJson.Default.FileList))!.Files.Single();
        Assert.StartsWith("https://cdn.test/f/shop/", file.PublicUrl);
        await Put("pub/a b", "one"); // The same again.
        await Put("private", "two");
        await Task.Delay(100);
        Assert.Empty(_received);

        await Put("pub/a b", "two");
        var path = file.PublicUrl!["https://cdn.test".Length..];
        await Until(() => _received.Count == (type == CdnType.Purge ? 2 : 1));
        var (method, url, headers, body) = _received.First();
        switch (type)
        {
            case CdnType.Cloudflare:
                Assert.Equal($"{{\"prefixes\":[\"cdn.test{path}\"]}}", body);
                Assert.EndsWith("/client/v4/zones/zone1/purge_cache", url);
                Assert.Equal("Bearer secret-token", headers.Authorization);
                break;
            case CdnType.Bunny:
                Assert.EndsWith($"/purge?async=true&url={Uri.EscapeDataString(file.PublicUrl + "*")}", url);
                Assert.Equal("secret-token", headers["AccessKey"]);
                break;
            default:
                Assert.Equal(("PURGE", $"http://cdn.test{path}"), (method, url));
                Assert.Contains(_received, r => r.Url.EndsWith("?download"));
                break;
        }

        // Another type is another answer at the same address.
        _received.Clear();
        (await _admin.PutAsync($"{Shop}/files/pub/a%20b", new StringContent("two", System.Text.Encoding.UTF8, "text/css"))).EnsureSuccessStatusCode();
        await Until(() => _received.Count == (type == CdnType.Purge ? 2 : 1));

        // Private again: everything goes.
        _received.Clear();
        await Patch(new UpdateProject(PublicPaths: []));
        await Until(() => !_received.IsEmpty);
        Assert.Contains("/f/shop/", Uri.UnescapeDataString(_received.First().Url + _received.First().Body));

        // The token stays, but only for the same place.
        Assert.Equal(HttpStatusCode.OK, await Status(Cdn(new CdnSettings(type, "https://other.test", "zone1", null, _url))));
        if (type != CdnType.Purge) Assert.Equal(HttpStatusCode.BadRequest, await Status(Cdn(new CdnSettings(type, "https://other.test", "zone1", null, "http://127.0.0.1:1"))));
    }

    [Fact]
    public async Task Downloads_stop_at_the_monthly_limit_which_survives_a_restart()
    {
        var reader = await KeyClient(KeyScope.Write);
        await Put("a", new string('x', 1000));
        await Patch(new UpdateProject(Limits: new ProjectLimits(MaxMonthlyBytes: 2500), PublicPaths: [""]));
        for (var i = 0; i < 3; i++) Assert.Equal(1000, (await reader.GetByteArrayAsync($"{Shop}/files/a")).Length);
        var refused = await reader.GetAsync($"{Shop}/files/a");
        Assert.Equal(HttpStatusCode.TooManyRequests, refused.StatusCode);
        Assert.Contains("traffic_exceeded", await refused.Content.ReadAsStringAsync());
        Assert.InRange(refused.Headers.RetryAfter!.Delta!.Value.TotalDays, 0, 31);
        await StopAsync();
        Start();
        reader = await KeyClient(KeyScope.Write);
        Assert.Equal(HttpStatusCode.TooManyRequests, await Status(reader.GetAsync($"{Shop}/files/a")));
        Assert.Equal(HttpStatusCode.TooManyRequests, await Status(Client().GetAsync("/f/shop/latest/a")));
        Assert.Equal(HttpStatusCode.OK, await Status(reader.GetAsync($"{Shop}/files"))); // Only downloads.
        Assert.Equal(HttpStatusCode.Created, await Status(reader.PutAsync($"{Shop}/files/b", Text("x"))));
        Assert.Equal(HttpStatusCode.OK, await Status(_admin.GetAsync($"{Shop}/files/a")));
        var usage = (await reader.GetFromJsonAsync($"{Shop}/usage", ZefirinJson.Default.UsageInfo))!;
        Assert.Equal((4000L, 1001L), (usage.BytesSent, usage.BytesReceived));
        await Patch(new UpdateProject(Limits: new ProjectLimits()));
        Assert.Equal(HttpStatusCode.OK, await Status(reader.GetAsync($"{Shop}/files/a")));
    }

    [Fact]
    public async Task Problems_are_told_once_and_again_when_they_are_over()
    {
        var options = _server.Services.GetRequiredService<ServerOptions>();
        (options.Alerts.Url, options.Alerts.Secret, options.MetricsKey) = (_url + "/alerts", "s", "metrics-key");
        var events = _server.Services.GetRequiredService<Events>();
        events.Look(); // Perhaps the disk of this computer is nearly full.
        await Task.Delay(100);
        _received.Clear();
        var outbox = _server.Services.GetRequiredService<Outbox>();
        outbox.RetryDelay = TimeSpan.FromMilliseconds(5);
        await Read(Hook(_admin, new WebhookSettings("http://127.0.0.1:1/")));
        await Put("a", "1");
        await Until(() => Hook().Result.Status.Problem is not null);
        var stats = (await _admin.GetFromJsonAsync("/v1/stats", ZefirinJson.Default.ServerStats))!;
        Assert.Contains("webhook 'app'", Assert.Single(stats.Problems!, p => p is { Kind: "webhook", Project: "shop" }).Text);
        Assert.True(stats.Load is { CpuSeconds: > 0, MemoryBytes: > 0, Running: 0 });
        events.Look();
        events.Look();
        await Until(() => !_received.IsEmpty);
        Assert.Contains("webhook 'app'", Assert.Single(Events()).Problem);
        await _admin.DeleteAsync($"{Shop}/webhooks/app");
        events.Look();
        await Until(() => _received.Count == 2);
        Assert.Equal([EventType.ProblemFound, EventType.ProblemSolved], Events().Select(e => e.Type));

        Assert.Equal(HttpStatusCode.Unauthorized, await Status(Client().GetAsync("/metrics")));
        Assert.Equal(HttpStatusCode.Forbidden, await Status((await KeyClient(KeyScope.Admin)).GetAsync("/metrics")));
        Assert.Equal(HttpStatusCode.Unauthorized, await Status(Client("metrics-key").GetAsync("/v1/stats")));
        var text = await Client("metrics-key").GetStringAsync("/metrics");
        Assert.Contains("zefirin_project_files{project=\"shop\"} 1\n", text);
        Assert.Contains("zefirin_file_request_seconds_bucket{operation=\"write\",le=\"+Inf\"} 1\n", text);
        Assert.Contains("zefirin_file_requests_total{operation=\"write\",status=\"2xx\"} 1\n", text);
        Assert.Contains("zefirin_file_requests_running 0\n", text);
        Assert.Contains("zefirin_images_processed_total 0\n", text);
        var series = text.Split('\n').Where(l => l.StartsWith("zefirin")).Select(l => l[..l.LastIndexOf(' ')]).ToList();
        Assert.Equal(series.Count, series.Distinct().Count());
        Assert.All(text.Split('\n', StringSplitOptions.RemoveEmptyEntries), line => Assert.Matches("^(# (HELP|TYPE) zefirin_.+|zefirin_[a-z_]+(\\{.+\\})? [0-9.E+-]+)$", line));
    }

    [Fact]
    public async Task Only_the_servers_admin_sets_addresses()
    {
        var owner = await KeyClient(KeyScope.Admin);
        Assert.Equal(HttpStatusCode.Forbidden, await Status(Hook(owner, new WebhookSettings(_url))));
        Assert.Equal(HttpStatusCode.Forbidden, await Status(owner.PutAsync($"{Shop}/cdn", JsonContent.Create(new CdnSettings(CdnType.Purge, _url), ZefirinJson.Default.CdnSettings))));
        foreach (var bad in new[] { new WebhookSettings("ftp://x"), new WebhookSettings("x"), new WebhookSettings(_url, []), new WebhookSettings(_url, [EventType.Test]), new WebhookSettings(_url, Prefix: "/x") })
            Assert.Equal(HttpStatusCode.BadRequest, await Status(Hook(_admin, bad)));
        foreach (var bad in new[] { new CdnSettings(CdnType.Bunny, _url), new CdnSettings(CdnType.Cloudflare, _url, "a/b", "t"), new CdnSettings(CdnType.Purge, _url + "/path") })
            Assert.Equal(HttpStatusCode.BadRequest, await Status(Cdn(bad)));
        await Read(Hook(_admin, new WebhookSettings(_url)));
        Assert.DoesNotContain("cbw_", await owner.GetStringAsync($"{Shop}/webhooks"));
        Assert.Equal(HttpStatusCode.NotFound, await Status(owner.GetAsync($"{Shop}/cdn")));
    }

    [Fact]
    public async Task Each_event_is_tried_for_its_own_time()
    {
        var outbox = _server.Services.GetRequiredService<Outbox>();
        (outbox.RetryDelay, outbox.GiveUpAfter) = (TimeSpan.FromMilliseconds(5), TimeSpan.FromSeconds(3));
        _status = 500;
        await Read(Hook(_admin, new WebhookSettings(_url)));
        var id = _server.Services.GetRequiredService<Catalog>().Projects.Single().Id;
        await Put("old", "1");
        await Until(() =>
        {
            outbox.Hurry(id, "app");
            return outbox.Status(id, "app").Lost == 1;
        });

        // It has been failing for long enough to give up, but not for this one.
        var tried = _tried;
        await Put("new", "1");
        await Until(() =>
        {
            outbox.Hurry(id, "app");
            return _tried >= tried + 3;
        });
        Assert.Equal((1, 1L), (outbox.Status(id, "app").Waiting, outbox.Status(id, "app").Lost));
        _status = 200;
        outbox.Hurry(id, "app");
        await Until(() => Events().Count == 1);
        Assert.Equal("new", Events().Single().Path);
    }

    [Fact]
    public async Task Every_file_that_is_made_private_leaves_the_cdn()
    {
        const int files = 10_050; // More than can wait otherwise.
        var storage = _server.Services.GetRequiredService<StorageEngine>();
        var outbox = _server.Services.GetRequiredService<Outbox>();
        var id = _server.Services.GetRequiredService<Catalog>().Projects.Single().Id;
        await Parallel.ForAsync(0, files, new ParallelOptions { MaxDegreeOfParallelism = 64 }, async (i, _) => await storage.PutAsync(id, $"f{i}", "text/plain", new MemoryStream(BitConverter.GetBytes(i))));
        await Patch(new UpdateProject(PublicPaths: [""]));
        _status = 500;
        (await Cdn(new CdnSettings(CdnType.Purge, _url))).EnsureSuccessStatusCode();
        await Patch(new UpdateProject(PublicPaths: []));
        Assert.Equal((files, 0L), (outbox.Status(id, Outbox.Cdn).Waiting, outbox.Status(id, Outbox.Cdn).Lost));

        // They don't take the place of others, also after a restart.
        await StopAsync();
        Start();
        outbox = _server.Services.GetRequiredService<Outbox>();
        Assert.Equal(files, outbox.Status(id, Outbox.Cdn).Waiting);
        outbox.Add(new Delivery(id, Outbox.Cdn, Purge: "/f/shop/1/a"));
        Assert.Equal((files + 1, 0L), (outbox.Status(id, Outbox.Cdn).Waiting, outbox.Status(id, Outbox.Cdn).Lost));
        for (var i = 0; i < 10_000; i++) outbox.Add(new Delivery(id, Outbox.Cdn, Purge: "/f/shop/1/b"));
        Assert.Equal((files + 10_000, 1L), (outbox.Status(id, Outbox.Cdn).Waiting, outbox.Status(id, Outbox.Cdn).Lost));
    }
}
