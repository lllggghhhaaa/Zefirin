using System.Net;
using System.Net.Http.Json;
using System.Text;
using Zefirin.Contracts;
using Zefirin.Server;
using Microsoft.Extensions.DependencyInjection;

namespace Zefirin.Tests;

public sealed class OriginTests : ApiTestBase
{
    private const string Shop = "/v1/projects/shop";
    private readonly FakeS3 _s3 = FakeS3.Start();

    public override async Task DisposeAsync()
    {
        await base.DisposeAsync();
        await _s3.DisposeAsync();
    }

    private async Task SetUp(OriginSettings origin)
    {
        Inside<Transfers>()?.RetryDelay = TimeSpan.FromMilliseconds(2);
        (await _admin.PutAsync($"{Shop}/connections/old", JsonContent.Create(new S3Connection(_s3.Url, FakeS3.Region, FakeS3.Bucket, FakeS3.KeyId, FakeS3.Secret), ZefirinJson.Default.Connection))).EnsureSuccessStatusCode();
        (await _admin.PutAsync($"{Shop}/origin", JsonContent.Create(origin, ZefirinJson.Default.OriginSettings))).EnsureSuccessStatusCode();
    }

    [Fact]
    public async Task Missing_files_are_fetched_once_and_stay_in_the_project()
    {
        var large = new byte[3_000_000];
        new Random(1).NextBytes(large);
        _s3.Add("site/a b.txt", Encoding.UTF8.GetBytes("hello"));
        _s3.Add("site/large", large);
        await SetUp(new OriginSettings("old", "img/", "site/"));
        _s3.Requests = 0;
        var reads = await Task.WhenAll(Enumerable.Range(0, 30).Select(_ => _admin.GetStringAsync($"{Shop}/files/img/a%20b.txt")));
        Assert.All(reads, r => Assert.Equal("hello", r));
        Assert.Equal(1, _s3.Requests);
        var response = await _admin.GetAsync($"{Shop}/files/img/large");
        Assert.Equal(large, await response.Content.ReadAsByteArrayAsync());
        Assert.Equal("text/plain", response.Content.Headers.ContentType!.MediaType);

        // What the project has comes first, and other paths have no origin.
        await _admin.PutAsync($"{Shop}/files/img/a%20b.txt", Text("mine"));
        Assert.Equal("mine", await _admin.GetStringAsync($"{Shop}/files/img/a%20b.txt"));
        _s3.Add("a", Encoding.UTF8.GetBytes("x"));
        Assert.Equal(HttpStatusCode.NotFound, await Status(_admin.GetAsync($"{Shop}/files/a")));
        _s3.Requests = 0;
        for (var i = 0; i < 5; i++) Assert.Equal(HttpStatusCode.NotFound, await Status(_admin.GetAsync($"{Shop}/files/img/none")));
        Assert.Equal(1, _s3.Requests);
        Assert.Equal(2, (await _admin.GetFromJsonAsync(Shop, ZefirinJson.Default.ProjectInfo))!.Files);

        Assert.Equal(HttpStatusCode.Conflict, await Status(_admin.DeleteAsync($"{Shop}/connections/old")));
        Assert.Equal(HttpStatusCode.NoContent, await Status(_admin.DeleteAsync($"{Shop}/origin")));
        Assert.Equal(HttpStatusCode.NoContent, await Status(_admin.DeleteAsync($"{Shop}/connections/old")));
        Assert.Equal("mine", await _admin.GetStringAsync($"{Shop}/files/img/a%20b.txt"));
    }

