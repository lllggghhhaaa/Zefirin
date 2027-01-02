using System.Globalization;
using System.Runtime.InteropServices;

namespace Zefirin.Server.Videos;

/// <summary>How busy the computer is, or the container if that has a limit of its own.</summary>
internal static partial class SystemLoad
{
    /// <param name="Busy">Seconds that processors worked since some time.</param>
    /// <param name="Possible">Seconds they could have worked since then.</param>
    public readonly record struct Sample(double Busy, double Possible);

    private static readonly string? Group = OperatingSystem.IsLinux() ? FindGroup() : null;

    /// <summary>Null on systems where this isn't known.</summary>
    public static Sample? Processors()
    {
        if (OperatingSystem.IsWindows()) return GetSystemTimes(out var idle, out var kernel, out var user) ? new Sample((kernel + user - idle) / 1e7, (kernel + user) / 1e7) : null;
        if (!OperatingSystem.IsLinux()) return null;
        try
        {
            if (Group is not null && Limit(Group) is { } processors)
            {
                var used = File.ReadLines(Path.Combine(Group, "cpu.stat")).First(l => l.StartsWith("usage_usec ", StringComparison.Ordinal));
                return new Sample(double.Parse(used.AsSpan(11), CultureInfo.InvariantCulture) / 1e6, Environment.TickCount64 / 1000.0 * processors);
            }

            // user, nice, system, idle, iowait, irq, softirq, steal; in hundredths of a second.
            var times = File.ReadLines("/proc/stat").First().Split(' ', StringSplitOptions.RemoveEmptyEntries).Skip(1).Take(8).Select(t => double.Parse(t, CultureInfo.InvariantCulture) / 100).ToArray();
            return new Sample(times.Sum() - times[3] - times[4], times.Sum());
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or FormatException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>How many processors there are to use.</summary>
    public static double Count => Group is not null && Limit(Group) is { } processors ? processors : Environment.ProcessorCount;

    /// <summary>Memory that can still be used, in bytes.</summary>
    public static long FreeMemory()
    {
        if (OperatingSystem.IsWindows())
        {
            var status = new MemoryStatus { Length = (uint)Marshal.SizeOf<MemoryStatus>() };
            return GlobalMemoryStatusEx(ref status) ? (long)Math.Min(status.FreePhysical, status.FreePageFile) : long.MaxValue;
        }

        if (!OperatingSystem.IsLinux()) return long.MaxValue;
        try
        {
            var line = File.ReadLines("/proc/meminfo").First(l => l.StartsWith("MemAvailable:", StringComparison.Ordinal));
            var free = long.Parse(line.Split(' ', StringSplitOptions.RemoveEmptyEntries)[1], CultureInfo.InvariantCulture) * 1024;
            if (Group is null || !long.TryParse(File.ReadAllText(Path.Combine(Group, "memory.max")), CultureInfo.InvariantCulture, out var most)) return free;
            // What files take there is given back when it is needed.
            var files = File.ReadLines(Path.Combine(Group, "memory.stat")).First(l => l.StartsWith("inactive_file ", StringComparison.Ordinal));
            return Math.Min(free, most - long.Parse(File.ReadAllText(Path.Combine(Group, "memory.current")), CultureInfo.InvariantCulture) + long.Parse(files.AsSpan(14), CultureInfo.InvariantCulture));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or FormatException or InvalidOperationException)
        {
            return long.MaxValue;
        }
    }

    // In a container its own group looks like the top one; a service of systemd has one below that.
    private static string? FindGroup()
    {
        const string root = "/sys/fs/cgroup";
        try
        {
            var own = File.ReadLines("/proc/self/cgroup").FirstOrDefault(l => l.StartsWith("0::", StringComparison.Ordinal))?[3..].TrimStart('/');
            foreach (var folder in new[] { Path.Combine(root, own ?? ""), root })
                if (File.Exists(Path.Combine(folder, "cpu.max"))) return folder;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }

        return null;
    }

    /// <summary>Null without a limit.</summary>
    private static double? Limit(string group)
    {
        var parts = File.ReadAllText(Path.Combine(group, "cpu.max")).Split(' ');
        return parts.Length == 2 && double.TryParse(parts[0], CultureInfo.InvariantCulture, out var quota) ? Math.Min(quota / double.Parse(parts[1], CultureInfo.InvariantCulture), Environment.ProcessorCount) : null;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatus
    {
        public uint Length, Load;
        public ulong Physical, FreePhysical, PageFile, FreePageFile, Virtual, FreeVirtual, FreeExtended;
    }

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetSystemTimes(out long idle, out long kernel, out long user);

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GlobalMemoryStatusEx(ref MemoryStatus status);
}

/// <summary>Decides once a second how much of the computer encoders may use. All values are parts of 1.</summary>
internal static class ProcessorShare
{
    private const double RisePerSecond = 0.05;

    /// <param name="share">What they may use now.</param>
    /// <param name="others">What everything else uses.</param>
    /// <param name="target">What all together should use at most.</param>
    /// <param name="slow">Requests take longer than usual.</param>
    /// <param name="least">What they always get, for a job that has waited for too long.</param>
    public static double Next(double share, double others, double target, bool slow, double least = 0)
    {
        var allowed = Math.Max(0, target - others);
        // Down at once, as somebody else needs it now, and up slowly, as that may come back.
        var next = allowed <= share ? allowed : Math.Min(allowed, share + RisePerSecond);
        if (slow) next = Math.Min(next, share / 2);
        return Math.Clamp(next, least, 1);
    }
}
