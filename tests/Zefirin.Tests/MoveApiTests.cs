using System.Net;
using System.Net.Http.Json;
using Zefirin.Contracts;

namespace Zefirin.Tests;

public sealed class MoveApiTests : ApiTestBase
{
    private async Task<ServerStats> Stats() => (await _admin.GetFromJsonAsync("/v1/stats", ZefirinJson.Default.ServerStats))!;

    private static Task<HttpResponseMessage> Empty(HttpClient client, Guid drive, bool emptying = true) =>
        client.PatchAsync($"/v1/drives/{drive}", JsonContent.Create(new UpdateDrive(emptying), ZefirinJson.Default.UpdateDrive));

    [Fact]
    public async Task The_first_drive_can_be_taken_out_with_everything_on_it()
    {
        using var key = await KeyClient(KeyScope.Write);
        var secret = key.DefaultRequestHeaders.Authorization!.Parameter;
        for (var i = 0; i < 30; i++) await key.PutAsync($"/v1/projects/shop/files/{i}", Text($"file {i}"));

        var first = (await Stats()).Drives[0];
        Assert.True(first.Files > 0);
        Assert.Equal(HttpStatusCode.NoContent, await Status(Empty(_admin, first.Id)));
        for (var i = 0; i < 100 && !(await Stats()).Drives[0].Removable; i++) await Task.Delay(50);
        Assert.True((await Stats()).Drives[0].Removable);
        Assert.Equal(HttpStatusCode.Conflict, await Status(Empty(_admin, (await Stats()).Drives[1].Id)));

        await StopAsync();
        Directory.Delete(Path.Combine(_root, "d0"), true); // In its place comes a new one.
        Start();
        using var again = Client(secret);
        for (var i = 0; i < 30; i++) Assert.Equal($"file {i}", await again.GetStringAsync($"/v1/projects/shop/files/{i}"));
        var stats = await Stats();
        Assert.NotEqual(first.Id, stats.Drives[0].Id);
        Assert.Equal((false, false), (stats.Drives[0].Emptying, stats.Drives[0].Missing));

        Assert.Equal(HttpStatusCode.Accepted, await Status(_admin.PostAsync("/v1/balance", null)));
        for (var i = 0; i < 100 && (await Stats()).Care.Balancing; i++) await Task.Delay(50);
        Assert.InRange((await Stats()).Drives[0].Files, 5, 25);
    }

    [Fact]
    public async Task Only_the_admin_can_move_files()
    {
        using var key = await KeyClient(KeyScope.Admin);
        Assert.Equal(HttpStatusCode.Forbidden, await Status(Empty(key, (await Stats()).Drives[0].Id)));
        Assert.Equal(HttpStatusCode.Forbidden, await Status(key.PostAsync("/v1/balance", null)));
        Assert.Equal(HttpStatusCode.NotFound, await Status(Empty(_admin, Guid.NewGuid())));
        Assert.Equal(HttpStatusCode.Accepted, await Status(_admin.DeleteAsync("/v1/balance")));
    }
}
