using System.Globalization;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Zefirin.Server.Updates;

/// <summary>Sets Zefirin up as a service, and removes it again. What was stored and the settings always stay.</summary>
internal abstract class Setup
{
    public static Setup Create() => OperatingSystem.IsWindows() ? new WindowsSetup() : OperatingSystem.IsLinux() ? new LinuxSetup()
        : throw new UpdateException("Only Windows and Linux are supported. On other systems, start the server yourself.");

    protected static string Root => Installation.DefaultRoot;

    protected static string Settings => Installation.DefaultSettings;

    protected abstract string DefaultData { get; }

    protected abstract ServerServices Services { get; }

    /// <summary>Why it is not possible here; null if it is.</summary>
    protected abstract string? Obstacle();

    /// <summary>Settings that someone without rights has put there could make the updater trust anyone.</summary>
    protected abstract void CheckSettings();

    /// <summary>Creates the services and gives them the rights they need, and no others.</summary>
    /// <param name="folders">What the server stores in. They exist.</param>
    /// <param name="created">Those of them that did not exist before, so nobody else needs them.</param>
    protected abstract void Register(string program, IReadOnlyList<string> folders, IReadOnlyList<string> created);

    protected abstract void Unregister();

    protected abstract string LogHint { get; }

    public async Task<int> InstallAsync(string? data, string? port, bool yes)
    {
        if (Obstacle() is { } obstacle) throw new UpdateException(obstacle);
        if (!Environment.IsPrivilegedProcess) throw new UpdateException(OperatingSystem.IsWindows() ? "Start this in a terminal that runs as administrator." : "Start this with sudo.");
        if (Directory.Exists(Path.Combine(Root, "versions"))) throw new UpdateException($"Zefirin is installed already, in {Root}. To get a new version, use the dashboard or \"update\".");

        // Settings from before are used as they are.
        CheckSettings();
        var own = !File.Exists(Settings);
        var settings = own ? null : Commands.ReadSettings(Settings);
        if (settings is null)
        {
            data ??= yes ? DefaultData : Ask("Folder to store files in", DefaultData);
            port ??= yes ? "8080" : Ask("Port", "8080");
        }
        else if (data is not null || port is not null)
        {
            throw new UpdateException($"There are settings in {Settings} already. Change them there, and leave out --data and --port.");
        }

        List<string> folders = settings is null ? [Path.GetFullPath(data!)] : FoldersIn(settings);
        if (folders.Count == 0) throw new UpdateException($"Set Zefirin:Drives in {Settings} to at least one folder.");
        foreach (var folder in folders) Check(folder);
        if (settings is null)
        {
            if (!int.TryParse(port, NumberStyles.None, CultureInfo.InvariantCulture, out var number) || number is < 1 or > 65535) throw new UpdateException($"{port} is not a port.");
            if (LocalServer.IsTaken(number)) throw new UpdateException($"Port {number} is in use. Choose another one with --port.");
        }

        Console.WriteLine($"""
            Zefirin {Releases.Current} will be installed as a service that starts with the computer:
              Program   {Root}
              Settings  {Settings}{(own ? "" : " (already there)")}
              Files     {string.Join(", ", folders)}{(folders.Any(IsDrive) ? " (already there; from now on, the service owns it)" : "")}
            """);
        if (!Commands.Confirm("Install it?", yes)) return 1;

        var created = folders.Where(f => !Directory.Exists(f)).ToList();
        try
        {
            var program = Path.Combine(Root, "versions", Releases.Current);
            Copy(AppContext.BaseDirectory, program);
            Installation.Protect(Root);
            Directory.CreateDirectory(Path.Combine(Root, "requests"));
            File.Create(Path.Combine(Root, "update.lock")).Dispose();
            foreach (var folder in folders) Directory.CreateDirectory(folder);
            if (settings is null)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(Settings)!);
                var content = new JsonObject { ["Urls"] = $"http://127.0.0.1:{port}", ["Zefirin"] = new JsonObject { ["Drives"] = new JsonArray(JsonValue.Create(folders[0])) } };
                await File.WriteAllTextAsync(Settings, content.ToJsonString(new JsonSerializerOptions(UpdateJson.Default.Options)));
                settings = Commands.ReadSettings(Settings);
            }

