using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Zefirin.Contracts;
using Zefirin.Server;
using Zefirin.Server.Updates;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Zefirin.Tests;

/// <summary>Releases as GitHub would offer them, signed with a key of their own.</summary>
internal sealed class FakeGitHub : IDisposable
{
    private readonly HttpListener _listener = new();
    private readonly ECDsa _key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    public string Url { get; } = $"http://127.0.0.1:{FreePort()}/";
    public Dictionary<string, byte[]> Files { get; } = [];
    public int Requests;

    public FakeGitHub()
    {
        _listener.Prefixes.Add(Url);
        _listener.Start();
        _ = AnswerAsync();
    }

    public UpdateOptions Options => new() { Source = Url + "latest", PublicKey = _key.ExportSubjectPublicKeyInfoPem() };

    public static int FreePort()
    {
        using var free = new TcpListener(IPAddress.Loopback, 0);
        free.Start();
        return ((IPEndPoint)free.LocalEndpoint).Port;
    }

    public void Publish(string version, byte[]? download = null, int database = 1)
    {
        Files.Clear();
        var name = $"zefirin-{version}-{Releases.System}{(OperatingSystem.IsWindows() ? ".zip" : ".tar.gz")}";
        Files[name] = download ?? [1, 2, 3];
        var manifest = new ReleaseManifest(version, database, 1, [new ReleaseFile(name, Files[name].Length, Convert.ToHexStringLower(SHA256.HashData(Files[name])))]);
        Files[Releases.ManifestName] = JsonSerializer.SerializeToUtf8Bytes(manifest, UpdateJson.Default.ReleaseManifest);
        Files[Releases.SignatureName] = Encoding.ASCII.GetBytes(Convert.ToBase64String(_key.SignData(Files[Releases.ManifestName], HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence)));
    }

    private async Task AnswerAsync()
    {
        try
        {
            while (true)
            {
                var http = await _listener.GetContextAsync();
                Interlocked.Increment(ref Requests);
                var name = http.Request.Url!.AbsolutePath[1..];
                var body = name == "latest"
                    ? JsonSerializer.SerializeToUtf8Bytes(new { tag_name = "v-test", html_url = "https://example.com/notes", body = "Better <b>things</b>", published_at = "2026-12-01T00:00:00Z", assets = Files.Keys.Select(f => new { name = f, browser_download_url = Url + f }) })
                    : Files.GetValueOrDefault(name);
                http.Response.StatusCode = body is null ? 404 : 200;
                await http.Response.OutputStream.WriteAsync(body ?? []);
                http.Response.Close();
            }
        }
        catch (Exception e) when (e is HttpListenerException or ObjectDisposedException)
        {
            // The test is over.
        }
    }

    public void Dispose()
    {
        _listener.Close();
        _key.Dispose();
    }
}

/// <summary>Real servers, but without the operating system's services.</summary>
internal sealed class ProcessServices(string settings) : ServerServices, IDisposable
{
    private string? _folder;
    private Process? _process;
    public List<string> Log { get; } = [];

    /// <summary>Versions that end at once, whatever they are.</summary>
    public HashSet<string> Broken { get; } = [];

    public override void Start()
    {
        Log.Add($"start {Path.GetFileName(_folder)}");
        if (Broken.Contains(Path.GetFileName(_folder)!)) return;
        var start = new ProcessStartInfo(Path.Combine(_folder!, Zefirin.Server.Updates.Updater.ProgramName), ["--settings", settings]) { CreateNoWindow = true, WorkingDirectory = Path.GetTempPath() };
        _process = Process.Start(start)!;
    }

    public override void Stop()
    {
        Log.Add("stop");
        Dispose();
    }

    public override bool IsRunning() => _process is { HasExited: false };

    public override void Use(string folder) => _folder = folder;

    public override void StartUpdater() => Log.Add("updater");

    public void Dispose()
    {
        if (_process is null) return;
        _process.Kill(entireProcessTree: true);
        _process.WaitForExit();
        _process.Dispose();
        _process = null;
    }
}

public sealed class UpdaterTests : IDisposable
{
    private const string Old = "0.0.1", New = "99.0.0";

