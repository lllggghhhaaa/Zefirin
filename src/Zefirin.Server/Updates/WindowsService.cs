using System.Runtime.Versioning;
using System.ServiceProcess;

namespace Zefirin.Server.Updates;

/// <summary>
/// Makes this process a Windows service. Windows is told at once that it runs, as opening large drives can take longer
/// than the 30 seconds it waits for that.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class WindowsService : ServiceBase
{
    private readonly CancellationTokenSource _stopping = new();
    private readonly ManualResetEventSlim _ended = new();
    private readonly Thread _thread;
    private bool _completed;

    public WindowsService(string name)
    {
        ServiceName = name;
        CanShutdown = true;
        AutoLog = false;
        _thread = new Thread(() => Run(this)) { IsBackground = true, Name = "Service" };
        _thread.Start();
    }

    /// <summary>Windows wants it to end.</summary>
    public CancellationToken Stopping => _stopping.Token;

    protected override void OnStop()
    {
        _stopping.Cancel();
        // It is over only when the storage is closed.
        for (var i = 0; i < 12 && !_ended.Wait(TimeSpan.FromSeconds(5)); i++) RequestAdditionalTime(TimeSpan.FromSeconds(10));
    }

    protected override void OnShutdown() => OnStop();

    /// <summary>It ends as it should. Without this, Windows takes it for a crash and starts it again.</summary>
    public void Completed() => _completed = true;

    /// <summary>Call it when everything is closed.</summary>
    protected override void Dispose(bool disposing)
    {
        if (disposing && _completed)
        {
            _completed = false;
            _ended.Set();
            if (!_stopping.IsCancellationRequested) Stop();
            _thread.Join(TimeSpan.FromSeconds(5));
        }

        base.Dispose(disposing);
    }
}
