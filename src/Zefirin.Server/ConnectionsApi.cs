using System.Text.Json;
using Zefirin.Contracts;
using Zefirin.Server.Adapters;
using Zefirin.Storage;

namespace Zefirin.Server;

/// <summary>What a project is connected to, and transfers over them.</summary>
internal static class ConnectionsApi
{
    private const int MaxConnections = 20;
    private const int MaxActive = 20;
    private const int MaxBackups = 20;

    public static void MapConnectionsApi(this IEndpointRouteBuilder app)
    {
        var connections = app.MapGroup("/v1/projects/{project}/connections");

        connections.MapGet("", IResult (HttpContext http, string project, Catalog catalog) =>
        {
            if (Access.Require(http, catalog, project, KeyScope.Admin, null, out var found) is { } error) return error;
            IReadOnlyList<ProjectConnection> list = [.. (found.Connections ?? new Dictionary<string, StoredConnection>()).OrderBy(c => c.Key, StringComparer.Ordinal).Select(c => Info(c.Key, c.Value))];
            return TypedResults.Ok(list);
        });

        // Only the server's admin: with a connection, the server sends requests to any address, also inside its own network.
        connections.MapPut("{name}", async Task<IResult> (HttpContext http, string project, string name, Catalog catalog, Transfers transfers) =>
        {
            if (Access.RequireAdmin(http, catalog) is { } error) return error;
            if (catalog.Find(project) is not { } found) return Errors.NotFound("There is no such project.");
            if (!Validation.IsSlug(name)) return Errors.Invalid("A connection's name has 1 to 63 lower-case letters, digits and hyphens, and no hyphen at either end.");
            if (await ReadAsync(http) is not { } request) return Errors.Invalid("Send the settings as JSON, with one of these as type: s3, azure, sftp.");
            if (AdapterFactory.Check(request) is { } problem) return Errors.Invalid(problem);
            if (!request.HasSecret && !(found.Connections?.GetValueOrDefault(name) is { } existing && request.WithSecretOf(existing.Settings).HasSecret))
                return Errors.Invalid("A new connection needs its secret.");

            var full = false;
            await transfers.CancelAsync(found.Id, t => t.Connection == name); // They would go on with the old settings.
            var changed = catalog.Update(found.Id, p =>
            {
                var all = new SortedDictionary<string, StoredConnection>(p.Connections?.ToDictionary() ?? [], StringComparer.Ordinal);
                var old = all.GetValueOrDefault(name);
                var settings = request.HasSecret || old is null ? request : request.WithSecretOf(old.Settings);
                if (!settings.HasSecret) return null;
                all[name] = new StoredConnection(settings, old?.Created ?? DateTimeOffset.UtcNow);
                full = all.Count > MaxConnections;
                return full ? null : p with { Connections = all };
            });
            if (full) return Errors.Invalid($"A project can have at most {MaxConnections} connections.");
            return changed && catalog.Find(project)?.Connections?.GetValueOrDefault(name) is { } saved ? TypedResults.Ok(Info(name, saved)) : Errors.NotFound("There is no such project.");
        });

        connections.MapPost("{name}/test", async Task<IResult> (HttpContext http, string project, string name, Catalog catalog, Transfers transfers) =>
        {
            if (Access.Require(http, catalog, project, KeyScope.Admin, null, out var found) is { } error) return error;
            if (found.Connections?.GetValueOrDefault(name) is not { } connection) return NoConnection();
            return await transfers.TestAsync(connection.Settings, http.RequestAborted) is { } problem ? Errors.Create(422, "connection_failed", problem) : TypedResults.NoContent();
        });

        connections.MapDelete("{name}", async Task<IResult> (HttpContext http, string project, string name, Catalog catalog, StorageEngine storage, Transfers transfers) =>
        {
            if (Access.RequireAdmin(http, catalog) is { } error) return error;
            if (catalog.Find(project) is not { } found) return Errors.NotFound("There is no such project.");
            if (found.Backups?.FirstOrDefault(b => b.Value.Settings.Connection == name).Key is { } backup)
                return Errors.Create(409, "in_use", $"The backup '{backup}' uses this connection. Delete or change it first.");
            if (found.Origin?.Connection == name) return Errors.Create(409, "in_use", "The project fetches missing files from this connection. Change that first.");
            if (found.Cold?.Connection == name) return Errors.Create(409, "in_use", "The project's cold storage uses this connection. Turn that off first.");
            await foreach (var (_, _, place) in storage.ColdFilesAsync(found.Id))
                if (place.StartsWith(name + "\n", StringComparison.Ordinal)) return Errors.Create(409, "in_use", "This connection still has files in cold storage. They come back by themselves once cold storage is off; that includes older versions.");
            if (!catalog.Update(found.Id, p => p.Connections?.ContainsKey(name) == true ? p with { Connections = p.Connections.Where(c => c.Key != name).ToDictionary() } : null))
                return NoConnection();
            await transfers.CancelAsync(found.Id, t => t.Connection == name);
            return TypedResults.NoContent();
        });

        MapTransfers(app);
        MapBackups(app);

        app.MapPut("/v1/projects/{project}/cold", IResult (HttpContext http, string project, ColdSettings request, Catalog catalog, StorageEngine storage, ColdStorage cold) =>
        {
            if (Access.Require(http, catalog, project, KeyScope.Admin, null, out var found) is { } error) return error;
            if (Check(request) is { } problem) return Errors.Invalid(problem);
            var saved = catalog.Update(found.Id, p => request.Connection is not null && p.Connections?.ContainsKey(request.Connection) == true
                ? p with { Cold = Complete(request) } : null);
            if (!saved || catalog.Find(project) is not { } changed) return NoConnection();
            cold.RunSoon();
            return TypedResults.Ok(ManagementApi.Info(changed, storage));
        });

        app.MapDelete("/v1/projects/{project}/cold", IResult (HttpContext http, string project, Catalog catalog, ColdStorage cold) =>
        {
            if (Access.Require(http, catalog, project, KeyScope.Admin, null, out var found) is { } error) return error;
            if (!catalog.Update(found.Id, p => p.Cold is null ? null : p with { Cold = null })) return Errors.NotFound("The project has no cold storage.");
            cold.RunSoon(); // Brings the files back.
            return TypedResults.NoContent();
        });

        app.MapPut("/v1/projects/{project}/origin", IResult (HttpContext http, string project, OriginSettings request, Catalog catalog, StorageEngine storage, Origins origins) =>
        {
            if (Access.Require(http, catalog, project, KeyScope.Admin, null, out var found) is { } error) return error;
            if (Check(request) is { } problem) return Errors.Invalid(problem);
            var saved = catalog.Update(found.Id, p => request.Connection is not null && p.Connections?.ContainsKey(request.Connection) == true
                ? p with { Origin = Complete(request) } : null);
            origins.Forget(found.Id);
            return saved && catalog.Find(project) is { } changed ? TypedResults.Ok(ManagementApi.Info(changed, storage)) : NoConnection();
        });

        app.MapDelete("/v1/projects/{project}/origin", IResult (HttpContext http, string project, Catalog catalog) =>
        {
            if (Access.Require(http, catalog, project, KeyScope.Admin, null, out var found) is { } error) return error;
            return catalog.Update(found.Id, p => p.Origin is null ? null : p with { Origin = null }) ? TypedResults.NoContent() : Errors.NotFound("The project has no origin.");
        });
    }

