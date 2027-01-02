using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Zefirin.Contracts;
using Zefirin.Server.Adapters;
using Zefirin.Storage;

namespace Zefirin.Server;

/// <param name="Cursor">Everything up to here is done; a restart goes on after it.</param>
internal sealed record StoredTransfer(Guid Project, TransferInfo Info, string? Cursor);

[JsonSourceGenerationOptions(UseStringEnumConverter = true)]
[JsonSerializable(typeof(StoredTransfer))]
internal sealed partial class TransferJson : JsonSerializerContext;

/// <summary>Copies files between projects and what they are connected to in the background, and goes on after a restart.</summary>
internal sealed partial class Transfers : IHostedService
{
    private const int PageSize = 1000;
    private const int KeptPerProject = 50;
    private const int KeptPerBackup = 10;
    private const int MaxFailures = 100; // Kept with their reasons. If there is nothing but failures by then, it stops.
    internal const int InMemoryLength = 16 * 1024 * 1024; // Files up to this size are sent in one piece.

    private sealed class Transfer(StoredTransfer stored) : IDisposable
    {
        private readonly List<TransferFailure> _failures = [.. stored.Info.Failures];
        private TransferInfo _info = stored.Info;

        public Guid Project { get; } = stored.Project;
        public string? Cursor { get; set; } = stored.Cursor;
        public CancellationTokenSource Canceling { get; } = new();
        public Lock Saving { get; } = new();
        public Task Task { get; set; } = Task.CompletedTask;

        public TransferInfo Info
        {
            get { lock (_failures) return _info; }
        }

        public bool Active => Info.State is TransferState.Waiting or TransferState.Running;

        public void Change(Func<TransferInfo, TransferInfo> change)
        {
            lock (_failures) _info = change(_info);
        }

        public void Fail(string path, string reason)
        {
            lock (_failures)
            {
                if (_failures.Count < MaxFailures) _failures.Add(new TransferFailure(path, reason));
                _info = _info with { Failed = _info.Failed + 1, Failures = [.. _failures] };
            }
        }

        public void Dispose() => Canceling.Dispose();
    }

    /// <summary>The whole transfer can't go on.</summary>
    private sealed class StoppedException(string message) : Exception(message);

    private readonly Catalog _catalog;
    private readonly StorageEngine _storage;
    private readonly ServerOptions _options;
    private readonly ILogger<Transfers> _logger;
    private readonly HttpClient _http = AdapterFactory.CreateHttp();
    private readonly ConcurrentDictionary<Guid, Transfer> _transfers = new();
    private readonly SemaphoreSlim _room = new(2, 2); // More at once would only share the same network.
    private readonly CancellationTokenSource _stopping = new();

    public Transfers(Catalog catalog, StorageEngine storage, ServerOptions options, ILogger<Transfers> logger) =>
        (_catalog, _storage, _options, _logger) = (catalog, storage, options, logger);

    /// <summary>Called when a transfer has ended.</summary>
    public Action<Guid, TransferInfo>? Ended { get; set; }

    /// <summary>First wait before a request is tried again. Tests make it short.</summary>
    internal TimeSpan RetryDelay { get; set; } = TimeSpan.FromMilliseconds(500);

    public IAdapter Adapter(Connection connection) => AdapterFactory.Create(connection, _http, RetryDelay);

    public Task StartAsync(CancellationToken cancellationToken)
    {
        foreach (var (id, data) in _catalog.Database.Read("SELECT id, data FROM transfers", r => (Guid.Parse(r.GetString(0)), r.GetString(1))))
        {
            try
            {
                if (JsonSerializer.Deserialize(data, TransferJson.Default.StoredTransfer) is not { } stored) continue;
                if (_catalog.Find(stored.Project) is null)
                {
                    Delete(id);
                    continue;
                }

                var transfer = new Transfer(stored);
                _transfers[id] = transfer;
                if (transfer.Active) Begin(transfer);
            }
            catch (JsonException e)
            {
                _logger.LogWarning(e, "The transfer {Id} can't be read", id);
            }
        }

        _schedule = Task.Run(ScheduleAsync, CancellationToken.None);
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        await _stopping.CancelAsync();
        await _schedule;
        await Task.WhenAll(_transfers.Values.Select(t => t.Task)).WaitAsync(cancellationToken);
        _http.Dispose();
    }

