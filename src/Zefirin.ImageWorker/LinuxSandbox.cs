using System.ComponentModel;
using System.Runtime.InteropServices;

namespace Zefirin.ImageWorker;

/// <summary>
/// The sandbox on Linux has two parts. Landlock allows only the files that are needed. It works for one thread and what
/// that starts, and a .NET program has several from the beginning, so the process starts itself once more under it.
/// Seccomp then takes away the system calls for networks, other processes and more, from all threads at once.
/// Neither needs any rights, so both work in containers. A kernel may have none or only one of them.
/// </summary>
internal static unsafe partial class LinuxSandbox
{
    private const string Started = "ZEFIRIN_SANDBOXED";
    private const ulong MaxMemory = 4UL * 1024 * 1024 * 1024; // WebP in full size takes 3 GB for the largest images allowed by default.

    /// <summary>To be called first of all. Starts the program again, unless that was done already or there is no Landlock.</summary>
    /// <param name="folder">The only one it can write to.</param>
    /// <param name="libraries">A file or folder that is needed too.</param>
    public static void Restart(string folder, string? libraries)
    {
        if (Environment.GetEnvironmentVariable(Started) is not null) return;

        // What the process may write to in its own memory; what is only reserved doesn't count.
        Set(DataLimit, MaxMemory);
        Set(CoreLimit, 0); // A dump would hold the image.
        Check(prctl(NoNewPrivileges, 1, 0, 0, 0));
        if (!RestrictFiles(folder, libraries))
        {
            Report("This kernel has no Landlock, so image workers can read all files that the server can.");
            return;
        }

        var arguments = File.ReadAllBytes("/proc/self/cmdline");
        var pointers = new List<nint>();
        fixed (byte* start = arguments)
        {
            for (var i = 0; i < arguments.Length; i += arguments.AsSpan(i).IndexOf((byte)0) + 1) pointers.Add((nint)(start + i));
            pointers.Add(0);
            Check(setenv(Started, "1", 1));
            fixed (nint* list = pointers.ToArray()) execv(Environment.ProcessPath!, list);
        }

        throw new Win32Exception();
    }

    /// <summary>
    /// Becomes another program, which can use only one folder and start nothing else. It keeps the process ID, so the
    /// server can pause it. This never returns.
    /// </summary>
    public static void Become(string folder, ulong memory, string program, string[] arguments)
    {
        Set(DataLimit, memory);
        Set(CoreLimit, 0);
        // Threads take this over from the one that starts them. Now, as it is forbidden afterwards.
        _ = setpriority(0, 0, 19);
        _ = syscall(DiskPriorityCall, 1, 0, 3 << 13, 0); // Only when nobody else needs the drives.
        Check(prctl(NoNewPrivileges, 1, 0, 0, 0));
        if (!RestrictFiles(folder, program)) Report("This kernel has no Landlock, so FFmpeg can read all files that the server can.");
        Restrict(mayStartItself: true);
        var texts = new List<nint> { Marshal.StringToCoTaskMemUTF8(program) };
        foreach (var argument in arguments) texts.Add(Marshal.StringToCoTaskMemUTF8(argument));
        texts.Add(0);
        fixed (nint* list = texts.ToArray()) execv(program, list);
        throw new Win32Exception();
    }

    /// <summary>To be called once everything is loaded.</summary>
    public static void Enter() => Restrict(mayStartItself: false);

    private static void Restrict(bool mayStartItself)
    {
        var filter = Filter(mayStartItself);
        if (filter.Length > 0)
        {
            fixed (Instruction* first = filter)
            {
                var program = new FilterProgram { Length = (ushort)filter.Length, First = first };
                var result = syscall(SeccompCall, SetFilter, AllThreads, (nint)(&program), 0);
                if (result == 0) return;
                if (result > 0) throw new InvalidOperationException($"Thread {result} could not be restricted.");
            }
        }

        Report("This system has no seccomp filters, so image workers and FFmpeg can use the network.");
    }

    // Only the first worker of a server is asked for it, or it would be in the log again and again.
    private static void Report(string problem)
    {
        if (Environment.GetEnvironmentVariable("ZEFIRIN_REPORT") is not null) Console.Error.WriteLine(problem);
    }

    private static nint Check(nint result) => result >= 0 ? result : throw new Win32Exception();

    private static void Set(int resource, ulong limit)
    {
        var limits = stackalloc ulong[2];
        Check(getrlimit(resource, limits));
        limits[0] = limits[1] = Math.Min(limit, limits[1]); // It can't be raised.
        Check(setrlimit(resource, limits));
    }

