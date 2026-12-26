using Zefirin.Contracts;
using Zefirin.Server.Adapters;
using Zefirin.Storage;

namespace Zefirin.Server;

/// <summary>What a project allows under its paths.</summary>
internal static class Rules
{
    public const int Max = 100;

    public static PathRule? For(Project project, string path) =>
        project.Rules?.Where(r => path.StartsWith(r.Prefix, StringComparison.Ordinal)).MaxBy(r => r.Prefix.Length);

    public static string? Check(IReadOnlyList<PathRule> rules)
    {
        if (rules.Count > Max) return $"A project can have at most {Max} rules.";
        if (rules.Any(r => r?.Prefix is null)) return "A rule has no prefix.";
        if (rules.Select(r => Validation.CheckPrefix(r.Prefix)).FirstOrDefault(p => p is not null) is { } problem) return problem;
        if (rules.DistinctBy(r => r.Prefix).Count() != rules.Count) return "Two rules have the same prefix.";
        if (rules.Any(r => r.MaxFileBytes < 0)) return "maxFileBytes can't be negative.";
        return rules.SelectMany(r => r.ContentTypes ?? []).Any(t => t is null || t.Length > 200 || t.Count(c => c == '/') != 1 || t.Any(c => char.IsWhiteSpace(c) || c == ';'))
            ? "contentTypes must be like 'image/png' or 'image/*'." : null;
    }

    /// <summary>Null if the file may be stored. Lowers maxLength and tightens the precondition as the rule demands.</summary>
    public static ApiProblem? CheckWrite(Project project, bool isAdmin, StorageEngine storage, string path, string contentType, ref long maxLength, ref Precondition precondition)
    {
        if (For(project, path) is not { } rule) return null;
        if (rule.ContentTypes is { } types)
        {
            var type = contentType == LosslessImages.ContentType ? "image/png" : contentType.Split(';')[0].Trim(); // For copies.
            if (!types.Any(t => t.EndsWith("/*", StringComparison.Ordinal) ? type.StartsWith(t[..^1], StringComparison.OrdinalIgnoreCase) : type.Equals(t, StringComparison.OrdinalIgnoreCase)))
                return new(415, "type_not_allowed", $"Under '{rule.Prefix}' only these types are allowed: {string.Join(", ", types)}.");
        }

        if (rule.MaxFileBytes is { } max) maxLength = Math.Min(maxLength, max);
        if (!rule.WriteOnce || isAdmin) return null;
        if (storage.Find(project.Id, path) is not null && !precondition.MustNotExist) return WriteOnce(rule);
        precondition = new Precondition(true, null); // Someone else may be storing it at this moment.
        return null;
    }

    public static ApiProblem? CheckDelete(Project project, bool isAdmin, string path) => !isAdmin && For(project, path) is { WriteOnce: true } rule ? WriteOnce(rule) : null;

    private static ApiProblem WriteOnce(PathRule rule) => new(403, "write_once", $"Files under '{rule.Prefix}' can only be replaced or deleted with an admin key.");
}

internal sealed record ApiProblem(int Status, string Error, string Message)
{
    public IResult ToResult() => Errors.Create(Status, Error, Message);

    // Messages about the drives are for the log, not for clients.
    public static ApiProblem From(StorageException e)
    {
        var (status, code) = e.Error switch
        {
            StorageError.PreconditionFailed => (412, "precondition_failed"),
            StorageError.TooLarge => (413, "too_large"),
            StorageError.QuotaExceeded => (413, "quota_exceeded"),
            StorageError.HashMismatch => (422, "hash_mismatch"),
            StorageError.ProjectDeleted or StorageError.UploadNotFound => (404, "not_found"),
            StorageError.UploadIncomplete => (409, "incomplete"),
            StorageError.Unavailable => (507, "unavailable"),
            _ => (500, "corrupt"),
        };
        return new ApiProblem(status, code, status >= 500 ? "The storage could not complete the request." : e.Message);
    }
}

/// <summary>Many small operations in one request, which saves the time of a round trip for each.</summary>
internal static class BatchApi
{
    private const int MaxOperations = 1000;
    private const int AtOnce = 32; // Enough for them to share flushes.