            Register(program, folders, created);
            Services.Start();
        }
        catch
        {
            // Nothing is stored yet, or it was there before.
            Remove();
            if (own) File.Delete(Settings);
            foreach (var folder in created.Where(Directory.Exists).Where(f => !Directory.EnumerateFileSystemEntries(f).Any())) Directory.Delete(folder);
            throw;
        }

        var address = LocalServer.AddressIn(settings);
        using var releases = new Releases(new UpdateOptions());
        var installation = new Installation(Root, Releases.Current, Services);
        if (!await new Updater(installation, releases, address, _ => { }).AnswersAsync())
            throw new UpdateException($"It is installed, but the server does not run. {LogHint} Correct {Settings} and start the service, or remove it with \"uninstall\".");
        Console.WriteLine($"""

            It runs. Open {new Uri(address, "/dashboard/")} and sign in with the key in
              {(settings["Zefirin:AdminKey"] is { Length: > 0 } ? $"{Settings} (Zefirin:AdminKey)" : AdminKeyPath(settings))}
            Before you open it to others, put a proxy with HTTPS in front. After changing the settings, restart the service.
            """);
        return 0;
    }

    public int Uninstall(bool yes)
    {
        if (Obstacle() is { } obstacle) throw new UpdateException(obstacle);
        if (!Environment.IsPrivilegedProcess) throw new UpdateException(OperatingSystem.IsWindows() ? "Start this in a terminal that runs as administrator." : "Start this with sudo.");
        if (!Directory.Exists(Path.Combine(Root, "versions"))) throw new UpdateException("Zefirin is not installed here.");
        if (!Commands.Confirm($"This removes the service and {Root}. Your files and {Settings} stay. Go on?", yes)) return 1;
        Services.Stop();
        Remove();
        Console.WriteLine(Directory.Exists(Root) ? $"The service is removed. Delete {Root} once this program has ended." : "Zefirin is removed.");
        Console.WriteLine($"Your files are still there. {Settings} says where.");
        return 0;
    }

    private void Remove()
    {
        Unregister();
        try
        {
            if (Directory.Exists(Root)) Directory.Delete(Root, recursive: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Windows keeps the program that is running.
        }
    }

    public static string AdminKeyPath(IConfiguration settings) => Path.Combine(MetadataIn(settings), "admin.key");

    private static string FullPath(string path) => Path.GetFullPath(path, Path.GetDirectoryName(Settings)!);

    private static string MetadataIn(IConfiguration settings) =>
        FullPath(settings["Zefirin:MetadataPath"] ?? Path.Combine(settings["Zefirin:Drives:0"] ?? throw new UpdateException($"Zefirin:Drives is missing in {Settings}."), "meta"));

    /// <summary>All that the server has to write to.</summary>
    private static List<string> FoldersIn(IConfiguration settings) =>
    [
        .. settings.GetSection("Zefirin:Drives").GetChildren().Select(d => d.Value)
            .Concat([settings["Zefirin:MetadataPath"], settings["Zefirin:ColdCachePath"], settings["Zefirin:Images:CachePath"]])
            .Where(p => !string.IsNullOrEmpty(p)).Select(p => FullPath(p!)).Distinct(),
    ];

    private static bool IsDrive(string folder) => File.Exists(Path.Combine(folder, "drive.id"));

    /// <summary>The service will own the folder, so it must not hold anything else.</summary>
    private static void Check(string folder)
    {
        if (File.Exists(folder)) throw new UpdateException($"{folder} is a file.");
        if (!Directory.Exists(folder) || !Directory.EnumerateFileSystemEntries(folder).Any()) return;
        if (!IsDrive(folder) && !File.Exists(Path.Combine(folder, Database.FileName))) throw new UpdateException($"{folder} holds something else already. Choose an empty folder, or one that Zefirin has stored in.");
        try
        {
            var path = Path.Combine(folder, "drive.lock");
            if (File.Exists(path)) new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None).Dispose();
        }
        catch (IOException)
        {
            throw new UpdateException($"{folder} is in use by a running server. Stop that first.");
        }
    }

    private static string Ask(string what, string usual)
    {
        if (Console.IsInputRedirected) throw new UpdateException("Add --yes to do it without being asked.");
        Console.Write($"{what} [{usual}]: ");
        return Console.ReadLine() is { } answer && answer.Trim() is { Length: > 0 } given ? given : usual;
    }

    private static void Copy(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (var folder in Directory.EnumerateDirectories(from, "*", SearchOption.AllDirectories)) Directory.CreateDirectory(Path.Combine(to, Path.GetRelativePath(from, folder)));
        foreach (var file in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories)) File.Copy(file, Path.Combine(to, Path.GetRelativePath(from, file)));
    }
}