    /// <summary>Newest first.</summary>
    public IReadOnlyList<TransferInfo> List(Guid project) =>
        [.. _transfers.Values.Where(t => t.Project == project).Select(t => t.Info).OrderByDescending(t => t.Id)];

    public TransferInfo? Find(Guid project, Guid id) => _transfers.GetValueOrDefault(id) is { } transfer && transfer.Project == project ? transfer.Info : null;

    /// <param name="backup">Name of the backup that starts it.</param>
    public TransferInfo Start(Project project, CreateTransfer request, string? backup = null)
    {
        // Frequent backups must not push all others out of the list.
        if (backup is not null)
            foreach (var old in List(project.Id).Where(t => t.Backup == backup && t.Finished is not null).Skip(KeptPerBackup - 1)) Forget(old.Id);
        foreach (var old in List(project.Id).Where(t => t.Finished is not null).Skip(KeptPerProject - 1)) Forget(old.Id);

        var info = new TransferInfo(
            Guid.CreateVersion7(), request.Kind, request.Connection, request.From ?? "", request.To ?? "", request.Existing,
            TransferState.Waiting, DateTimeOffset.UtcNow, null, 0, 0, 0, 0, null, [], backup);
        var transfer = new Transfer(new StoredTransfer(project.Id, info, null));
        Save(transfer);
        _transfers[info.Id] = transfer;
        Begin(transfer);
        return transfer.Info;
    }

    /// <summary>Stops a transfer. What it has copied stays. False if it has ended already.</summary>
    public async Task<bool> CancelAsync(Guid project, Guid id)
    {
        if (_transfers.GetValueOrDefault(id) is not { } transfer || transfer.Project != project || !transfer.Active) return false;
        await transfer.Canceling.CancelAsync();
        await transfer.Task;
        return transfer.Info.State == TransferState.Canceled;
    }

    public Task CancelAsync(Guid project, Func<TransferInfo, bool> which) =>
        Task.WhenAll(_transfers.Values.Where(t => t.Project == project && which(t.Info)).Select(t => CancelAsync(project, t.Info.Id)));

    /// <summary>For a project that is being deleted.</summary>
    public async Task RemoveAsync(Guid project)
    {
        await CancelAsync(project, _ => true);
        foreach (var transfer in _transfers.Values.Where(t => t.Project == project)) Forget(transfer.Info.Id);
    }

    private void Forget(Guid id)
    {
        if (!_transfers.TryRemove(id, out var transfer)) return;
        lock (transfer.Saving) Delete(id);
        transfer.Dispose();
    }

    private void Delete(Guid id)
    {
        try
        {
            _catalog.Database.Write(change => change.Run("DELETE FROM transfers WHERE id = $id", ("$id", id.ToString())));
        }
        catch (IOException e)
        {
            _logger.LogWarning(e, "The transfer {Id} can't be deleted", id);
        }
    }

    private void Save(Transfer transfer)
    {
        lock (transfer.Saving)
        {
            var stored = new StoredTransfer(transfer.Project, transfer.Info, transfer.Cursor);
            _catalog.Database.Write(change => Write(change, stored));
        }
    }

    internal static void Write(Database.Change change, StoredTransfer transfer) => change.Run(
        "INSERT OR REPLACE INTO transfers VALUES($id, $project, $data)", ("$id", transfer.Info.Id.ToString()), ("$project", transfer.Project.ToString()),
        ("$data", JsonSerializer.Serialize(transfer, TransferJson.Default.StoredTransfer)));

