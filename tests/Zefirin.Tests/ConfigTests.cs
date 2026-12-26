using System.Net;
using System.Net.Http.Json;
using System.Text;
using Zefirin.Contracts;

namespace Zefirin.Tests;

public sealed class ConfigTests : ApiTestBase
{
    private const string Shop = "/v1/projects/shop";

    private static readonly ProjectConfig Full = new(
        "The shop", ["img/"], new VersionSettings(30, 5), new ProjectLimits(1000), [new PathRule("img/", 500, ["image/*"])],
        new Dictionary<string, ImagePreset> { ["small"] = new(100) }, new OriginSettings("old", "o/", ""), new ColdSettings("old", 10, "c/", ""),
        new Dictionary<string, BackupSettings> { ["nightly"] = new("old", BackupInterval.Daily, "", "b/", 3) });

    private static Task<HttpResponseMessage> Put(HttpClient client, ProjectConfig config, string query = "") =>
        client.PutAsync($"{Shop}/config{query}", JsonContent.Create(config, ZefirinJson.Default.ProjectConfig));

    private static async Task<ConfigResult> Result(HttpResponseMessage response) =>
        (await response.EnsureSuccessStatusCode().Content.ReadFromJsonAsync(ZefirinJson.Default.ConfigResult))!;

    private Task<string> Text() => _admin.GetStringAsync($"{Shop}/config");

    private async Task Connect() => (await _admin.PutAsync($"{Shop}/connections/old",
        JsonContent.Create(new S3Connection("http://127.0.0.1:1", "eu", "bucket", "id", "very-secret"), ZefirinJson.Default.Connection))).EnsureSuccessStatusCode();

    [Fact]
    public async Task All_settings_are_read_and_applied_as_one_document()
    {
        await Connect();
        var before = await Text();
        string[] all = ["name", "publicPaths", "versions", "limits", "rules", "presets", "origin", "cold", "backups"];

        Assert.Equal(all.Order(), (await Result(await Put(_admin, Full, "?dryRun=true"))).Changes.Order());
        Assert.Equal(before, await Text());

        Assert.Equal(all.Order(), (await Result(await Put(_admin, Full))).Changes.Order());
        var info = (await _admin.GetFromJsonAsync(Shop, ZefirinJson.Default.ProjectInfo))!;
        Assert.Equal(("The shop", 30, 1000L, 100, "old", "old"), (info.Name, info.Versions!.KeepDays, info.Limits.MaxBytes, info.Presets["small"].Width, info.Origin!.Connection, info.Cold!.Settings!.Connection));
        Assert.Equal("nightly", (await _admin.GetFromJsonAsync($"{Shop}/backups", ZefirinJson.Default.IReadOnlyListBackupInfo))!.Single().Name);

        // What it gives can be sent back, and holds no secret.
        var after = await Text();
        Assert.DoesNotContain("very-secret", after);
        Assert.DoesNotContain("null", after);
        var again = await _admin.PutAsync($"{Shop}/config", new StringContent(after, Encoding.UTF8, "application/json"));
        Assert.Empty((await Result(again)).Changes);

        // What is missing is turned off, but the name stays.
        await Result(await Put(_admin, new ProjectConfig()));
        info = (await _admin.GetFromJsonAsync(Shop, ZefirinJson.Default.ProjectInfo))!;
        Assert.Equal(("The shop", null, null, 0, 0), (info.Name, info.Versions, info.Origin, info.Presets.Count, info.PublicPaths.Count));
        Assert.Single((await _admin.GetFromJsonAsync($"{Shop}/connections", ZefirinJson.Default.IReadOnlyListProjectConnection))!);
    }

    [Fact]
    public async Task Nothing_is_changed_if_a_part_is_not_valid()
    {
        await Connect();
        var before = await Text();
        ProjectConfig[] wrong =
        [
            Full with { Name = " " }, Full with { PublicPaths = ["/x"] }, Full with { Versions = new VersionSettings(-1) }, Full with { Limits = new ProjectLimits(-1) },
            Full with { Presets = new Dictionary<string, ImagePreset> { ["Not a slug"] = new(100) } }, Full with { Presets = new Dictionary<string, ImagePreset> { ["a"] = new(0) } },
            Full with { Origin = new OriginSettings("none") }, Full with { Cold = new ColdSettings("old", -1) },
            Full with { Backups = new Dictionary<string, BackupSettings> { ["a"] = new("old", BackupInterval.Daily, Hour: 24) } },
        ];
        foreach (var config in wrong) Assert.Equal(HttpStatusCode.BadRequest, (await Put(_admin, config)).StatusCode);
        foreach (var text in new[] { "", "null", "[]", """{"preset": {}}""", """{"presets": {"a": null}}""", """{"origin": {}}""", """{"rules": [null]}""" })
            Assert.Equal(HttpStatusCode.BadRequest, (await _admin.PutAsync($"{Shop}/config", new StringContent(text, Encoding.UTF8, "application/json"))).StatusCode);
        Assert.Equal(before, await Text());
    }

    [Fact]
    public async Task Limits_need_the_servers_admin_key()
    {
        var project = await KeyClient(KeyScope.Admin);
        Assert.Equal(HttpStatusCode.Forbidden, (await Put(project, new ProjectConfig(Limits: new ProjectLimits(5)))).StatusCode);
        Assert.Equal(["publicPaths"], (await Result(await Put(project, new ProjectConfig(PublicPaths: ["a/"])))).Changes);
        Assert.Equal(HttpStatusCode.Forbidden, (await (await KeyClient(KeyScope.Write)).GetAsync($"{Shop}/config")).StatusCode);
    }
}
