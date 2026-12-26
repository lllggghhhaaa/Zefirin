using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using Zefirin.Contracts;
using Zefirin.Server;

namespace Zefirin.Tests;

public sealed class LimitTests : ApiTestBase
{
    private const string Shop = "/v1/projects/shop";

    private static Task<HttpResponseMessage> Limit(HttpClient client, ProjectLimits limits) =>
        client.PatchAsync(Shop, JsonContent.Create(new UpdateProject(Limits: limits), ZefirinJson.Default.UpdateProject));

    [Fact]
    public async Task Only_the_server_admin_changes_limits()
    {
        Assert.Equal(HttpStatusCode.Forbidden, await Status(Limit(await KeyClient(KeyScope.Admin), new ProjectLimits())));
        Assert.Equal(HttpStatusCode.BadRequest, await Status(Limit(_admin, new ProjectLimits(MaxBytes: -1))));
        Assert.Equal(HttpStatusCode.BadRequest, await Status(Limit(_admin, new ProjectLimits(RequestsPerMinute: 0))));
        (await Limit(_admin, new ProjectLimits(100, 5, 60))).EnsureSuccessStatusCode();
        await _admin.PatchAsync(Shop, JsonContent.Create(new UpdateProject("New name"), ZefirinJson.Default.UpdateProject));
        await StopAsync();
        Start();
        var project = await _admin.GetFromJsonAsync(Shop, ZefirinJson.Default.ProjectInfo);
        Assert.Equal(("New name", new ProjectLimits(100, 5, 60)), (project!.Name, project.Limits));
    }

    [Fact]
    public async Task The_admin_sees_limits_that_are_nearly_reached_and_secrets_that_are_not_encrypted()
    {
        async Task<string> Problems() => string.Join("|", (await _admin.GetFromJsonAsync("/v1/stats", ZefirinJson.Default.ServerStats))!.Problems!
            .Where(p => p.Kind is "limit" or "secrets").Select(p => p.Kind == "limit" ? p.Text : p.Kind));

        (await Limit(_admin, new ProjectLimits(MaxBytes: 100, MaxFiles: 2))).EnsureSuccessStatusCode();
        await _admin.PutAsync($"{Shop}/files/a", Text(new string('x', 89)));
        Assert.Equal("", await Problems());
        await _admin.PutAsync($"{Shop}/files/a", Text(new string('x', 95)));
        await _admin.PutAsync($"{Shop}/files/b", Text(""));
        Assert.Equal("Project 'shop' has used 95% of its storage limit.|Project 'shop' has reached its file limit.", await Problems());

        await Limit(_admin, new ProjectLimits());
        (await _admin.PutAsync($"{Shop}/webhooks/w", JsonContent.Create(new WebhookSettings("http://127.0.0.1:1/"), ZefirinJson.Default.WebhookSettings))).EnsureSuccessStatusCode();
        Assert.Equal("secrets", await Problems());
        await StopAsync();
        _settings["Zefirin:SecretsKey"] = new string('k', 32);
        Start();
        Assert.Equal("", await Problems());
    }

    [Fact]
    public async Task A_full_project_refuses_every_kind_of_upload_but_still_reads_and_deletes()
    {
        (await Limit(_admin, new ProjectLimits(MaxBytes: 10))).EnsureSuccessStatusCode();
        var client = await KeyClient(KeyScope.Write);
        Assert.Equal(HttpStatusCode.Created, await Status(client.PutAsync($"{Shop}/files/a", Text("0123456789"))));

        var refused = await client.PutAsync($"{Shop}/files/b", Text("1"));
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, refused.StatusCode);
        Assert.Equal("quota_exceeded", (await refused.Content.ReadFromJsonAsync(ZefirinJson.Default.ApiError))!.Error);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, await Status(client.PostAsync(
            $"{Shop}/uploads", JsonContent.Create(new CreateUpload("c", Length: 5), ZefirinJson.Default.CreateUpload))));

        var signed = await (await _admin.PostAsync($"{Shop}/sign", JsonContent.Create(new SignRequest("PUT", "d", 60), ZefirinJson.Default.SignRequest)))
            .Content.ReadFromJsonAsync(ZefirinJson.Default.SignedUrl);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, await Status(Client().PutAsync(signed!.Url, Text("1"))));

        Assert.Equal("0123456789", await client.GetStringAsync($"{Shop}/files/a"));
        Assert.Equal(HttpStatusCode.NoContent, await Status(client.DeleteAsync($"{Shop}/files/a")));
        Assert.Equal(HttpStatusCode.Created, await Status(client.PutAsync($"{Shop}/files/b", Text("1"))));
    }

    [Fact]
    public async Task Too_many_requests_are_refused_for_keys_and_visitors_but_not_the_admin()
    {
        await _admin.PutAsync($"{Shop}/files/a", Text("hi"));
        await _admin.PatchAsync(Shop, JsonContent.Create(new UpdateProject(PublicPaths: [""]), ZefirinJson.Default.UpdateProject));
        var url = (await _admin.GetFromJsonAsync($"{Shop}/files", ZefirinJson.Default.FileList))!.Files[0].PublicUrl!;
        var client = await KeyClient(KeyScope.Read);
        (await Limit(_admin, new ProjectLimits(RequestsPerMinute: 4))).EnsureSuccessStatusCode();

        // Without permission nothing is used up.
        for (var i = 0; i < 10; i++) Assert.Equal(HttpStatusCode.Unauthorized, await Status(Client("wrong").GetAsync($"{Shop}/files/a")));
        for (var i = 0; i < 2; i++)
        {
            Assert.Equal(HttpStatusCode.OK, await Status(client.GetAsync($"{Shop}/files/a")));
            Assert.Equal(HttpStatusCode.OK, await Status(Client().GetAsync(url)));
        }

        foreach (var response in new[] { await client.GetAsync($"{Shop}/files/a"), await Client().GetAsync(url) })
        {
            Assert.Equal(HttpStatusCode.TooManyRequests, response.StatusCode);
            Assert.InRange(response.Headers.RetryAfter!.Delta!.Value.TotalSeconds, 1, 15);
            Assert.True(response.Headers.CacheControl!.NoStore);
        }

        Assert.Equal(HttpStatusCode.OK, await Status(_admin.GetAsync($"{Shop}/files/a")));
        (await Limit(_admin, new ProjectLimits())).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.OK, await Status(client.GetAsync($"{Shop}/files/a")));
    }

    [Fact]
    public void Room_for_requests_comes_back_evenly()
    {
        var rates = new RateLimits();
        var project = new Project(Guid.NewGuid(), "p", "p", default, [], [], Limits: new ProjectLimits(RequestsPerMinute: 60));
        var second = Stopwatch.Frequency;
        int Allowed(double at) => Enumerable.Range(0, 200).Count(_ => rates.Take(project, (long)((1000 + at) * second)) is null);

        Assert.Equal(60, Allowed(0));
        Assert.Equal(1, rates.Take(project, 1000 * second));
        Assert.Equal(1, Allowed(1));
        Assert.Equal(10, Allowed(11));
        Assert.Equal(60, Allowed(500));

        // A tighter limit doesn't lock the project out for longer than its own pace.
        project = project with { Limits = new ProjectLimits(RequestsPerMinute: 2) };
        Assert.Equal(30, rates.Take(project, 1500 * second));

        var parallel = 0;
        Parallel.For(0, 5000, _ => { if (rates.Take(project with { Id = Guid.Empty, Limits = new ProjectLimits(RequestsPerMinute: 1000) }, 0) is null) Interlocked.Increment(ref parallel); });
        Assert.Equal(1000, parallel);
    }
}
