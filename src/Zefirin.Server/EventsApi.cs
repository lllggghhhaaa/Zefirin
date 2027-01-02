using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Zefirin.Contracts;
using Zefirin.Server.Adapters;
using Zefirin.Server.Videos;
using Zefirin.Storage;

namespace Zefirin.Server;

/// <summary>Webhooks, the CDN and the usage of a project, and metrics of the server.</summary>
internal static class EventsApi
{
    private const int MaxWebhooks = 20;

    public static void MapEventsApi(this IEndpointRouteBuilder app)
    {
        var hooks = app.MapGroup("/v1/projects/{project}/webhooks");

        hooks.MapGet("", IResult (HttpContext http, string project, Catalog catalog, Outbox outbox) =>
        {
            if (Access.Require(http, catalog, project, KeyScope.Admin, null, out var found) is { } error) return error;
            IReadOnlyList<WebhookInfo> list = [.. (found.Webhooks ?? new Dictionary<string, StoredWebhook>()).OrderBy(h => h.Key, StringComparer.Ordinal).Select(h => Info(found, h.Key, h.Value, outbox))];
            return TypedResults.Ok(list);
        });

        // Only the server's admin, as for connections: the server sends requests to that address.
        hooks.MapPut("{name}", IResult (HttpContext http, string project, string name, WebhookSettings request, Catalog catalog, Outbox outbox) =>
        {
            if (Access.RequireAdmin(http, catalog) is { } error) return error;
            if (catalog.Find(project) is not { } found) return Errors.NotFound("There is no such project.");
            if (!Validation.IsSlug(name)) return Errors.Invalid("A webhook's name has 1 to 63 lower-case letters, digits and hyphens, and no hyphen at either end.");
            if (!Uri.TryCreate(request.Url, UriKind.Absolute, out var url) || url.Scheme is not ("https" or "http") || url.UserInfo.Length > 0) return Errors.Invalid("The url must start with https:// or http://.");
            if (request.Events is { } events && (events.Count == 0 || events.Any(e => e is not (EventType.FileStored or EventType.FileDeleted or EventType.TransferEnded))))
                return Errors.Invalid("events may have FileStored, FileDeleted and TransferEnded. Leave it out for all.");
            if (Validation.CheckPrefix(request.Prefix ?? "") is { } problem) return Errors.Invalid(problem);

            string? secret = null;
            var full = false;
            var saved = catalog.Update(found.Id, p =>
            {
                var all = new SortedDictionary<string, StoredWebhook>(p.Webhooks?.ToDictionary() ?? [], StringComparer.Ordinal);
                all[name] = all.GetValueOrDefault(name) is { } old ? old with { Settings = request }
                    : new StoredWebhook(request, secret = $"cbw_{RandomNumberGenerator.GetHexString(64, lowercase: true)}", DateTimeOffset.UtcNow);
                full = all.Count > MaxWebhooks;
                return full ? null : p with { Webhooks = all };
            });
            if (full) return Errors.Invalid($"A project can have at most {MaxWebhooks} webhooks.");
            if (!saved || catalog.Find(project)?.Webhooks?.GetValueOrDefault(name) is not { } hook) return Errors.NotFound("There is no such project.");
            outbox.Hurry(found.Id, name);
            return TypedResults.Ok(Info(found, name, hook, outbox) with { Secret = secret });
        });

        hooks.MapPost("{name}/test", async Task<IResult> (HttpContext http, string project, string name, Catalog catalog, Outbox outbox) =>
        {
            if (Access.Require(http, catalog, project, KeyScope.Admin, null, out var found) is { } error) return error;
            if (found.Webhooks?.GetValueOrDefault(name) is not { } hook) return Errors.NotFound("There is no such webhook.");
            return await outbox.TestAsync(found, hook, http.RequestAborted) is { } problem ? Errors.Create(422, "webhook_failed", problem) : TypedResults.NoContent();
        });

        hooks.MapDelete("{name}", IResult (HttpContext http, string project, string name, Catalog catalog, Outbox outbox) =>
        {
            if (Access.RequireAdmin(http, catalog) is { } error) return error;
            if (catalog.Find(project) is not { } found) return Errors.NotFound("There is no such project.");
            if (!catalog.Update(found.Id, p => p.Webhooks?.ContainsKey(name) == true ? p with { Webhooks = p.Webhooks.Where(h => h.Key != name).ToDictionary() } : null))
                return Errors.NotFound("There is no such webhook.");
            outbox.Forget(found.Id, name);
            return TypedResults.NoContent();
        });

        MapCdn(app);

        app.MapGet("/v1/projects/{project}/usage", IResult (HttpContext http, string project, Catalog catalog, Usage usage) =>
            Access.Require(http, catalog, project, KeyScope.Read, "", out var found) ?? TypedResults.Ok(usage.Of(found.Id)));

        app.MapGet("/v1/projects/{project}/usage/days", IResult (HttpContext http, string project, int? days, Catalog catalog, Usage usage) =>
            Access.Require(http, catalog, project, KeyScope.Read, "", out var found) ?? (CheckDays(days) ?? TypedResults.Ok(usage.Days(found.Id, days ?? 30))));

        app.MapGet("/v1/usage/hours", IResult (HttpContext http, int? hours, Catalog catalog, Usage usage) =>
        {
            if (Access.RequireAdmin(http, catalog) is { } error) return error;
            return hours is < 1 or > 24 * 7 ? Errors.Invalid("hours must be between 1 and 168.") : TypedResults.Ok(usage.Hours(hours ?? 24));
        });

        app.MapGet("/v1/usage", IResult (HttpContext http, int? days, Catalog catalog, Usage usage) =>
        {
            if ((Access.RequireAdmin(http, catalog) ?? CheckDays(days)) is { } error) return error;
            var all = usage.AllDays(days ?? 30);
            return TypedResults.Ok(new ServerUsage(
                usage.ServerDays(days ?? 30),
                [.. catalog.Projects.Where(p => all.ContainsKey(p.Id))
                    .Select(p => new ProjectUsage(p.Slug, p.Name, all[p.Id].Sum(d => d.Requests), all[p.Id].Sum(d => d.BytesReceived), all[p.Id].Sum(d => d.BytesSent)))
                    .OrderByDescending(p => p.BytesSent).ThenByDescending(p => p.Requests).ThenBy(p => p.Project, StringComparer.Ordinal)]));
        });

        app.MapGet("/metrics", IResult (HttpContext http, Catalog catalog, ServerOptions options, StorageEngine storage, Traffic traffic, Usage usage, Events events, Outbox outbox,
            ImageService images, ImageWorkers workers, ColdStorage cold, VideoJobs videos, MediaRunner media) =>
        {
            var own = options.MetricsKey is { Length: > 0 } key && CryptographicOperations.FixedTimeEquals(
                SHA256.HashData(Encoding.UTF8.GetBytes($"Bearer {key}")), SHA256.HashData(Encoding.UTF8.GetBytes(http.Request.Headers.Authorization.ToString())));
            if (!own && Access.RequireAdmin(http, catalog) is { } error) return error;
            return TypedResults.Text(Metrics.Write(catalog, storage, traffic, usage, events, outbox, images, workers, cold, videos, media), "text/plain; version=0.0.4", Encoding.UTF8);
        });
    }