    [Fact]
    public async Task Only_public_files_are_fetched_for_everyone()
    {
        _s3.Add("pub/a", Encoding.UTF8.GetBytes("hello"));
        _s3.Add("secret", Encoding.UTF8.GetBytes("hello"));
        await SetUp(new OriginSettings("old"));
        await _admin.PatchAsync(Shop, JsonContent.Create(new UpdateProject(PublicPaths: ["pub/"]), ZefirinJson.Default.UpdateProject));
        _s3.Requests = 0;
        Assert.Equal(HttpStatusCode.NotFound, await Status(Client().GetAsync("/f/shop/latest/secret")));
        Assert.Equal(0, _s3.Requests);
        Assert.Equal("hello", await Client().GetStringAsync("/f/shop/latest/pub/a"));
        Assert.Equal(HttpStatusCode.Forbidden, await Status((await KeyClient(KeyScope.Read, "pub/")).GetAsync($"{Shop}/files/secret")));
        Assert.Equal(1, _s3.Requests);
    }

    [Fact]
    public async Task An_origin_that_fails_is_not_taken_for_a_missing_file()
    {
        _s3.Add("a", Encoding.UTF8.GetBytes("hello"));
        await SetUp(new OriginSettings("old"));
        _s3.Intercept = async (http, _) =>
        {
            await FakeS3.Error(http, 503, "SlowDown", "Reduce your request rate");
            return true;
        };
        var failed = await _admin.GetAsync($"{Shop}/files/a");
        Assert.Equal(HttpStatusCode.BadGateway, failed.StatusCode);
        Assert.Contains("origin_failed", await failed.Content.ReadAsStringAsync());
        _s3.Intercept = null;
        Assert.Equal("hello", await _admin.GetStringAsync($"{Shop}/files/a"));
        Assert.Equal(HttpStatusCode.NotFound, await Status(_admin.PutAsync($"{Shop}/origin", JsonContent.Create(new OriginSettings("nope"), ZefirinJson.Default.OriginSettings))));
        Assert.Equal(HttpStatusCode.Forbidden, await Status((await KeyClient(KeyScope.Write)).PutAsync($"{Shop}/origin", JsonContent.Create(new OriginSettings("old"), ZefirinJson.Default.OriginSettings))));
    }

    [Fact]
    public async Task Requests_without_a_key_count_before_the_origin_is_asked()
    {
        _s3.Add("a", Encoding.UTF8.GetBytes("hello"));
        await SetUp(new OriginSettings("old"));
        await _admin.PatchAsync(Shop, JsonContent.Create(new UpdateProject(PublicPaths: [""], Limits: new ProjectLimits(RequestsPerMinute: 3)), ZefirinJson.Default.UpdateProject));
        _s3.Requests = 0;
        Assert.Equal("hello", await Client().GetStringAsync("/f/shop/latest/a")); // Two, with the one it is redirected to.
        Assert.Equal(HttpStatusCode.NotFound, await Status(Client().GetAsync("/f/shop/latest/none")));
        for (var i = 0; i < 5; i++)
        {
            Assert.Equal(HttpStatusCode.TooManyRequests, await Status(Client().GetAsync($"/f/shop/latest/none{i}")));
            Assert.Equal(HttpStatusCode.TooManyRequests, await Status(Client().GetAsync($"/i/shop/latest/card/none{i}")));
        }

        Assert.Equal(2, _s3.Requests);
    }

    [Fact]
    public async Task Paths_that_uploads_refuse_are_not_fetched()
    {
        _s3.Add("a//b", Encoding.UTF8.GetBytes("hello"));
        await SetUp(new OriginSettings("old"));
        _s3.Requests = 0;
        Assert.Equal(HttpStatusCode.BadRequest, await Status(_admin.PutAsync($"{Shop}/files/a//b", Text("x"))));
        Assert.Equal(HttpStatusCode.NotFound, await Status(_admin.GetAsync($"{Shop}/files/a//b")));
        Assert.Equal(HttpStatusCode.NotFound, await Status(_admin.GetAsync($"{Shop}/images/a//b")));
        Assert.Equal(0, _s3.Requests);
        Assert.Equal(0, (await _admin.GetFromJsonAsync(Shop, ZefirinJson.Default.ProjectInfo))!.Files);
    }
}