    private readonly string _root = Directory.CreateTempSubdirectory("zefirin-update-").FullName;
    private readonly FakeGitHub _gitHub = new();
    private readonly ProcessServices _services;
    private readonly Installation _installation;
    private readonly Uri _address = new($"http://127.0.0.1:{FakeGitHub.FreePort()}");
    private readonly List<string> _log = [];

    public UpdaterTests()
    {
        var settings = Path.Combine(_root, "etc", "settings.json");
        Directory.CreateDirectory(Path.GetDirectoryName(settings)!);
        File.WriteAllText(settings, $$"""{ "Urls": "{{_address.OriginalString}}", "Logging": { "LogLevel": { "Default": "Warning" } }, "Zefirin": { "Drives": [ "../data" ], "Storage": { "MinFreeBytes": 0 } } }""");
        _services = new ProcessServices(settings);
        _installation = new Installation(_root, Old, _services);
        Directory.CreateDirectory(_installation.Versions);
        Directory.CreateDirectory(_installation.Requests);
    }

    public void Dispose()
    {
        _services.Dispose();
        _gitHub.Dispose();
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                Directory.Delete(_root, recursive: true);
                return;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException && attempt < 50)
            {
                Thread.Sleep(100); // Windows lets go of ended programs a little later.
            }
        }
    }

    /// <summary>The server as it was built for the tests, without what isn't needed to start.</summary>
    private static void CopyProgram(string to)
    {
        var from = Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory.Replace(Path.Combine("tests", "Zefirin.Tests"), Path.Combine("src", "Zefirin.Server")));
        foreach (var file in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories))
        {
            var name = Path.GetRelativePath(from, file);
            if (name.StartsWith("image-worker") || name.StartsWith("dashboard") || name.StartsWith("win-x64") || name.EndsWith(".pdb")) continue;
            var target = Path.Combine(to, name);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target);
        }
    }

    private byte[] Pack(Action<string>? change = null)
    {
        var folder = Path.Combine(_root, "pack", "zefirin");
        CopyProgram(folder);
        change?.Invoke(folder);
        using var packed = new MemoryStream();
        if (OperatingSystem.IsWindows()) ZipFile.CreateFromDirectory(folder, packed, CompressionLevel.Fastest, includeBaseDirectory: true);
        else
            using (var gzip = new GZipStream(packed, CompressionLevel.Fastest, leaveOpen: true)) TarFile.CreateFromDirectory(folder, gzip, includeBaseDirectory: true);
        Directory.Delete(Path.Combine(_root, "pack"), recursive: true);
        return packed.ToArray();
    }

    private async Task<UpdateStatus?> Update(string version = New)
    {
        using var releases = new Releases(_gitHub.Options);
        return await new Updater(_installation, releases, _address, _log.Add) { Probation = TimeSpan.FromMilliseconds(500), Patience = TimeSpan.FromSeconds(60) }.RunAsync(version, default);
    }

    private async Task StartOld()
    {
        CopyProgram(_installation.FolderOf(Old));
        _services.Use(_installation.FolderOf(Old));
        _services.Start();
        using var releases = new Releases(_gitHub.Options);
        Assert.True(await new Updater(_installation, releases, _address, _log.Add) { Probation = TimeSpan.Zero }.AnswersAsync());
        using var http = Admin();
        (await http.PostAsJsonAsync("/v1/projects", new CreateProject("shop", null))).EnsureSuccessStatusCode();
        (await http.PutAsync("/v1/projects/shop/files/a", new StringContent("kept"))).EnsureSuccessStatusCode();
    }

    private HttpClient Admin()
    {
        var http = new HttpClient { BaseAddress = _address };
        http.DefaultRequestHeaders.Authorization = new("Bearer", File.ReadAllText(Path.Combine(_root, "data", "meta", "admin.key")).Trim());
        return http;
    }

    private async Task<string> Stored()
    {
        using var http = Admin();
        return await http.GetStringAsync("/v1/projects/shop/files/a");
    }

    private string[] Installed() => [.. Directory.EnumerateFileSystemEntries(_installation.Versions).Select(p => Path.GetFileName(p)!).Order(StringComparer.Ordinal)];

    [Fact]
    public async Task A_new_version_takes_over()
    {
        await StartOld();
        _gitHub.Publish(New, Pack());
        var status = await Update();
        Assert.Equal((UpdateState.Completed, New, Old, null), (status!.State, status.Version, status.From, status.Error));
        Assert.Equal(status, _installation.Status());
        Assert.Equal(["start 0.0.1", "stop", "start 99.0.0"], _services.Log);
        Assert.Equal("kept", await Stored());
        Assert.Equal(OperatingSystem.IsWindows() ? [Old, New] : [New], Installed()); // There, "clean-up" removes it later.
        if (!OperatingSystem.IsWindows()) Assert.Equal(UnixFileMode.None, File.GetUnixFileMode(Path.Combine(_installation.FolderOf(New), Updater.ProgramName)) & (UnixFileMode.GroupWrite | UnixFileMode.OtherWrite));
    }

    [Fact]
    public async Task The_old_version_comes_back_if_the_new_one_does_not_start()
    {
        await StartOld();
        _gitHub.Publish(New, Pack(folder => File.WriteAllText(Path.Combine(folder, "appsettings.json"), """{ "Zefirin": { "Storage": { "CompressionLevel": 99 } } }""")));
        var status = await Update();
        Assert.Equal(UpdateState.Failed, status!.State);
        Assert.Contains("0.0.1 runs again", status.Error);
        Assert.Equal(["start 0.0.1", "stop", "start 99.0.0", "stop", "start 0.0.1"], _services.Log);
        Assert.Equal("kept", await Stored());
        Assert.Equal([Old], Installed());
    }

    [Fact]
    public async Task The_new_version_stays_if_the_old_one_can_not_read_the_data_any_more()
    {
        Directory.CreateDirectory(_installation.FolderOf(Old));
        _services.Broken.UnionWith([Old, New]);
        _gitHub.Publish(New, Pack());
        var status = await Update();
        Assert.Equal(UpdateState.Failed, status!.State);
        Assert.Contains("99.0.0 stays installed", status.Error);
        Assert.Equal("start 99.0.0", _services.Log[^1]);
        Assert.Equal([Old, New], Installed());
    }

    [Fact]
    public async Task Nothing_is_stopped_for_what_is_not_a_genuine_newer_release()
    {
        Directory.CreateDirectory(_installation.FolderOf(Old));
        async Task Refused(string reason, string version = New)
        {
            var status = await Update(version);
            Assert.Equal(UpdateState.Failed, status!.State);
            Assert.Contains(reason, status.Error);
            Assert.Empty(_services.Log);
            Assert.Equal([Old], Installed());
        }

        var name = $"zefirin-{New}-{Releases.System}{(OperatingSystem.IsWindows() ? ".zip" : ".tar.gz")}";
        _gitHub.Publish(New);
        await Refused("was not stopped"); // Signed, but not an archive.
        _gitHub.Files[name] = [1, 2, 4];
        await Refused("not the file that was signed");
        _gitHub.Files[name] = [1, 2, 3, 4];
        await Refused("not the file that was signed");
        _gitHub.Files.Remove(name);
        await Refused("has no file");

        _gitHub.Publish(New);
        _gitHub.Files[Releases.ManifestName] = Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(_gitHub.Files[Releases.ManifestName]).Replace("99.0.0", "99.0.1"));
        await Refused("signature", "99.0.1");
        _gitHub.Files[Releases.SignatureName] = "x"u8.ToArray();
        await Refused("signature");
        _gitHub.Files.Remove(Releases.SignatureName);
        await Refused("not signed");

        // Genuine, but an old one, perhaps with a known hole.
        _gitHub.Publish("0.0.0");
        await Refused("not newer", "0.0.0");
        await Refused("The newest version is 0.0.0");
        _gitHub.Publish("../../x");
        await Refused("not a version", "../../x");
    }

    [Fact]
    public async Task Requests_name_a_version_and_nothing_else()
    {
        Assert.Null(_installation.TakeRequest());
        Assert.Null(_installation.Status());
        _installation.Request(New);
        Assert.Equal((UpdateState.Waiting, New), (_installation.Status()!.State, _installation.Status()!.Version));
        Assert.Equal(New, _installation.TakeRequest());
        Assert.Null(_installation.TakeRequest());
        foreach (var wrong in new[] { "", "../1.2.3", "1.2", "1.2.3.4", "01.2.3", "1.2.3 --x", new string('1', 100_000) })
        {
            _installation.Request(wrong);
            Assert.Throws<UpdateException>(() => _installation.TakeRequest());
            Assert.Null(_installation.TakeRequest()); // Or it would start for ever.
        }

        using (_installation.TryLock())
        {
            _installation.Write(new UpdateStatus(New, Old, UpdateState.Installing, DateTimeOffset.UtcNow));
            Assert.Equal(UpdateState.Installing, _installation.Status()!.State);
            Assert.Null(await Update());
        }

        // Its process has ended without finishing.
        Assert.Equal(UpdateState.Failed, _installation.Status()!.State);
        Assert.Contains("interrupted", _installation.Status()!.Error);
    }

    [Fact]
    public void The_file_with_settings_comes_after_the_programs_own_and_before_the_environment()
    {
        var (own, given) = (Path.Combine(_root, "appsettings.json"), Path.Combine(_root, "etc", "own.json"));
        File.WriteAllText(own, """{ "a": "program", "b": "program", "c": "program" }""");
        File.WriteAllText(given, """{ "b": "file", "c": "file" }""");
        var configuration = new ConfigurationBuilder().AddJsonFile(own).AddInMemoryCollection([new("c", "environment")]);
        configuration.AddSettings(given);
        var built = configuration.Build();
        Assert.Equal(("program", "file", "environment"), (built["a"], built["b"], built["c"]));
        Assert.Throws<FileNotFoundException>(() => configuration.AddSettings(given + "x"));
    }

    [Theory]
    [InlineData("http://127.0.0.1:8080", "http://127.0.0.1:8080/")]
    [InlineData("http://*:80;https://*:443", "http://127.0.0.1/")]
    [InlineData("https://0.0.0.0:8443", "https://127.0.0.1:8443/")]
    [InlineData("http://[::]:5000", "http://[::1]:5000/")]
    [InlineData(null, "http://127.0.0.1:5000/")]
    public void The_server_is_found_by_its_settings(string? urls, string expected) =>
        Assert.Equal(expected, LocalServer.AddressIn(new ConfigurationBuilder().AddInMemoryCollection([new("Urls", urls)]).Build()).AbsoluteUri);
}

