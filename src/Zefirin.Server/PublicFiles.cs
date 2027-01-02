using Zefirin.Storage;

namespace Zefirin.Server;

/// <summary>
/// Files anyone may read, at /f/{project}/{version}/{path}. The version comes from the content, so an address
/// never changes its meaning, and browsers and CDNs can keep the answer forever without ever being purged.
/// </summary>
internal static class PublicFiles
{
    private const int VersionLength = 16;

    public static string PathOf(Project project, FileEntry entry) =>
        $"/f/{project.Slug}/{Version(entry)}/{Validation.EscapePath(entry.Path)}";

    private static string Version(FileEntry entry) => entry.Hash.ToString()[..VersionLength];

    public static void MapPublicFiles(this IEndpointRouteBuilder app)
    {
        app.MapMethods("/f/{project}/{version}/{**path}", ["GET", "HEAD"], async Task<IResult> (
            HttpContext http, string project, string version, string path, Catalog catalog, StorageEngine storage) =>
        {
            FilesApi.AllowAnyOrigin(http.Response);

            // The same answer for private and missing files, so that nobody can find out which exist.
            var (counted, refused) = await http.RequestServices.GetRequiredService<Origins>().EnsurePublicAsync(http, catalog.Find(project), path);
            if (refused is not null) return refused;
            if (catalog.Find(project) is not { } found || !found.IsPublic(path) || http.Request.Query.ContainsKey("version") || storage.Find(found.Id, path) is not { } entry)
            {
                http.Response.Headers.CacheControl = "no-store";
                return FilesApi.FileNotFound();
            }

            if (!counted && Access.Limit(http, found) is { } limited) return limited;

            if (version == Version(entry))
            {
                // The version doesn't change with a preset's settings, so such an answer can't be kept forever.
                var result = await FilesApi.DownloadAsync(http, found, path, storage, http.Request.Query.ContainsKey("preset") || http.Request.Query.ContainsKey("as") ? "public, max-age=60" : "public, max-age=31536000, immutable");
                // Replaced since the check above: this answer must not be kept under the old version.
                if (storage.Find(found.Id, path)?.Hash != entry.Hash) http.Response.Headers.CacheControl = "no-store";
                return result;
            }

            // The original of a file that was made from it is still there for a day, for those who are watching it.
            if (storage.OriginalOf(found.Id, entry) is { } original && version == Version(original) && !http.Request.Query.ContainsKey("as"))
                return await FilesApi.DownloadAsync(http, found, path, storage, "public, max-age=3600", original.Version);

            // An older version, or any other word such as "latest": on to the current one.
            http.Response.Headers.CacheControl = "public, max-age=60";
            var query = new List<string>();
            foreach (var name in new[] { "preset", "format", "as" })
                if (http.Request.Query[name] is [{ } value, ..]) query.Add($"{name}={Uri.EscapeDataString(value)}");
            if (http.Request.Query.ContainsKey("download")) query.Add("download");
            return TypedResults.Redirect(PathOf(found, entry) + (query.Count > 0 ? "?" + string.Join('&', query) : ""));
        }).WithMetadata(FileTraffic.Instance);
    }
}
