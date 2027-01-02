using System.Diagnostics;
using System.Runtime.InteropServices;
using Zefirin.Imaging;

namespace Zefirin.Server;

/// <summary>The image could not be processed this time: too much to do, or the worker was stopped or crashed.</summary>
internal sealed class ImageWorkerException(string message, bool busy) : Exception(message)
{
    public bool Busy { get; } = busy;
}

/// <summary>Place of an image in the queue for a worker.</summary>
/// <param name="background">Nobody waits for it, so it lets everybody else go first.</param>
internal sealed class ImageTurn(bool background)
{
    /// <summary>Changed only by the workers, while they hold their lock.</summary>
    public bool Background { get; set; } = background;
}

/// <summary>
/// Runs the programs that decode and encode images. A malicious image can then at worst take over a process that holds
/// no keys, and one that never finishes or takes too much memory doesn't hurt the server.
/// </summary>
internal sealed class ImageWorkers : IAsyncDisposable
{
    private const string FolderPrefix = "zefirin-images-";
    private const int MaxResultBytes = 256 * 1024 * 1024;
    private const int JobsPerProcess = 1000; // Then a new one, in case the native libraries leak.
    private static readonly TimeSpan IdleTime = TimeSpan.FromMinutes(5);

    private sealed class Slot(int number)
    {
        public int Number { get; } = number;
        public Process? Process { get; set; }
        public int Jobs { get; set; }
        public long LastUsed { get; set; }
    }

    private readonly ImageOptions _options;
    private readonly string? _jxlLibrary;
    private readonly ILogger<ImageWorkers> _logger;
    private readonly Lock _lock = new();
    private readonly List<Slot> _free = []; // The one used last is at the end and is taken first, so that the others can stop.
    private readonly List<(ImageTurn Turn, TaskCompletionSource<Slot> Slot)> _queue = [];
    private readonly int _count;
    private readonly string _folder = Path.Combine(Path.GetTempPath(), $"{FolderPrefix}{Environment.ProcessId}-{Guid.NewGuid():N}");
    private readonly WindowsJob? _job;
    private readonly CancellationTokenSource _stopping = new();
    private int _waiting, _visitors;
    private bool _reported;

    /// <summary>With those being processed.</summary>
    public int Waiting => Volatile.Read(ref _waiting);

    public ImageWorkers(ServerOptions options, ILogger<ImageWorkers> logger) : this(options.Images, logger, null)
    {
    }

    /// <param name="jxlLibrary">Then they only pack and unpack JPEGs.</param>
    internal ImageWorkers(ImageOptions options, ILogger<ImageWorkers> logger, string? jxlLibrary)
    {
        (_options, _logger, _jxlLibrary) = (options, logger, jxlLibrary);
        if (_options.CpuPercent is < 1 or > 100) throw new ArgumentException("Images:CpuPercent must be between 1 and 100.");
        if (OperatingSystem.IsWindows()) _job = new WindowsJob(_options.CpuPercent);
        else if (_options.CpuPercent < 100) logger.LogWarning("Images:CpuPercent has no effect on this system; set Images:Workers instead");
        DeleteLeftovers();
        _count = Math.Max(1, _options.Workers);
        for (var i = _count - 1; i >= 0; i--) _free.Add(new Slot(i));
    }

    /// <summary>Removes the folders of servers that were killed.</summary>
    private static void DeleteLeftovers()
    {
        foreach (var folder in Directory.EnumerateDirectories(Path.GetTempPath(), FolderPrefix + "*"))
        {
            if (!int.TryParse(Path.GetFileName(folder)[FolderPrefix.Length..].Split('-')[0], out var id)) continue;
            try
            {
                using var owner = Process.GetProcessById(id);
            }
            catch (ArgumentException)
            {
                try
                {
                    Directory.Delete(folder, recursive: true);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    // Another user's, or another server is deleting it too.
                }
            }
        }
    }

    /// <param name="turn">Null: somebody waits for it.</param>
    public async Task<(ImageJobResult Result, byte[] Data)> RunAsync(ImageJob job, ReadOnlyMemory<byte> image, ImageTurn? turn = null)
    {
        turn ??= new ImageTurn(background: false);
        // Work in the background takes no place away from those who wait.
        var visitor = !turn.Background;
        if (visitor && Interlocked.Increment(ref _visitors) > _options.MaxWaiting + _count)
        {
            Interlocked.Decrement(ref _visitors);
            throw new ImageWorkerException("Too many images are being processed. Try again in a moment.", busy: true);
        }

        Interlocked.Increment(ref _waiting);
        Slot? slot = null;
        try
        {
            slot = await TakeAsync(turn);
            return await RunAsync(slot, job, image);
        }
        finally
        {
            Interlocked.Decrement(ref _waiting);
            if (visitor) Interlocked.Decrement(ref _visitors);
            if (slot is not null) Return(slot);
        }
    }

