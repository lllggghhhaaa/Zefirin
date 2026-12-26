using System.Net;
using System.Net.Http.Json;
using Zefirin.Contracts;
using Zefirin.Server;

namespace Zefirin.Tests;

public sealed class TrafficTests : ApiTestBase
{
    [Fact]
    public void Quantiles_are_as_exact_as_the_limits()
    {
        var times = new long[Traffic.Limits.Length];
        Assert.Null(Traffic.Quantile(times, 0.5));
        times[3] = 90; // From 1 to 2.5 ms.
        times[8] = 10; // From 50 to 100 ms.
        Assert.Equal(1.83, Traffic.Quantile(times, 0.5));
        Assert.Equal(75, Traffic.Quantile(times, 0.95));
        times[^1] = 1000;
        Assert.Equal(10_000, Traffic.Quantile(times, 0.95));
    }

    [Fact]
    public async Task Requests_are_counted_by_operation()
    {
        const string files = "/v1/projects/shop/files";
        for (var i = 0; i < 3; i++) (await _admin.PutAsync($"{files}/{i}", Text("x"))).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.OK, await Status(_admin.GetAsync($"{files}/0")));
        Assert.Equal(HttpStatusCode.NotFound, await Status(_admin.GetAsync($"{files}/none")));
        Assert.Equal(HttpStatusCode.NoContent, await Status(_admin.DeleteAsync($"{files}/0")));
        (await _admin.PostAsJsonAsync("/v1/projects/shop/batch", new BatchRequest([new(BatchAction.Info, "1")]), ZefirinJson.Default.BatchRequest)).EnsureSuccessStatusCode();
        var stats = (await _admin.GetFromJsonAsync("/v1/stats", ZefirinJson.Default.ServerStats))!;
        Assert.Equal([("Read", 2L, 1L, 0L), ("Write", 3, 0, 0), ("Delete", 1, 0, 0), ("Batch", 1, 0, 0)], stats.Operations!.Select(o => (o.Name, o.Requests, o.Refused, o.Errors)));
        Assert.All(stats.Operations!, o => Assert.True(o.Median > 0 && o.P95 >= o.Median));
        Assert.Equal((7L, 0L), (stats.Traffic.Sum(t => t.Requests), stats.Traffic.Sum(t => t.Errors)));
    }
}
