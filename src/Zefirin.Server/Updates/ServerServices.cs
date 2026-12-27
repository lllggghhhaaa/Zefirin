using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.Versioning;
using System.ServiceProcess;

namespace Zefirin.Server.Updates;

/// <summary>The server and the updater as services of the operating system.</summary>
internal abstract class ServerServices
{
    public const string Server = "Zefirin", Updater = "ZefirinUpdate";

    public static ServerServices Create() =>
        OperatingSystem.IsWindows() ? new WindowsServices() : OperatingSystem.IsLinux() ? new SystemdServices() : throw new UpdateException("Only Windows and Linux are supported.");

    public abstract void Start();

    /// <summary>Returns once it has stopped.</summary>
    public abstract void Stop();

    /// <summary>False if it has ended, also if it is about to be started again after a crash.</summary>
    public abstract bool IsRunning();

    /// <summary>From the next start on, both run the version in this folder.</summary>
    public abstract void Use(string folder);

    /// <summary>What the server calls once there is a request.</summary>
    public abstract void StartUpdater();

    /// <summary>Runs a tool of the operating system and returns what it wrote.</summary>
    internal static string Run(string program, params IEnumerable<string> arguments)
    {
        var start = new ProcessStartInfo(program) { RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        try
        {
            using var process = Process.Start(start)!;
            var errors = process.StandardError.ReadToEndAsync();
            var output = process.StandardOutput.ReadToEnd();
            process.WaitForExit();
            if (process.ExitCode != 0) throw new UpdateException($"{Path.GetFileName(program)} {string.Join(' ', start.ArgumentList)} failed: {(errors.Result + output).Trim()}");
            return output;
        }
        catch (Win32Exception e)
        {
            throw new UpdateException($"{program} can't be started: {e.Message}", e);
        }
    }
}

[SupportedOSPlatform("linux")]
internal sealed class SystemdServices : ServerServices
{
    public const string Name = "zefirin", UpdaterName = "zefirin-update";

    private static string Link => Path.Combine(Installation.DefaultRoot, "current");

    public override void Start()
    {
        // After several crashes in a row, systemd would refuse.
        Run("systemctl", "reset-failed", Name);
        Run("systemctl", "start", Name);
    }

    public override void Stop() => Run("systemctl", "stop", Name);

    public override bool IsRunning() => Run("systemctl", "show", Name, "--property=ActiveState", "--value").Trim() is "active" or "reloading";

    public override void Use(string folder)
    {
        // Renaming replaces the link in one step. File.Move can't do it, as it doesn't take a link to a folder for a file.
        var next = Link + ".next";
        File.Delete(next);
        File.CreateSymbolicLink(next, folder);
        Run("mv", "--force", "--no-target-directory", next, Link);
    }

    public override void StartUpdater()
    {
        // systemd waits for the request itself.
    }
}

[SupportedOSPlatform("windows")]
internal sealed class WindowsServices : ServerServices
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(90);

    public static string Sc { get; } = Path.Combine(Environment.SystemDirectory, "sc.exe");

    /// <summary>What Windows runs for a service.</summary>
    public static string CommandOf(string service, string folder) =>
        $"\"{Path.Combine(folder, "Zefirin.Server.exe")}\" {(service == Updater ? "updater" : $"service --settings \"{Installation.DefaultSettings}\"")}";

    public override void Start()
    {
        using var service = new ServiceController(Server);
        try
        {
            service.Start();
        }
        catch (InvalidOperationException e)
        {
            throw new UpdateException($"The service {Server} can't be started: {e.InnerException?.Message ?? e.Message}", e);
        }
    }

    public override void Stop()
    {
        using var service = new ServiceController(Server);
        try
        {
            // Between two attempts to start after a crash it is stopped already.
            if (service.Status is not (ServiceControllerStatus.Stopped or ServiceControllerStatus.StopPending)) service.Stop();
            service.WaitForStatus(ServiceControllerStatus.Stopped, Patience);
        }
        catch (Exception e) when (e is InvalidOperationException or System.ServiceProcess.TimeoutException)
        {
            service.Refresh();
            if (service.Status != ServiceControllerStatus.Stopped) throw new UpdateException($"The service {Server} can't be stopped: {e.InnerException?.Message ?? e.Message}", e);
        }
    }

    public override bool IsRunning()
    {
        using var service = new ServiceController(Server);
        return service.Status is ServiceControllerStatus.Running or ServiceControllerStatus.StartPending;
    }

    public override void Use(string folder)
    {
        foreach (var name in new[] { Server, Updater }) Run(Sc, "config", name, "binPath=", CommandOf(name, folder));
    }

    public override void StartUpdater()
    {
        using var service = new ServiceController(Updater);
        try
        {
            service.Start();
        }
        catch (InvalidOperationException e)
        {
            throw new UpdateException($"The service {Updater} can't be started: {e.InnerException?.Message ?? e.Message}", e);
        }
    }
}
