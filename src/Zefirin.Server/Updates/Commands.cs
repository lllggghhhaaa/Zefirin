using System.Globalization;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Runtime.Versioning;
using Zefirin.Contracts;
using Microsoft.Extensions.Configuration.Json;
using Microsoft.Extensions.Logging.EventLog;

namespace Zefirin.Server.Updates;

/// <summary>What this program can do besides being the server.</summary>
internal static class Commands
{
    /// <summary>The last three are for the updater itself and for making a release.</summary>
    public static readonly string[] Names = ["install", "uninstall", "update", "updater", "clean-up", "manifest"];

    public static async Task<int> RunAsync(string command, string[] args)
    {
        try
        {
            switch (command)
            {
                case "install":
                    var (data, port) = (TakeOption(ref args, "--data"), TakeOption(ref args, "--port"));
                    var yes = TakeFlag(ref args, "--yes");
                    None(args);
                    return await Setup.Create().InstallAsync(data, port, yes);
                case "uninstall":
                    yes = TakeFlag(ref args, "--yes");
                    None(args);
                    return Setup.Create().Uninstall(yes);
                case "update":
                    yes = TakeFlag(ref args, "--yes");
                    None(args);
                    return await UpdateAsync(yes);
                case "updater":
                    return await RunUpdaterAsync();
                case "clean-up":
                    return await CleanUpAsync();
                default:
                    await File.WriteAllBytesAsync(Path.Combine(args[0], Releases.ManifestName), Releases.Describe(args[0]));
                    return 0;
            }
        }
        catch (Exception e) when (e is UpdateException or IOException or UnauthorizedAccessException)
        {
            await Console.Error.WriteLineAsync(e.Message);
            return 1;
        }
    }

    /// <summary>Removes an option and its value from the arguments; null if it is not there.</summary>
    public static string? TakeOption(ref string[] args, string name)
    {
        var at = Array.IndexOf(args, name);
        if (at < 0) return null;
        if (at + 1 == args.Length) throw new UpdateException($"{name} needs a value.");
        var value = args[at + 1];
        args = [.. args[..at], .. args[(at + 2)..]];
        return value;
    }

    private static bool TakeFlag(ref string[] args, string name)
    {
        var count = args.Length;
        args = [.. args.Where(a => a != name)];
        return args.Length < count;
    }

    private static void None(string[] rest)
    {
        if (rest.Length > 0) throw new UpdateException($"Unknown argument: {rest[0]}");
    }

    /// <summary>Asks before something is done.</summary>
    public static bool Confirm(string question, bool yes)
    {
        if (yes) return true;
        if (Console.IsInputRedirected) throw new UpdateException("Add --yes to do it without being asked.");
        Console.Write($"{question} [y/N] ");
        return Console.ReadLine()?.Trim().ToLowerInvariant() is "y" or "yes";
    }

    /// <summary>After appsettings.json, so that environment variables and arguments still come first.</summary>
    public static void AddSettings(this IConfigurationBuilder configuration, string path)
    {
        if (!File.Exists(path)) throw new FileNotFoundException($"There is no settings file '{path}'.", path);
        var source = new JsonConfigurationSource { Path = path };
        source.ResolveFileProvider();
        var last = -1;
        for (var i = 0; i < configuration.Sources.Count; i++)
            if (configuration.Sources[i] is JsonConfigurationSource) last = i;
        configuration.Sources.Insert(last + 1, source);
    }

    /// <summary>A Windows service has no console that anyone sees.</summary>
    public static ILoggingBuilder AddServiceLog(this ILoggingBuilder logging, bool isWindowsService)
    {
        if (isWindowsService && OperatingSystem.IsWindows())
        {
            logging.AddEventLog(NameSource);
            logging.AddFilter<EventLogLoggerProvider>(level => level >= LogLevel.Warning);
        }

        return logging;
    }

    [SupportedOSPlatform("windows")]
    private static void NameSource(EventLogSettings log) => log.SourceName = ServerServices.Server;

    public static IConfiguration ReadSettings(string path)
    {
        var configuration = new ConfigurationBuilder();
        configuration.AddSettings(path);
        try
        {
            return configuration.Build();
        }
        catch (InvalidDataException e)
        {
            throw new UpdateException($"The settings in {path} can't be read: {e.InnerException?.Message ?? e.Message}", e);
        }
    }