    /* ---- Files ---- */

    private const ulong Execute = 1, WriteFile = 1 << 1, ReadFile = 1 << 2, ReadFolder = 1 << 3, Truncate = 1 << 14;
    private const ulong Read = Execute | ReadFile | ReadFolder;
    private const ulong Create = 1 << 4 | 1 << 5 | 1 << 7 | 1 << 8; // And delete, both files and folders.
    private const ulong OfFiles = Execute | WriteFile | ReadFile | Truncate;

    /// <summary>False if the kernel can't do it.</summary>
    private static bool RestrictFiles(string folder, string? libraries)
    {
        var version = syscall(CreateRuleset, 0, 0, 1, 0);
        if (version < 1) return false;

        // Whatever is named here is forbidden unless a rule allows it. Older versions know less of it.
        var all = version switch { 1 => (1UL << 13) - 1, 2 => (1UL << 14) - 1, 3 or 4 => (1UL << 15) - 1, _ => (1UL << 16) - 1 };
        var forbidden = stackalloc ulong[] { all, 3, 3 }; // Files; TCP; signals and abstract sockets of others.
        var rules = (int)Check(syscall(CreateRuleset, (nint)forbidden, version >= 6 ? 24 : version >= 4 ? 16 : 8, 0, 0));
        try
        {
            foreach (var path in Needed(libraries)) Allow(rules, path, Read & all);
            Allow(rules, "/dev/null", (ReadFile | WriteFile) & all);
            Allow(rules, folder, (Read | WriteFile | Truncate | Create) & all);
            Check(syscall(RestrictSelf, rules, 0, 0, 0));
        }
        finally
        {
            _ = close(rules);
        }

        return true;
    }

    private static HashSet<string> Needed(string? libraries)
    {
        var paths = new HashSet<string>
        {
            // System libraries, wherever they are, and what they and .NET want to know. Of /proc only the own process.
            "/usr", "/lib", "/lib64", "/etc/ld.so.cache", "/etc/localtime", "/dev/zero", "/dev/random", "/dev/urandom",
            "/proc/self", "/proc/meminfo", "/proc/cpuinfo", "/proc/stat", "/sys/devices/system", "/sys/fs/cgroup",
            AppContext.BaseDirectory,
            // The folder with "host" and "shared", for the program that starts .NET.
            Path.GetFullPath(Path.Combine(RuntimeEnvironment.GetRuntimeDirectory(), "..", "..", "..")) is var root && File.Exists(Path.Combine(root, "dotnet")) ? root : RuntimeEnvironment.GetRuntimeDirectory(),
        };
        if (libraries is not null) paths.Add(Directory.Exists(libraries) ? libraries : Path.GetDirectoryName(Path.GetFullPath(libraries))!);
        foreach (var path in (Environment.GetEnvironmentVariable("LD_LIBRARY_PATH") ?? "").Split(':'))
            if (path.StartsWith('/')) paths.Add(path);
        // Some systems keep their libraries elsewhere. Those of this process are what the next one needs.
        foreach (var line in File.ReadLines("/proc/self/maps"))
            if (line.IndexOf('/') is > 0 and var at && line[at..] is var file && file.Contains(".so")) paths.Add(Path.GetDirectoryName(file)!);
        return paths;
    }

    private static void Allow(int rules, string path, ulong access)
    {
        const int onlyAsPlace = 0x200000 | 0x80000; // O_PATH | O_CLOEXEC
        var place = open(path, onlyAsPlace);
        if (place < 0) return; // Not every system has all of them.
        try
        {
            var rule = stackalloc byte[12];
            *(ulong*)rule = Directory.Exists(path) ? access : access & OfFiles;
            *(int*)(rule + 8) = place;
            Check(syscall(AddRule, rules, 1, (nint)rule, 0));
        }
        finally
        {
            _ = close(place);
        }
    }

    /* ---- System calls ---- */

    private const uint Allowed = 0x7FFF0000, Forbidden = 0x00050000 | 1, Unknown = 0x00050000 | 38, Kill = 0x80000000; // EPERM and ENOSYS.
    private const ushort Load = 0x20, IfEqual = 0x15, IfAtLeast = 0x35, IfAnyBit = 0x45, Return = 0x06;
    private const uint Number = 0, Architecture = 4, FirstArgument = 16, SecondArgument = 24; // Of the call.
    private const uint FirstNew = 424; // From here on, all processors have the same numbers.

