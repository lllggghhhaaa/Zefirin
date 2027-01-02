using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace Zefirin.Server.Videos;

/// <param name="Output">What it wrote to standard output.</param>
/// <param name="Error">The end of what it wrote to standard error.</param>
internal sealed record MediaResult(int ExitCode, string Output, string Error);

/// <summary>When a program gets processor time.</summary>
/// <param name="Due">Until then, only what nothing else needs. Null if somebody waits for it, which is only for what is done quickly.</param>
internal readonly record struct MediaPriority(DateTimeOffset? Due)
{
    public static readonly MediaPriority Urgent = new(null);

    public bool IsUrgent => Due is null;

    /// <summary>It has waited for so long that it gets a little time in any case.</summary>
    public bool IsOverdue => Due < DateTimeOffset.UtcNow;
}

/// <summary>
/// Runs FFmpeg in the sandbox. As long as something runs in the background, it measures every second how busy the
/// computer is, and gives those programs only what is left of the target.
/// </summary>
internal sealed partial class MediaRunner(ServerOptions options, Traffic traffic, ILogger<MediaRunner> logger) : IAsyncDisposable
{
    private const int MaxOutput = 64 * 1024 * 1024, MaxError = 4000;
    private const int IdleSeconds = 10; // Until measuring stops. One video takes several programs, one after the other.
    private const int Slices = 10; // Of each second, on systems where programs are paused.
    private const long SpareMemory = 1024L * 1024 * 1024;
    private static readonly TimeSpan MaxProcessorTime = TimeSpan.FromHours(2);

    private sealed class Running(Process process, WindowsJob? job, int threads, MediaPriority priority)
    {
        public Process Process => process;
        public WindowsJob? Job => job;
        public int Threads => threads;
        public MediaPriority Priority => priority;
        public bool Paused { get; set; }
        public TimeSpan Used { get; set; }
    }

    private readonly Lock _lock = new();
    private readonly List<Running> _running = [];
    private readonly List<(int Threads, MediaPriority Priority, TaskCompletionSource Turn)> _waiting = [];
    private readonly CancellationTokenSource _stopping = new();
    private Task _control = Task.CompletedTask;
    private bool _controlling, _reported;
    private int _starting, _startingThreads; // Have their turn, but don't run yet.
    private double _share, _ended;

    /// <summary>Of the computer that encoders may use now, as a part of 1. For the statistics.</summary>
    public double Share
    {
        get
        {
            lock (_lock) return _running.Exists(r => !r.Priority.IsUrgent) ? _share : 0;
        }
    }

    public int Count
    {
        get
        {
            lock (_lock) return _running.Count;
        }
    }

