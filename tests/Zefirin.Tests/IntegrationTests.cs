using System.Net;
using System.Net.Http.Json;
using System.Text;
using Zefirin.Client;
using Zefirin.Contracts;
using Zefirin.Server;
using Microsoft.Extensions.DependencyInjection;

namespace Zefirin.Tests;

/// <summary>What an app needs to use the server as its storage: signing by itself, and projects from the configuration.</summary>
public sealed class IntegrationTests : ApiTestBase
{
    private const string Shop = "/v1/projects/shop";
    private static readonly string AppSecret = new('a', 40), SignSecret = new('s', 40), Other = new('o', 40);

    private sealed class Counting(HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        public int Requests;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Requests);
            return base.SendAsync(request, cancellationToken);
        }
    }

    private async Task<string> SignAsync(SignRequest request)
    {
        var response = await _admin.PostAsync($"{Shop}/sign", JsonContent.Create(request, ZefirinJson.Default.SignRequest));
        response.EnsureSuccessStatusCode();
        return new Uri((await response.Content.ReadFromJsonAsync(ZefirinJson.Default.SignedUrl))!.Url).PathAndQuery;
    }

    private async Task RestartAsync(params (string Name, string? Value)[] settings)
    {
        await StopAsync();
        foreach (var name in _settings.Keys.Where(k => k.StartsWith("Zefirin:Projects")).ToList()) _settings.Remove(name);
        foreach (var (name, value) in settings) _settings[$"Zefirin:Projects:{name}"] = value;
        Start();
    }

    private Task<HttpStatusCode> Put(string? key, string path, string project = "shop") => Status(Client(key).PutAsync($"/v1/projects/{project}/files/{path}", Text("x")));

    [Fact]
    public async Task A_url_for_new_files_never_replaces_one()
    {
        using var anyone = Client();
        var url = await SignAsync(new SignRequest("PUT", "a", 60, MaxLength: 10, ContentType: "text/plain; charset=utf-8", IfNew: true));

        using (var match = new HttpRequestMessage(HttpMethod.Put, url) { Content = Text("x"), Headers = { { "If-Match", "*" } } })
            Assert.Equal(HttpStatusCode.BadRequest, await Status(anyone.SendAsync(match)));
        Assert.Equal(HttpStatusCode.Created, await Status(anyone.PutAsync(url, Text("first"))));
        Assert.Equal(HttpStatusCode.PreconditionFailed, await Status(anyone.PutAsync(url, Text("second"))));
        Assert.Equal(HttpStatusCode.PreconditionFailed, await Status(anyone.PutAsync(url, Text("first"))));

        // Replacing it with a key, as a server does that cleans what was uploaded, doesn't open it again.
        await _admin.PutAsync($"{Shop}/files/a", Text("clean"));
        Assert.Equal(HttpStatusCode.PreconditionFailed, await Status(anyone.PutAsync(url, Text("dirty"))));
        Assert.Equal("clean", await _admin.GetStringAsync($"{Shop}/files/a"));

        // Every way to leave it out, or to hide it in another value.
        var type = Uri.EscapeDataString("text/plain; charset=utf-8");
        foreach (var changed in new[]
                 {
                     url.Replace("&new=1", ""), url.Replace("&new=1", "&new="), url.Replace("&new=1", "&new=0"), url.Replace("&new=1", "&version=new"),
                     url.Replace("&new=1", "&version=%0Anew"), url.Replace("&new=1", "").Replace(type, type + "%0A%0Anew"),
                 })
        {
            Assert.NotEqual(url, changed);
            Assert.Equal(HttpStatusCode.Forbidden, await Status(anyone.PutAsync(changed, Text("dirty"))));
        }

        // Without it, all is as before.
        var plain = await SignAsync(new SignRequest("PUT", "a", 60));
        Assert.DoesNotContain("new=", plain);
        Assert.Equal(HttpStatusCode.OK, await Status(anyone.PutAsync(plain, Text("again"))));
        Assert.Equal(HttpStatusCode.Forbidden, await Status(anyone.PutAsync(plain + "&new=1", Text("x"))));
    }

    [Fact]
    public async Task The_signed_version_can_not_be_hidden_in_another_value()
    {
        (await _admin.PatchAsync(Shop, JsonContent.Create(new UpdateProject(Versions: new VersionSettings(30)), ZefirinJson.Default.UpdateProject))).EnsureSuccessStatusCode();
        await _admin.PutAsync($"{Shop}/files/f", Text("one"));
        await _admin.PutAsync($"{Shop}/files/f", Text("two"));
        var versions = await _admin.GetFromJsonAsync($"{Shop}/versions/f", ZefirinJson.Default.FileVersionList);
        var version = versions!.Files[1].Version;

        using var anyone = Client();
        var old = await SignAsync(new SignRequest("GET", "f", 60, Version: version));
        Assert.Equal("one", await anyone.GetStringAsync(old));
        Assert.Equal(HttpStatusCode.Forbidden, await Status(anyone.GetAsync(old.Replace($"&version={version}", $"&type=%0A{version}"))));
    }

    [Fact]
    public async Task The_client_signs_by_itself_what_the_server_would()
    {
        await RestartAsync(("shop:Keys:app:Secret", AppSecret), ("shop:Keys:app:Scope", "Write"), ("shop:SigningKeys:app", SignSecret));
        var counting = new Counting(_server.Server.CreateHandler());
        await using var services = new ServiceCollection().AddZefirin(o =>
        {
            (o.Url, o.PublicUrl, o.Project, o.Key) = ("http://localhost", "https://files.example.com/base/", "shop", AppSecret);
            (o.SigningKeyId, o.SigningKeySecret, o.Handler) = ("config-app", SignSecret, counting);
        }).BuildServiceProvider();
        var shop = services.GetRequiredService<ZefirinProject>();
        Assert.Same(shop, services.GetRequiredService<ZefirinProject>());
        using var anyone = Client();

        async Task<string> Sign(SignRequest request)
        {
            var signed = await shop.SignAsync(request);
            Assert.InRange(signed.Expires, DateTimeOffset.UtcNow.AddSeconds(request.ExpiresIn - 5), DateTimeOffset.UtcNow.AddSeconds(request.ExpiresIn));
            Assert.StartsWith("https://files.example.com/base/s/shop/", signed.Url);
            return new Uri(signed.Url).PathAndQuery["/base".Length..];
        }

        var upload = await Sign(new SignRequest("PUT", "g/ä 1&2+%.txt", 60, MaxLength: 10, ContentType: "text/plain; charset=utf-8", IfNew: true));
        Assert.Equal(HttpStatusCode.Forbidden, await Status(anyone.PutAsync(upload, new StringContent("x", Encoding.UTF8, "text/html"))));
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, await Status(anyone.PutAsync(upload, Text("much too long"))));
        Assert.Equal(HttpStatusCode.Created, await Status(anyone.PutAsync(upload, Text("signed"))));
        Assert.Equal(HttpStatusCode.PreconditionFailed, await Status(anyone.PutAsync(upload, Text("x"))));

        var download = await Sign(new SignRequest("GET", "g/ä 1&2+%.txt", 60));
        Assert.Equal("signed", await anyone.GetStringAsync(download));
        Assert.Equal("attachment", (await anyone.GetAsync(download + "&download")).Content.Headers.ContentDisposition!.DispositionType);
        var folder = await Sign(new SignRequest("GET", "g/", 60, IsPrefix: true));
        Assert.Equal("signed", await anyone.GetStringAsync(folder.Replace("/g/?", "/g/%C3%A4%201%262%2B%25.txt?")));
        Assert.Equal(1, counting.Requests); // For the project's ID.

        await Assert.ThrowsAsync<ArgumentException>(() => shop.SignAsync(new SignRequest("DELETE", "a", 60)));
        await Assert.ThrowsAsync<ArgumentException>(() => shop.SignAsync(new SignRequest("GET", "a", 0)));
        await Assert.ThrowsAsync<ArgumentException>(() => shop.SignAsync(new SignRequest("GET", "a", 60, IfNew: true)));
        await Assert.ThrowsAsync<ArgumentException>(() => shop.SignAsync(new SignRequest("PUT", "a", 60, ContentType: "a/b\nc")));

        var info = await shop.ProjectAsync();
        Assert.Equal(("shop", 1, 6L), (info.Slug, info.Files, info.Bytes));

        // On the server, the same key can't sign for as long, and one for a folder needs to know the project's ID.
        var plain = new ZefirinProject(new HttpClient(counting) { BaseAddress = new Uri("http://localhost") }, "shop", AppSecret);
        Assert.Equal(HttpStatusCode.Forbidden, (await Assert.ThrowsAsync<ZefirinException>(() => plain.SignAsync(new SignRequest("GET", "a", 3601)))).Status);
        Assert.EndsWith("signed", await anyone.GetStringAsync(new Uri((await plain.SignAsync(new SignRequest("GET", "g/ä 1&2+%.txt", 60))).Url).PathAndQuery));
        var limited = (await KeyClient(KeyScope.Read, "g/")).DefaultRequestHeaders.Authorization!.Parameter!;
        ZefirinProject Folder(Guid? id) => new(new HttpClient(counting) { BaseAddress = new Uri("http://localhost") }, "shop", limited) { SigningKey = new("config-app", SignSecret), ProjectId = id };
        await Assert.ThrowsAsync<ZefirinException>(() => Folder(null).SignAsync(new SignRequest("GET", "g/x", 60)));
        Assert.Equal("/s/shop/g/x", new Uri((await Folder(info.Id).SignAsync(new SignRequest("GET", "g/x", 60))).Url).AbsolutePath);
    }

    [Fact]
    public void Missing_settings_of_the_client_are_named_at_once()
    {
        void Fails(string name, Action<ZefirinOptions> change)
        {
            var error = Assert.Throws<ArgumentException>(() => new ServiceCollection().AddZefirin(o =>
            {
                (o.Url, o.Project, o.Key) = ("http://localhost", "shop", AppSecret);
                change(o);
            }));
            Assert.Contains($" {name} ", error.Message);
        }

        Fails("Url", o => o.Url = null);
        Fails("Url", o => o.Url = "localhost:8080");
        Fails("PublicUrl", o => o.PublicUrl = "/files");
        Fails("Project", o => o.Project = "");
        Fails("Key", o => o.Key = null);
        Fails("SigningKeySecret", o => o.SigningKeyId = "x");
        Fails("SigningKeyId", o => o.SigningKeySecret = "x");
    }

    [Fact]
    public async Task Projects_and_keys_come_from_the_configuration()
    {
        var own = (await KeyClient(KeyScope.Write)).DefaultRequestHeaders.Authorization!.Parameter!;
        await RestartAsync(
            ("chat:Name", "Chat"), ("chat:Keys:app:Secret", AppSecret), ("chat:Keys:app:Scope", "Write"), ("chat:SigningKeys:app", SignSecret),
            ("shop:Keys:reader:Secret", Other), ("shop:Keys:reader:Prefix", "a/"));

        Assert.Equal("Chat", (await _admin.GetFromJsonAsync("/v1/projects/chat", ZefirinJson.Default.ProjectInfo))!.Name);
        Assert.Equal(HttpStatusCode.Created, await Put(AppSecret, "a", "chat"));
        Assert.Equal(HttpStatusCode.Forbidden, await Put(AppSecret, "a"));
        Assert.Equal(HttpStatusCode.Forbidden, await Put(Other, "a/b")); // Only Read, as nothing else was said.
        Assert.Equal(HttpStatusCode.NotFound, await Status(Client(Other).GetAsync($"{Shop}/files/a/b")));
        Assert.Equal(HttpStatusCode.Forbidden, await Status(Client(Other).GetAsync($"{Shop}/files/b")));
        Assert.Equal(HttpStatusCode.Created, await Put(own, "own"));
        var key = Assert.Single((await _admin.GetFromJsonAsync("/v1/projects/chat/keys", ZefirinJson.Default.IReadOnlyListKeyInfo))!);
        Assert.Equal(("config-app", "app", KeyScope.Write), (key.Id, key.Name, key.Scope));

        // Starting again changes nothing, not even the name if someone changed it.
        await _admin.PatchAsync("/v1/projects/chat", JsonContent.Create(new UpdateProject(Name: "Talk"), ZefirinJson.Default.UpdateProject));
        await StopAsync();
        Start();
        Assert.Equal("Talk", (await _admin.GetFromJsonAsync("/v1/projects/chat", ZefirinJson.Default.ProjectInfo))!.Name);
        Assert.Equal(key, Assert.Single((await _admin.GetFromJsonAsync("/v1/projects/chat/keys", ZefirinJson.Default.IReadOnlyListKeyInfo))!));

        // Another secret, and one that moved to another project.
        await RestartAsync(("chat:Keys:app:Secret", Other), ("chat:Keys:app:Scope", "Write"), ("shop:Keys:app:Secret", AppSecret), ("shop:Keys:app:Scope", "Write"));
        Assert.Equal(HttpStatusCode.Created, await Put(Other, "b", "chat"));
        Assert.Equal(HttpStatusCode.Forbidden, await Put(AppSecret, "b", "chat"));
        Assert.Equal(HttpStatusCode.Created, await Put(AppSecret, "b"));
        var signing = await _admin.GetFromJsonAsync("/v1/projects/chat/signing-keys", ZefirinJson.Default.IReadOnlyListSigningKeyInfo);
        Assert.DoesNotContain(signing!, k => k.Id.StartsWith("config-"));

        // All gone from the configuration: the keys too, but no project, file or other key.
        await RestartAsync();
        Assert.Equal(HttpStatusCode.Unauthorized, await Put(Other, "c", "chat"));
        Assert.Equal(HttpStatusCode.Unauthorized, await Put(AppSecret, "c"));
        Assert.Equal("x", await _admin.GetStringAsync("/v1/projects/chat/files/b"));
        Assert.Equal(HttpStatusCode.Created, await Put(own, "c"));
    }

    [Fact]
    public async Task A_configuration_that_is_not_valid_changes_nothing()
    {
        var own = (await KeyClient(KeyScope.Write)).DefaultRequestHeaders.Authorization!.Parameter!;
        await StopAsync();
        (string, string?)[][] wrong =
        [
            [("Not a slug:Name", "x")],
            [("new:Keys:app:Secret", "short")],
            [("new:Keys:app:Scope", "Write")],
            [("new:Keys:App 1:Secret", AppSecret)],
            [("new:Keys:app:Secret", AppSecret + "ä")],
            [("new:Keys:app:Secret", AppSecret), ("new:Keys:app:Scope", "Everything")],
            [("new:Keys:app:Secret", AppSecret), ("new:Keys:app:Scope", "Admin"), ("new:Keys:app:Prefix", "a/")],
            [("new:Keys:app:Secret", AppSecret), ("new:Keys:app2:Secret", AppSecret)],
            [("new:Keys:app:Secret", own)],
            [("new:SigningKeys:app", "short")],
        ];
        foreach (var settings in wrong)
        {
            var error = await Assert.ThrowsAnyAsync<Exception>(() => RestartAsync(settings));
            Assert.Contains("Zefirin:Projects:", error.ToString());
        }

        await RestartAsync();
        Assert.Equal("shop", Assert.Single(_server.Services.GetRequiredService<Catalog>().Projects).Slug);
        Assert.Equal(HttpStatusCode.Created, await Put(own, "a"));
    }
}