    /// <summary>Somebody waits for this image now.</summary>
    public void Hurry(ImageTurn turn)
    {
        lock (_lock)
        {
            if (!turn.Background) return;
            turn.Background = false;
            HandOut();
        }
    }

    private Task<Slot> TakeAsync(ImageTurn turn)
    {
        var slot = new TaskCompletionSource<Slot>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_lock)
        {
            _stopping.Token.ThrowIfCancellationRequested();
            _queue.Add((turn, slot));
            HandOut();
        }

        return slot.Task;
    }

    private void Return(Slot slot)
    {
        lock (_lock)
        {
            _free.Add(slot);
            HandOut();
        }
    }

    // Only while holding the lock.
    private void HandOut()
    {
        while (_free.Count > 0 && _queue.Count > 0)
        {
            var next = _queue.FindIndex(w => !w.Turn.Background);
            if (next < 0)
            {
                // The last free worker is kept for the next visitor, unless there is only one at all.
                if (_free.Count == 1 && _count > 1) return;
                next = 0;
            }

            var slot = _free[^1];
            _free.RemoveAt(_free.Count - 1);
            _queue[next].Slot.SetResult(slot);
            _queue.RemoveAt(next);
        }
    }

    private async Task<(ImageJobResult, byte[])> RunAsync(Slot slot, ImageJob job, ReadOnlyMemory<byte> image)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_stopping.Token);
        timeout.CancelAfter(_options.Timeout);
        var completed = false;
        try
        {
            if (slot.Process is not { HasExited: false })
            {
                Stop(slot);
                Start(slot);
            }

            var process = slot.Process!;
            await Protocol.WriteAsync(process.StandardInput.BaseStream, job, ImagingJson.Default.ImageJob, image, timeout.Token);
            var answer = await Protocol.ReadAsync(process.StandardOutput.BaseStream, ImagingJson.Default.ImageJobResult, MaxResultBytes, timeout.Token)
                ?? throw new EndOfStreamException("The worker ended.");
            completed = true;
            return answer;
        }
        catch (Exception e) when (!_stopping.IsCancellationRequested)
        {
            _logger.LogWarning(e, "An image worker was stopped after a failure");
            throw new ImageWorkerException("The image could not be processed.", busy: false);
        }
        finally
        {
            slot.LastUsed = Environment.TickCount64;
            if (!completed || ++slot.Jobs >= JobsPerProcess) Stop(slot);
        }
    }

    private void Start(Slot slot)
    {
        var folder = Path.Combine(_folder, slot.Number.ToString());
        Directory.CreateDirectory(folder);
        var program = _options.WorkerPath! + (OperatingSystem.IsWindows() && !_options.WorkerPath!.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? ".exe" : "");
        var start = new ProcessStartInfo(program, _jxlLibrary is null ? [folder] : [folder, _jxlLibrary])
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            CreateNoWindow = true,
            WorkingDirectory = folder,
        };

        CleanEnvironment(start, folder);
        if (!Interlocked.Exchange(ref _reported, true)) start.Environment["ZEFIRIN_REPORT"] = "1"; // Whether the sandbox lacks something.

        var process = Process.Start(start)!;
        (slot.Process, slot.Jobs) = (process, 0);
        try
        {
            if (OperatingSystem.IsWindows()) _job!.Add(process);
            if (_jxlLibrary is null) process.PriorityClass = ProcessPriorityClass.BelowNormal; // Sending files comes first.
        }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            // Without its limits it must not run.
            Stop(slot);
            throw;
        }
    }

    /// <summary>Leaves only the variables a program needs: those of the server may hold secrets.</summary>
    public static void CleanEnvironment(ProcessStartInfo start, string folder)
    {
        var keep = start.Environment.Where(v => v.Key.ToUpperInvariant() is "PATH" or "SYSTEMROOT" or "DOTNET_ROOT" or "DOTNET_ROOT_X64" or "DOTNET_ROOT_ARM64" or "LD_LIBRARY_PATH").ToList();
        start.Environment.Clear();
        foreach (var (name, value) in keep) start.Environment[name] = value;
        start.Environment["TEMP"] = start.Environment["TMP"] = start.Environment["TMPDIR"] = folder;
        start.Environment["DOTNET_EnableDiagnostics"] = "0";
    }

    private static void Stop(Slot slot)
    {
        if (slot.Process is not { } process) return;
        slot.Process = null;
        try
        {
            process.Kill();
            process.WaitForExit(5000);
        }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            // Has ended already.
        }

        process.Dispose();
    }

    /// <summary>Ends processes that have had nothing to do for some time, to free their memory.</summary>
    public void StopIdle()
    {
        List<Slot> idle;
        lock (_lock)
        {
            idle = _free.FindAll(s => s.Process is not null && Environment.TickCount64 - s.LastUsed > IdleTime.TotalMilliseconds);
            _free.RemoveAll(idle.Contains);
        }

        foreach (var slot in idle) Stop(slot);
        lock (_lock)
        {
            _free.InsertRange(0, idle);
            HandOut();
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _stopping.CancelAsync();
        lock (_lock)
        {
            foreach (var (_, slot) in _queue) slot.SetCanceled(_stopping.Token);
            _queue.Clear();
        }

        // Every slot comes back once its job has noticed.
        using var patience = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try
        {
            for (var stopped = 0; stopped < _count;)
            {
                Slot[] free;
                lock (_lock)
                {
                    free = [.. _free];
                    _free.Clear();
                }

                foreach (var slot in free) Stop(slot);
                if ((stopped += free.Length) < _count) await Task.Delay(10, patience.Token);
            }

            if (Directory.Exists(_folder)) Directory.Delete(_folder, recursive: true);
        }
        catch (Exception e) when (e is OperationCanceledException or IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(e, "Cleaning up after the image workers failed");
        }

        _job?.Dispose();
    }
}

