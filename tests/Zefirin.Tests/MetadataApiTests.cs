using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using Zefirin.Contracts;
using static Zefirin.Tests.MetadataSamples;
using FileInfo = Zefirin.Contracts.FileInfo;

namespace Zefirin.Tests;

public sealed class MetadataApiTests : ApiTestBase
{
    private const string Files = "/v1/projects/shop/files/";

    private static string HashOf(byte[] data) => Convert.ToHexStringLower(SHA256.HashData(data));

    private static ByteArrayContent Body(byte[] data, string type) => new(data) { Headers = { ContentType = new MediaTypeHeaderValue(type) } };

    private async Task<(FileInfo Info, byte[] Stored)> Upload(string path, byte[] data, string type)
    {
        var request = new HttpRequestMessage(HttpMethod.Put, Files + path) { Content = Body(data, type) };
        request.Headers.Add("X-Content-Sha256", HashOf(data));
        var response = await _admin.SendAsync(request);
        response.EnsureSuccessStatusCode();
        return ((await response.Content.ReadFromJsonAsync(ZefirinJson.Default.FileInfo))!, await _admin.GetByteArrayAsync(Files + path));
    }

    private Task<HttpResponseMessage> SetRules(params PathRule[] rules) =>
        _admin.PatchAsync("/v1/projects/shop", JsonContent.Create(new UpdateProject(Rules: rules), ZefirinJson.Default.UpdateProject));

    [Fact]
    public async Task Each_path_has_its_own_rule()
    {
        (await SetRules(new PathRule("original/", Metadata: MetadataHandling.Keep), new PathRule("bare/", Metadata: MetadataHandling.RemoveAll), new PathRule("small/", 10_000_000))).EnsureSuccessStatusCode();
        var photo = Jpeg();
        foreach (var path in new[] { "a.jpg", "small/a.jpg" })
        {
            var (info, stored) = await Upload(path, photo, "image/jpeg");
            Assert.Equal((HashOf(stored), HashOf(photo), photo.Length), (info.Sha256, info.SentSha256, stored.Length));
            Assert.Equal((0, Count(photo, "KEEP")), (Count(stored, "SECRET"), Count(stored, "KEEP")));
        }

        var (kept, original) = await Upload("original/a.jpg", photo, "image/jpeg");
        Assert.Equal(photo, original);
        Assert.Null(kept.SentSha256);
        Assert.Equal(0, Count((await Upload("bare/a.jpg", photo, "image/jpeg")).Stored, "KEEPartist"));
        Assert.Contains("zefirin_metadata_cleaned_total 3", await _admin.GetStringAsync("/metrics"));
        Assert.Equal(HttpStatusCode.BadRequest, (await SetRules(new PathRule("", Metadata: (MetadataHandling)9))).StatusCode);
    }

    [Fact]
    public async Task All_ways_to_store_a_file_remove_private_data()
    {
        (await SetRules(new PathRule("original/", Metadata: MetadataHandling.Keep))).EnsureSuccessStatusCode();
        var video = Mp4(200_000);
        new Random(1).NextBytes(video.AsSpan(50, 190_000));
        var (first, clean) = await Upload("a.mp4", video, "video/mp4");
        Assert.Equal(0, Count(clean, "SECRET"));
        await Upload("original/a.mp4", video, "video/mp4");

        // By hash, copied, in a batch, with a folder, and in parts.
        Assert.Equal(first.Sha256, (await Batch(new BatchOperation(BatchAction.Put, "known.mp4", ContentType: "video/mp4", Sha256: HashOf(video)))).File!.Sha256);
        Assert.Equal(first.Sha256, (await Batch(new BatchOperation(BatchAction.Copy, "original/a.mp4", "copy.mp4"))).File!.Sha256);
        Assert.Equal(first.Sha256, (await Batch(new BatchOperation(BatchAction.Put, "data.mp4", Data: video, ContentType: "video/mp4", Sha256: HashOf(video)))).File!.Sha256);
        (await _admin.PostAsync("/v1/projects/shop/folders", JsonContent.Create(new FolderRequest(BatchAction.Move, "original/", "moved/"), ZefirinJson.Default.FolderRequest))).EnsureSuccessStatusCode();
        Assert.Equal(clean, await _admin.GetByteArrayAsync(Files + "moved/a.mp4"));
        Assert.Equal(HttpStatusCode.NotFound, await Status(_admin.GetAsync(Files + "original/a.mp4")));

        var upload = await (await _admin.PostAsync("/v1/projects/shop/uploads", JsonContent.Create(new CreateUpload("parts.mp4", "video/mp4"), ZefirinJson.Default.CreateUpload))).Content.ReadFromJsonAsync(ZefirinJson.Default.UploadInfo);
        (await _admin.PutAsync($"/v1/projects/shop/uploads/{upload!.Id}/parts/1", Body(video, "application/octet-stream"))).EnsureSuccessStatusCode();
        var done = await _admin.PostAsync($"/v1/projects/shop/uploads/{upload.Id}/complete", JsonContent.Create(new CompleteUpload(HashOf(video)), ZefirinJson.Default.CompleteUpload));
        Assert.Equal(HttpStatusCode.Created, done.StatusCode);
        Assert.Equal(clean, await _admin.GetByteArrayAsync(Files + "parts.mp4"));
    }

    private async Task<BatchResult> Batch(BatchOperation operation)
    {
        var response = await _admin.PostAsync("/v1/projects/shop/batch", JsonContent.Create(new BatchRequest([operation]), ZefirinJson.Default.BatchRequest));
        return (await response.Content.ReadFromJsonAsync(ZefirinJson.Default.BatchResponse))!.Results[0];
    }
}