    /// <param name="folder">The only one the program can write to.</param>
    /// <param name="threads">How many it uses.</param>
    public async Task<MediaResult> RunAsync(string program, IReadOnlyList<string> arguments, string folder, int threads, MediaPriority priority, CancellationToken cancellationToken)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _stopping.Token);
        if (!priority.IsUrgent) await TakeTurnAsync(threads, priority, stop.Token);
        Running running;
        try
        {
            running = Start(program, arguments, folder, threads, priority);
        }
        finally
        {
            if (!priority.IsUrgent)
                lock (_lock) (_starting, _startingThreads) = (_starting - 1, _startingThreads - threads);
        }

        try
        {
            await using var kill = stop.Token.Register(() => Kill(running));
            var output = ReadAsync(running.Process.StandardOutput.BaseStream, MaxOutput, keepEnd: false);
            var error = ReadAsync(running.Process.StandardError.BaseStream, MaxError, keepEnd: true);
            running.Process.StandardInput.BaseStream.WriteByte((byte)'\n');
            running.Process.StandardInput.Close();
            await Task.WhenAll(output, error, running.Process.WaitForExitAsync(CancellationToken.None));
            stop.Token.ThrowIfCancellationRequested();
            return new MediaResult(running.Process.ExitCode, await output, (await error).Trim());
        }
        finally
        {
            lock (_lock)
            {
                Measure(running);
                _running.Remove(running);
                if (!running.Priority.IsUrgent) _ended += running.Used.TotalSeconds;
                HandOut(); // The next one can have its place at once.
            }

            Kill(running);
            running.Job?.Dispose();
            running.Process.Dispose();
        }
    }

    private static async Task<string> ReadAsync(Stream stream, int most, bool keepEnd)
    {
        var text = new MemoryStream();
        var buffer = new byte[16 * 1024];
        while (await stream.ReadAsync(buffer) is > 0 and var read)
        {
            // It has to be read in any case, or the program would wait.
            if (keepEnd && text.Length > most) text.SetLength(0);
            if (text.Length <= most) text.Write(buffer, 0, read);
        }

        return Encoding.UTF8.GetString(text.GetBuffer(), 0, (int)text.Length);
    }

    private Running Start(string program, IReadOnlyList<string> arguments, string folder, int threads, MediaPriority priority)
    {
        var worker = options.Images.WorkerPath! + (OperatingSystem.IsWindows() && !options.Images.WorkerPath!.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? ".exe" : "");
        var start = new ProcessStartInfo(worker, ["run", folder, $"{options.Videos.MemoryMegabytes}", program, .. arguments])
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            WorkingDirectory = folder,
        };
        ImageWorkers.CleanEnvironment(start, folder);
        if (!Interlocked.Exchange(ref _reported, true)) start.Environment["ZEFIRIN_REPORT"] = "1";

        var process = Process.Start(start)!;
        WindowsJob? job = null;
        try
        {
            if (OperatingSystem.IsWindows())
            {
                job = new WindowsJob(100, options.Videos.MemoryMegabytes * 1024L * 1024);
                job.Add(process);
                process.PriorityClass = priority.IsUrgent ? ProcessPriorityClass.BelowNormal : ProcessPriorityClass.Idle;
            }

            var running = new Running(process, job, threads, priority);
            lock (_lock)
            {
                _running.Add(running);
                Apply();
            }

            return running;
        }
        catch
        {
            process.Kill(entireProcessTree: true);
            process.Dispose();
            job?.Dispose();
            throw;
        }
    }

    private static void Kill(Running running)
    {
        try
        {
            if (running.Job is { } job) job.Kill();
            else if (!running.Process.HasExited) running.Process.Kill(); // Also one that is paused.
        }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            // Has ended already.
        }
    }

    /* ---- Sharing the processors ---- */

    private Task TakeTurnAsync(int threads, MediaPriority priority, CancellationToken cancellationToken)
    {
        var turn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_lock)
        {
            cancellationToken.ThrowIfCancellationRequested();
            _waiting.Add((threads, priority, turn));
            if (!_controlling)
            {
                _controlling = true;
                _control = Task.Run(ControlAsync, CancellationToken.None);
            }
            else
            {
                HandOut();
            }
        }

        // If it is given up at the moment it gets its turn, the turn is given back.
        return WaitAsync();

        async Task WaitAsync()
        {
            await using var _ = cancellationToken.Register(() =>
            {
                lock (_lock)
                {
                    _waiting.RemoveAll(w => w.Turn == turn);
                    turn.TrySetCanceled(cancellationToken);
                }
            });
            await turn.Task;
        }
    }

    // Runs only as long as there is something to run.
    private async Task ControlAsync()
    {
        try
        {
            var before = SystemLoad.Processors();
            var used = 0.0;
            lock (_lock) (_share, used) = (0, Measure());
            for (var idle = 0; ;)
            {
                var late = await WaitASecondAsync();
                lock (_lock)
                {
                    idle = _running.Count == 0 && _waiting.Count == 0 && _starting == 0 ? idle + 1 : 0;
                    if (idle >= IdleSeconds || idle > 0 && _stopping.IsCancellationRequested)
                    {
                        _controlling = false;
                        return;
                    }

                    var now = SystemLoad.Processors();
                    var ours = Measure();
                    if (now is { } current && before is { } earlier && current.Possible > earlier.Possible)
                    {
                        var possible = current.Possible - earlier.Possible;
                        var others = Math.Clamp((current.Busy - earlier.Busy - (ours - used)) / possible, 0, 1);
                        var least = _running.Exists(r => r.Priority.IsOverdue) || _waiting.Exists(w => w.Priority.IsOverdue) ? 1 / SystemLoad.Count : 0;
                        _share = ProcessorShare.Next(_share, others, options.Videos.CpuPercentAt(TimeOnly.FromDateTime(DateTime.Now)) / 100.0, traffic.IsSlow || late > TimeSpan.FromMilliseconds(200), least);
                    }
                    else if (now is null)
                    {
                        _share = options.Videos.CpuPercentAt(TimeOnly.FromDateTime(DateTime.Now)) / 100.0; // It can't be measured here.
                    }

                    (before, used) = (now, ours);
                    Apply();
                    HandOut();
                }
            }
        }
        catch (Exception e)
        {
            logger.LogError(e, "Sharing the processors with FFmpeg failed");
            lock (_lock)
            {
                _controlling = false;
                foreach (var waiting in _waiting) waiting.Turn.TrySetException(e);
                _waiting.Clear();
            }
        }
    }

    /// <summary>Processor time of all that ran in the background, since the start.</summary>
    private double Measure()
    {
        foreach (var running in _running)
        {
            Measure(running);
            if (running.Used <= MaxProcessorTime) continue;
            logger.LogWarning("FFmpeg was stopped, as it took more than {Hours} hours of processor time for one piece", MaxProcessorTime.TotalHours);
            Kill(running);
        }

        return _ended + _running.Where(r => !r.Priority.IsUrgent).Sum(r => r.Used.TotalSeconds);
    }

    private static void Measure(Running running)
    {
        try
        {
            if (running.Job is not null)
            {
                running.Used = running.Job.ProcessorTime();
                return;
            }

            running.Process.Refresh();
            running.Used = running.Process.TotalProcessorTime;
        }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            // Has just ended.
        }
    }

    /// <summary>Lets those run that the share is enough for. Needs the lock.</summary>
    private void HandOut()
    {
        while (_waiting.Count > 0)
        {
            var next = Math.Max(0, _waiting.FindIndex(w => w.Priority.IsOverdue));
            var (threads, _, turn) = _waiting[next];
            var busy = _running.Where(r => !r.Priority.IsUrgent).ToList();
            var count = busy.Count + _starting;
            var booked = busy.Sum(r => r.Threads) + _startingThreads;
            var room = _share * SystemLoad.Count;
            // One alone may start with less, and is slowed down. Not with nothing at all: it would only take memory.
            if (count >= options.Videos.Pieces || (count == 0 ? room < 0.5 : booked + threads > room + 0.5)) return;
            if (count > 0 && SystemLoad.FreeMemory() < options.Videos.MemoryMegabytes * 1024L * 1024 / 2 + SpareMemory) return;
            _waiting.RemoveAt(next);
            if (!turn.TrySetResult()) continue;
            _starting++;
            _startingThreads += threads;
        }
    }

    /// <summary>On Windows, gives each its part of the share. Needs the lock.</summary>
    private void Apply()
    {
        var all = _running.Where(r => !r.Priority.IsUrgent).ToList();
        var threads = all.Sum(r => r.Threads);
        foreach (var running in all)
        {
            if (running.Job is not { } job) continue;
            try
            {
                job.Limit(_share * running.Threads / threads);
            }
            catch (System.ComponentModel.Win32Exception e)
            {
                logger.LogDebug(e, "The processor share could not be changed");
            }
        }
    }

    /// <summary>Elsewhere, pauses them for a part of each second. Returns how much longer than a second it took.</summary>
    private async Task<TimeSpan> WaitASecondAsync()
    {
        var started = Stopwatch.GetTimestamp();
        if (OperatingSystem.IsWindows())
        {
            await Task.Delay(1000, CancellationToken.None);
            return Stopwatch.GetElapsedTime(started) - TimeSpan.FromSeconds(1);
        }

        for (var slice = 0; slice < Slices; slice++)
        {
            double part;
            lock (_lock)
            {
                var threads = _running.Where(r => !r.Priority.IsUrgent).Sum(r => r.Threads);
                part = threads == 0 ? 1 : _share * SystemLoad.Count / threads;
                Pause(part < 0.03);
            }

            const int length = 1000 / Slices;
            var run = part is >= 0.03 and < 0.97 ? (int)(length * part) : length;
            await Task.Delay(run, CancellationToken.None);
            if (run == length) continue;
            lock (_lock) Pause(true);
            await Task.Delay(length - run, CancellationToken.None);
        }

        return Stopwatch.GetElapsedTime(started) - TimeSpan.FromSeconds(1);
    }

    private void Pause(bool pause)
    {
        foreach (var running in _running)
        {
            if (running.Priority.IsUrgent || running.Paused == pause) continue;
            running.Paused = pause;
            // SIGSTOP and SIGCONT have other numbers on macOS.
            _ = kill(running.Process.Id, pause ? OperatingSystem.IsLinux() ? 19 : 17 : OperatingSystem.IsLinux() ? 18 : 19);
        }
    }

    /// <summary>Ends programs of a server that was killed: they may be paused and would stay forever. Windows does that by itself.</summary>
    public static void KillLeftovers(string folder)
    {
        if (!OperatingSystem.IsLinux()) return;
        foreach (var process in Directory.EnumerateDirectories("/proc"))
        {
            if (!int.TryParse(Path.GetFileName(process), out var id) || id == Environment.ProcessId) continue;
            try
            {
                if (new DirectoryInfo(Path.Combine(process, "cwd")).LinkTarget?.StartsWith(folder, StringComparison.Ordinal) == true) _ = kill(id, 9);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // Has ended, or is another user's.
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _stopping.CancelAsync();
        try
        {
            await _control.WaitAsync(TimeSpan.FromSeconds(5));
        }
        catch (TimeoutException)
        {
        }
    }

    [LibraryImport("libc")]
    private static partial int kill(int process, int signal);
}