    public static void MapBatchApi(this IEndpointRouteBuilder app) => app.MapPost("/v1/projects/{project}/batch", async Task<IResult> (
        HttpContext http, string project, BatchRequest request, Catalog catalog, StorageEngine storage, ServerOptions options, ILogger<BatchRequest> logger) =>
    {
        if (Access.Identify(http, catalog) is not { } identity) return Errors.Unauthorized(http);
        var operations = request.Operations;
        if (operations is not { Count: > 0 and <= MaxOperations } || operations.Any(o => o?.Path is null)) return Errors.Invalid($"operations must have 1 to {MaxOperations:N0} entries, each with a path.");
        // What each one needs is checked below; this is for the project itself.
        if (Access.Require(http, catalog, project, KeyScope.Read, identity.Prefix, out var found) is { } error) return error;

        // They run at the same time, so none may depend on another.
        var changed = operations.SelectMany(o => o.Action switch
        {
            BatchAction.Info => [],
            BatchAction.Copy => [o.To],
            BatchAction.Move => [o.Path, o.To],
            _ => (string?[])[o.Path],
        }).OfType<string>().ToList();
        var set = changed.ToHashSet(StringComparer.Ordinal);
        if (set.Count != changed.Count || operations.Any(o => o.Action is BatchAction.Info or BatchAction.Copy && set.Contains(o.Path))) return Errors.Invalid("A path that is changed may appear only once.");

        FileTraffic.SetOperation(http, FileOperation.Batch);
        FileTraffic.SetReceived(http, operations.Sum(o => (long)(o.Data?.Length ?? 0)));
        var results = new BatchResult[operations.Count];
        await Parallel.ForEachAsync(Enumerable.Range(0, operations.Count), new ParallelOptions { MaxDegreeOfParallelism = AtOnce, CancellationToken = http.RequestAborted }, async (i, stopping) =>
        {
            try
            {
                results[i] = await RunAsync(operations[i], stopping);
            }
            catch (StorageException e)
            {
                var problem = ApiProblem.From(e);
                if (problem.Status >= 500) logger.LogError(e, "Storage error");
                results[i] = Failed(problem);
            }
            catch (Exception e) when (e is AdapterException or IOException && !stopping.IsCancellationRequested)
            {
                // The others must not fail with a file that can't be fetched.
                logger.LogWarning(e, "A file could not be fetched from another storage");
                results[i] = new BatchResult(502, null, "origin_failed", "The file could not be fetched from the storage it is in.");
            }
        });
        return TypedResults.Ok(new BatchResponse(results));

        async Task<BatchResult> RunAsync(BatchOperation o, CancellationToken stopping)
        {
            var isAdmin = identity is { Admin: true } or { Scope: KeyScope.Admin };
            if (!Enum.IsDefined(o.Action)) return Invalid("Unknown action.");
            if (Access.Refusal(identity, project, o.Action is BatchAction.Info or BatchAction.Copy ? KeyScope.Read : KeyScope.Write, o.Path) is { } refusal) return new BatchResult(403, null, "forbidden", refusal);
            if (o.Action is BatchAction.Copy or BatchAction.Move)
            {
                if (o.To is null) return Invalid("'to' is missing.");
                if (Access.Refusal(identity, project, KeyScope.Write, o.To) is { } denied) return new BatchResult(403, null, "forbidden", denied);
            }

            BlobHash? expected = null;
            if (o.IfSha256 is not null)
            {
                if (!BlobHash.TryParse(o.IfSha256, out var hash)) return Invalid("ifSha256 must have 64 hex digits.");
                expected = hash;
            }

            var condition = expected is { } only ? new Precondition(false, [only]) : Precondition.None;
            switch (o.Action)
            {
                case BatchAction.Info:
                    return storage.Find(found.Id, o.Path) is not { } file ? Missing() : expected is not null && file.Hash != expected ? Changed() : Ok(file, false);
                case BatchAction.Delete:
                    if (Rules.CheckDelete(found, isAdmin, o.Path) is { } kept) return Failed(kept);
                    return await storage.DeleteAsync(found.Id, o.Path, condition) ? new BatchResult(204) : Missing();
                case BatchAction.Put:
                    if (o.Data is null) return Invalid("'data' is missing.");
                    if (o.IfNew && expected is not null) return Invalid("Use either ifNew or ifSha256.");
                    return await StoreAsync(o.Path, string.IsNullOrEmpty(o.ContentType) ? "application/octet-stream" : o.ContentType, new MemoryStream(o.Data), null, o.IfNew ? new Precondition(true, null) : condition, stopping);
                default:
                    if (o.Action == BatchAction.Move && Rules.CheckDelete(found, isAdmin, o.Path) is { } stays) return Failed(stays);
                    if (await storage.OpenAsync(found.Id, o.Path, cancellationToken: stopping) is not { } source) return Missing();
                    await using (source.Stream)
                    {
                        if (expected is not null && source.Entry.Hash != expected) return Changed();
                        await using var bytes = source.Stream is null ? new MemoryStream(source.Bytes.ToArray()) : null;
                        var stored = await StoreAsync(o.To!, source.Entry.ContentType, source.Stream ?? bytes!, source.Entry.Hash, o.IfNew ? new Precondition(true, null) : Precondition.None, stopping);
                        if (o.Action == BatchAction.Copy || stored.Status >= 300) return stored;
                    }

                    // Only what was copied: a new version uploaded meanwhile stays.
                    try
                    {
                        await storage.DeleteAsync(found.Id, o.Path, new Precondition(false, [source.Entry.Hash]));
                    }
                    catch (StorageException e) when (e.Error == StorageError.PreconditionFailed)
                    {
                    }

                    return Ok(storage.Find(found.Id, o.To!) ?? source.Entry with { Path = o.To! }, false);
            }
        }

        async Task<BatchResult> StoreAsync(string path, string type, Stream content, BlobHash? hash, Precondition condition, CancellationToken stopping)
        {
            if (Validation.CheckPath(path) is { } problem) return Invalid(problem);
            if (!Validation.IsContentType(type)) return Invalid("The content type is not valid.");
            var max = options.MaxFileBytes;
            if (Rules.CheckWrite(found, identity is { Admin: true } or { Scope: KeyScope.Admin }, storage, path, type, ref max, ref condition) is { } refused) return Failed(refused);
            var (entry, created) = await storage.PutAsync(found.Id, path, type, content, new PutOptions { MaxLength = max, ExpectedHash = hash, Quota = found.Quota, Precondition = condition, SkipUnchanged = true }, stopping);
            return Ok(entry, created);
        }

        BatchResult Ok(FileEntry file, bool created) => new(created ? 201 : 200, FilesApi.Info(http, options, found, file));
        static BatchResult Failed(ApiProblem p) => new(p.Status, null, p.Error, p.Message);
        static BatchResult Invalid(string message) => new(400, null, "invalid", message);
        static BatchResult Missing() => new(404, null, "not_found", "There is no such file.");
        static BatchResult Changed() => new(412, null, "precondition_failed", "The file has another content.");
    }).WithMetadata(FileTraffic.Instance);
}