    /// <summary>The numbers that differ between processors.</summary>
    /// <param name="Forbidden">
    /// Networks; starting programs; other processes, their memory and priority; owners, rights and times of files, which
    /// Landlock doesn't look at; shared memory and messages; keys; everything for administrators.
    /// </param>
    private sealed record Calls(uint Architecture, uint NewThread, uint Kill, uint KillThread, uint Limits, uint Control, uint Start, uint[] Forbidden);

    private static readonly Calls X64 = new(0xC000003E, NewThread: 56, Kill: 62, KillThread: 234, Limits: 302, Control: 16, Start: 59,
    [
        41, 42, 43, 49, 50, 53, 288, // socket, connect, accept, bind, listen, socketpair, accept4
        57, 58, 59, 322, // fork, vfork, execve, execveat
        101, 129, 200, 297, 310, 311, 312, // ptrace, rt_sigqueueinfo, tkill, rt_tgsigqueueinfo, process_vm_readv, process_vm_writev, kcmp
        141, 142, 144, 203, 251, 256, 279, 314, // setpriority, sched_setparam, sched_setscheduler, sched_setaffinity, ioprio_set, migrate_pages, move_pages, sched_setattr
        90, 91, 92, 93, 94, 260, 268, 132, 235, 261, 280, 133, 259, // chmod, fchmod, chown, fchown, lchown, fchownat, fchmodat, utime, utimes, futimesat, utimensat, mknod, mknodat
        188, 189, 190, 197, 198, 199, // setxattr, lsetxattr, fsetxattr, removexattr, lremovexattr, fremovexattr
        29, 30, 31, 64, 65, 66, 68, 69, 70, 71, 220, 240, 241, 242, 243, 244, 245, // shmget, shmat, shmctl, sem*, msg*, semtimedop, mq_*
        248, 249, 250, // add_key, request_key, keyctl
        105, 106, 109, 112, 113, 114, 116, 117, 119, 122, 123, 126, // setuid, setgid, setpgid, setsid, setreuid, setregid, setgroups, setresuid, setresgid, setfsuid, setfsgid, capset
        103, 134, 135, 153, 154, 155, 156, 159, 161, 163, 164, 165, 166, 167, 168, 169, 170, 171, 172, 173, 174, 175, 176, 177, 178, 179, 180, // syslog, uselib, personality, vhangup, modify_ldt, pivot_root … nfsservctl
        212, 227, 246, 272, 298, 300, 303, 304, 305, 308, 313, 320, 321, 323, // lookup_dcookie, clock_settime, kexec_load, unshare, perf_event_open, fanotify_init, name_to_handle_at, open_by_handle_at, clock_adjtime, setns, finit_module, kexec_file_load, bpf, userfaultfd
    ]);

    // In the same order, without those that are not there.
    private static readonly Calls Arm64 = new(0xC00000B7, NewThread: 220, Kill: 129, KillThread: 131, Limits: 261, Control: 29, Start: 221,
    [
        198, 203, 202, 200, 201, 199, 242,
        221, 281,
        117, 138, 130, 240, 270, 271, 272,
        140, 118, 119, 122, 30, 238, 239, 274,
        52, 55, 54, 53, 88, 33,
        5, 6, 7, 14, 15, 16,
        194, 196, 195, 190, 193, 191, 186, 189, 188, 187, 192, 180, 181, 182, 183, 184, 185,
        217, 218, 219,
        146, 144, 154, 157, 145, 143, 159, 147, 149, 151, 152, 91,
        116, 92, 58, 41, 171, 51, 89, 170, 40, 39, 224, 225, 142, 161, 162, 105, 106, 60, 42,
        18, 112, 104, 97, 241, 262, 264, 265, 266, 268, 273, 294, 280, 282,
    ]);

    // close_range, openat2, faccessat2, epoll_pwait2, futex_waitv, cachestat, map_shadow_stack, futex_wake, futex_wait, futex_requeue, mseal
    private static readonly uint[] AllowedNew = [436, 437, 439, 441, 449, 451, 453, 454, 455, 456, 462];