[SupportedOSPlatform("linux")]
internal sealed class LinuxSetup : Setup
{
    private const string User = "zefirin", Units = "/etc/systemd/system";

    protected override string DefaultData => "/var/lib/zefirin/drive1";

    protected override ServerServices Services { get; } = new SystemdServices();

    protected override string LogHint => "\"journalctl -u zefirin\" shows why.";

    protected override string? Obstacle() => Directory.Exists("/run/systemd/system") ? null : "This needs systemd. In a container, start the server directly.";

    protected override void CheckSettings()
    {
        // Only administrators can write to /etc.
    }

    internal static IReadOnlyDictionary<string, string> UnitFiles { get; } = new Dictionary<string, string>
    {
        [$"{SystemdServices.Name}.service"] = $"""
            [Unit]
            Description=Zefirin file storage
            Wants=network-online.target
            After=network-online.target

            [Service]
            User={User}
            ExecStart={Installation.DefaultRoot}/current/Zefirin.Server --settings {Installation.DefaultSettings}
            Restart=on-failure
            RestartSec=5
            TimeoutStopSec=60
            LimitNOFILE=65536
            UMask=0027
            NoNewPrivileges=true
            PrivateTmp=true
            ProtectSystem=full

            [Install]
            WantedBy=multi-user.target

            """,
        // Costs nothing: systemd is told by the kernel when the file is there.
        [$"{SystemdServices.UpdaterName}.path"] = $"""
            [Unit]
            Description=Waits for the wish to update Zefirin

            [Path]
            PathExists={Installation.DefaultRoot}/requests/update

            [Install]
            WantedBy=multi-user.target

            """,
        [$"{SystemdServices.UpdaterName}.service"] = $"""
            [Unit]
            Description=Updates Zefirin

            [Service]
            Type=oneshot
            ExecStart={Installation.DefaultRoot}/current/Zefirin.Server updater
            PrivateTmp=true

            """,
    };

    protected override void Register(string program, IReadOnlyList<string> folders, IReadOnlyList<string> created)
    {
        if (!File.ReadLines("/etc/passwd").Any(l => l.StartsWith($"{User}:", StringComparison.Ordinal)))
            ServerServices.Run("useradd", "--system", "--user-group", "--no-create-home", "--home-dir", "/nonexistent", "--shell", "/usr/sbin/nologin", User);
        foreach (var folder in folders)
        {
            ServerServices.Run("chown", "-R", "--no-dereference", $"{User}:{User}", folder + "/"); // Links in it could point anywhere.
            if (created.Contains(folder)) File.SetUnixFileMode(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.GroupExecute);
        }

        ServerServices.Run("chown", $"{User}:{User}", Path.Combine(Root, "requests"));
        ServerServices.Run("chown", $"root:{User}", Settings);
        // They may hold secrets.
        File.SetUnixFileMode(Settings, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead);

        Services.Use(program);
        foreach (var (name, content) in UnitFiles) File.WriteAllText(Path.Combine(Units, name), content.ReplaceLineEndings("\n"));
        ServerServices.Run("systemctl", "daemon-reload");
        ServerServices.Run("systemctl", "enable", $"{SystemdServices.Name}.service");
        ServerServices.Run("systemctl", "enable", "--now", $"{SystemdServices.UpdaterName}.path");
    }

    protected override void Unregister()
    {
        foreach (var name in UnitFiles.Keys.Where(n => File.Exists(Path.Combine(Units, n))))
        {
            try
            {
                ServerServices.Run("systemctl", "disable", "--now", name);
            }
            catch (UpdateException)
            {
                // It goes anyway.
            }

            File.Delete(Path.Combine(Units, name));
        }

        ServerServices.Run("systemctl", "daemon-reload");
        // The user stays, as the files belong to it.
    }
}

[SupportedOSPlatform("windows")]
internal sealed class WindowsSetup : Setup
{
    private const string Account = $@"NT SERVICE\{ServerServices.Server}";

    protected override string DefaultData => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Zefirin", "drive1");

    protected override ServerServices Services { get; } = new WindowsServices();

    protected override string LogHint => "The event log (Windows Logs, Application) shows why.";

    protected override string? Obstacle() => null;

