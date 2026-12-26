using System.Net;
using System.Text;
using System.Text.Json;

namespace Zefirin.Tests;

public sealed class UploadedPagesTests : ApiTestBase
{
    [Theory]
    [InlineData("evil.html", "text/html")]
    [InlineData("evil.svg", "image/svg+xml")]
    [InlineData("evil.xml", "application/xhtml+xml")]
    [InlineData("evil.js", "text/javascript")]
    public async Task Uploaded_files_never_act_as_part_of_the_site(string path, string type)
    {
        (await _admin.PatchAsync("/v1/projects/shop", new StringContent("{\"publicPaths\":[\"\"]}", Encoding.UTF8, "application/json"))).EnsureSuccessStatusCode();
        (await _admin.PutAsync($"/v1/projects/shop/files/{path}", new StringContent("<script>alert(1)</script>", Encoding.UTF8, type))).EnsureSuccessStatusCode();
        var signed = await _admin.PostAsync("/v1/projects/shop/sign", new StringContent($"{{\"method\":\"GET\",\"path\":\"{path}\",\"expiresIn\":60}}", Encoding.UTF8, "application/json"));
        var url = JsonElement.Parse(await signed.Content.ReadAsStringAsync()).GetProperty("url").GetString()!;
        var details = await _admin.GetStringAsync("/v1/projects/shop/files?limit=10");
        var open = JsonElement.Parse(details).GetProperty("files")[0].GetProperty("publicUrl").GetString()!;

        using var browser = Client();
        foreach (var address in new[] { url, open })
        {
            var response = await browser.GetAsync(address);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal("attachment", response.Content.Headers.ContentDisposition!.DispositionType);
            Assert.Equal("default-src 'none'; sandbox", response.Headers.GetValues("Content-Security-Policy").Single());
            Assert.Equal("nosniff", response.Headers.GetValues("X-Content-Type-Options").Single());
        }
    }
}