    /// <summary>Empty on other processors.</summary>
    /// <param name="mayStartItself">Another program can take the place of this one, but no new process can be made.</param>
    private static Instruction[] Filter(bool mayStartItself)
    {
        if ((RuntimeInformation.ProcessArchitecture switch { System.Runtime.InteropServices.Architecture.X64 => X64, System.Runtime.InteropServices.Architecture.Arm64 => Arm64, _ => null }) is not { } calls) return [];
        const uint thread = 0x10000; // CLONE_THREAD
        const uint typeIntoTerminal = 0x5412, controlConsole = 0x541C; // TIOCSTI, TIOCLINUX: the log may be a terminal.
        var self = (uint)Environment.ProcessId;
        var filter = new List<Instruction>
        {
            // Each number means another call in the 32-bit mode of the processor.
            new(Load, Architecture), new(IfEqual, calls.Architecture, 1, 0), new(Return, Kill),
            new(Load, Number),
        };

        // Newer calls than those known here, and io_uring, which could do the forbidden ones. The libraries then use the
        // older ones, such as clone instead of clone3, whose flags can't be seen from here.
        filter.Add(new(IfAtLeast, FirstNew, 0, (byte)(AllowedNew.Length * 2 + 1)));
        foreach (var call in AllowedNew) filter.AddRange([new(IfEqual, call, 0, 1), new(Return, Allowed)]);
        filter.Add(new(Return, Unknown));

        foreach (var call in calls.Forbidden.Where(c => !mayStartItself || c != calls.Start)) filter.AddRange([new(IfEqual, call, 0, 1), new(Return, Forbidden)]);
        // Threads, but no processes.
        filter.AddRange([new(IfEqual, calls.NewThread, 0, 4), new(Load, FirstArgument), new(IfAnyBit, thread, 0, 1), new(Return, Allowed), new(Return, Forbidden)]);
        // Only itself: .NET stops its threads this way.
        foreach (var call in new[] { calls.Kill, calls.KillThread })
            filter.AddRange([new(IfEqual, call, 0, 4), new(Load, FirstArgument), new(IfEqual, self, 0, 1), new(Return, Allowed), new(Return, Forbidden)]);
        filter.AddRange([new(IfEqual, calls.Limits, 0, 5), new(Load, FirstArgument), new(IfEqual, 0, 1, 0), new(IfEqual, self, 0, 1), new(Return, Allowed), new(Return, Forbidden)]);
        filter.AddRange([new(IfEqual, calls.Control, 0, 5), new(Load, SecondArgument), new(IfEqual, typeIntoTerminal, 1, 0), new(IfEqual, controlConsole, 0, 1), new(Return, Forbidden), new(Return, Allowed)]);
        filter.Add(new(Return, Allowed));
        return [.. filter];
    }

    /// <summary>The kernel's sock_filter.</summary>
    /// <param name="then">How many instructions to skip if the condition is true, and otherwise if it is not.</param>
    [StructLayout(LayoutKind.Sequential)]
    private readonly struct Instruction(ushort code, uint value, byte then = 0, byte otherwise = 0)
    {
        public readonly ushort Code = code;
        public readonly byte Then = then, Otherwise = otherwise;
        public readonly uint Value = value;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FilterProgram
    {
        public ushort Length;
        public Instruction* First;
    }

    private const int NoNewPrivileges = 38, DataLimit = 2, CoreLimit = 4;
    private const int SetFilter = 1, AllThreads = 1;
    private const int CreateRuleset = 444, AddRule = 445, RestrictSelf = 446;
    private static readonly int SeccompCall = RuntimeInformation.ProcessArchitecture == System.Runtime.InteropServices.Architecture.X64 ? 317 : 277;

    [LibraryImport("libc", SetLastError = true)]
    private static partial nint syscall(nint number, nint a, nint b, nint c, nint d);

    private static readonly int DiskPriorityCall = RuntimeInformation.ProcessArchitecture == System.Runtime.InteropServices.Architecture.X64 ? 251 : 30;

    [LibraryImport("libc")]
    private static partial int setpriority(int kind, int id, int priority);

    [LibraryImport("libc", SetLastError = true)]
    private static partial int prctl(int option, nuint a, nuint b, nuint c, nuint d);

    [LibraryImport("libc", SetLastError = true)]
    private static partial int getrlimit(int resource, ulong* limits);

    [LibraryImport("libc", SetLastError = true)]
    private static partial int setrlimit(int resource, ulong* limits);

    [LibraryImport("libc", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int open(string path, int flags);

    [LibraryImport("libc")]
    private static partial int close(int file);

    [LibraryImport("libc", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int setenv(string name, string value, int overwrite);

    [LibraryImport("libc", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int execv(string path, nint* arguments);
}
