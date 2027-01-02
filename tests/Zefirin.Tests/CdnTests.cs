using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Zefirin.Contracts;
using Zefirin.Server;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Zefirin.Tests;

/// <summary>With a small CDN in front of the server, which can do everything wrong that real ones do.</summary>
public sealed class CdnTests : ApiTestBase
{
    private const string Shop = "/v1/projects/shop";
    private readonly WebApplication _cdn;
    private readonly string _url;
    private readonly ConcurrentDictionary<string, (byte[] Body, string Type)> _cache = new();
    private readonly ConcurrentQueue<string[]> _purges = new();
    private volatile bool _down, _caches = true, _knowsQuery = true, _knowsAccept = true, _purging = true;
    private volatile int _refuse; // So many purges get 429.
    private volatile TaskCompletionSource? _hold;
    private volatile int _tried;

    public CdnTests()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        _cdn = builder.Build();
        _cdn.Run(http => http.Request.Method == "GET" ? ServeAsync(http) : PurgeAsync(http));
        _cdn.StartAsync().GetAwaiter().GetResult();
        _url = _cdn.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
    }

    public override async Task DisposeAsync()
    {
        _hold?.TrySetResult();
        await base.DisposeAsync();
        await _cdn.DisposeAsync();
    }

    private async Task ServeAsync(HttpContext http)
    {
        if (_down)
        {
            http.Response.StatusCode = 522;
            return;
        }

        var accept = http.Request.Headers.Accept.ToString();
        var key = $"{http.Request.Path}{(_knowsQuery ? http.Request.QueryString : "")} {(_knowsAccept ? accept : "")}";
        if (!_cache.TryGetValue(key, out var answer))
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, http.Request.Path + http.Request.QueryString);
            request.Headers.TryAddWithoutValidation("Accept", accept);
            using var client = Client();
            using var response = await client.SendAsync(request);
            answer = (await response.Content.ReadAsByteArrayAsync(), response.Content.Headers.ContentType?.ToString() ?? "");
            if (_caches && response.Headers.CacheControl?.Public == true) _cache[key] = answer;
        }

        http.Response.ContentType = answer.Type;
        await http.Response.Body.WriteAsync(answer.Body);
    }

    private async Task PurgeAsync(HttpContext http)
    {
        _tried++;
        var prefixes = JsonDocument.Parse(await new StreamReader(http.Request.Body).ReadToEndAsync()).RootElement.GetProperty("prefixes").EnumerateArray().Select(p => p.GetString()!).ToArray();
        if (_hold is { } hold) await hold.Task;
        if (_refuse > 0)
        {
            _refuse--;
            http.Response.StatusCode = 429;
            http.Response.Headers.RetryAfter = "1";
            return;
        }

        if (http.Request.Headers.Authorization != "Bearer good")
        {
            http.Response.StatusCode = 403;
            return;
        }

        _purges.Enqueue(prefixes);
        if (!_purging) return;
        foreach (var path in prefixes.Select(p => p[p.IndexOf('/')..]))
            foreach (var key in _cache.Keys.Where(k => k.StartsWith(path, StringComparison.Ordinal))) _cache.TryRemove(key, out _);
    }

    private async Task SetUpAsync(string token = "good", CdnType type = CdnType.Cloudflare)
    {
        (await _admin.PatchAsync(Shop, JsonContent.Create(new UpdateProject(PublicPaths: [""]), ZefirinJson.Default.UpdateProject))).EnsureSuccessStatusCode();
        (await _admin.PutAsync($"{Shop}/cdn", JsonContent.Create(new CdnSettings(type, _url, "zone1", token, _url), ZefirinJson.Default.CdnSettings))).EnsureSuccessStatusCode();
    }

    private async Task<string> TestAsync()
    {
        var tester = _server.Services.GetRequiredService<CdnTester>();
        (tester.PurgeTime, tester.Pause) = (TimeSpan.FromMilliseconds(300), TimeSpan.FromMilliseconds(5));
        var response = (await _admin.PostAsync($"{Shop}/cdn/test", null)).EnsureSuccessStatusCode();
        var test = (await response.Content.ReadFromJsonAsync(ZefirinJson.Default.CdnTest))!;
        Assert.Equal(Enum.GetValues<CdnCheckType>(), test.Checks.Select(c => c.Type));
        Assert.All(test.Checks, c => Assert.NotEmpty(c.Text));
        return string.Join(' ', test.Checks.Select(c => c.State));
    }

    private Task<HttpResponseMessage> PresetAsync() => _admin.PutAsync($"{Shop}/presets/small", JsonContent.Create(new ImagePreset(100, 100), ZefirinJson.Default.ImagePreset));

    private static async Task Until(Func<bool> done)
    {
        for (var i = 0; i < 500 && !done(); i++) await Task.Delay(20);
        Assert.True(done(), "It took too long.");
    }

    [Fact]
    public async Task The_test_tells_what_a_cdn_does_wrong()
    {
        Assert.Equal(HttpStatusCode.NotFound, await Status(_admin.PostAsync($"{Shop}/cdn/test", null)));
        await SetUpAsync();
        Assert.Equal("Good Good Good Skipped Good", await TestAsync()); // No images in different formats.
        (await PresetAsync()).EnsureSuccessStatusCode();
        Assert.Equal("Good Good Good Good Good", await TestAsync());

        _knowsAccept = false;
        Assert.Equal("Good Good Good Bad Good", await TestAsync());
        _knowsAccept = true;

        _knowsQuery = false;
        Assert.Equal("Good Good Bad Good Good", await TestAsync());
        _knowsQuery = true;

        _purging = false;
        Assert.Equal("Good Good Good Good Bad", await TestAsync());
        _purging = true;

        _caches = false;
        Assert.Equal("Good Bad Good Good Skipped", await TestAsync());
        _caches = true;

        await SetUpAsync("wrong");
        Assert.Equal("Good Good Good Good Bad", await TestAsync());

        _down = true;
        Assert.Equal("Bad Skipped Skipped Skipped Skipped", await TestAsync());
    }

    [Fact]
    public async Task The_answers_of_the_test_are_there_only_while_it_runs()
    {
        await SetUpAsync();
        await TestAsync();
        var purged = _purges.Single()[0];
        var response = await Client().GetAsync(purged[purged.IndexOf('/')..]);
        Assert.Equal((HttpStatusCode.NotFound, "no-store"), (response.StatusCode, response.Headers.CacheControl!.ToString()));
        Assert.Equal(HttpStatusCode.Forbidden, await Status((await KeyClient(KeyScope.Write)).PostAsync($"{Shop}/cdn/test", null)));
    }

    [Fact]
    public async Task Too_many_purges_become_one_of_everything()
    {
        var outbox = _server.Services.GetRequiredService<Outbox>();
        var id = _server.Services.GetRequiredService<Catalog>().Projects.Single().Id;
        await SetUpAsync();
        _hold = new TaskCompletionSource();
        outbox.Add(new Delivery(id, Outbox.Cdn, Purge: "/f/shop/1/first"));
        await Until(() => _tried == 1);
        // One is on its way, and still in the queue. What takes the place of all must not be taken for it.
        for (var i = 0; i < 10_000; i++) outbox.Add(new Delivery(id, Outbox.Cdn, Purge: $"/f/shop/1/{i}"));
        var status = outbox.Status(id, Outbox.Cdn);
        Assert.Equal((3, 0L), (status.Waiting, status.Lost));
        outbox.Add(new Delivery(id, Outbox.Cdn, Purge: "/f/shop/1/later"));
        var hold = _hold;
        _hold = null;
        hold.SetResult();
        await Until(() => outbox.Status(id, Outbox.Cdn).Waiting == 0);
        var host = new Uri(_url).Authority;
        Assert.Equal([[$"{host}/f/shop/1/first"], [$"{host}/f/shop/", $"{host}/i/shop/", $"{host}/v/shop/", $"{host}/f/shop/1/later"]], _purges);
    }

    [Fact]
    public async Task Files_that_are_deleted_together_leave_the_cdn_as_fast_as_it_allows()
    {
        var outbox = _server.Services.GetRequiredService<Outbox>();
        var id = _server.Services.GetRequiredService<Catalog>().Projects.Single().Id;
        outbox.RetryDelay = TimeSpan.FromMilliseconds(5);
        await SetUpAsync();
        _refuse = 2;
        var hold = _hold = new TaskCompletionSource();
        outbox.Add(new Delivery(id, Outbox.Cdn, Purge: "/f/shop/1/first"));
        await Until(() => _tried == 1);
        for (var i = 0; i < 250; i++) outbox.Add(new Delivery(id, Outbox.Cdn, Purge: $"/f/shop/1/{i}"));
        var deep = "/f/shop/1/" + string.Join('/', Enumerable.Repeat("a", 40));
        outbox.Add(new Delivery(id, Outbox.Cdn, Purge: deep));
        _hold = null;
        hold.SetResult();
        await Until(() => _tried == 2);
        await Task.Delay(100);
        Assert.Equal((2, 252, null), (_tried, outbox.Status(id, Outbox.Cdn).Waiting, outbox.Status(id, Outbox.Cdn).Problem)); // It waits as long as it was told to, and nobody is alerted.
        await Until(() => outbox.Status(id, Outbox.Cdn).Waiting == 0);
        Assert.Equal([100, 100, 52], _purges.Select(p => p.Length));
        Assert.Equal(31, _purges.Last()[^1].Count(c => c == '/'));
        Assert.Contains(_purges.Last()[^1][_purges.Last()[^1].IndexOf('/')..], deep);
    }
}
