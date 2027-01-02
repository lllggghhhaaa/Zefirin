using Zefirin.Contracts;
using Zefirin.Server.Videos;
using Zefirin.Storage;

namespace Zefirin.Server;

/// <summary>Turns what happens on the server into events, purges and alerts.</summary>
internal sealed class Events(Catalog catalog, StorageEngine storage, Outbox outbox, Transfers transfers, EarlyImages images, LosslessImages lossless, VideoJobs videos, ColdStorage cold, ServerOptions options, ILogger<Events> logger) : BackgroundService
{
    private readonly Dictionary<string, string> _problems = [];

    public override Task StartAsync(CancellationToken cancellationToken)
    {
        storage.Changed = OnFile;
        transfers.Ended = OnTransfer;
        return base.StartAsync(cancellationToken);
    }

    // Called while the file is locked, so this only puts it into a queue.
    private void OnFile(Guid projectId, FileEntry file, FileEntry? previous)
    {
        if (catalog.Find(projectId) is not { } project) return;
        if (!file.IsDeletion && !lossless.Add(project, file)) images.Add(project, file);
        if (!file.IsDeletion && !file.IsRestored && !ReferenceEquals(file, previous)) videos.Add(project, file);
        if (project.Webhooks is { Count: > 0 } && !(file.IsDeletion && previous is null))
        {
            outbox.Publish(project, file.IsDeletion
                ? new ServerEvent(Guid.CreateVersion7(), EventType.FileDeleted, file.Modified, project.Slug, file.Path)
                : new ServerEvent(Guid.CreateVersion7(), EventType.FileStored, ReferenceEquals(file, previous) ? DateTimeOffset.UtcNow : file.Modified, project.Slug, file.Path, file.Hash.ToString(), file.Length, file.ContentType));
        }

        // The address of the old content would go on showing it, or its old type, for as long as the CDN keeps it.
        if (project.Cdn is not null && previous is not null && project.IsPublic(file.Path) && (file.IsDeletion || file.Hash != previous.Hash || file.ContentType != previous.ContentType))
            foreach (var address in EventsApi.AddressesOf(project, previous, options)) outbox.Add(new Delivery(project.Id, Outbox.Cdn, Purge: address), always: project.Cdn.Type == CdnType.Purge);
    }

    private void OnTransfer(Guid projectId, TransferInfo transfer)
    {
        if (catalog.Find(projectId) is { } project)
            outbox.Publish(project, new ServerEvent(Guid.CreateVersion7(), EventType.TransferEnded, transfer.Finished ?? DateTimeOffset.UtcNow, project.Slug,
                Transfer: transfer.Id, Backup: transfer.Backup, Problem: Transfers.Problem(transfer)));
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(30));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                Look();
            }
            catch (Exception e)
            {
                logger.LogError(e, "Looking for problems failed. It is tried again");
            }
        }
    }

    /// <summary>Compares the problems with those of the last time and tells what is new and what is over.</summary>
    internal void Look()
    {
        if (options.Alerts.Url is null) return;
        var now = Problems().ToDictionary();
        foreach (var (key, text) in now.Where(p => !_problems.ContainsKey(p.Key))) Tell(EventType.ProblemFound, text);
        foreach (var (key, text) in _problems.Where(p => !now.ContainsKey(p.Key))) Tell(EventType.ProblemSolved, text);
        _problems.Clear();
        foreach (var (key, text) in now) _problems[key] = text;

        void Tell(EventType type, string text) =>
            outbox.Add(new Delivery(Guid.Empty, Outbox.Alerts, new ServerEvent(Guid.CreateVersion7(), type, DateTimeOffset.UtcNow, Problem: text)));
    }

    /// <summary>All that someone should look after, each with a key that stays the same as long as it lasts.</summary>
    public IEnumerable<KeyValuePair<string, string>> Problems()
    {
        foreach (var drive in storage.DriveStats())
        {
            if (drive.Missing) yield return new($"missing:{drive.Id}", $"Drive '{drive.Path}' is missing.");
            else if (!drive.Healthy) yield return new($"failed:{drive.Id}", $"Drive '{drive.Path}' is read-only: {drive.Error}");
            else if (drive.FreeBytes < drive.TotalBytes / 20) yield return new($"full:{drive.Id}", $"Drive '{drive.Path}' is more than 95% full.");
        }

        var health = storage.Health();
        if (health.Damaged is { Count: > 0 } damaged) yield return new("damaged", $"{damaged.Count} files are damaged and have no good copy.");
        if (health.LostParts > 0) yield return new("lost", $"The storage was found damaged in {health.LostParts} places at the start: files may be missing, or be back in an older state. The log of the server tells where.");
        if (videos.Problem is { } waiting) yield return new("videos", $"Videos can't be processed: {waiting}");
        foreach (var backup in transfers.BackupProblems()) yield return new($"backup:{backup.Project}/{backup.Backup}", $"The backup '{backup.Backup}' of project '{backup.Project}' is not complete: {backup.Problem}");
        foreach (var project in catalog.Projects)
        {
            if (cold.Problem(project.Id) is { } stuck) yield return new($"cold:{project.Id}", $"Cold storage of project '{project.Slug}' has a problem: {stuck}");
            foreach (var name in project.Webhooks?.Keys ?? [])
                if (outbox.Status(project.Id, name).Problem is { } problem) yield return new($"webhook:{project.Id}/{name}", $"The webhook '{name}' of project '{project.Slug}' fails: {problem}");
            if (project.Cdn is not null && outbox.Status(project.Id, Outbox.Cdn).Problem is { } cdn) yield return new($"cdn:{project.Id}", $"The CDN of project '{project.Slug}' can't be cleared: {cdn}");
        }
    }
}
