using System.Diagnostics;
using Zefirin.Contracts;
using Zefirin.Server.Videos;
using Zefirin.Storage;

namespace Zefirin.Server;

/// <summary>Projects, keys, signed URLs and statistics.</summary>
internal static class ManagementApi
{
    public const int MaxSignedSeconds = 30 * 24 * 3600;

    // Deleting a key doesn't end the URLs it was used for, so those of keys that don't manage the project end soon by themselves.
    public const int MaxSignedSecondsWithoutAdmin = 3600;

    /// <summary>Null if a URL may be valid for this long.</summary>
    internal static IResult? CheckExpiry(HttpContext http, int seconds)
    {
        if (seconds is < 1 or > MaxSignedSeconds) return Errors.Invalid($"expiresIn must be between 1 and {MaxSignedSeconds} seconds.");
        return seconds > MaxSignedSecondsWithoutAdmin && !Access.IsAdmin(http)
            ? Errors.Forbidden($"With a key that doesn't have the scope '{KeyScope.Admin}', expiresIn can be at most {MaxSignedSecondsWithoutAdmin} seconds.") : null;
    }

    public static void MapManagementApi(this IEndpointRouteBuilder app)
    {
        app.MapGet("/health", () => TypedResults.Text("ok"));

        app.MapGet("/v1/me", IResult (HttpContext http, Catalog catalog) =>
            Access.Identify(http, catalog) is { } identity ? TypedResults.Ok(identity) : Errors.Unauthorized(http));

        app.MapGet("/v1/stats", IResult (HttpContext http, Catalog catalog, StorageEngine storage, Traffic traffic, Transfers transfers, Usage usage, ServerOptions options, Events events, ImageService images, ImageWorkers workers) =>
        {
            if (Access.RequireAdmin(http, catalog) is { } error) return error;
            var projects = catalog.Projects.Select(p => storage.Stats(p.Id)).ToList();
            return TypedResults.Ok(new ServerStats(
                traffic.Started,
                [.. storage.DriveStats().Select(d => new Contracts.DriveInfo(
                    d.Id, d.Path, d.Healthy, d.Error, d.TotalBytes, d.FreeBytes, d.Segments, d.SegmentBytes, d.DeadBytes, d.LargeFileBytes, d.Missing,
                    d.Files, d.Uploads, d.Emptying, d.Removable, d.EmptyingProblem))],
                traffic.LastHour(), projects.Count, projects.Sum(p => (long)p.Files), projects.Sum(p => p.Bytes), projects.Sum(p => p.StoredBytes), Info(storage.Health(), catalog),
                transfers.BackupProblems(), traffic.LastHourByOperation(),
                [.. events.Problems().Select(p => Problem(p.Key, p.Value, catalog)), .. Advice(catalog, storage, usage, options)], Load(traffic, images, workers),
                Info(projects.Aggregate(default(Savings), (sum, p) => sum + p.Saved)), projects.Sum(p => (long)p.Versions), projects.Sum(p => p.VersionBytes), projects.Sum(p => p.VersionStoredBytes), Work(storage, traffic)));
        });

        app.MapPost("/v1/check", IResult (HttpContext http, Catalog catalog, StorageEngine storage) =>
        {
            if (Access.RequireAdmin(http, catalog) is { } error) return error;
            storage.RequestCheck();
            return TypedResults.Accepted((string?)null);
        });

        app.MapPatch("/v1/drives/{id:guid}", IResult (HttpContext http, Guid id, UpdateDrive request, Catalog catalog, StorageEngine storage) =>
        {
            if (Access.RequireAdmin(http, catalog) is { } error) return error;
            try
            {
                return storage.SetEmptying(id, request.Emptying) ? TypedResults.NoContent() : Errors.NotFound("There is no such drive, or it is missing.");
            }
            catch (InvalidOperationException e)
            {
                return Errors.Create(409, "not_possible", e.Message);
            }
        });

        app.MapMethods("/v1/balance", ["POST", "DELETE"], IResult (HttpContext http, Catalog catalog, StorageEngine storage) =>
        {
            if (Access.RequireAdmin(http, catalog) is { } error) return error;
            storage.SetBalancing(HttpMethods.IsPost(http.Request.Method));
            return TypedResults.Accepted((string?)null);
        });

        MapProjects(app);
        MapKeys(app);
    }