public sealed class UpdateApiTests : ApiTestBase
{
    private const string New = "99.0.0";
    private readonly FakeGitHub _gitHub = new();
    private ProcessServices? _services;

    public override async Task DisposeAsync()
    {
        await base.DisposeAsync();
        _gitHub.Dispose();
    }

    private async Task Restart(bool installed)
    {
        await StopAsync();
        _settings["Zefirin:Updates:Source"] = _gitHub.Options.Source;
        _settings["Zefirin:Updates:PublicKey"] = _gitHub.Options.PublicKey;
        _services = new ProcessServices("");
        var installation = new Installation(Path.Combine(_root, "program"), Releases.Current, _services);
        Directory.CreateDirectory(installation.Requests);
        if (installed) _replace = services => services.AddSingleton(new Installed(installation));
        Start();
    }

    private async Task<UpdateInfo> Info(bool check = true) => (await _admin.GetFromJsonAsync($"/v1/updates?check={check}", ZefirinJson.Default.UpdateInfo))!;

    private Task<HttpResponseMessage> Ask(HttpClient client, string version = New, bool confirmed = false) =>
        client.PostAsync("/v1/updates", JsonContent.Create(new StartUpdate(version, confirmed), ZefirinJson.Default.StartUpdate));

    private static async Task<string> Error(Task<HttpResponseMessage> request) => (await (await request).Content.ReadFromJsonAsync(ZefirinJson.Default.ApiError))!.Error;

