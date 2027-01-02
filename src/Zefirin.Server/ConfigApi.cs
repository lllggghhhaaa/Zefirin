using System.Text.Json;
using Zefirin.Contracts;
using Zefirin.Server.Videos;
using Zefirin.Storage;

namespace Zefirin.Server;

/// <summary>All settings of a project as one JSON document, to keep with the code of an app or to give another project.</summary>
internal static class ConfigApi
{
    public static void MapConfigApi(this IEndpointRouteBuilder app)
    {
        app.MapGet("/v1/projects/{project}/config", IResult (HttpContext http, string project, Catalog catalog) =>
            Access.Require(http, catalog, project, KeyScope.Admin, null, out var found) ?? TypedResults.Json(Of(found), ZefirinJson.Default.ProjectConfig)); // Without what is not set.

        // The document is the whole truth: what it leaves out is turned off.
        app.MapPut("/v1/projects/{project}/config", async Task<IResult> (
            HttpContext http, string project, bool? dryRun, Catalog catalog, StorageEngine storage, Outbox outbox, Origins origins, ColdStorage cold, Transfers transfers, LosslessImages lossless, VideoJobs videos, ServerOptions options) =>
        {
            if (Access.Require(http, catalog, project, KeyScope.Admin, null, out var found) is { } error) return error;
            ProjectConfig? request;
            try
            {
                request = await JsonSerializer.DeserializeAsync(http.Request.Body, ZefirinJson.Default.ProjectConfig, http.RequestAborted);
            }
            catch (JsonException e)
            {
                return Errors.Invalid($"This is not a valid configuration: {e.Message}");
            }

            if (request is null) return Errors.Invalid("Send the configuration as JSON.");
            if (Normalize(request, found, out var problem) is not { } wanted) return Errors.Invalid(problem!);
            var changes = Changes(Of(found), wanted);
            if (changes.Contains("limits") && Access.RequireAdmin(http, catalog) is { } denied) return denied;
            if (changes.Count == 0 || dryRun == true) return TypedResults.Json(new ConfigResult(changes, wanted), ZefirinJson.Default.ConfigResult);

            var gone = false;
            var saved = catalog.Update(found.Id, p =>
            {
                // Something may have been changed or a connection deleted since it was checked.
                gone = Changes(Of(p), Of(found)).Count > 0 || Connections(wanted).Any(c => p.Connections?.ContainsKey(c) != true);
                return gone ? null : p with
                {
                    Name = wanted.Name!, PublicPaths = wanted.PublicPaths, Versions = wanted.Versions, Limits = wanted.Limits, Rules = wanted.Rules, Presets = wanted.Presets,
                    Origin = wanted.Origin, Cold = wanted.Cold, Backups = wanted.Backups?.ToDictionary(b => b.Key, b => ConnectionsApi.Renew(p.Backups?.GetValueOrDefault(b.Key), b.Value)),
                    StorePngAsJxl = wanted.StorePngAsJxl == true, Videos = wanted.Videos,
                };
            });
            if (gone) return Errors.Create(409, "changed", "The project was changed at the same time. Try again.");
            if (!saved || catalog.Find(project) is not { } changed) return Errors.NotFound("There is no such project.");

            if (changes.Contains("publicPaths")) EventsApi.Purge(changed, [.. (found.PublicPaths ?? []).Where(p => !changed.IsPublic(p))], storage, outbox, options);
            if (changes.Contains("origin")) origins.Forget(found.Id);
            if (changes.Contains("cold")) cold.RunSoon();
            if (changed.StorePngAsJxl) lossless.RunSoon();
            if (changes.Contains("videos")) videos.RunSoon();
            if (changes.Contains("backups")) await transfers.CancelAsync(found.Id, t => t.Backup is { } name && changed.Backups?.ContainsKey(name) != true);
            return TypedResults.Json(new ConfigResult(changes, Of(changed)), ZefirinJson.Default.ConfigResult);
        });
    }