    /// <param name="key">As Events makes them: what it is about, the ID of a drive or project or the slug of one, and perhaps a name.</param>
    private static ServerProblem Problem(string key, string text, Catalog catalog)
    {
        var parts = key.Split(':', '/');
        var project = parts.Length == 1 ? null : Guid.TryParse(parts[1], out var id) ? catalog.Find(id) : catalog.Find(parts[1]);
        return new ServerProblem(parts[0], text, project?.Slug);
    }

    // Not among the problems of Events: nothing is broken, and nobody has to be woken up for it.
    private static IEnumerable<ServerProblem> Advice(Catalog catalog, StorageEngine storage, Usage usage, ServerOptions options)
    {
        if (string.IsNullOrEmpty(options.SecretsKey) && catalog.Projects.Any(p => p.Connections is { Count: > 0 } || p.Webhooks is { Count: > 0 } || p.Cdn is not null))
            yield return new ServerProblem("secrets", "The secrets of connections, webhooks and CDNs are stored unencrypted. Set Zefirin:SecretsKey to at least 32 random characters and restart; what is there is encrypted then.");
        foreach (var project in catalog.Projects)
        {
            // Reached limits refuse uploads or downloads.
            if (project.Limits is not { } limits) continue;
            var stats = storage.Stats(project.Id);
            foreach (var (name, used, max) in new[] { ("storage", stats.Bytes + stats.UploadBytes, limits.MaxBytes), ("file", stats.Files, limits.MaxFiles), ("monthly download", usage.Of(project.Id).BytesSent, limits.MaxMonthlyBytes) })
                if (max is { } most && used >= most * 0.9)
                    yield return new ServerProblem("limit", $"Project '{project.Slug}' {(used >= most ? "has reached" : $"has used {100.0 * used / most:0}% of")} its {name} limit.", project.Slug);
        }
    }

    private static ServerLoad Load(Traffic traffic, ImageService images, ImageWorkers workers)
    {
        using var process = Process.GetCurrentProcess();
        return new ServerLoad(DateTimeOffset.UtcNow, process.TotalProcessorTime.TotalSeconds, Environment.ProcessorCount, process.WorkingSet64, traffic.Running,
            images.Cached, images.Processed, images.Failed, workers.Waiting);
    }