/// <summary>Limits for a group of processes: memory and processor time, and they end together with the server.</summary>
internal sealed partial class WindowsJob : IDisposable
{
    private const uint ProcessMemory = 0x100, KillOnClose = 0x2000;
    private const int BasicAccountingInformation = 1, ExtendedLimitInformation = 9, CpuRateControlInformation = 15;
    private const uint RateEnabled = 1, RateHardCap = 4;
    private const long MaxMemory = 1536L * 1024 * 1024;

    private readonly nint _handle;

    public unsafe WindowsJob(int cpuPercent, long maxMemory = MaxMemory)
    {
        _handle = CreateJobObjectW(0, 0);
        if (_handle == 0) throw new System.ComponentModel.Win32Exception();
        var limits = new ExtendedLimits
        {
            Flags = ProcessMemory | KillOnClose,
            ProcessMemoryLimit = (nuint)maxMemory,
        };
        if (!SetInformationJobObject(_handle, ExtendedLimitInformation, &limits, (uint)sizeof(ExtendedLimits))) throw new System.ComponentModel.Win32Exception();
        if (cpuPercent < 100) Limit(cpuPercent / 100.0);
    }

    /// <summary>Also while they run.</summary>
    /// <param name="share">Of all processors, as a part of 1.</param>
    public unsafe void Limit(double share)
    {
        var rate = new CpuRate { Flags = RateEnabled | RateHardCap, Rate = (uint)Math.Clamp(share * 10_000, 1, 10_000) };
        if (!SetInformationJobObject(_handle, CpuRateControlInformation, &rate, (uint)sizeof(CpuRate))) throw new System.ComponentModel.Win32Exception();
    }

    /// <summary>What all of them used so far.</summary>
    public unsafe TimeSpan ProcessorTime()
    {
        Accounting used;
        return QueryInformationJobObject(_handle, BasicAccountingInformation, &used, (uint)sizeof(Accounting), 0) ? TimeSpan.FromTicks(used.User + used.Kernel) : TimeSpan.Zero;
    }

    public void Kill() => TerminateJobObject(_handle, 1);

    public void Add(Process process)
    {
        if (!AssignProcessToJobObject(_handle, process.Handle)) throw new System.ComponentModel.Win32Exception();
    }

    public void Dispose() => CloseHandle(_handle);

    [StructLayout(LayoutKind.Sequential)]
    private struct CpuRate
    {
        public uint Flags, Rate; // In hundredths of a percent.
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ExtendedLimits
    {
        public long ProcessTime, JobTime;
        public uint Flags;
        public nuint MinWorkingSet, MaxWorkingSet;
        public uint ActiveProcesses;
        public nuint Affinity;
        public uint Priority, Scheduling;
        public ulong Read, Write, Other, ReadBytes, WriteBytes, OtherBytes;
        public nuint ProcessMemoryLimit, JobMemoryLimit, PeakProcess, PeakJob;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Accounting
    {
        public long User, Kernel, PeriodUser, PeriodKernel;
        public uint PageFaults, Processes, Active, Terminated;
    }

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool QueryInformationJobObject(nint job, int kind, void* value, uint length, nint returned);

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool TerminateJobObject(nint job, uint code);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial nint CreateJobObjectW(nint security, nint name);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool SetInformationJobObject(nint job, int kind, void* value, uint length);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool AssignProcessToJobObject(nint job, nint process);

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseHandle(nint handle);
}