    private static IResult? CheckDays(int? days) => days is < 1 or > Usage.MaxDays ? Errors.Invalid($"days must be between 1 and {Usage.MaxDays}.") : null;

    private static void MapCdn(IEndpointRouteBuilder app)
    {
        var cdn = app.MapGroup("/v1/projects/{project}/cdn");

        cdn.MapGet("", IResult (HttpContext http, string project, Catalog catalog, Outbox outbox) =>
            Access.Require(http, catalog, project, KeyScope.Admin, null, out var found)
            ?? (found.Cdn is { } settings ? TypedResults.Ok(Info(found, settings, outbox)) : Errors.NotFound("The project has no CDN.")));

        cdn.MapPut("", IResult (HttpContext http, string project, CdnSettings request, Catalog catalog, Outbox outbox) =>
        {
            if (Access.RequireAdmin(http, catalog) is { } error) return error;
            if (catalog.Find(project) is not { } found) return Errors.NotFound("There is no such project.");
            if (!Enum.IsDefined(request.Type)) return Errors.Invalid("Unknown type.");
            if (AdapterFactory.CheckEndpoint(request.BaseUrl, "https://cdn.example.com") is not null) return Errors.Invalid("baseUrl must be an address without a path, such as https://cdn.example.com.");
            if (request.Endpoint is not null && AdapterFactory.CheckEndpoint(request.Endpoint, "https://api.example.com") is { } problem) return Errors.Invalid(problem);
            if (request.Token is not null && !AdapterFactory.IsKey(request.Token)) return Errors.Invalid("The token is not valid.");
            if (request.Type == CdnType.Cloudflare && !(request.Zone is { Length: > 0 and <= 64 } zone && zone.All(char.IsAsciiLetterOrDigit))) return Errors.Invalid("Cloudflare needs the zone's ID.");
            // The token goes only where it was meant to go.
            var token = request.Token ?? (found.Cdn is { } old && old.Type == request.Type && old.Endpoint == request.Endpoint ? old.Token : null);
            if (token is null && request.Type != CdnType.Purge) return Errors.Invalid("The token is missing.");
            var settings = request with { BaseUrl = request.BaseUrl.TrimEnd('/'), Token = token };
            if (!catalog.Update(found.Id, p => p with { Cdn = settings })) return Errors.NotFound("There is no such project.");
            outbox.Hurry(found.Id, Outbox.Cdn);
            return TypedResults.Ok(Info(found, settings, outbox));
        });

        cdn.MapPost("purge", IResult (HttpContext http, string project, Catalog catalog, StorageEngine storage, Outbox outbox, ServerOptions options) =>
        {
            if (Access.Require(http, catalog, project, KeyScope.Admin, null, out var found) is { } error) return error;
            if (found.Cdn is null) return Errors.NotFound("The project has no CDN.");
            Purge(found, [""], storage, outbox, options);
            return TypedResults.Accepted((string?)null);
        });

        cdn.MapPost("test", async Task<IResult> (HttpContext http, string project, Catalog catalog, CdnTester tester) =>
            Access.Require(http, catalog, project, KeyScope.Admin, null, out var found)
            ?? (found.Cdn is { } settings ? TypedResults.Ok(await tester.RunAsync(found, settings, http.RequestAborted)) : Errors.NotFound("The project has no CDN.")));

        cdn.MapDelete("", IResult (HttpContext http, string project, Catalog catalog, Outbox outbox) =>
        {
            if (Access.RequireAdmin(http, catalog) is { } error) return error;
            if (catalog.Find(project) is not { } found || !catalog.Update(found.Id, p => p.Cdn is null ? null : p with { Cdn = null })) return Errors.NotFound("The project has no CDN.");
            outbox.Forget(found.Id, Outbox.Cdn);
            return TypedResults.NoContent();
        });
    }

