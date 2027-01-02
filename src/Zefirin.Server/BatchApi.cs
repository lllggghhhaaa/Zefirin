using Zefirin.Contracts;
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
        if (rules.Any(r => r.Metadata is { } metadata && !Enum.IsDefined(metadata))) return "Unknown metadata.";
        return rules.SelectMany(r => r.ContentTypes ?? []).Any(t => t is null || t.Length > 200 || t.Count(c => c == '/') != 1 || t.Any(c => char.IsWhiteSpace(c) || c == ';'))
            ? "contentTypes must be like 'image/png' or 'image/*'." : null;
    }

    /// <summary>What to remove from photos and videos that are stored there.</summary>
    public static MetadataRemoval Metadata(Project project, string path) => For(project, path)?.Metadata switch
    {
        MetadataHandling.Keep => MetadataRemoval.None,
        MetadataHandling.RemoveAll => MetadataRemoval.All,
        _ => MetadataRemoval.Private,
    };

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
        var files = new FileOperations(http, found, identity is { Admin: true } or { Scope: KeyScope.Admin }, storage, options, logger);
        await Parallel.ForEachAsync(Enumerable.Range(0, operations.Count), new ParallelOptions { MaxDegreeOfParallelism = FileOperations.AtOnce, CancellationToken = http.RequestAborted },
            async (i, stopping) => results[i] = await files.TryAsync(() => RunAsync(operations[i], stopping), stopping));
        return TypedResults.Ok(new BatchResponse(results));

        async Task<BatchResult> RunAsync(BatchOperation o, CancellationToken stopping)
        {
            if (!Enum.IsDefined(o.Action)) return FileOperations.Invalid("Unknown action.");
            if (Access.Refusal(identity, project, o.Action is BatchAction.Info or BatchAction.Copy ? KeyScope.Read : KeyScope.Write, o.Path) is { } refusal) return Forbidden(refusal);
            if (o.Action is BatchAction.Copy or BatchAction.Move)
            {
                if (o.To is null) return FileOperations.Invalid("'to' is missing.");
                if (Access.Refusal(identity, project, KeyScope.Write, o.To) is { } denied) return Forbidden(denied);
            }

            if (!TryRead(o.IfSha256, out var expected)) return FileOperations.Invalid("ifSha256 must have 64 hex digits.");
            switch (o.Action)
            {
                case BatchAction.Info:
                    return files.Info(o.Path, expected);
                case BatchAction.Delete:
                    return await files.DeleteAsync(o.Path, expected);
                case BatchAction.Put:
                    if (!TryRead(o.Sha256, out var hash)) return FileOperations.Invalid("sha256 must have 64 hex digits.");
                    if (o.Data is null && hash is null) return FileOperations.Invalid("Either 'data' or 'sha256' is needed.");
                    if (o.IfNew && expected is not null) return FileOperations.Invalid("Use either ifNew or ifSha256.");
                    return await files.PutAsync(o.Path, string.IsNullOrEmpty(o.ContentType) ? "application/octet-stream" : o.ContentType, o.Data, hash, o.IfNew, expected, identity.Prefix ?? "", stopping);
                default:
                    return await files.CopyAsync(o.Path, o.To!, o.Action == BatchAction.Move, o.IfNew, expected, stopping);
            }
        }

        static BatchResult Forbidden(string message) => new(403, null, "forbidden", message);

        static bool TryRead(string? text, out BlobHash? hash)
        {
            var valid = BlobHash.TryParse(text, out var read);
            hash = valid ? read : null;
            return valid || text is null;
        }
    }).WithMetadata(FileTraffic.Instance);
}