    /// <summary>The updater: started by the operating system when the server has left a request, with all rights.</summary>
    private static async Task<int> RunUpdaterAsync()
    {
        using var service = OperatingSystem.IsWindows() && !Environment.UserInteractive ? new WindowsService(ServerServices.Updater) : null;
        using var logs = LoggerFactory.Create(logging => logging.AddServiceLog(service is not null).AddSimpleConsole());
        var logger = logs.CreateLogger("Zefirin.Updater");
        try
        {
            var installation = Installation.Find() ?? throw new UpdateException("This is not an installed version.");
            if (installation.TakeRequest() is not { } version) return 0;
            var settings = ReadSettings(Installation.DefaultSettings);
            var options = new UpdateOptions();
            settings.GetSection("Zefirin:Updates").Bind(options);
            using var releases = new Releases(options);
            var updater = new Updater(installation, releases, LocalServer.AddressIn(settings), message => logger.LogWarning("{Message}", message));
            var status = await updater.RunAsync(version, CancellationToken.None);
            if (status?.State == UpdateState.Completed && OperatingSystem.IsWindows())
            {
                // The new version removes this one once it has ended.
                using var _ = System.Diagnostics.Process.Start(Path.Combine(installation.FolderOf(version), Updater.ProgramName), ["clean-up"]);
            }

            return status?.State == UpdateState.Completed ? 0 : 1;
        }
        catch (Exception e)
        {
            logger.LogError(e, "The update failed");
            return 1;
        }
        finally
        {
            if (OperatingSystem.IsWindows()) service?.Completed();
        }
    }

    private static async Task<int> CleanUpAsync()
    {
        if (Installation.Find() is not { } installation) return 1;
        // The updater, and "update" in a terminal, are still the version from before.
        for (var i = 0; i < 120; i++)
        {
            if (!installation.IsOtherRunning())
            {
                installation.RemoveOthers(installation.Version);
                return 0;
            }

            await Task.Delay(1000);
        }

        return 1; // The next update removes it.
    }

    /// <summary>Does the same as the dashboard's page, through the same API.</summary>
    private static async Task<int> UpdateAsync(bool yes)
    {
        if (!File.Exists(Installation.DefaultSettings)) throw new UpdateException("Zefirin is not installed here. For a container, pull the new image instead.");
        var settings = ReadSettings(Installation.DefaultSettings);
        var key = settings["Zefirin:AdminKey"] is { Length: > 0 } own ? own : await File.ReadAllTextAsync(Setup.AdminKeyPath(settings));
        using var http = LocalServer.Client(LocalServer.AddressIn(settings), LocalServer.HostIn(settings));
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", key.Trim());

        var info = await GetAsync("/v1/updates?check=true");
        if (info.Newer is not { } newer)
        {
            Console.WriteLine($"{info.Version} is the newest version.");
            return 0;
        }

        Console.WriteLine($"Version {newer.Version} is there, {info.Version} is installed. What is new: {newer.Url}");
        if (info.Obstacle is not null) throw new UpdateException(info.Obstacle);
        foreach (var warning in info.Warnings) Console.WriteLine($"! {warning}");
        if (!Confirm("The server stops for a moment. Install it?", yes)) return 1;

        var asked = DateTimeOffset.UtcNow;
        using (var response = await http.PostAsync("/v1/updates", JsonContent.Create(new StartUpdate(newer.Version, Confirmed: true), ZefirinJson.Default.StartUpdate)))
            if (!response.IsSuccessStatusCode) throw await ProblemAsync(response);

        for (UpdateState? shown = null; ; await Task.Delay(1000))
        {
            UpdateStatus? status;
            try
            {
                status = (await GetAsync("/v1/updates")).Status;
            }
            catch (HttpRequestException)
            {
                continue; // It is being replaced.
            }

            // Of an earlier one.
            if (status is null || status.State != UpdateState.Waiting && (status.Version != newer.Version || status.Changed < asked.AddSeconds(-1)))
            {
                if (DateTimeOffset.UtcNow - asked > TimeSpan.FromMinutes(1)) throw new UpdateException("The updater did not start.");
                continue;
            }

            if (status.State == UpdateState.Waiting && DateTimeOffset.UtcNow - asked > TimeSpan.FromMinutes(1)) throw new UpdateException("The updater did not start.");
            if (shown != status.State) Console.WriteLine($"{shown = status.State}");
            if (status.State == UpdateState.Failed) throw new UpdateException(status.Error ?? "It failed.");
            if (status.State == UpdateState.Completed) return 0;
        }

        async Task<UpdateInfo> GetAsync(string url)
        {
            using var response = await http.GetAsync(url);
            return response.IsSuccessStatusCode ? (await response.Content.ReadFromJsonAsync(ZefirinJson.Default.UpdateInfo))! : throw await ProblemAsync(response);
        }

        static async Task<UpdateException> ProblemAsync(HttpResponseMessage response)
        {
            try
            {
                return new UpdateException((await response.Content.ReadFromJsonAsync(ZefirinJson.Default.ApiError))!.Message);
            }
            catch (System.Text.Json.JsonException)
            {
                return new UpdateException($"The server answered {(int)response.StatusCode}.");
            }
        }
    }
}