    private static void MapTransfers(IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/v1/projects/{project}/transfers");

        group.MapGet("", IResult (HttpContext http, string project, Catalog catalog, Transfers transfers) =>
            Access.Require(http, catalog, project, KeyScope.Admin, null, out var found) ?? TypedResults.Ok(transfers.List(found.Id)));

        group.MapGet("{id:guid}", IResult (HttpContext http, string project, Guid id, Catalog catalog, Transfers transfers) =>
            Access.Require(http, catalog, project, KeyScope.Admin, null, out var found)
            ?? (transfers.Find(found.Id, id) is { } transfer ? TypedResults.Ok(transfer) : Errors.NotFound("There is no such transfer.")));

        group.MapPost("", IResult (HttpContext http, string project, CreateTransfer request, Catalog catalog, Transfers transfers) =>
        {
            if (Access.Require(http, catalog, project, KeyScope.Admin, null, out var found) is { } error) return error;
            if (!Enum.IsDefined(request.Kind) || !Enum.IsDefined(request.Existing)) return Errors.Invalid("Unknown kind or value for existing.");
            if (request.Connection is null || found.Connections?.ContainsKey(request.Connection) != true) return NoConnection();
            if (CheckPrefixes(request.From, request.To) is { } problem) return Errors.Invalid(problem);

            if (transfers.List(found.Id).Count(t => t.Finished is null) >= MaxActive) return Errors.Create(409, "too_many_transfers", $"A project can have at most {MaxActive} unfinished transfers.");
            var transfer = transfers.Start(found, request);
            return TypedResults.Created($"/v1/projects/{project}/transfers/{transfer.Id}", transfer);
        });

        group.MapDelete("{id:guid}", async Task<IResult> (HttpContext http, string project, Guid id, Catalog catalog, Transfers transfers) =>
        {
            if (Access.Require(http, catalog, project, KeyScope.Admin, null, out var found) is { } error) return error;
            if (transfers.Find(found.Id, id) is null) return Errors.NotFound("There is no such transfer.");
            return await transfers.CancelAsync(found.Id, id) ? TypedResults.NoContent() : Errors.Create(409, "finished", "The transfer has ended already.");
        });
    }

