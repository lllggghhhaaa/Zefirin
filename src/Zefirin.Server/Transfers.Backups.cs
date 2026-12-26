using Zefirin.Contracts;

namespace Zefirin.Server;

/// <summary>Backups: exports that start by themselves.</summary>
internal sealed partial class Transfers
{
    private static readonly TimeSpan RetryAfter = TimeSpan.FromHours(1);
    private static readonly TimeSpan RetrySomeAfter = TimeSpan.FromDays(1); // Only some files failed.

    private readonly Lock _starting = new();
    private Task _schedule = Task.CompletedTask;

    private async Task ScheduleAsync()
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(15));
        try
        {
            do
            {
                try
                {
                    StartDueBackups(DateTimeOffset.UtcNow);
                }
                catch (Exception e)
                {
                    _logger.LogError(e, "Starting the backups failed. It is tried again");
                }
            }
            while (await timer.WaitForNextTickAsync(_stopping.Token));
        }
        catch (OperationCanceledException)
        {
            // Shutting down.
        }
    }

    internal void StartDueBackups(DateTimeOffset now)
    {
        foreach (var project in _catalog.Projects)
            foreach (var (name, job) in project.Backups ?? new Dictionary<string, BackupJob>())
                if (NextStart(project.Id, job) <= now) StartBackup(project.Id, name, now);
    }

    /// <summary>Null if it is running already or was deleted.</summary>
    public TransferInfo? StartBackup(Guid projectId, string name, DateTimeOffset now)
    {
        lock (_starting)
        {
            if (_catalog.Find(projectId) is not { } project || project.Backups?.GetValueOrDefault(name) is not { } job) return null;
            if (List(projectId).Any(t => t.Backup == name && t.Finished is null)) return null;
            var transfer = Start(project, new CreateTransfer(TransferKind.Export, job.Settings.Connection, job.Settings.From, job.Settings.To), name);
            Change(projectId, name, b => b with { LastStarted = now, LastTransfer = transfer.Id });
            return transfer;
        }
    }

    private void EndBackup(Guid project, TransferInfo transfer)
    {
        var problem = Problem(transfer);
        if (problem is not null) _logger.LogWarning("The backup {Backup} of project {Project} is not complete: {Problem}", transfer.Backup, project, problem);
        try
        {
            // Its settings may have changed meanwhile, so that it was for another place.
            if (problem is null && transfer.State == TransferState.Completed)
                Change(project, transfer.Backup!, b => (b.Settings.Connection, b.Settings.From, b.Settings.To) == (transfer.Connection, transfer.From, transfer.To)
                    ? b with { LastCompleted = transfer.Created } : b);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _logger.LogError(e, "The end of the backup {Backup} could not be saved", transfer.Backup);
        }
    }

    private void Change(Guid project, string name, Func<BackupJob, BackupJob> change) => _catalog.Update(project, p =>
        p.Backups?.GetValueOrDefault(name) is { } job ? p with { Backups = p.Backups.ToDictionary(b => b.Key, b => b.Key == name ? change(job) : b.Value) } : null);

    /// <summary>In the past if one is due, for example because the server was not running at that time.</summary>
    private DateTimeOffset NextStart(Guid project, BackupJob job)
    {
        if (job.LastStarted is not { } last) return job.Created;
        var next = NextAfter(job.Settings, last);
        // Perhaps the network was down or the service busy: don't wait for a whole day or week.
        var retry = LastOf(project, job) switch
        {
            { State: TransferState.Failed, Finished: { } end } => end + RetryAfter,
            { State: TransferState.Completed, Copied: 0, Skipped: 0, Failed: > 0, Finished: { } end } => end + RetryAfter,
            { State: TransferState.Completed, Failed: > 0, Finished: { } end } => end + RetrySomeAfter,
            _ => next,
        };
        return retry < next ? retry : next;
    }

    internal static DateTimeOffset NextAfter(BackupSettings settings, DateTimeOffset last)
    {
        var time = last.UtcDateTime;
        var next = settings.Interval switch
        {
            BackupInterval.Hourly => time.Date.AddHours(time.Hour + 1),
            BackupInterval.Daily => time.Date.AddHours(settings.Hour),
            _ => time.Date.AddDays(((int)settings.Day - (int)time.DayOfWeek + 7) % 7).AddHours(settings.Hour),
        };
        if (next <= time) next = next.AddDays(settings.Interval == BackupInterval.Weekly ? 7 : 1);
        return new DateTimeOffset(next, TimeSpan.Zero);
    }

    private TransferInfo? LastOf(Guid project, BackupJob job) => job.LastTransfer is { } id ? Find(project, id) : null;

    public IReadOnlyList<BackupInfo> Backups(Project project) =>
    [
        .. (project.Backups ?? new Dictionary<string, BackupJob>()).OrderBy(b => b.Key, StringComparer.Ordinal).Select(b =>
        {
            var last = LastOf(project.Id, b.Value);
            return new BackupInfo(b.Key, b.Value.Settings, b.Value.Created, b.Value.LastCompleted,
                last is { Finished: null } ? null : NextStart(project.Id, b.Value), last);
        }),
    ];

    /// <summary>Backups whose last run is not complete.</summary>
    public IReadOnlyList<BackupProblem> BackupProblems() =>
    [
        .. _catalog.Projects.SelectMany(p => (p.Backups ?? new Dictionary<string, BackupJob>())
            .Select(b => (Project: p, Name: b.Key, Job: b.Value, Problem: LastOf(p.Id, b.Value) is { Finished: not null } last ? Problem(last) : null)))
            .Where(b => b.Problem is not null).Select(b => new BackupProblem(b.Project.Slug, b.Name, b.Problem!, b.Job.LastCompleted)),
    ];

    /// <summary>Why an ended transfer is not complete; null if it is.</summary>
    internal static string? Problem(TransferInfo transfer) => transfer switch
    {
        { State: TransferState.Failed } => transfer.Error,
        { State: TransferState.Canceled } => "It was stopped.",
        { Failed: > 0 } => transfer.Failed == 1 ? "1 file could not be copied." : $"{transfer.Failed} files could not be copied.",
        _ => null,
    };
}
