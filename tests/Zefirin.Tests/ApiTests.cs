using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using Zefirin.Contracts;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;

namespace Zefirin.Tests;

public sealed class ApiTests : ApiTestBase
{
    [Fact]
    public async Task Files_are_found_by_any_part_of_their_path()
    {
        foreach (var path in new[] { "a/Photo 1.jpg", "a/b/photo-2.jpg", "a/b/text.txt", "other/PHOTO.png", "photos/x" }) await _admin.PutAsync($"/v1/projects/shop/files/{path}", Text("x"));
        async Task<string> Find(string query)
        {
            List<string> found = [];
            for (string? next = null; ;)
            {
                var page = (await _admin.GetFromJsonAsync($"/v1/projects/shop/files?{query}{(next is null ? "" : $"&cursor={Uri.EscapeDataString(next)}")}", ZefirinJson.Default.FileList))!;
                found.AddRange(page.Files.Select(f => f.Path));
                if ((next = page.Next) is null) return string.Join("|", found);
            }
        }

        Assert.Equal("a/Photo 1.jpg|a/b/photo-2.jpg|other/PHOTO.png|photos/x", await Find("contains=photo"));
        Assert.Equal("a/Photo 1.jpg|a/b/photo-2.jpg|other/PHOTO.png|photos/x", await Find("contains=photo&limit=1"));
        Assert.Equal("a/Photo 1.jpg|a/b/photo-2.jpg", await Find("contains=photo&prefix=a/"));
        Assert.Equal("", await Find("contains=a/&prefix=a/")); // Not in the prefix itself.
        Assert.Equal(HttpStatusCode.BadRequest, await Status(_admin.GetAsync("/v1/projects/shop/files?contains=x&delimiter=/")));
        Assert.Equal(HttpStatusCode.Forbidden, await Status((await KeyClient(KeyScope.Read, "a/")).GetAsync("/v1/projects/shop/files?contains=photo")));
    }

    [Fact]
    public async Task Upload_download_list_and_delete()
    {
        const string url = "/v1/projects/shop/files/docs/hello world.txt";
        var put = await _admin.PutAsync(url, Text("hello"));
        Assert.Equal(HttpStatusCode.Created, put.StatusCode);
        Assert.Equal(HttpStatusCode.OK, await Status(_admin.PutAsync(url, Text("hello, world"))));

        var get = await _admin.GetAsync(url);
        Assert.Equal("hello, world", await get.Content.ReadAsStringAsync());
        Assert.Equal("text/plain; charset=utf-8", get.Content.Headers.ContentType!.ToString());
        Assert.Equal("nosniff", get.Headers.GetValues("X-Content-Type-Options").Single());

        var head = await _admin.SendAsync(new HttpRequestMessage(HttpMethod.Head, url));
        Assert.Equal(12, head.Content.Headers.ContentLength);

        var cached = new HttpRequestMessage(HttpMethod.Get, url);
        cached.Headers.IfNoneMatch.Add(get.Headers.ETag!);
        Assert.Equal(HttpStatusCode.NotModified, await Status(_admin.SendAsync(cached)));

        var list = await _admin.GetFromJsonAsync("/v1/projects/shop/files?delimiter=/", ZefirinJson.Default.FileList);
        Assert.Equal(["docs/"], list!.Folders);
        Assert.Equal(HttpStatusCode.NoContent, await Status(_admin.DeleteAsync(url)));
        Assert.Equal(HttpStatusCode.NotFound, await Status(_admin.DeleteAsync(url)));
        Assert.Equal(HttpStatusCode.NotFound, await Status(_admin.GetAsync(url)));
    }

