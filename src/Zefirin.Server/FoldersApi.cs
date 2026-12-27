using Zefirin.Contracts;
using Zefirin.Storage;

namespace Zefirin.Server;

/// <summary>Deletes, copies or moves everything in a folder. Folders are only the starts of paths, so this goes file by file.</summary>
internal static class FoldersApi
{
    private const int MaxProblems = 100;
    private const int PageSize = 256;

    // Proxies and clients give up on requests that take long, so the rest is left to the next one.
    private static readonly TimeSpan MaxTime = TimeSpan.FromSeconds(20);

    public static void MapFoldersApi(this IEndpointRouteBuilder app) => app.MapPost("/v1/projects/{project}/folders", async Task<IResult> (
        HttpContext http, string project, FolderRequest request, Catalog catalog, StorageEngine storage, ServerOptions options, ILogger<FolderRequest> logger) =>
    {
        if (Access.Require(http, catalog, project, request.Action == BatchAction.Copy ? KeyScope.Read : KeyScope.Write, request.Path, out var found) is { } error) return error;
        if (request.Action is not (BatchAction.Delete or BatchAction.Copy or BatchAction.Move)) return Errors.Invalid("The action must be Delete, Copy or Move.");
        if (CheckFolder(request.Path, "path") is { } wrong) return Errors.Invalid(wrong);
        if (request.Action == BatchAction.Delete)
        {
            if (request.To is not null || request.IfNew) return Errors.Invalid("'to' and ifNew are for Copy and Move only.");
        }
        else
        {
            if (request.To is null) return Errors.Invalid("'to' is missing. Use \"\" for the top of the project.");
            if (request.To.Length > 0 && CheckFolder(request.To, "to") is { } problem) return Errors.Invalid(problem);
            if (Access.Identify(http, catalog) is not { } identity) return Errors.Unauthorized(http);
            if (Access.Refusal(identity, project, KeyScope.Write, request.To) is { } refusal) return Errors.Forbidden(refusal);
            // Otherwise files would be found again at their new place.
            if (request.To.StartsWith(request.Path, StringComparison.Ordinal)) return Errors.Invalid("A folder can't be copied or moved into itself.");
            if (request.Path.StartsWith(request.To, StringComparison.Ordinal) && storage.List(found.Id, request.Path + request.Path[request.To.Length..], limit: 1).Files.Count > 0)
                return Errors.Invalid($"The folder has another '{request.Path[request.To.Length..]}' in it, which would get into its place. Move that first.");
        }

        FileTraffic.SetOperation(http, FileOperation.Batch);
        var operations = new FileOperations(http, found, Access.IsAdmin(http), storage, options, logger);
        var started = TimeProvider.System.GetTimestamp();
        var (files, bytes, failed) = (0L, 0L, 0L);
        var problems = new List<FolderProblem>();
        var cursor = request.Cursor;
        do
        {
            var page = storage.List(found.Id, request.Path, cursor, PageSize);
            BatchResult? broken = null;
            if (request.DryRun) (files, bytes) = (files + page.Files.Count, bytes + page.Files.Sum(f => f.Length));
            else
            {
                await Parallel.ForEachAsync(page.Files, new ParallelOptions { MaxDegreeOfParallelism = FileOperations.AtOnce, CancellationToken = http.RequestAborted }, async (file, stopping) =>
                {
                    var result = await operations.TryAsync(() => request.Action == BatchAction.Delete ? operations.DeleteAsync(file.Path, null)
                        : operations.CopyAsync(file.Path, request.To + file.Path[request.Path.Length..], request.Action == BatchAction.Move, request.IfNew, null, stopping), stopping);
                    lock (problems)
                    {
                        if (result.Status < 300) (files, bytes) = (files + 1, bytes + file.Length);
                        else if (result.Status == 507) broken = result;
                        else if (result.Error != "not_found") // Deleted by someone else meanwhile.
                        {
                            failed++;
                            if (problems.Count < MaxProblems) problems.Add(new FolderProblem(file.Path, result.Status, result.Error!, result.Message!));
                        }
                    }
                });
            }

            // No drive can take anything, so the others would fail too.
            if (broken is not null) return Errors.Create(broken.Status, broken.Error!, broken.Message!);
            cursor = page.Next;
        }
        while (cursor is not null && TimeProvider.System.GetElapsedTime(started) < MaxTime);

        return TypedResults.Ok(new FolderResult(files, bytes, failed, [.. problems.OrderBy(p => p.Path, StringComparer.Ordinal)], cursor));
    }).WithMetadata(FileTraffic.Instance);

    // With the slash, "2026" can't mean "2026-backup/" too.
    private static string? CheckFolder(string? path, string name) =>
        path is not { Length: > 1 } || !path.EndsWith('/') ? $"'{name}' must be a folder, which ends in '/'." : Validation.CheckPath(path[..^1]);
}