    /// <summary>A backup with these settings. Another place has nothing yet, so then it starts anew.</summary>
    internal static BackupJob Renew(BackupJob? old, BackupSettings settings) =>
        old is not null && (old.Settings.Connection, old.Settings.From, old.Settings.To) == (settings.Connection, settings.From, settings.To)
            ? old with { Settings = settings } : new BackupJob(settings, DateTimeOffset.UtcNow);

    internal static OriginSettings Complete(OriginSettings origin) => origin with { Prefix = origin.Prefix ?? "", From = origin.From ?? "" };

    internal static ColdSettings Complete(ColdSettings cold) => cold with { Prefix = cold.Prefix ?? "", To = cold.To ?? "" };

    internal static BackupSettings Complete(BackupSettings backup) => backup with { From = backup.From ?? "", To = backup.To ?? "" };

    /// <summary>What is wrong with these settings; null if nothing. That the connection exists is checked when they are saved.</summary>
    internal static string? Check(OriginSettings origin) => CheckPrefixes(origin.Prefix, origin.From);

    internal static string? Check(ColdSettings cold) => CheckPrefixes(cold.Prefix, cold.To)
        ?? (cold.AfterDays is < 0 or > 36500 || cold.MinBytes < 0 ? "afterDays must be between 0 and 36,500, and minBytes can't be negative." : null);

    internal static string? CheckBackups(IReadOnlyDictionary<string, BackupSettings>? backups) =>
        backups is { Count: > MaxBackups } ? $"A project can have at most {MaxBackups} backups."
        : backups?.Select(b => (b.Key, Problem: b.Value is null ? "It has no settings." : Check(b.Key, b.Value))).Where(b => b.Problem is not null).Select(b => $"Backup '{b.Key}': {b.Problem}").FirstOrDefault();

    private static string? Check(string name, BackupSettings backup)
    {
        if (!Validation.IsSlug(name)) return "A backup's name has 1 to 63 lower-case letters, digits and hyphens, and no hyphen at either end.";
        if (!Enum.IsDefined(backup.Interval) || !Enum.IsDefined(backup.Day)) return "Unknown interval or day.";
        return backup.Hour is < 0 or > 23 ? "hour must be between 0 and 23." : CheckPrefixes(backup.From, backup.To);
    }

