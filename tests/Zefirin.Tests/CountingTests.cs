using System.Net.Http.Json;
using Zefirin.Contracts;
using Zefirin.Server;
using Microsoft.Extensions.DependencyInjection;

namespace Zefirin.Tests;

/// <summary>What counts as downloaded.</summary>
public sealed class CountingTests : ApiTestBase
{
    private const string File = "/v1/projects/shop/files/large";

    private async Task<UsageInfo> UsageAfter(int requests)
    {
        var usage = _server.Services.GetRequiredService<Usage>();
        var id = _server.Services.GetRequiredService<Catalog>().Find("shop")!.Id;
        for (var i = 0; i < 200 && usage.Of(id).Requests < requests; i++) await Task.Delay(20);
        Assert.Equal(requests, usage.Of(id).Requests);
        return usage.Of(id);
    }

    [Fact]
    public async Task Only_what_was_sent_counts()
    {
        const int length = 40_000_000;
        var data = new byte[length];
        new Random(1).NextBytes(data);
        (await _admin.PutAsync(File, new ByteArrayContent(data))).EnsureSuccessStatusCode();
        await UsageAfter(1);

        using (var response = await _admin.GetAsync(File, HttpCompletionOption.ResponseHeadersRead))
            await (await response.Content.ReadAsStreamAsync()).ReadExactlyAsync(new byte[100_000]);
        var left = (await UsageAfter(2)).BytesSent;
        Assert.InRange(left, 100_000, 5_000_000);

        await _admin.GetByteArrayAsync(File);
        Assert.Equal(left + length, (await UsageAfter(3)).BytesSent);

        using var range = new HttpRequestMessage(HttpMethod.Get, File) { Headers = { Range = new(10, 2_000_009) } };
        Assert.Equal(2_000_000, (await (await _admin.SendAsync(range)).Content.ReadAsByteArrayAsync()).Length);
        Assert.Equal(left + length + 2_000_000, (await UsageAfter(4)).BytesSent);

        await _admin.SendAsync(new HttpRequestMessage(HttpMethod.Head, File));
        Assert.Equal(left + length + 2_000_000, (await UsageAfter(5)).BytesSent);
    }
}
