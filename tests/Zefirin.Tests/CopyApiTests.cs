using System.Net;
using System.Net.Http.Json;
using Zefirin.Contracts;
using Zefirin.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace Zefirin.Tests;

public sealed class CopyApiTests : ApiTestBase
{
    public CopyApiTests() => _copies = 2;

    private Task<ServerStats?> Stats() => _admin.GetFromJsonAsync("/v1/stats", ZefirinJson.Default.ServerStats);

    [Fact]
    public async Task Everything_survives_losing_the_first_drive()
    {
        var key = await KeyClient(KeyScope.Read);
        var secret = key.DefaultRequestHeaders.Authorization!.Parameter;
        await _admin.PutAsync("/v1/projects/shop/files/a", Text("hello"));
        for (var i = 0; i < 100 && File.ReadAllText(Path.Combine(_root, "d0", "drives.json")).Contains("\"Exclusive\":true"); i++) await Task.Delay(50);
        Assert.Equal((2, 0L), ((await Stats())!.Care.Copies, (await Stats())!.Care.MissingCopies));
        await StopAsync();

        Directory.Delete(Path.Combine(_root, "d0"), true);
        Start();
        Assert.Equal("hello", await Client(secret).GetStringAsync("/v1/projects/shop/files/a"));
        var lost = (await Stats())!.Drives.Single(d => d.Missing);
        Assert.False(lost.Healthy);
        Assert.Equal(1, (await Stats())!.Care.MissingCopies);
        await _admin.PostAsync("/v1/projects", JsonContent.Create(new CreateProject("later", null), ZefirinJson.Default.CreateProject));
        Assert.False(Directory.Exists(Path.Combine(_root, "d0")));
        await StopAsync();

        _abandoned = lost.Id.ToString();
        Start();
        for (var i = 0; i < 100 && (await Stats())!.Care.MissingCopies > 0; i++) await Task.Delay(50);
        Assert.Equal(0, (await Stats())!.Care.MissingCopies);
        Assert.DoesNotContain((await Stats())!.Drives, d => d.Missing);
        const string everything = "SELECT data FROM projects UNION ALL SELECT data FROM keys UNION ALL SELECT value FROM meta";
        Assert.Equal(Query("d1", everything), Query("d0", everything));
        Assert.Contains(Query("d0", "SELECT data FROM projects"), p => p.Contains("later"));
    }

    [Fact]
    public async Task Only_the_admin_can_start_a_check()
    {
        Assert.Equal(HttpStatusCode.Forbidden, await Status((await KeyClient(KeyScope.Admin)).PostAsync("/v1/check", null)));
        await _admin.PutAsync("/v1/projects/shop/files/a", Text("hello"));
        await _server.Services.GetRequiredService<StorageEngine>().RestoreCopiesAsync();
        Assert.Equal(HttpStatusCode.Accepted, await Status(_admin.PostAsync("/v1/check", null)));
        for (var i = 0; i < 100 && (await Stats())!.Care.Checking; i++) await Task.Delay(50);
        var care = (await Stats())!.Care;
        Assert.Equal((false, 1L, 0L, 0), (care.Checking, care.CheckedFiles, care.RepairedCopies, care.Damaged.Count));
    }
}