    private static string? CheckPrefixes(params string?[] prefixes)
    {
        foreach (var prefix in prefixes)
        {
            if (Validation.CheckPrefix(prefix ?? "") is { } problem) return problem;
            if ((prefix ?? "").Split('/').Any(part => part is "." or "..")) return "The path has a '.' or '..' part.";
        }

        return null;
    }

    private static void MapBackups(IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/v1/projects/{project}/backups");

        group.MapGet("", IResult (HttpContext http, string project, Catalog catalog, Transfers transfers) =>
            Access.Require(http, catalog, project, KeyScope.Admin, null, out var found) ?? TypedResults.Ok(transfers.Backups(found)));

        group.MapPut("{name}", IResult (HttpContext http, string project, string name, BackupSettings request, Catalog catalog, Transfers transfers) =>
        {
            if (Access.Require(http, catalog, project, KeyScope.Admin, null, out var found) is { } error) return error;
            if (Check(name, request) is { } problem) return Errors.Invalid(problem);

            IResult? refused = null;
            var saved = catalog.Update(found.Id, p =>
            {
                if (request.Connection is null || p.Connections?.ContainsKey(request.Connection) != true) refused = NoConnection();
                var all = new SortedDictionary<string, BackupJob>(p.Backups?.ToDictionary() ?? [], StringComparer.Ordinal);
                all[name] = Renew(all.GetValueOrDefault(name), Complete(request));
                if (all.Count > MaxBackups) refused ??= Errors.Invalid($"A project can have at most {MaxBackups} backups.");
                return refused is null ? p with { Backups = all } : null;
            });
            if (!saved || catalog.Find(project) is not { } changed) return refused ?? Errors.NotFound("There is no such project.");
            return TypedResults.Ok(transfers.Backups(changed).First(b => b.Name == name));
        });

        group.MapPost("{name}/run", IResult (HttpContext http, string project, string name, Catalog catalog, Transfers transfers) =>
        {
            if (Access.Require(http, catalog, project, KeyScope.Admin, null, out var found) is { } error) return error;
            if (found.Backups?.ContainsKey(name) != true) return NoBackup();
            return transfers.StartBackup(found.Id, name, DateTimeOffset.UtcNow) is { } transfer
                ? TypedResults.Created($"/v1/projects/{project}/transfers/{transfer.Id}", transfer)
                : Errors.Create(409, "running", "This backup is running already.");
        });

        group.MapDelete("{name}", async Task<IResult> (HttpContext http, string project, string name, Catalog catalog, Transfers transfers) =>
        {
            if (Access.Require(http, catalog, project, KeyScope.Admin, null, out var found) is { } error) return error;
            if (!catalog.Update(found.Id, p => p.Backups?.ContainsKey(name) == true ? p with { Backups = p.Backups.Where(b => b.Key != name).ToDictionary() } : null))
                return NoBackup();
            await transfers.CancelAsync(found.Id, t => t.Backup == name);
            return TypedResults.NoContent();
        });
    }

    private static IResult NoBackup() => Errors.NotFound("There is no such backup.");

    private static IResult NoConnection() => Errors.NotFound("There is no such connection.");

    private static ProjectConnection Info(string name, StoredConnection c) => new(name, c.Settings.WithoutSecret(), c.Created);

    // By hand: a missing or unknown type is not a JsonException, so it would end as an error of the server.
    private static async Task<Connection?> ReadAsync(HttpContext http)
    {
        try
        {
            return http.Request.HasJsonContentType() ? await JsonSerializer.DeserializeAsync(http.Request.Body, ZefirinJson.Default.Connection, http.RequestAborted) : null;
        }
        catch (Exception e) when (e is JsonException or NotSupportedException)
        {
            return null;
        }
    }
}