    private static void MapProjects(IEndpointRouteBuilder app)
    {
        app.MapGet("/v1/projects", IResult (HttpContext http, Catalog catalog, StorageEngine storage) =>
        {
            if (Access.Identify(http, catalog) is not { } identity) return Errors.Unauthorized(http);
            IReadOnlyList<ProjectInfo> projects = [.. catalog.Projects
                .Where(p => identity.Admin || p.Slug == identity.Project)
                .OrderBy(p => p.Slug, StringComparer.Ordinal)
                .Select(p => Info(p, storage))];
            return TypedResults.Ok(projects);
        });

        app.MapPost("/v1/projects", IResult (HttpContext http, CreateProject request, Catalog catalog, StorageEngine storage) =>
        {
            if (Access.RequireAdmin(http, catalog) is { } error) return error;
            if (!Validation.IsSlug(request.Slug))
                return Errors.Invalid("A slug has 1 to 63 lower-case letters, digits and hyphens, and no hyphen at either end.");
            return catalog.Create(request.Slug, string.IsNullOrWhiteSpace(request.Name) ? request.Slug : request.Name.Trim()) is { } project
                ? TypedResults.Created($"/v1/projects/{project.Slug}", Info(project, storage))
                : Errors.Create(409, "exists", "There already is a project with this slug.");
        });

        app.MapGet("/v1/projects/{project}", IResult (HttpContext http, string project, Catalog catalog, StorageEngine storage, ColdStorage cold) =>
        {
            if (Access.Require(http, catalog, project, KeyScope.Read, "", out var found) is { } error) return error;
            var info = Info(found, storage);
            return TypedResults.Ok(info.Cold is null ? info : info with { Cold = info.Cold with { Problem = cold.Problem(found.Id) } });
        });

        app.MapPatch("/v1/projects/{project}", IResult (HttpContext http, string project, UpdateProject request, Catalog catalog, StorageEngine storage, Outbox outbox, LosslessImages lossless, VideoJobs videos, ServerOptions options) =>
        {
            if (Access.Require(http, catalog, project, KeyScope.Admin, null, out var found) is { } error) return error;
            if (request.Name is not null && string.IsNullOrWhiteSpace(request.Name)) return Errors.Invalid("The name is empty.");
            if (request.Limits is not null)
            {
                if (Access.RequireAdmin(http, catalog) is { } denied) return denied;
            }

            if ((Check(request.PublicPaths, request.Limits, request.Rules, request.Versions) ?? VideosApi.Check(request.Videos)) is { } problem) return Errors.Invalid(problem);

            var changedProject = catalog.Update(found.Id, p => p with
                {
                    Versions = request.Versions is { KeepDays: 0 } ? null : request.Versions ?? p.Versions,
                    Name = request.Name?.Trim() ?? p.Name,
                    PublicPaths = request.PublicPaths?.Distinct().Order(StringComparer.Ordinal).ToList() ?? p.PublicPaths,
                    Limits = request.Limits ?? p.Limits,
                    Rules = request.Rules is { Count: 0 } ? null : request.Rules?.OrderBy(r => r.Prefix, StringComparer.Ordinal).ToList() ?? p.Rules,
                    StorePngAsJxl = request.StorePngAsJxl ?? p.StorePngAsJxl,
                    Videos = request.Videos is { Enabled: false } ? null : request.Videos is { } videoSettings ? VideosApi.Normalize(videoSettings) : p.Videos,
                });
            if (!changedProject || catalog.Find(project) is not { } changed) return Errors.NotFound("There is no such project.");
            if (changed.StorePngAsJxl && !found.StorePngAsJxl) lossless.RunSoon();
            if (request.Videos is { Enabled: true }) videos.RunSoon();
            // What is private now must not stay in the CDN.
            EventsApi.Purge(changed, [.. (found.PublicPaths ?? []).Where(p => !changed.IsPublic(p))], storage, outbox, options);
            return TypedResults.Ok(Info(changed, storage));
        });

        app.MapDelete("/v1/projects/{project}", async Task<IResult> (HttpContext http, string project, Catalog catalog, StorageEngine storage, RateLimits rates, Transfers transfers, Outbox outbox, Usage usage, ColdStorage cold) =>
        {
            if (Access.RequireAdmin(http, catalog) is { } error) return error;
            if (catalog.Find(project) is not { } found) return Errors.NotFound("There is no such project.");
            await transfers.RemoveAsync(found.Id);
            var elsewhere = await cold.FoldersAsync(found);
            // Files first: if this stops halfway, the project is still listed and can be deleted again.
            await storage.DropProjectAsync(found.Id);
            catalog.Remove(found.Id);
            rates.Forget(found.Id);
            outbox.Forget(found.Id);
            usage.Forget(found.Id);
            cold.Clear(elsewhere);
            return TypedResults.NoContent();
        });
    }

