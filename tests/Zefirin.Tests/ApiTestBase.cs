using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text;
using Zefirin.Contracts;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;

namespace Zefirin.Tests;

/// <summary>
/// A running server with an empty project "shop". It runs inside the test process, or as a program of its own if
/// ZEFIRIN_TEST_SERVER is the path of one, such as one made with Native AOT. Tests that look inside it fail then and say so.
/// </summary>
public abstract class ApiTestBase : IAsyncLifetime
{
    protected readonly string _root = Directory.CreateTempSubdirectory("zefirin-api-").FullName;
    private static readonly string? External = Environment.GetEnvironmentVariable("ZEFIRIN_TEST_SERVER") is { Length: > 0 } path ? path : null;
    private WebApplicationFactory<Program>? _factory;
    private Process? _process;
    private Uri? _address;

    protected WebApplicationFactory<Program> _server => _factory ?? throw new NotSupportedException("This test looks inside the server, which is a program of its own.");

    /// <summary>To make things faster than usual, where that is possible: null if the server is a program of its own.</summary>
    protected T? Inside<T>() where T : class => _factory?.Services.GetRequiredService<T>();

    protected HttpClient _admin = null!;
    protected int _copies = 1;
    protected string? _abandoned;
    protected readonly Dictionary<string, string?> _settings = [];
    protected Action<IServiceCollection> _replace = _ => { };

    public async Task InitializeAsync()
    {
        Start();
        (await _admin.PostAsJsonAsync("/v1/projects", new CreateProject("shop", "Shop"))).EnsureSuccessStatusCode();
    }

    public virtual async Task DisposeAsync()
    {
        await StopAsync();
        Directory.Delete(_root, recursive: true);
    }

    protected async Task StopAsync()
    {
        if (_factory is not null) await _factory.DisposeAsync();
        if (_process is not null)
        {
            _process.Kill(entireProcessTree: true); // As in a crash: there is no simple way to ask it to stop on Windows.
            await _process.WaitForExitAsync();
            _process.Dispose();
        }

        // The program closes the storage a moment after the host has stopped.
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                foreach (var drive in new[] { "d0", "d1" }.Where(d => File.Exists(Path.Combine(_root, d, "drive.lock"))))
                    await File.Open(Path.Combine(_root, drive, "drive.lock"), FileMode.Open, FileAccess.ReadWrite, FileShare.None).DisposeAsync();
                return;
            }
            catch (IOException) when (attempt < 100)
            {
                await Task.Delay(50);
            }
        }
    }

    protected void Start()
    {
        var settings = new Dictionary<string, string?>(_settings)
        {
            ["Zefirin:Drives:0"] = Path.Combine(_root, "d0"),
            ["Zefirin:Drives:1"] = Path.Combine(_root, "d1"),
            ["Zefirin:Storage:MinFreeBytes"] = "0",
            ["Zefirin:Storage:Copies"] = $"{_copies}",
            ["Zefirin:Storage:MaintenanceInterval"] = _copies > 1 ? "00:00:00.1" : "00:01:00",
            ["Zefirin:Storage:CopyAgainAfter"] = "00:00:00",
            ["Zefirin:Storage:AbandonDrives:0"] = _abandoned,
            ["Zefirin:Images:Workers"] = "2",
            ["Logging:LogLevel:Default"] = "Warning", // Otherwise every test shows a server starting and stopping.
        };
        if (External is not null) StartProgram(External, settings);
        else
        {
            settings["Zefirin:Images:WorkerPath"] = ProgramPath("Zefirin.ImageWorker");
            settings["Zefirin:DashboardPath"] = Path.Combine(AppContext.BaseDirectory.Replace(Path.Combine("tests", "Zefirin.Tests"), Path.Combine("src", "Zefirin.Server")), "dashboard");
            _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(host => settings.Aggregate(host, (h, s) => h.UseSetting(s.Key, s.Value)).UseEnvironment("Testing").ConfigureTestServices(_replace));
            _factory.CreateClient(); // Starts it, which creates the admin key.
        }

        _admin = Client(File.ReadAllText(new[] { "d0", "d1" }.Select(d => Path.Combine(_root, d, "meta", "admin.key")).First(File.Exists)));
    }

    private void StartProgram(string path, Dictionary<string, string?> settings)
    {
        using (var free = new TcpListener(IPAddress.Loopback, 0))
        {
            free.Start();
            _address = new Uri($"http://127.0.0.1:{((IPEndPoint)free.LocalEndpoint).Port}");
        }

        var start = new ProcessStartInfo(path) { WorkingDirectory = Path.GetDirectoryName(path), CreateNoWindow = true };
        foreach (var (name, value) in settings.Where(s => s.Value is not null)) start.Environment[name.Replace(":", "__")] = value;
        start.Environment["ASPNETCORE_ENVIRONMENT"] = "Testing";
        start.Environment["ASPNETCORE_URLS"] = _address.OriginalString;
        _process = Process.Start(start)!;
        using var http = new HttpClient();
        for (var attempt = 0; ; attempt++)
        {
            if (_process.HasExited) throw new InvalidOperationException($"The server ended with {_process.ExitCode}.");
            try
            {
                using var response = http.Send(new HttpRequestMessage(HttpMethod.Get, new Uri(_address, "health")));
                return;
            }
            catch (HttpRequestException) when (attempt < 200)
            {
                Thread.Sleep(50);
            }
        }
    }

    private static string ProgramPath(string name) =>
        Path.Combine(AppContext.BaseDirectory.Replace(Path.Combine("tests", "Zefirin.Tests"), Path.Combine("src", name)), name);

    protected HttpClient Client(string? key = null, bool redirect = true)
    {
        var client = _factory?.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = redirect })
            ?? new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = redirect, UseCookies = false }) { BaseAddress = _address };
        if (key is not null) client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", key);
        return client;
    }

    protected async Task<HttpClient> KeyClient(KeyScope scope, string? prefix = null)
    {
        var response = await _admin.PostAsync("/v1/projects/shop/keys", JsonContent.Create(new CreateKey("test", scope, prefix), ZefirinJson.Default.CreateKey));
        var created = await response.Content.ReadFromJsonAsync(ZefirinJson.Default.CreatedKey);
        return Client(created!.Secret);
    }

    protected string DatabasePath(string drive) => Path.Combine(_root, drive, "meta", "zefirin.db");

    /// <summary>First column of what a query finds in the database of a drive.</summary>
    protected List<string> Query(string drive, string sql)
    {
        using var connection = new SqliteConnection($"Data Source={DatabasePath(drive)};Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        using var reader = command.ExecuteReader();
        var rows = new List<string>();
        while (reader.Read()) rows.Add(reader.GetValue(0).ToString()!);
        return rows;
    }

    protected static StringContent Text(string text) => new(text, Encoding.UTF8, "text/plain");

    protected static async Task<HttpStatusCode> Status(Task<HttpResponseMessage> request) => (await request).StatusCode;
}