    [Fact]
    public async Task Only_the_servers_admin_sees_and_starts_updates()
    {
        _gitHub.Publish(New);
        await Restart(installed: true);
        foreach (var (client, status) in new[] { (Client(), HttpStatusCode.Unauthorized), (await KeyClient(KeyScope.Admin), HttpStatusCode.Forbidden) })
        {
            Assert.Equal(status, await Status(client.GetAsync("/v1/updates?check=true")));
            Assert.Equal(status, await Status(Ask(client, confirmed: true)));
        }

        Assert.Equal(0, _gitHub.Requests);
        Assert.Empty(_services!.Log);
    }

    [Fact]
    public async Task The_admin_is_warned_and_has_to_confirm()
    {
        _gitHub.Publish(New, database: Database.NewestFormat + 1);
        await Restart(installed: true);
        var info = await Info(check: false);
        Assert.Equal((Releases.Current, null, null, null, 0), (info.Version, info.Newer, info.Obstacle, info.Status, _gitHub.Requests));

        info = await Info();
        Assert.Equal((New, "Better <b>things</b>", true, null), (info.Newer!.Version, info.Newer.Notes, info.Newer.ChangesData, info.Obstacle));
        Assert.Equal(3, info.Warnings.Count);
        Assert.Contains("can't go back", info.Warnings[0]);
        Assert.Contains("Nothing is copied", info.Warnings[1]);
        Assert.Contains("shop", info.Warnings[2]);
        await Info();
        Assert.Equal(3, _gitHub.Requests); // Remembered for a while.

        Assert.Equal("not_confirmed", await Error(Ask(_admin)));
        Assert.Equal("not_newest", await Error(Ask(_admin, "98.0.0", confirmed: true)));
        Assert.Empty(_services!.Log);
        Assert.Equal(HttpStatusCode.Accepted, await Status(Ask(_admin, confirmed: true)));
        Assert.Equal(["updater"], _services.Log);
        Assert.Equal(New, await File.ReadAllTextAsync(Path.Combine(_root, "program", "requests", "update")));
        Assert.Equal(UpdateState.Waiting, (await Info(check: false)).Status!.State);
        Assert.Equal("running", await Error(Ask(_admin, confirmed: true)));
    }