    /// <summary>What is wrong with these settings; null if nothing.</summary>
    internal static string? Check(IReadOnlyList<string>? publicPaths, ProjectLimits? limits, IReadOnlyList<PathRule>? rules, VersionSettings? versions)
    {
        if (limits is { MaxBytes: < 0 } or { MaxFiles: < 0 } or { RequestsPerMinute: < 1 } or { MaxMonthlyBytes: < 0 })
            return "maxBytes, maxFiles and maxMonthlyBytes can't be negative, and requestsPerMinute must be at least 1.";
        if (publicPaths is { Count: > 100 }) return "A project can have at most 100 public paths.";
        foreach (var path in publicPaths ?? [])
        {
            if (path is null) return "A public path is null.";
            if (Validation.CheckPrefix(path) is { } problem) return problem;
        }

        if (rules is not null && Rules.Check(rules) is { } wrong) return wrong;
        return versions is { KeepDays: < 0 or > 36500 } or { MaxVersions: < 1 } ? "keepDays must be between 0 and 36,500, and maxVersions at least 1." : null;
    }

    /// <summary>What is wrong with a new key; null if nothing.</summary>
    internal static string? CheckKey(string? name, KeyScope scope, string? prefix)
    {
        if (string.IsNullOrWhiteSpace(name)) return "The key needs a name.";
        if (!Enum.IsDefined(scope)) return "Unknown scope.";
        if (prefix is null) return null;
        return Validation.CheckPrefix(prefix) ?? (scope == KeyScope.Admin ? "A key with the scope 'Admin' can't have a prefix." : null);
    }