    [Theory]
    [InlineData(1000)]
    [InlineData(300_000)]
    public async Task Ranges_return_the_right_bytes(int size)
    {
        var data = new byte[size];
        new Random(1).NextBytes(data);
        await _admin.PutAsync("/v1/projects/shop/files/r", new ByteArrayContent(data));

        var request = new HttpRequestMessage(HttpMethod.Get, "/v1/projects/shop/files/r");
        request.Headers.Range = new RangeHeaderValue(size - 500, size - 101);
        var response = await _admin.SendAsync(request);
        Assert.Equal(HttpStatusCode.PartialContent, response.StatusCode);
        Assert.Equal(data[(size - 500)..(size - 100)], await response.Content.ReadAsByteArrayAsync());
    }

    [Fact]
    public async Task Preconditions_and_checksums()
    {
        const string url = "/v1/projects/shop/files/a";
        HttpRequestMessage Put(string text, string header, string value)
        {
            var request = new HttpRequestMessage(HttpMethod.Put, url) { Content = Text(text) };
            request.Headers.TryAddWithoutValidation(header, value);
            return request;
        }

        var first = await _admin.SendAsync(Put("1", "If-None-Match", "*"));
        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        Assert.Equal(HttpStatusCode.PreconditionFailed, await Status(_admin.SendAsync(Put("2", "If-None-Match", "*"))));
        Assert.Equal(HttpStatusCode.PreconditionFailed, await Status(_admin.SendAsync(Put("2", "If-Match", "\"other\""))));
        Assert.Equal(HttpStatusCode.OK, await Status(_admin.SendAsync(Put("2", "If-Match", first.Headers.ETag!.Tag))));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, await Status(_admin.SendAsync(Put("3", "X-Content-Sha256", new string('0', 64)))));
        Assert.Equal(HttpStatusCode.BadRequest, await Status(_admin.SendAsync(Put("3", "If-None-Match", "\"x\""))));
        Assert.Equal("2", await _admin.GetStringAsync(url));
    }

    [Theory]
    [InlineData("a//b")]
    [InlineData("a%2Fb")]
    [InlineData("a%5Cb")]
    [InlineData("a%0Ab")]
    [InlineData("a/")]
    public async Task Ambiguous_paths_are_rejected(string path) =>
        Assert.Equal(HttpStatusCode.BadRequest, await Status(_admin.PutAsync($"/v1/projects/shop/files/{path}", Text("x"))));

    [Fact]
    public async Task Keys_only_do_what_they_allow()
    {
        await _admin.PostAsJsonAsync("/v1/projects", new CreateProject("other", null));
        await _admin.PutAsync("/v1/projects/shop/files/in/a", Text("a"));
        const string inside = "/v1/projects/shop/files/in/a", outside = "/v1/projects/shop/files/out/a";

        using var read = await KeyClient(KeyScope.Read);
        Assert.Equal(HttpStatusCode.OK, await Status(read.GetAsync(inside)));
        Assert.Equal(HttpStatusCode.Forbidden, await Status(read.PutAsync(inside, Text("b"))));
        Assert.Equal(HttpStatusCode.Forbidden, await Status(read.DeleteAsync(inside)));
        Assert.Equal(HttpStatusCode.Forbidden, await Status(read.GetAsync("/v1/projects/other/files")));
        Assert.Equal(HttpStatusCode.Forbidden, await Status(read.GetAsync("/v1/projects/missing/files")));
        Assert.Single((await read.GetFromJsonAsync("/v1/projects", ZefirinJson.Default.IReadOnlyListProjectInfo))!);

        using var limited = await KeyClient(KeyScope.Write, "in/");
        Assert.Equal(HttpStatusCode.OK, await Status(limited.PutAsync(inside, Text("b"))));
        Assert.Equal(HttpStatusCode.Forbidden, await Status(limited.PutAsync(outside, Text("b"))));
        Assert.Equal(HttpStatusCode.Forbidden, await Status(limited.GetAsync("/v1/projects/shop/files")));
        Assert.Equal(HttpStatusCode.OK, await Status(limited.GetAsync("/v1/projects/shop/files?prefix=in/")));
        Assert.Equal(HttpStatusCode.Forbidden, await Status(limited.GetAsync("/v1/projects/shop/keys")));

        using var projectAdmin = await KeyClient(KeyScope.Admin);
        Assert.Equal(HttpStatusCode.OK, await Status(projectAdmin.GetAsync("/v1/projects/shop/keys")));
        Assert.Equal(HttpStatusCode.Forbidden, await Status(projectAdmin.GetAsync("/v1/stats")));
        Assert.Equal(HttpStatusCode.Forbidden, await Status(projectAdmin.DeleteAsync("/v1/projects/shop")));

        foreach (var key in (await _admin.GetFromJsonAsync("/v1/projects/shop/keys", ZefirinJson.Default.IReadOnlyListKeyInfo))!)
            await _admin.DeleteAsync($"/v1/projects/shop/keys/{key.Id}");
        Assert.Equal(HttpStatusCode.Unauthorized, await Status(read.GetAsync(inside)));
        Assert.Equal(HttpStatusCode.Unauthorized, await Status(Client().GetAsync(inside)));
        Assert.Equal(HttpStatusCode.Unauthorized, await Status(Client("cb_wrong").GetAsync(inside)));
    }

    [Fact]
    public async Task Signed_urls_allow_exactly_what_was_signed()
    {
        using var client = Client();
        async Task<string> Sign(SignRequest request)
        {
            var response = await _admin.PostAsync("/v1/projects/shop/sign", JsonContent.Create(request, ZefirinJson.Default.SignRequest));
            return new Uri((await response.Content.ReadFromJsonAsync(ZefirinJson.Default.SignedUrl))!.Url).PathAndQuery;
        }

        var upload = await Sign(new SignRequest("PUT", "g/ä 1&2.txt", 60, MaxLength: 10, ContentType: "text/plain; charset=utf-8"));
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, await Status(client.PutAsync(upload, Text("much too long"))));
        Assert.Equal(HttpStatusCode.Forbidden, await Status(client.PutAsync(upload, new StringContent("x", Encoding.UTF8, "text/html"))));
        Assert.Equal(HttpStatusCode.Created, await Status(client.PutAsync(upload, Text("signed"))));
        Assert.Equal(HttpStatusCode.Forbidden, await Status(client.GetAsync(upload)));
        Assert.Equal(HttpStatusCode.Forbidden, await Status(client.PutAsync(upload.Replace("max=10", "max=99"), Text("x"))));
        Assert.Equal(HttpStatusCode.Forbidden, await Status(client.PutAsync(upload.Replace("g/", "h/"), Text("x"))));

        var download = await Sign(new SignRequest("GET", "g/", 60, IsPrefix: true));
        var file = download.Replace("/g/?", "/g/%C3%A4%201%262.txt?");
        var response = await client.GetAsync(file);
        Assert.Equal("signed", await response.Content.ReadAsStringAsync());
        Assert.Equal("*", response.Headers.GetValues("Access-Control-Allow-Origin").Single());
        Assert.Equal(HttpStatusCode.Forbidden, await Status(client.GetAsync(file.Replace("/g/%", "/x/%"))));

        var brief = await Sign(new SignRequest("GET", "g/ä 1&2.txt", 1));
        await Task.Delay(2100);
        Assert.Equal(HttpStatusCode.Forbidden, await Status(client.GetAsync(brief)));

        var keys = await _admin.GetFromJsonAsync("/v1/projects/shop/signing-keys", ZefirinJson.Default.IReadOnlyListSigningKeyInfo);
        await _admin.DeleteAsync($"/v1/projects/shop/signing-keys/{keys!.Single().Id}");
        Assert.Equal(HttpStatusCode.Forbidden, await Status(client.GetAsync(file)));
    }

    [Fact]
    public async Task Html_is_downloaded_and_never_run()
    {
        await _admin.PutAsync("/v1/projects/shop/files/x.html", new StringContent("<script>alert(1)</script>", Encoding.UTF8, "text/html"));
        var response = await _admin.GetAsync("/v1/projects/shop/files/x.html");
        Assert.Equal("attachment", response.Content.Headers.ContentDisposition!.DispositionType);
        Assert.Contains("sandbox", response.Headers.GetValues("Content-Security-Policy").Single());
    }

    [Theory]
    [InlineData("report-2026_v1.bin")]
    [InlineData("a b.bin")]
    [InlineData("ä;\"x.bin")]
    public async Task Downloads_get_the_name_ASP_NET_Core_would_give_them(string name)
    {
        var address = $"/v1/projects/shop/files/folder/{Uri.EscapeDataString(name)}";
        (await _admin.PutAsync(address, new ByteArrayContent([1]))).EnsureSuccessStatusCode();
        var expected = new Microsoft.Net.Http.Headers.ContentDispositionHeaderValue("attachment");
        expected.SetHttpFileName(name);
        Assert.Equal(expected.ToString(), (await _admin.GetAsync(address)).Content.Headers.GetValues("Content-Disposition").Single());
    }

    [Fact]
    public async Task Everything_survives_a_restart()
    {
        await _admin.PutAsync("/v1/projects/shop/files/a", Text("a"));
        using var read = await KeyClient(KeyScope.Read);
        var key = read.DefaultRequestHeaders.Authorization!.Parameter;

        await StopAsync();
        Start();
        Assert.Equal("a", await Client(key).GetStringAsync("/v1/projects/shop/files/a"));

        var stats = await _admin.GetFromJsonAsync("/v1/stats", ZefirinJson.Default.ServerStats);
        Assert.Equal((1, 1L, 2), (stats!.Projects, stats.Files, stats.Drives.Count));
        Assert.Equal(1, stats.Traffic.Sum(t => t.Requests));

        Assert.Equal(HttpStatusCode.NoContent, await Status(_admin.DeleteAsync("/v1/projects/shop")));
        Assert.Equal(HttpStatusCode.NotFound, await Status(_admin.GetAsync("/v1/projects/shop/files/a")));
        Assert.Equal(HttpStatusCode.Unauthorized, await Status(Client(key).GetAsync("/v1/projects")));
    }

    private async Task<T> Send<T>(HttpMethod method, string url, HttpContent content, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> type)
    {
        var response = await _admin.SendAsync(new HttpRequestMessage(method, url) { Content = content });
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync(type))!;
    }

    [Fact]
    public async Task Uploads_in_parts()
    {
        const int partSize = 1024 * 1024;
        const string uploads = "/v1/projects/shop/uploads";
        var data = new byte[2 * partSize + 5];
        new Random(4).NextBytes(data);

        Task<UploadInfo> Create(string path) => Send(HttpMethod.Post, uploads,
            JsonContent.Create(new CreateUpload(path, "video/mp4", data.Length, partSize), ZefirinJson.Default.CreateUpload), ZefirinJson.Default.UploadInfo);
        var upload = await Create("in/film");
        var url = $"{uploads}/{upload.Id}";

        // Parts by signed URL, without a key.
        using var anyone = Client();
        var signed = await Send(HttpMethod.Post, $"{url}/sign", JsonContent.Create(new SignParts(60), ZefirinJson.Default.SignParts), ZefirinJson.Default.SignedPartsUrl);
        string PartUrl(int part) => new Uri(signed.Url.Replace("{part}", part.ToString())).PathAndQuery;
        Assert.Equal(HttpStatusCode.NoContent, await Status(anyone.PutAsync(PartUrl(3), new ByteArrayContent(data, 2 * partSize, 5))));
        Assert.Equal(HttpStatusCode.NoContent, await Status(anyone.PutAsync(PartUrl(1), new ByteArrayContent(data, 0, partSize))));
        var other = await Create("in/other");
        Assert.Equal(HttpStatusCode.Forbidden, await Status(anyone.PutAsync(PartUrl(1).Replace(upload.Id.ToString(), other.Id.ToString()), Text("x"))));
        Assert.Equal(HttpStatusCode.Forbidden, await Status(anyone.PutAsync(PartUrl(1).Replace("/u/", "/s/"), Text("x"))));

        Assert.Equal(HttpStatusCode.Conflict, await Status(_admin.PostAsync($"{url}/complete", null)));
        var state = await _admin.GetFromJsonAsync(url, ZefirinJson.Default.UploadInfo);
        Assert.Equal([1, 3], state!.Parts.Select(p => p.Number));

        // Keys are limited to their paths here too.
        using var outside = await KeyClient(KeyScope.Write, "out/");
        Assert.Equal(HttpStatusCode.Forbidden, await Status(outside.PutAsync($"{url}/parts/2", Text("x"))));
        Assert.Equal(HttpStatusCode.Forbidden, await Status(outside.GetAsync(uploads)));
        using var inside = await KeyClient(KeyScope.Write, "in/");
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, await Status(inside.PutAsync($"{url}/parts/2", new ByteArrayContent(data))));
        Assert.Equal(HttpStatusCode.NoContent, await Status(inside.PutAsync($"{url}/parts/2", new ByteArrayContent(data, partSize, partSize))));

        Assert.Equal(HttpStatusCode.UnprocessableEntity, await Status(_admin.PostAsync($"{url}/complete",
            JsonContent.Create(new CompleteUpload(new string('0', 64)), ZefirinJson.Default.CompleteUpload))));
        Assert.Equal(HttpStatusCode.Created, await Status(inside.PostAsync($"{url}/complete", null)));
        Assert.Equal(HttpStatusCode.NotFound, await Status(_admin.PostAsync($"{url}/complete", null)));
        Assert.Equal(data, await _admin.GetByteArrayAsync("/v1/projects/shop/files/in/film"));

        Assert.Equal(HttpStatusCode.NoContent, await Status(_admin.DeleteAsync($"{uploads}/{other.Id}")));
        Assert.Empty((await _admin.GetFromJsonAsync(uploads, ZefirinJson.Default.IReadOnlyListUploadInfo))!);
    }

    [Fact]
    public async Task Public_files_have_addresses_that_can_be_cached_forever()
    {
        using var anyone = Client(redirect: false);
        await _admin.PutAsync("/v1/projects/shop/files/pub/ä.txt", Text("one"));
        await _admin.PutAsync("/v1/projects/shop/files/private.txt", Text("secret"));
        Assert.Equal(HttpStatusCode.NotFound, await Status(anyone.GetAsync("/f/shop/latest/pub/ä.txt")));

        var project = await Send(HttpMethod.Patch, "/v1/projects/shop",
            JsonContent.Create(new UpdateProject(PublicPaths: ["pub/"]), ZefirinJson.Default.UpdateProject), ZefirinJson.Default.ProjectInfo);
        Assert.Equal(["pub/"], project.PublicPaths);
        Assert.Equal("Shop", project.Name);

        var files = (await _admin.GetFromJsonAsync("/v1/projects/shop/files", ZefirinJson.Default.FileList))!.Files;
        Assert.Null(files.Single(f => f.Path == "private.txt").PublicUrl);
        var url = new Uri(files.Single(f => f.Path == "pub/ä.txt").PublicUrl!).PathAndQuery;
        var response = await anyone.GetAsync(url);
        Assert.Equal("one", await response.Content.ReadAsStringAsync());
        Assert.Equal("public, max-age=31536000, immutable", response.Headers.GetValues("Cache-Control").Single());

        // The old address leads to the new content, but only by a redirect that is soon forgotten.
        await _admin.PutAsync("/v1/projects/shop/files/pub/ä.txt", Text("two"));
        response = await anyone.GetAsync(url);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal(60, response.Headers.CacheControl!.MaxAge!.Value.TotalSeconds);
        Assert.Equal("two", await anyone.GetStringAsync(response.Headers.Location));

        Assert.Equal(HttpStatusCode.NotFound, await Status(anyone.GetAsync("/f/shop/latest/private.txt")));
        Assert.Equal(HttpStatusCode.NotFound, await Status(anyone.GetAsync("/f/shop/latest/pub/missing")));
        using var write = await KeyClient(KeyScope.Write);
        Assert.Equal(HttpStatusCode.Forbidden, await Status(write.PatchAsync("/v1/projects/shop",
            JsonContent.Create(new UpdateProject(PublicPaths: [""]), ZefirinJson.Default.UpdateProject))));
    }

    [Theory]
    [InlineData(20_000, true)]
    [InlineData(900_000, true)]
    [InlineData(3_000_000, false)] // More than one frame, which not every client can read.
    public async Task Compressed_files_are_sent_as_they_are_to_clients_that_can_read_them(int size, bool sentCompressed)
    {
        const string url = "/v1/projects/shop/files/page.txt";
        var text = CompressionTests.Text(size);
        await _admin.PutAsync(url, new StringContent(text));

        HttpRequestMessage Get(string encoding, Action<HttpRequestHeaders>? change = null)
        {
            var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.TryAddWithoutValidation("Accept-Encoding", encoding);
            change?.Invoke(request.Headers);
            return request;
        }

        var response = await _admin.SendAsync(Get("gzip, br, zstd"));
        Assert.Equal(sentCompressed ? ["zstd"] : [], response.Content.Headers.ContentEncoding);
        Assert.Equal(["Accept-Encoding"], response.Headers.Vary);
        var body = await response.Content.ReadAsStreamAsync();
        if (sentCompressed)
        {
            Assert.True(response.Content.Headers.ContentLength < size / 2);
            body = new System.IO.Compression.ZstandardStream(body, System.IO.Compression.CompressionMode.Decompress);
        }

        Assert.Equal(text, await new StreamReader(body).ReadToEndAsync());
        var tag = response.Headers.ETag!;
        Assert.Equal(HttpStatusCode.NotModified, await Status(_admin.SendAsync(Get("zstd", h => h.IfNoneMatch.Add(tag)))));

        foreach (var encoding in new[] { "gzip", "zstd;q=0" })
        {
            response = await _admin.SendAsync(Get(encoding));
            Assert.Empty(response.Content.Headers.ContentEncoding);
            Assert.Equal(sentCompressed, !response.Headers.ETag!.Equals(tag));
            Assert.Equal(text, await response.Content.ReadAsStringAsync());
        }

        response = await _admin.SendAsync(Get("zstd", h => h.Range = new RangeHeaderValue(size - 50, size - 1)));
        Assert.Equal(HttpStatusCode.PartialContent, response.StatusCode);
        Assert.Empty(response.Content.Headers.ContentEncoding);
        Assert.Equal(text[^50..], await response.Content.ReadAsStringAsync());

        // Either tag names the version when replacing it.
        var replace = new HttpRequestMessage(HttpMethod.Put, url) { Content = Text("new") };
        replace.Headers.IfMatch.Add(tag);
        Assert.Equal(HttpStatusCode.OK, await Status(_admin.SendAsync(replace)));
    }

    [Theory]
    [InlineData(1, 16)]
    [InlineData(160_000L << 20, 16)]
    [InlineData((160_000L << 20) + 1, 17)]
    [InlineData(1_000_000_000_000, 96)]
    [InlineData(10_000L << 30, 1024)]
    public void Parts_are_whole_megabytes_and_enough_for_the_file(long length, long expected)
    {
        Assert.Equal(expected << 20, Server.UploadsApi.PartSizeFor(length));
        Assert.True(Server.UploadsApi.PartSizeFor(length) * 10_000 >= length);
    }
}