    private static ProjectConfig Of(Project p) => new(
        p.Name, NullIfEmpty(p.PublicPaths), p.Versions, p.Limits is null || p.Limits == new ProjectLimits() ? null : p.Limits, NullIfEmpty(p.Rules),
        p.Presets is { Count: > 0 } ? Sorted(p.Presets) : null, p.Origin, p.Cold, p.Backups is { Count: > 0 } ? Sorted(p.Backups.ToDictionary(b => b.Key, b => b.Value.Settings)) : null, p.StorePngAsJxl ? true : null, p.Videos);

    private static IReadOnlyList<T>? NullIfEmpty<T>(IReadOnlyList<T>? list) => list is { Count: > 0 } ? list : null;

    private static SortedDictionary<string, T> Sorted<T>(IEnumerable<KeyValuePair<string, T>> items) => new(items.ToDictionary(), StringComparer.Ordinal);

    private static IEnumerable<string> Connections(ProjectConfig config) =>
        [.. config.Origin is { } o ? [o.Connection] : Array.Empty<string>(), .. config.Cold is { } c ? [c.Connection] : Array.Empty<string>(), .. config.Backups?.Values.Select(b => b.Connection) ?? []];

    /// <summary>As it would be saved, or null if something is not valid.</summary>
    private static ProjectConfig? Normalize(ProjectConfig request, Project project, out string? problem)
    {
        var presets = request.Presets?.ToDictionary(p => p.Key, p => p.Value is { Prefix.Length: 0 } ? p.Value with { Prefix = null } : p.Value);
        problem = request.Name is not null && string.IsNullOrWhiteSpace(request.Name) ? "The name is empty."
            : ManagementApi.Check(request.PublicPaths, request.Limits, request.Rules, request.Versions)
            ?? ImagesApi.CheckPresets(presets)
            ?? VideosApi.Check(request.Videos)
            ?? (request.Origin is { } origin ? ConnectionsApi.Check(origin) : null)
            ?? (request.Cold is { } cold ? ConnectionsApi.Check(cold) : null)
            ?? ConnectionsApi.CheckBackups(request.Backups);
        if (problem is not null) return null;
        if (Connections(request).FirstOrDefault(c => c is null || project.Connections?.ContainsKey(c) != true, "") is not "" and var missing)
        {
            problem = $"There is no connection '{missing}'. Connections have secrets, so they are not part of the configuration: create it first.";
            return null;
        }

        return new ProjectConfig(
            request.Name?.Trim() ?? project.Name, NullIfEmpty(request.PublicPaths?.Distinct().Order(StringComparer.Ordinal).ToList()), request.Versions is { KeepDays: 0 } ? null : request.Versions,
            request.Limits == new ProjectLimits() ? null : request.Limits, NullIfEmpty(request.Rules?.OrderBy(r => r.Prefix, StringComparer.Ordinal).ToList()),
            presets is { Count: > 0 } ? Sorted(presets) : null, request.Origin is { } o ? ConnectionsApi.Complete(o) : null, request.Cold is { } c ? ConnectionsApi.Complete(c) : null,
            request.Backups is { Count: > 0 } ? Sorted(request.Backups.ToDictionary(b => b.Key, b => ConnectionsApi.Complete(b.Value))) : null, request.StorePngAsJxl == true ? true : null, request.Videos is { Enabled: true } v ? VideosApi.Normalize(v) : null);
    }

    /// <summary>Names of the parts that differ, as they are in JSON.</summary>
    private static List<string> Changes(ProjectConfig from, ProjectConfig to)
    {
        var (a, b) = (JsonSerializer.SerializeToElement(from, ZefirinJson.Default.ProjectConfig), JsonSerializer.SerializeToElement(to, ZefirinJson.Default.ProjectConfig));
        return [.. a.EnumerateObject().Concat(b.EnumerateObject()).Select(p => p.Name).Distinct()
            .Where(name => !(a.TryGetProperty(name, out var x) && b.TryGetProperty(name, out var y) && JsonElement.DeepEquals(x, y)))];
    }
}
