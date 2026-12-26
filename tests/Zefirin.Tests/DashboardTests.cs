using System.Net;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Mvc.Testing;

namespace Zefirin.Tests;

public sealed partial class DashboardTests : ApiTestBase
{
    private HttpClient Browser() => Client(redirect: false);

    [GeneratedRegex("(?:src|href)=\"([^\"/:][^\":]*)\"")]
    private static partial Regex FileAddress();

    [Theory]
    [InlineData("/dashboard/")]
    [InlineData("/dashboard/login")]
    [InlineData("/dashboard/projects/shop/settings")]
    public async Task Every_page_is_the_same_file(string address)
    {
        using var browser = Browser();
        var response = await browser.GetAsync(address);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/html", response.Content.Headers.ContentType!.MediaType);
        Assert.Contains("frame-ancestors 'none'", response.Headers.GetValues("Content-Security-Policy").Single());
        Assert.True(response.Headers.CacheControl!.NoCache); // Or a new version would not be noticed.

        var page = await response.Content.ReadAsStringAsync();
        Assert.Contains("<base href=\"/dashboard/\"", page);
        Assert.DoesNotContain("#[", page);
        var files = FileAddress().Matches(page).Select(m => m.Groups[1].Value).Where(f => f != ".").ToList();
        Assert.Contains("khamsin.css", files);
        Assert.Contains(files, f => f.StartsWith("_framework/blazor.webassembly."));
        foreach (var file in files) Assert.Equal(HttpStatusCode.OK, await Status(browser.GetAsync("/dashboard/" + file)));
        Assert.Equal(HttpStatusCode.OK, await Status(browser.GetAsync("/dashboard/_content/WaxUI/js/dialog.g.js")));
        // The browser asks for it like this; without it no dialog opens.
        Assert.Equal(HttpStatusCode.OK, await Status(browser.GetAsync("/dashboard/_content/WaxUI/js/dialog.g.1dvh1145w2.js")));
    }

    [Fact]
    public async Task Its_own_scripts_are_found_by_the_name_the_page_uses()
    {
        using var browser = Browser();
        var page = await browser.GetStringAsync("/dashboard/");
        var name = OwnScript().Match(page).Groups[1].Value;
        Assert.NotEqual("", name);
        Assert.Contains("OpenUpload", await browser.GetStringAsync($"/dashboard/{name}"));
    }

    [GeneratedRegex("\\./(drop\\.[a-z0-9]{10}\\.js)")]
    private static partial Regex OwnScript();

    [Fact]
    public async Task Files_are_not_sent_again()
    {
        using var browser = Browser();
        var first = await browser.GetAsync("/dashboard/khamsin.css");
        using var again = new HttpRequestMessage(HttpMethod.Get, "/dashboard/khamsin.css");
        again.Headers.IfNoneMatch.Add(first.Headers.ETag!);
        Assert.Equal(HttpStatusCode.NotModified, await Status(browser.SendAsync(again)));
    }

    [Theory]
    [InlineData("gzip", "gzip")]
    [InlineData("gzip;q=0", null)]
    [InlineData("identity", null)]
    public async Task Compressed_if_the_browser_can_read_it(string accepted, string? sent)
    {
        using var browser = Browser();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/dashboard/app.css");
        request.Headers.TryAddWithoutValidation("Accept-Encoding", accepted);
        var response = await browser.SendAsync(request);
        Assert.Equal(sent, response.Content.Headers.ContentEncoding.SingleOrDefault());
        Assert.Equal("text/css", response.Content.Headers.ContentType!.MediaType);
        Assert.Contains("Accept-Encoding", response.Headers.Vary);
    }

    [Theory]
    [InlineData("/dashboard/..%2fappsettings.json")]
    [InlineData("/dashboard/%2e%2e/%2e%2e/appsettings.json")]
    [InlineData("/dashboard/..%5c..%5cappsettings.json")]
    [InlineData("/dashboard/C:%5cWindows%5cwin.ini")]
    [InlineData("/dashboard//etc/hosts.txt")]
    public async Task Nothing_outside_its_folder_is_sent(string address)
    {
        using var browser = Browser();
        Assert.Equal(HttpStatusCode.NotFound, await Status(browser.GetAsync(address)));
    }

    [Fact]
    public async Task Only_its_own_addresses_lead_to_it()
    {
        using var browser = Browser();
        Assert.Equal("/dashboard/", (await browser.GetAsync("/")).Headers.Location!.OriginalString);
        Assert.Equal("/dashboard/", (await browser.GetAsync("/dashboard")).Headers.Location!.OriginalString);
        Assert.Equal(HttpStatusCode.NotFound, await Status(browser.GetAsync("/dashboard/missing.js")));
        Assert.Equal(HttpStatusCode.NotFound, await Status(browser.GetAsync("/index.html")));
        Assert.Equal(HttpStatusCode.NotFound, await Status(browser.GetAsync("/projects/shop")));
        Assert.Equal(HttpStatusCode.NotFound, await Status(_admin.GetAsync("/v1/nothing")));
    }

    [Fact]
    public async Task Can_be_turned_off()
    {
        await StopAsync();
        _settings["Zefirin:Dashboard"] = "false";
        Start();
        using var browser = Browser();
        Assert.Equal(HttpStatusCode.NotFound, await Status(browser.GetAsync("/")));
        Assert.Equal(HttpStatusCode.NotFound, await Status(browser.GetAsync("/dashboard/")));
        Assert.Equal(HttpStatusCode.OK, await Status(_admin.GetAsync("/v1/projects")));
    }
}