    /// <summary>Anyone may create folders where the settings are.</summary>
    protected override void CheckSettings()
    {
        using var user = WindowsIdentity.GetCurrent();
        foreach (var path in new[] { Path.GetDirectoryName(Settings)!, Settings }.Where(Path.Exists))
        {
            var owner = (SecurityIdentifier)new FileInfo(path).GetAccessControl(AccessControlSections.Owner).GetOwner(typeof(SecurityIdentifier))!;
            if (!owner.IsWellKnown(WellKnownSidType.BuiltinAdministratorsSid) && !owner.IsWellKnown(WellKnownSidType.LocalSystemSid) && owner != user.User)
                throw new UpdateException($"{path} belongs to someone who is not an administrator. Look at what it is, and remove it.");
        }
    }

    protected override void Register(string program, IReadOnlyList<string> folders, IReadOnlyList<string> created)
    {
        var (sc, server, updater) = (WindowsServices.Sc, ServerServices.Server, ServerServices.Updater);
        // An account of its own that has no password and hardly any rights. Windows makes it with the service.
        ServerServices.Run(sc, "create", server, "binPath=", WindowsServices.CommandOf(server, program), "start=", "auto", "obj=", Account, "DisplayName=", "Zefirin");
        ServerServices.Run(sc, "description", server, "Stores files for apps.");
        ServerServices.Run(sc, "failure", server, "reset=", "86400", "actions=", "restart/5000/restart/5000/restart/60000");
        ServerServices.Run(sc, "create", updater, "binPath=", WindowsServices.CommandOf(updater, program), "start=", "demand", "DisplayName=", "Zefirin Updater");
        ServerServices.Run(sc, "description", updater, "Installs a new version of Zefirin when its administrator asks for it.");

        var account = (SecurityIdentifier)new NTAccount(Account).Translate(typeof(SecurityIdentifier));
        // As Windows sets it for every service, and in addition the server may start the updater (RP) and see its state (LC).
        ServerServices.Run(sc, "sdset", updater,
            $"D:(A;;CCLCSWRPWPDTLOCRRC;;;SY)(A;;CCDCLCSWRPWPDTLOCRSDRCWDWO;;;BA)(A;;CCLCSWLOCRRC;;;IU)(A;;CCLCSWLOCRRC;;;SU)(A;;LCRP;;;{account})");

        // Others on this computer may read neither the settings nor the files.
        Allow(Path.GetDirectoryName(Settings)!, account, FileSystemRights.ReadAndExecute, only: true);
        var settings = new FileSecurity();
        settings.SetAccessRuleProtection(isProtected: false, preserveInheritance: false); // Only those of the folder.
        settings.SetOwner(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null));
        new FileInfo(Settings).SetAccessControl(settings);
        foreach (var folder in folders) Allow(folder, account, FileSystemRights.FullControl, only: created.Contains(folder));
        Allow(Path.Combine(Root, "requests"), account, FileSystemRights.Modify, only: false);
        if (!System.Diagnostics.EventLog.SourceExists(server)) System.Diagnostics.EventLog.CreateEventSource(server, "Application");
    }

    /// <param name="only">Takes the rights of all others away, except for administrators.</param>
    private static void Allow(string folder, SecurityIdentifier account, FileSystemRights rights, bool only)
    {
        var info = new DirectoryInfo(folder);
        var security = info.GetAccessControl(AccessControlSections.Access);
        void Add(IdentityReference who, FileSystemRights what) =>
            security.AddAccessRule(new FileSystemAccessRule(who, what, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        if (only)
        {
            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            foreach (FileSystemAccessRule rule in security.GetAccessRules(includeExplicit: true, includeInherited: false, typeof(SecurityIdentifier))) security.RemoveAccessRuleSpecific(rule);
            security.SetOwner(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null));
            Add(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), FileSystemRights.FullControl);
            Add(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), FileSystemRights.FullControl);
        }

        Add(account, rights);
        info.SetAccessControl(security);
    }

    protected override void Unregister()
    {
        foreach (var name in new[] { ServerServices.Server, ServerServices.Updater })
        {
            try
            {
                if (name == ServerServices.Server) Services.Stop();
                ServerServices.Run(WindowsServices.Sc, "delete", name);
            }
            catch (UpdateException)
            {
                // It was not there.
            }
        }

        if (System.Diagnostics.EventLog.SourceExists(ServerServices.Server)) System.Diagnostics.EventLog.DeleteEventSource(ServerServices.Server);
    }
}