    /* ---- Running ---- */

    private void Begin(Transfer transfer) => transfer.Task = Task.Run(() => RunAsync(transfer));

    private async Task RunAsync(Transfer transfer)
    {
        using var ending = CancellationTokenSource.CreateLinkedTokenSource(transfer.Canceling.Token, _stopping.Token);
        try
        {
            await _room.WaitAsync(ending.Token);
            try
            {
                transfer.Change(i => i with { State = TransferState.Running });
                await CopyAsync(transfer, ending.Token);
            }
            finally
            {
                _room.Release();
            }

            End(transfer, TransferState.Completed, null);
        }
        catch (OperationCanceledException) when (transfer.Canceling.IsCancellationRequested)
        {
            End(transfer, TransferState.Canceled, null);
        }
        catch (OperationCanceledException) when (_stopping.IsCancellationRequested)
        {
            // The database still says what is done, and the next start goes on from there.
        }
        catch (Exception e) when (e is StoppedException or AdapterException)
        {
            End(transfer, TransferState.Failed, e.Message);
        }
        catch (Exception e)
        {
            _logger.LogError(e, "Transfer {Id} failed", transfer.Info.Id);
            End(transfer, TransferState.Failed, "Something went wrong on the server. Its log has the details.");
        }
    }

    private void End(Transfer transfer, TransferState state, string? error)
    {
        transfer.Change(i => i with { State = state, Error = error, Finished = DateTimeOffset.UtcNow });
        if (transfer.Info.Backup is not null) EndBackup(transfer.Project, transfer.Info);
        Ended?.Invoke(transfer.Project, transfer.Info);
        try
        {
            Save(transfer);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _logger.LogError(e, "The end of transfer {Id} could not be saved; it will run again after a restart", transfer.Info.Id);
        }
    }

    private async Task CopyAsync(Transfer transfer, CancellationToken cancellationToken)
    {
        var info = transfer.Info;
        var connection = _catalog.Find(transfer.Project)?.Connections?.GetValueOrDefault(info.Connection)
            ?? throw new StoppedException($"The connection '{info.Connection}' was deleted.");
        var client = Adapter(connection.Settings);
        var parallel = new ParallelOptions { MaxDegreeOfParallelism = _options.Transfers.FilesAtOnce, CancellationToken = cancellationToken };
        for (var more = true; more;)
        {
            string? last;
            if (info.Kind == TransferKind.Import)
            {
                (var objects, more) = await client.ListAsync(info.From, transfer.Cursor, PageSize, cancellationToken);
                if (more && (objects.Count == 0 || objects[^1].Path == transfer.Cursor)) throw new StoppedException("The storage service lists the same page again and again.");
                last = objects.Count > 0 ? objects[^1].Path : null;
                await Parallel.ForEachAsync(objects, parallel, (o, token) => TryAsync(transfer, o.Path, () => ImportAsync(transfer, client, o, token)));
            }
            else
            {
                var page = _storage.List(transfer.Project, info.From, transfer.Cursor, PageSize);
                (last, more) = (page.Next, page.Next is not null);
                var present = info.Existing == ExistingFiles.Replace ? null : await PresentAsync(client, info, transfer.Cursor, page.Files, cancellationToken);
                await Parallel.ForEachAsync(page.Files, parallel, (f, token) => TryAsync(transfer, f.Path, () => ExportAsync(transfer, client, f, present, token)));
            }

            if (last is not null) transfer.Cursor = last;
            Save(transfer);
        }
    }

