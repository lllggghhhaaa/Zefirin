using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using Zefirin.Contracts;
using Zefirin.Server;
using Microsoft.Extensions.DependencyInjection;

namespace Zefirin.Tests;

public sealed class SecretTests : ApiTestBase
{
    private const string Shop = "/v1/projects/shop";
    private static readonly string Key = new('k', 32), Other = new('o', 32);

    // All bytes of the files, so also what SQLite only marked as free.
    private string Stored() => string.Concat(Directory.GetFiles(_root, "zefirin.db*", SearchOption.AllDirectories).Where(f => !f.EndsWith("-shm")).Select(f =>
    {
        using var file = new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(file, System.Text.Encoding.Latin1);
        return reader.ReadToEnd();
    })).Replace("\\u002B", "+");

    private Project Shop0 => _server.Services.GetRequiredService<Catalog>().Find("shop")!;

    [Fact]
    public async Task Secrets_are_encrypted_with_the_key_and_only_with_it()
    {
        Connection[] connections =
        [
            new S3Connection("http://localhost:1", "r", "bucket", "id", "visible-secret-1"),
            new AzureConnection("account", "container", Convert.ToBase64String("visible-secret-2"u8)),
            new SftpConnection("localhost", "me", Password: "visible-secret-3"),
        ];
        // A type added later must be in the test above, so that its secret is looked for.
        Assert.Equal(typeof(Connection).Assembly.GetTypes().Count(t => t.IsSubclassOf(typeof(Connection))), connections.Length);
        for (var i = 0; i < connections.Length; i++)
            (await _admin.PutAsync($"{Shop}/connections/c{i}", JsonContent.Create(connections[i], ZefirinJson.Default.Connection))).EnsureSuccessStatusCode();
        using var rsa = RSA.Create(2048);
        var pem = rsa.ExportPkcs8PrivateKeyPem();
        (await _admin.PutAsync($"{Shop}/connections/key", JsonContent.Create(new SftpConnection("localhost", "me", PrivateKey: pem), ZefirinJson.Default.Connection))).EnsureSuccessStatusCode();
        (await _admin.PutAsync($"{Shop}/webhooks/w", JsonContent.Create(new WebhookSettings("http://localhost:1/"), ZefirinJson.Default.WebhookSettings))).EnsureSuccessStatusCode();
        (await _admin.PutAsync($"{Shop}/cdn", JsonContent.Create(new CdnSettings(CdnType.Purge, "http://localhost:1", Token: "visible-secret-4"), ZefirinJson.Default.CdnSettings))).EnsureSuccessStatusCode();
        string[] secrets = ["visible-secret-1", Convert.ToBase64String("visible-secret-2"u8), "visible-secret-3", "visible-secret-4", pem.Split('\n')[1].Trim(), Shop0.SigningKeys[0].Secret, Shop0.Webhooks!["w"].Secret];
        var before = Shop0;
        Assert.All(secrets, s => Assert.Contains(s, Stored()));

        async Task Restart(string? key, string? old = null)
        {
            await StopAsync();
            (_settings["Zefirin:SecretsKey"], _settings["Zefirin:OldSecretsKey"]) = (key, old);
            Start();
            await _admin.GetAsync(Shop);
        }

        void Same()
        {
            Assert.Equal(before.SigningKeys, Shop0.SigningKeys);
            Assert.Equal(before.Webhooks!["w"].Secret, Shop0.Webhooks!["w"].Secret);
            Assert.Equal(before.Cdn, Shop0.Cdn);
            foreach (var (name, connection) in before.Connections!) Assert.Equal(connection, Shop0.Connections![name]);
        }

        await Restart(Key);
        Same();
        Assert.All(secrets, s => Assert.DoesNotContain(s, Stored()));
        Assert.Contains("\"shop\"", Stored());
        await Restart(Key);
        Same();
        await Restart(Other, Key);
        Same();
        await Restart(Other);
        Same();

        await StopAsync();
        var encrypted = Stored();
        foreach (var wrong in new[] { null, Key, "short" })
        {
            _settings["Zefirin:SecretsKey"] = wrong;
            Assert.ThrowsAny<Exception>(Start);
            Assert.Equal(encrypted, Stored());
        }

        _settings["Zefirin:SecretsKey"] = Other;
        Start();
        await _admin.GetAsync(Shop);
        Same();
        await Restart(null, Other);
        Same();
        Assert.All(secrets, s => Assert.Contains(s, Stored()));
    }

    [Fact]
    public async Task The_admin_key_can_come_from_the_settings()
    {
        await StopAsync();
        foreach (var file in Directory.GetFiles(_root, "admin.key", SearchOption.AllDirectories)) File.Move(file, file + ".old");
        _settings["Zefirin:AdminKey"] = new string('a', 32);
        try
        {
            Start();
        }
        catch (InvalidOperationException)
        {
            // The base class reads the file, which must not be there.
        }

        using var client = Client();
        Assert.Equal(HttpStatusCode.Unauthorized, await Status(client.GetAsync("/v1/projects")));
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", new string('a', 32));
        Assert.Equal(HttpStatusCode.OK, await Status(client.GetAsync("/v1/projects")));
        Assert.Empty(Directory.GetFiles(_root, "admin.key", SearchOption.AllDirectories));
    }
}
