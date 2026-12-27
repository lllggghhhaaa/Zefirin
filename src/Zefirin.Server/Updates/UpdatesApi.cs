using Zefirin.Contracts;

namespace Zefirin.Server.Updates;

/// <summary>Shows new versions, and hands the wish for one on to the updater. Only the server's admin key can do either.</summary>
internal static class UpdatesApi
{
    private static readonly bool InContainer = Environment.GetEnvironmentVariable("DOTNET_RUNNING_IN_CONTAINER") is "true" or "1";

    public static void MapUpdatesApi(this IEndpointRouteBuilder app)
    {
        // Without "check", nobody else is asked.
        app.MapGet("/v1/updates", async Task<IResult> (HttpContext http, bool? check, Catalog catalog, Transfers transfers, Installed installed, ServerOptions options) =>
        {
            if (Access.RequireAdmin(http, catalog) is { } error) return error;
            http.Response.Headers.CacheControl = "no-store";
            try
            {
                var newer = check == true ? await installed.NewerAsync(options.Updates, http.RequestAborted) : null;
                return TypedResults.Ok(new UpdateInfo(Releases.Current, newer, Obstacle(installed), newer is null ? [] : Warnings(newer, catalog, transfers), installed.Installation?.Status()));
            }
            catch (UpdateException e)
            {
                return Errors.Create(502, "updates_unavailable", e.Message);
            }
        });

        app.MapPost("/v1/updates", async Task<IResult> (HttpContext http, StartUpdate request, Catalog catalog, Transfers transfers, Installed installed, ServerOptions options, ILogger<Installation> logger) =>
        {
            if (Access.RequireAdmin(http, catalog) is { } error) return error;
            if (Obstacle(installed) is { } obstacle) return Errors.Create(409, "not_possible", obstacle);
            var installation = installed.Installation!;
            try
            {
                if (installation.Status() is { State: UpdateState.Waiting or UpdateState.Downloading or UpdateState.Installing }) return Errors.Create(409, "running", "An update is running already.");
                if (await installed.NewerAsync(options.Updates, http.RequestAborted) is not { } newer || newer.Version != request.Version)
                    return Errors.Create(409, "not_newest", "This is not the newest version. Check again.");
                if (!request.Confirmed && Warnings(newer, catalog, transfers) is { Count: > 0 } warnings)
                    return Errors.Create(409, "not_confirmed", $"Confirm that you know this: {string.Join(' ', warnings)}");
                logger.LogWarning("The update from version {Current} to {New} was asked for with the admin key", Releases.Current, newer.Version);
                installation.Request(newer.Version);
                return TypedResults.Accepted("/v1/updates");
            }
            catch (UpdateException e)
            {
                return Errors.Create(502, "updates_unavailable", e.Message);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                return Errors.Create(500, "not_possible", $"The updater can't be asked: {e.Message}");
            }
        });
    }

    private static string? Obstacle(Installed installed) => installed.Installation is not null ? null
        : InContainer ? "A container can't replace itself. Pull the new image and create the container again. With Docker Compose: docker compose pull && docker compose up -d"
        : "This server was not set up with \"install\", so it can't replace itself. Unpack the new version in place of this one, or run its \"install\".";

    private static IReadOnlyList<string> Warnings(ReleaseInfo release, Catalog catalog, Transfers transfers)
    {
        var warnings = new List<string>();
        var projects = catalog.Projects.OrderBy(p => p.Slug, StringComparer.Ordinal).Select(p => (p.Slug, Backups: transfers.Backups(p))).ToList();
        if (release.ChangesData)
        {
            warnings.Add($"Version {release.Version} stores data in a new way. Once it has started, you can't go back to {Releases.Current}.");
            // The same rule as in Catalog.UseFolders.
            warnings.Add(projects.Any(p => p.Backups.Count > 0)
                ? "The database with projects and keys is copied first, but not the files."
                : "Nothing is copied first, as no project has a backup.");
        }

        if (projects.Where(p => p.Backups.Count == 0).Select(p => p.Slug).ToList() is { Count: > 0 } without) warnings.Add($"No backup is set up for {Names(without)}.");
        if (projects.Where(p => p.Backups.Count > 0 && !p.Backups.Any(b => b.LastCompleted is not null && b.Last is not { State: TransferState.Failed or TransferState.Canceled } and not { Failed: > 0 })).Select(p => p.Slug).ToList() is { Count: > 0 } failed)
            warnings.Add($"The last backup is not complete for {Names(failed)}.");
        return warnings;
    }

    private static string Names(List<string> slugs) => slugs.Count <= 5 ? string.Join(", ", slugs) : $"{string.Join(", ", slugs.Take(4))} and {slugs.Count - 4} more projects";
}

/// <summary>What the API knows about this installation. It holds nothing until someone asks.</summary>
internal sealed class Installed(Installation? installation)
{
    private static readonly TimeSpan KeepFor = TimeSpan.FromMinutes(5);

    private (ReleaseInfo Release, long Until)? _last;

    public Installation? Installation => installation;

    /// <summary>Null if this is the newest version.</summary>
    public async Task<ReleaseInfo?> NewerAsync(UpdateOptions options, CancellationToken cancellationToken)
    {
        if (_last is not { } last || Environment.TickCount64 > last.Until)
        {
            using var releases = new Releases(options);
            _last = last = ((await releases.LatestAsync(cancellationToken)).Info, Environment.TickCount64 + (long)KeepFor.TotalMilliseconds);
        }

        return Releases.IsNewer(last.Release.Version, Releases.Current) ? last.Release : null;
    }
}