    // One bad file must not stop the others.
    private async ValueTask TryAsync(Transfer transfer, string path, Func<Task> copy)
    {
        try
        {
            await copy();
        }
        catch (StorageException e) when (e.Error is StorageError.QuotaExceeded or StorageError.ProjectDeleted)
        {
            throw new StoppedException(e.Message);
        }
        catch (StorageException e) when (e.Error == StorageError.Unavailable)
        {
            _logger.LogError(e, "Transfer {Id} stopped", transfer.Info.Id);
            throw new StoppedException("The server's drives can't take more files.");
        }
        catch (StorageException e)
        {
            transfer.Fail(path, e.Error == StorageError.Corrupt ? "The stored file is damaged." : e.Message);
        }
        catch (AdapterException e) when (e.Unreachable)
        {
            throw new StoppedException(e.Message); // Tried often enough, and the next file would fare the same.
        }
        catch (AdapterException e)
        {
            transfer.Fail(path, e.Message);
        }

        if (transfer.Info is { Copied: 0, Skipped: 0, Failed: >= MaxFailures } info)
            throw new StoppedException($"None of the first {MaxFailures} files could be copied. The last reason: {info.Failures[^1].Reason}");
    }

    private static void Skip(Transfer transfer) => transfer.Change(i => i with { Skipped = i.Skipped + 1 });

    private static void Copied(Transfer transfer, long bytes) => transfer.Change(i => i with { Copied = i.Copied + 1, Bytes = i.Bytes + bytes });

    private async Task ImportAsync(Transfer transfer, IAdapter client, RemoteFile source, CancellationToken cancellationToken)
    {
        var info = transfer.Info;
        if (source.Path.EndsWith('/') && source.Length == 0) return; // How some tools mark a folder.
        var path = info.To + source.Path[info.From.Length..];
        if (Validation.CheckPath(path) is { } problem)
        {
            transfer.Fail(source.Path, problem);
            return;
        }

        var project = _catalog.Find(transfer.Project) ?? throw new StoppedException("The project was deleted.");
        if (_storage.Find(project.Id, path) is { } existing
            && (info.Existing == ExistingFiles.Skip || (info.Existing == ExistingFiles.Update && (existing.Length == source.Length || LosslessImages.IsOne(existing) || existing.IsConverted) && existing.Modified >= source.Modified)))
        {
            Skip(transfer);
            return;
        }

        if (source.Length > _options.MaxFileBytes)
        {
            transfer.Fail(source.Path, $"The file is larger than the allowed {_options.MaxFileBytes} bytes.");
            return;
        }

        var (head, content) = await client.OpenAsync(source.Path, cancellationToken);
        await using var stream = content;
        if (head.ContentEncoding is { Length: > 0 } encoding && !encoding.Equals("identity", StringComparison.OrdinalIgnoreCase))
        {
            // Without this header, which Zefirin doesn't keep, nobody could read the file.
            transfer.Fail(source.Path, $"It is stored with the Content-Encoding '{encoding}'. Store it uncompressed to import it.");
            return;
        }

        try
        {
            var (entry, _) = await _storage.PutAsync(project.Id, path, head.ContentType is { } type && Validation.IsContentType(type) ? type : "application/octet-stream", stream, new PutOptions
            {
                MaxLength = _options.MaxFileBytes,
                ExpectedHash = head.Hash,
                Quota = project.Quota,
                Precondition = info.Existing == ExistingFiles.Skip ? new Precondition(true, null) : Precondition.None,
                Metadata = Rules.Metadata(project, path),
            }, cancellationToken);
            Copied(transfer, entry.Length);
        }
        catch (StorageException e) when (e.Error == StorageError.PreconditionFailed)
        {
            Skip(transfer); // Uploaded by someone else meanwhile.
        }
    }

    /// <summary>What the other side has between two keys, both not included.</summary>
    /// <param name="After">Null for the start.</param>
    /// <param name="To">Null for the end.</param>
    private sealed record Present(string? After, string? To, Dictionary<string, RemoteFile> Objects)
    {
        /// <summary>False if the list doesn't say.</summary>
        public bool Knows(string key) => (After is null || RemoteOrder.Compare(key, After) > 0) && (To is null || RemoteOrder.Compare(key, To) <= 0);
    }


