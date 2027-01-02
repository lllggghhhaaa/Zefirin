using Zefirin.Contracts;
using Zefirin.Server.Adapters;
using Zefirin.Storage;

namespace Zefirin.Server;

/// <summary>What one request does with many files. The project's rules hold for each; whether the key may use the paths is for the caller to check.</summary>
internal sealed class FileOperations(HttpContext http, Project project, bool isAdmin, StorageEngine storage, ServerOptions options, ILogger logger)
{
    public const int AtOnce = 32; // Enough for them to share flushes.

    /// <summary>Turns the errors of an operation into its result.</summary>
    public async Task<BatchResult> TryAsync(Func<Task<BatchResult>> operation, CancellationToken stopping)
    {
        try
        {
            return await operation();
        }
        catch (StorageException e)
        {
            var problem = ApiProblem.From(e);
            if (problem.Status >= 500) logger.LogError(e, "Storage error");
            return Failed(problem);
        }
        catch (Exception e) when (e is AdapterException or IOException && !stopping.IsCancellationRequested)
        {
            // The others must not fail with a file that can't be fetched.
            logger.LogWarning(e, "A file could not be fetched from another storage");
            return new BatchResult(502, null, "origin_failed", "The file could not be fetched from the storage it is in.");
        }
    }

    public BatchResult Info(string path, BlobHash? expected) =>
        storage.Find(project.Id, path) is not { } file ? Missing() : expected is not null && file.Hash != expected ? new BatchResult(412, null, "precondition_failed", "The file has another content.") : Ok(file, false);

    public async Task<BatchResult> DeleteAsync(string path, BlobHash? expected)
    {
        if (Rules.CheckDelete(project, isAdmin, path) is { } kept) return Failed(kept);
        return await storage.DeleteAsync(project.Id, path, Only(expected)) ? new BatchResult(204) : Missing();
    }

    /// <param name="hash">What the content must have. If there is no content, the project must have it already.</param>
    /// <param name="within">Only a file under this prefix can stand in for the content.</param>
    public async Task<BatchResult> PutAsync(string path, string type, byte[]? data, BlobHash? hash, bool ifNew, BlobHash? expected, string within, CancellationToken stopping)
    {
        if (Prepare(path, type, ifNew ? new Precondition(true, null) : Only(expected), out var put) is { } refused) return refused;
        if (data is not null) return Ok(await storage.PutAsync(project.Id, path, type, new MemoryStream(data), put with { ExpectedHash = hash }, stopping));
        return await storage.PutKnownAsync(project.Id, path, type, hash!.Value, put, within) is { } known
            ? Ok(known) : new BatchResult(404, null, "content_unknown", "The project has no file with this content that can be used. Upload it.");
    }

    public async Task<BatchResult> CopyAsync(string path, string to, bool move, bool ifNew, BlobHash? expected, CancellationToken stopping)
    {
        if (move && Rules.CheckDelete(project, isAdmin, path) is { } stays) return Failed(stays);
        for (var attempt = 0; ; attempt++)
        {
            if (storage.Find(project.Id, path) is not { } file) return Missing();
            if (Prepare(to, file.ContentType, ifNew ? new Precondition(true, null) : Precondition.None, out var put) is { } refused) return refused;
            try
            {
                // What was checked must be what is copied.
                var source = Only(expected ?? file.Hash);
                var copy = move ? await storage.MoveFileAsync(project.Id, path, to, put, source, stopping) : await storage.CopyFileAsync(project.Id, path, to, put, source, stopping);
                return copy is { } done ? Ok(done.Entry, done.Created && !move) : Missing();
            }
            catch (StorageException e) when (e.Error == StorageError.PreconditionFailed && expected is null && attempt < 3 && storage.Find(project.Id, path)?.Hash != file.Hash)
            {
                // Replaced meanwhile: then the new one is meant.
            }
        }
    }

    /// <summary>Not null if a file like this can't be stored there.</summary>
    private BatchResult? Prepare(string path, string type, Precondition condition, out PutOptions put)
    {
        put = null!;
        if (Validation.CheckPath(path) is { } problem) return Invalid(problem);
        if (!Validation.IsContentType(type)) return Invalid("The content type is not valid.");
        var max = options.MaxFileBytes;
        if (Rules.CheckWrite(project, isAdmin, storage, path, type, ref max, ref condition) is { } refused) return Failed(refused);
        put = new PutOptions { MaxLength = max, Quota = project.Quota, Precondition = condition, SkipUnchanged = true, AcceptConverted = project.AcceptsConverted(path), Metadata = Rules.Metadata(project, path) };
        return null;
    }

    private BatchResult Ok((FileEntry Entry, bool Created) stored) => Ok(stored.Entry, stored.Created);

    private BatchResult Ok(FileEntry file, bool created) => new(created ? 201 : 200, FilesApi.Info(http, options, project, file));

    private static Precondition Only(BlobHash? hash) => hash is { } only ? new Precondition(false, [only]) : Precondition.None;

    private static BatchResult Failed(ApiProblem p) => new(p.Status, null, p.Error, p.Message);

    public static BatchResult Invalid(string message) => new(400, null, "invalid", message);

    private static BatchResult Missing() => new(404, null, "not_found", "There is no such file.");
}
