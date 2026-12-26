using Zefirin.Contracts;

namespace Zefirin.Server;

/// <summary>Checks the "Authorization: Bearer" key of a request.</summary>
internal static class Access
{
    private static readonly IdentityInfo ServerAdmin = new(true, null, null, null);

    public static IdentityInfo? Identify(HttpContext context, Catalog catalog)
    {
        const string scheme = "Bearer ";
        var header = context.Request.Headers.Authorization.ToString();
        if (!header.StartsWith(scheme, StringComparison.OrdinalIgnoreCase)) return null;

        var hash = Catalog.HashSecret(header.AsSpan(scheme.Length).Trim());
        if (catalog.IsAdmin(hash)) return ServerAdmin;
        return catalog.FindKey(hash) is var (project, key) ? new IdentityInfo(false, project.Slug, key.Scope, key.Prefix) : null;
    }

    /// <summary>Null if the request carries the server's admin key, otherwise the error to return.</summary>
    public static IResult? RequireAdmin(HttpContext context, Catalog catalog) => Identify(context, catalog) switch
    {
        null => Errors.Unauthorized(context),
        { Admin: true } => null,
        _ => Errors.Forbidden("This needs the server's admin key."),
    };

    /// <summary>Finds the project if the key may use it this way.</summary>
    /// <param name="path">The file or prefix in question; null for something about the whole project.</param>
    public static IResult? Require(HttpContext context, Catalog catalog, string slug, KeyScope scope, string? path, out Project project)
    {
        project = null!;
        if (Identify(context, catalog) is not { } identity) return Errors.Unauthorized(context);
        if (Refusal(identity, slug, scope, path) is { } refusal) return Errors.Forbidden(refusal);
        if (catalog.Find(slug) is not { } found) return Errors.NotFound("There is no such project.");
        project = found;
        FileTraffic.SetProject(context, found);
        return identity.Admin ? null : Limit(context, found);
    }

    /// <summary>Null if the key may do this, otherwise the reason.</summary>
    public static string? Refusal(IdentityInfo identity, string slug, KeyScope scope, string? path)
    {
        if (identity.Admin) return null;
        // The same answer whether or not another project exists.
        if (identity.Project != slug) return "This key belongs to another project.";
        if (identity.Scope < scope) return $"This needs a key with the scope '{scope}'.";
        return identity.Prefix is { } prefix && path?.StartsWith(prefix, StringComparison.Ordinal) != true ? $"This key is limited to paths starting with '{prefix}'." : null;
    }

    /// <summary>Whether the request has a key that manages the project. Signed addresses never do.</summary>
    public static bool IsAdmin(HttpContext context) =>
        Identify(context, context.RequestServices.GetRequiredService<Catalog>()) is { Admin: true } or { Scope: KeyScope.Admin };

    /// <summary>
    /// Counts a request that is allowed so far; not null if the project has had too many. Refused requests don't
    /// count, or anyone could use up a project's share without a key.
    /// </summary>
    public static IResult? Limit(HttpContext context, Project project)
    {
        FileTraffic.SetProject(context, project);
        if (HttpMethods.IsGet(context.Request.Method) && context.GetEndpoint()?.Metadata.GetMetadata<FileTraffic>() is not null
            && context.RequestServices.GetRequiredService<Usage>().Exceeded(project) is { } wait)
        {
            context.Response.Headers.RetryAfter = wait.ToString(System.Globalization.CultureInfo.InvariantCulture);
            context.Response.Headers.CacheControl = "no-store";
            return Errors.Create(429, "traffic_exceeded", "The project has reached its limit of downloads for this month.");
        }

        if (context.RequestServices.GetRequiredService<RateLimits>().Take(project) is not { } seconds) return null;
        context.Response.Headers.RetryAfter = seconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
        context.Response.Headers.CacheControl = "no-store";
        return Errors.Create(429, "too_many_requests", $"The project has reached its limit of requests per minute. Try again in {seconds} s.");
    }
}

internal static class Errors
{
    public static IResult Unauthorized(HttpContext context)
    {
        context.Response.Headers.WWWAuthenticate = "Bearer";
        return Create(401, "unauthorized", "A valid API key is needed: Authorization: Bearer <key>.");
    }

    public static IResult Forbidden(string message) => Create(403, "forbidden", message);

    public static IResult NotFound(string message) => Create(404, "not_found", message);

    public static IResult Invalid(string message) => Create(400, "invalid", message);

    public static IResult Create(int status, string error, string message) =>
        TypedResults.Json(new ApiError(error, message), ZefirinJson.Default.ApiError, statusCode: status);
}
