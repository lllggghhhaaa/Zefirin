using System.Collections.Concurrent;
using Zefirin.Contracts;
using Zefirin.Server.Adapters;
using Zefirin.Storage;

namespace Zefirin.Server;

/// <summary>Fetches files that a project doesn't have from its origin, when someone asks for them, and stores them in the project.</summary>
internal sealed class Origins(Catalog catalog, StorageEngine storage, Transfers transfers, ServerOptions options)
{
    // Asking for files that are nowhere must not cost a request to the origin each time.
    private static readonly TimeSpan RememberMissing = TimeSpan.FromSeconds(30);
    private const int MaxMissing = 100_000;

    private readonly ConcurrentDictionary<(Guid, string), Lazy<Task>> _fetching = new();
    private readonly ConcurrentDictionary<(Guid Project, string Path), long> _missing = new();
    private readonly SemaphoreSlim _room = new(16);

    /// <summary>Whether the origin has to be asked for this file.</summary>
    public bool Needs(Project project, string path)
    {
        if (project.Origin is not { } origin || !path.StartsWith(origin.Prefix ?? "", StringComparison.Ordinal) || storage.Find(project.Id, path) is not null) return false;
        if (Validation.CheckPath(path) is not null) return false; // It could not be uploaded either.
        if (!_missing.TryGetValue((project.Id, path), out var until)) return true;
        if (Environment.TickCount64 < until) return false;
        _missing.TryRemove((project.Id, path), out _);
        return true;
    }

    /// <summary>The same for a request without a key. It counts for the project's limits first, or anyone could have the origin asked without end.</summary>
    /// <returns>Whether it was counted, and not null if it is refused.</returns>
    public async ValueTask<(bool Counted, IResult? Refused)> EnsurePublicAsync(HttpContext http, Project? project, string path)
    {
        if (project is null || !project.IsPublic(path) || !Needs(project, path)) return (false, null);
        if (Access.Limit(http, project) is { } refused) return (true, refused);
        await EnsureAsync(project, path, http.RequestAborted);
        return (true, null);
    }

    /// <summary>Returns when the file is there, or it is certain that the origin doesn't have it.</summary>
    /// <exception cref="AdapterException">The origin can't be asked.</exception>
    public async ValueTask EnsureAsync(Project project, string path, CancellationToken cancellationToken)
    {
        if (!Needs(project, path)) return;
        var key = (project.Id, path);

        // Many may ask for a new file at once; it is fetched one time. It goes on if one of them leaves.
        var fetch = _fetching.GetOrAdd(key, _ => new Lazy<Task>(() => Task.Run(async () =>
        {
            try
            {
                await FetchAsync(project.Id, path);
            }
            finally
            {
                _fetching.TryRemove(key, out var _);
            }
        }, CancellationToken.None)));
        await fetch.Value.WaitAsync(cancellationToken);
    }

    public void Forget(Guid project)
    {
        foreach (var key in _missing.Keys.Where(k => k.Project == project)) _missing.TryRemove(key, out _);
    }

    private async Task FetchAsync(Guid projectId, string path)
    {
        await _room.WaitAsync();
        try
        {
            if (catalog.Find(projectId) is not { Origin: { } origin } project || project.Connections?.GetValueOrDefault(origin.Connection) is not { } connection) return;
            var adapter = transfers.Adapter(connection.Settings);
            RemoteHead head;
            Stream content;
            try
            {
                (head, content) = await adapter.OpenAsync((origin.From ?? "") + path[(origin.Prefix ?? "").Length..], CancellationToken.None);
            }
            catch (AdapterException e) when (e.Status == System.Net.HttpStatusCode.NotFound && e.Code is not ("NoSuchBucket" or "ContainerNotFound"))
            {
                if (_missing.Count >= MaxMissing) _missing.Clear();
                _missing[(projectId, path)] = Environment.TickCount64 + (long)RememberMissing.TotalMilliseconds;
                return;
            }

            await using (content)
            {
                if (head.ContentEncoding is { Length: > 0 } encoding && !encoding.Equals("identity", StringComparison.OrdinalIgnoreCase))
                    throw new AdapterException(System.Net.HttpStatusCode.UnsupportedMediaType, null, $"'{path}' is stored with the Content-Encoding '{encoding}'.");
                try
                {
                    await storage.PutAsync(projectId, path, head.ContentType is { } type && Validation.IsContentType(type) ? type : "application/octet-stream", content, new PutOptions
                    {
                        MaxLength = options.MaxFileBytes,
                        ExpectedHash = head.Hash,
                        Quota = project.Quota,
                        Precondition = new Precondition(true, null),
                        Metadata = Rules.Metadata(project, path),
                    }, CancellationToken.None);
                }
                catch (StorageException e) when (e.Error == StorageError.PreconditionFailed)
                {
                    // Uploaded by someone meanwhile; that one counts.
                }
            }
        }
        finally
        {
            _room.Release();
        }
    }
}