    /// <summary>
    /// Lists what is there where a page of files goes: one request instead of one per file. Null if the key
    /// may not list; then each file is asked for.
    /// </summary>
    private static async Task<Present?> PresentAsync(IAdapter client, TransferInfo info, string? cursor, IReadOnlyList<FileEntry> files, CancellationToken cancellationToken)
    {
        if (files.Count == 0) return null;
        var after = cursor is null ? null : info.To + cursor[info.From.Length..];
        var end = info.To + files[^1].Path[info.From.Length..];
        var found = new Dictionary<string, RemoteFile>(StringComparer.Ordinal);
        var reached = after;
        try
        {
            // There may be much else in between, so not for too long.
            for (var request = 0; request < 10; request++)
            {
                var (objects, more) = await client.ListAsync(info.To, reached, PageSize, cancellationToken);
                foreach (var o in objects) found[o.Path] = o;
                if (!more) return new Present(after, null, found);
                if (objects.Count == 0 || objects[^1].Path == reached) return null;
                reached = objects[^1].Path;
                if (RemoteOrder.Compare(reached, end) >= 0) break;
            }

            return new Present(after, reached, found);
        }
        catch (AdapterException e) when (!e.Unreachable)
        {
            return null;
        }
    }

    // Clocks differ, and a file may be replaced while it is being sent. If the times are closer than this, the hash decides.
    private static readonly TimeSpan ClockDifference = TimeSpan.FromMinutes(15);

    // Sending a larger one may take longer than that. There the hash always decides.
    private const int MaxLengthByTime = 1024 * 1024;

    private static async Task<bool> IsPresentAsync(IAdapter client, string key, FileEntry source, ExistingFiles existing, Present? present, CancellationToken cancellationToken)
    {
        if (present?.Knows(key) == true)
        {
            if (!present.Objects.TryGetValue(key, out var o)) return false;
            if (existing == ExistingFiles.Skip || (o.Length == source.Length && o.Length <= MaxLengthByTime && o.Modified > source.Modified + ClockDifference)) return true;
            if (o.Length != source.Length) return false;
        }

        return await client.HeadAsync(key, cancellationToken) is { } head && (existing == ExistingFiles.Skip || head.Hash == source.Hash);
    }

    private async Task ExportAsync(Transfer transfer, IAdapter client, FileEntry source, Present? present, CancellationToken cancellationToken)
    {
        var info = transfer.Info;
        var key = info.To + source.Path[info.From.Length..];
        if (key.Length == 0 || key.Split('/').Any(part => part is "." or ".."))
        {
            transfer.Fail(source.Path, "The name it would get there is not valid.");
            return;
        }

        if (info.Existing != ExistingFiles.Replace && await IsPresentAsync(client, key, source, info.Existing, present, cancellationToken))
        {
            Skip(transfer);
            return;
        }

        if (await _storage.OpenAsync(transfer.Project, source.Path, cancellationToken: cancellationToken) is not { } content) return; // Deleted meanwhile.
        await using var stream = content.Stream;
        var entry = content.Entry;
        if (stream is null)
        {
            await client.PutAsync(key, content.Bytes, entry.ContentType, entry.Hash, cancellationToken);
        }
        else if (entry.Length <= InMemoryLength)
        {
            var data = new byte[(int)entry.Length];
            await stream.ReadExactlyAsync(data, cancellationToken);
            await client.PutAsync(key, data, entry.ContentType, entry.Hash, cancellationToken);
        }
        else
        {
            await client.PutAsync(key, stream, entry.Length, entry.ContentType, entry.Hash, cancellationToken);
        }

        Copied(transfer, entry.Length);
    }

    /// <summary>Null if it can be read, otherwise what is wrong.</summary>
    public async Task<string?> TestAsync(Connection settings, CancellationToken cancellationToken)
    {
        try
        {
            await Adapter(settings).ListAsync("", null, 1, cancellationToken);
            return null;
        }
        catch (AdapterException e)
        {
            return e.Message;
        }
    }
}
