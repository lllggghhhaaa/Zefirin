using Zefirin.Contracts;
using Zefirin.Storage;

namespace Zefirin.Server;

/// <summary>Older versions of files, and deleted files. Seeing and restoring them needs a key that can write; removing them for good, an admin key.</summary>
internal static class VersionsApi
{
    public static void MapVersionsApi(this IEndpointRouteBuilder app)
    {
        var project = app.MapGroup("/v1/projects/{project}");

        project.MapGet("trash", IResult (HttpContext http, string project, Catalog catalog, StorageEngine storage, string? prefix, string? cursor, int limit = 1000) =>
        {
            prefix ??= "";
            if (Access.Require(http, catalog, project, KeyScope.Write, prefix, out var found) is { } error) return error;
            if (limit is < 1 or > 1000) return Errors.Invalid("limit must be between 1 and 1,000.");
            var page = storage.Trash(found.Id, prefix, cursor, limit);
            return TypedResults.Ok(new FileVersionList([.. page.Files.Select(f => Info(found, f))], page.Next));
        });

        project.MapDelete("trash", async Task<IResult> (HttpContext http, string project, Catalog catalog, StorageEngine storage, string? prefix) =>
            Access.Require(http, catalog, project, KeyScope.Admin, prefix ?? "", out var found)
            ?? TypedResults.Ok(new PurgeResult(await storage.EmptyTrashAsync(found.Id, prefix ?? "", http.RequestAborted))));

        project.MapGet("versions/{**path}", IResult (HttpContext http, string project, string path, Catalog catalog, StorageEngine storage) =>
        {
            if (Access.Require(http, catalog, project, KeyScope.Write, path, out var found) is { } error) return error;
            var versions = storage.Versions(found.Id, path);
            return versions.Count == 0 ? FilesApi.FileNotFound() : TypedResults.Ok(new FileVersionList([.. versions.Select(v => Info(found, v))]));
        });

        project.MapDelete("versions/{**path}", async Task<IResult> (HttpContext http, string project, string path, Catalog catalog, StorageEngine storage, ulong? version) =>
        {
            if (Access.Require(http, catalog, project, KeyScope.Admin, path, out var found) is { } error) return error;
            var removed = await storage.PurgeAsync(found.Id, path, version);
            return removed == 0 ? VersionNotFound() : TypedResults.Ok(new PurgeResult(removed));
        });

        project.MapPost("restore/{**path}", async Task<IResult> (
            HttpContext http, string project, string path, Catalog catalog, StorageEngine storage, ServerOptions options, ulong? version) =>
        {
            if (Access.Require(http, catalog, project, KeyScope.Write, path, out var found) is { } error) return error;
            if (storage.Find(found.Id, path) is not null && Rules.CheckDelete(found, Access.IsAdmin(http), path) is { } kept) return kept.ToResult();
            return await storage.RestoreVersionAsync(found.Id, path, version, found.Quota) is { } entry
                ? TypedResults.Ok(FilesApi.Info(http, options, found, entry))
                : VersionNotFound();
        });
    }

    private static IResult VersionNotFound() => Errors.NotFound("There is no such older version.");

    private static FileVersionInfo Info(Project project, FileVersion version) => new(
        version.File.Path, version.File.Version, version.File.ContentType, version.File.Length, version.File.Hash.ToString(), version.File.Modified, version.Replaced,
        version.Replaced is { } replaced && project.Versions is { } settings ? replaced.AddDays(settings.KeepDays) : null);
}