    /// <summary>All public addresses of a file: its own, and for images one per preset.</summary>
    public static IEnumerable<string> AddressesOf(Project project, FileEntry file, ServerOptions options) =>
    [
        PublicFiles.PathOf(project, file),
        .. file.ContentType.StartsWith("image/", StringComparison.OrdinalIgnoreCase) ? (project.Presets ?? new Dictionary<string, ImagePreset>()).Select(p => ImagesApi.PathOf(project, file, p.Key, p.Value)) : [],
        .. VideosApi.AddressesOf(project, file, options),
    ];

    /// <summary>Removes the files under these paths from the CDN, for example because they are not public any more.</summary>
    public static void Purge(Project project, IReadOnlyList<string> prefixes, StorageEngine storage, Outbox outbox, ServerOptions options)
    {
        if (project.Cdn is null || prefixes.Count == 0) return;
        if (CdnPurger.Everything(project, project.Cdn) is { } everything)
        {
            // The version comes before the path, so only the whole project has a common start.
            foreach (var start in everything) outbox.Add(new Delivery(project.Id, Outbox.Cdn, Purge: start), always: true);
            return;
        }

        foreach (var prefix in prefixes)
        {
            string? cursor = null;
            do
            {
                var page = storage.List(project.Id, prefix, cursor);
                foreach (var address in page.Files.SelectMany(f => AddressesOf(project, f, options))) outbox.Add(new Delivery(project.Id, Outbox.Cdn, Purge: address), always: true);
                cursor = page.Next;
            }
            while (cursor is not null);
        }
    }

    private static WebhookInfo Info(Project project, string name, StoredWebhook hook, Outbox outbox) => new(name, hook.Settings, hook.Created, outbox.Status(project.Id, name));

    private static CdnInfo Info(Project project, CdnSettings cdn, Outbox outbox) => new(cdn with { Token = null }, outbox.Status(project.Id, Outbox.Cdn));
}