    [Fact]
    public async Task With_backups_it_says_what_is_copied_and_which_are_not_complete()
    {
        _gitHub.Publish(New, database: Database.NewestFormat + 1);
        await Restart(installed: true);
        await _admin.PutAsync("/v1/projects/shop/connections/copy", JsonContent.Create((Connection)new S3Connection("http://127.0.0.1:1", "auto", "bucket", "a", "b"), ZefirinJson.Default.Connection));
        (await _admin.PutAsync("/v1/projects/shop/backups/daily", JsonContent.Create(new BackupSettings("copy", BackupInterval.Daily), ZefirinJson.Default.BackupSettings))).EnsureSuccessStatusCode();
        var warnings = (await Info()).Warnings;
        Assert.Contains("database with projects and keys is copied", warnings[1]);
        Assert.Contains("not complete for shop", warnings[2]);
    }

    [Fact]
    public async Task Without_an_installation_it_only_tells_what_is_new()
    {
        _gitHub.Publish(New);
        await Restart(installed: false);
        var info = await Info();
        Assert.Equal(New, info.Newer!.Version);
        Assert.NotNull(info.Obstacle);
        Assert.Equal("not_possible", await Error(Ask(_admin, confirmed: true)));

        _gitHub.Publish(Releases.Current);
        await Restart(installed: false);
        Assert.Null((await Info()).Newer);

        _gitHub.Files.Remove(Releases.SignatureName);
        await Restart(installed: false);
        Assert.Equal("updates_unavailable", await Error(_admin.GetAsync("/v1/updates?check=true")));
        _settings["Zefirin:Updates:Enabled"] = "false";
        await Restart(installed: false);
        var before = _gitHub.Requests;
        Assert.Equal(HttpStatusCode.BadGateway, await Status(_admin.GetAsync("/v1/updates?check=true")));
        Assert.Equal(before, _gitHub.Requests);
    }
}