    private static void MapKeys(IEndpointRouteBuilder app)
    {
        app.MapGet("/v1/projects/{project}/keys", IResult (HttpContext http, string project, Catalog catalog) =>
        {
            if (Access.Require(http, catalog, project, KeyScope.Admin, null, out var found) is { } error) return error;
            IReadOnlyList<KeyInfo> keys = [.. found.Keys.Select(Info)];
            return TypedResults.Ok(keys);
        });

        app.MapPost("/v1/projects/{project}/keys", IResult (HttpContext http, string project, CreateKey request, Catalog catalog) =>
        {
            if (Access.Require(http, catalog, project, KeyScope.Admin, null, out var found) is { } error) return error;
            var prefix = string.IsNullOrEmpty(request.Prefix) ? null : request.Prefix;
            if (CheckKey(request.Name, request.Scope, prefix) is { } problem) return Errors.Invalid(problem);

            var (key, secret) = Catalog.NewKey(request with { Name = request.Name.Trim(), Prefix = prefix });
            return catalog.Update(found.Id, p => p with { Keys = [.. p.Keys, key] })
                ? TypedResults.Ok(new CreatedKey(Info(key), secret))
                : Errors.NotFound("There is no such project.");
        });

        app.MapDelete("/v1/projects/{project}/keys/{id}", IResult (HttpContext http, string project, string id, Catalog catalog) =>
        {
            if (Access.Require(http, catalog, project, KeyScope.Admin, null, out var found) is { } error) return error;
            return catalog.Update(found.Id, p => p.Keys.Any(k => k.Id == id) ? p with { Keys = [.. p.Keys.Where(k => k.Id != id)] } : null)
                ? TypedResults.NoContent()
                : Errors.NotFound("There is no such key.");
        });

        app.MapGet("/v1/projects/{project}/signing-keys", IResult (HttpContext http, string project, Catalog catalog) =>
        {
            if (Access.Require(http, catalog, project, KeyScope.Admin, null, out var found) is { } error) return error;
            IReadOnlyList<SigningKeyInfo> keys = [.. found.SigningKeys.Select(k => new SigningKeyInfo(k.Id, k.Created))];
            return TypedResults.Ok(keys);
        });

        app.MapPost("/v1/projects/{project}/signing-keys", IResult (HttpContext http, string project, Catalog catalog) =>
        {
            if (Access.Require(http, catalog, project, KeyScope.Admin, null, out var found) is { } error) return error;
            var key = Catalog.NewSigningKey();
            return catalog.Update(found.Id, p => p with { SigningKeys = [.. p.SigningKeys, key] })
                ? TypedResults.Ok(new CreatedSigningKey(new SigningKeyInfo(key.Id, key.Created), key.Secret))
                : Errors.NotFound("There is no such project.");
        });

        // Every URL signed with the key stops working at once.
        app.MapDelete("/v1/projects/{project}/signing-keys/{id}", IResult (HttpContext http, string project, string id, Catalog catalog) =>
        {
            if (Access.Require(http, catalog, project, KeyScope.Admin, null, out var found) is { } error) return error;
            return catalog.Update(found.Id, p => p.SigningKeys.Any(k => k.Id == id) ? p with { SigningKeys = [.. p.SigningKeys.Where(k => k.Id != id)] } : null)
                ? TypedResults.NoContent()
                : Errors.NotFound("There is no such key.");
        });

        app.MapPost("/v1/projects/{project}/sign", IResult (HttpContext http, string project, SignRequest request, Catalog catalog, ServerOptions options) =>
        {
            // A URL can't do more than the key. Older versions are only for those who may write, as without a signature.
            var scope = request.Method == "GET" && request.Version is null ? KeyScope.Read : KeyScope.Write;
            if (Access.Require(http, catalog, project, scope, request.Path, out var found) is { } error) return error;
            if (request.Path is null) return Errors.Invalid("The path is missing.");
            if (UrlSignature.Check(request) is { } wrong) return Errors.Invalid(wrong);
            var problem = request.IsPrefix ? Validation.CheckPrefix(request.Path) : Validation.CheckPath(request.Path);
            if (problem is not null) return Errors.Invalid(problem);
            if (CheckExpiry(http, request.ExpiresIn) is { } tooLong) return tooLong;
            if (request.ContentType is { } type && !Validation.IsContentType(type)) return Errors.Invalid("The content type is not valid.");
            if (found.SigningKeys.Count == 0) return Errors.Create(409, "no_signing_key", "The project has no signing key. Create one first.");

            var expires = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds() + request.ExpiresIn);
            return TypedResults.Ok(new SignedUrl(
                $"{options.AddressFor(http)}/s/{found.Slug}/{Validation.EscapePath(request.Path)}{UrlSigner.Query(found, found.SigningKeys[^1], request, expires)}", expires));
        });
    }

    private static readonly IReadOnlyDictionary<string, ImagePreset> NoPresets = new Dictionary<string, ImagePreset>();

    internal static ProjectInfo Info(Project project, StorageEngine storage)
    {
        var stats = storage.Stats(project.Id);
        return new ProjectInfo(project.Id, project.Slug, project.Name, project.Created, stats.Files, stats.Bytes, stats.StoredBytes, stats.UploadBytes, project.Limits ?? new ProjectLimits(), project.PublicPaths ?? [], project.Presets ?? NoPresets,
            project.Versions, stats.Versions, stats.VersionBytes, project.Origin, project.Rules, project.Cold is null && stats.ColdFiles == 0 ? null : new ColdInfo(project.Cold, stats.ColdFiles, stats.ColdBytes),
            stats.VersionStoredBytes, Info(stats.Saved), project.StorePngAsJxl, project.Videos);
    }

    private static SavingsInfo Info(Savings saved)
    {
        return new SavingsInfo(One(saved.Compression), One(saved.Jpegs), One(saved.Differences), One(saved.Repeated));
        static SavingInfo One(Saving s) => new(s.Files, s.Bytes, s.StoredBytes);
    }

    private static BackgroundWork Work(StorageEngine storage, Traffic traffic) =>
        new(traffic.SavedBytes, storage.Maintenance.Compacted, storage.Maintenance.CopiedBytes, storage.Maintenance.FreedBytes, storage.Maintenance.ErasedBytes);

    private static StorageCare Info(StorageHealth health, Catalog catalog) => new(
        health.Copies, health.MissingCopies, health.CheckStarted, health.CheckFinished, health.Checking, health.CheckedFiles, health.RepairedCopies,
        [.. health.Damaged.Select(d => new DamagedFileInfo(catalog.Find(d.Project)?.Slug ?? d.Project.ToString(), d.Path))],
        health.Balancing, health.BalancedFiles);

    private static KeyInfo Info(ApiKey key) => new(key.Id, key.Name, key.Scope, key.Prefix, key.Created);
}
