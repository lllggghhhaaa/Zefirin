using System.Buffers;
using Microsoft.AspNetCore.Hosting.StaticWebAssets;
using Microsoft.Extensions.FileProviders;
using Microsoft.Net.Http.Headers;

namespace Zefirin.Server;

/// <summary>
/// Sends the files of the dashboard. It runs in the browser and calls the API like any other client. Files are looked
/// up when they are asked for and nothing is kept, so it costs nothing while nobody uses it. (MapStaticAssets would
/// take over 10 MB for its lists from the start.)
/// </summary>
internal static class Dashboard
{
    private const string Page = "index.html";

    private static readonly SearchValues<char> FingerprintCharacters = SearchValues.Create("abcdefghijklmnopqrstuvwxyz0123456789");

    public static void AddDashboard(this WebApplicationBuilder builder, string folder)
    {
        var files = Path.Combine(folder, "wwwroot");
        builder.Environment.WebRootFileProvider = Directory.Exists(files) ? new PhysicalFileProvider(files) : new NullFileProvider();

        // Builds that are not published have the files in several places, which this lists.
        var places = Path.Combine(folder, "Zefirin.Dashboard.staticwebassets.runtime.json");
        if (!File.Exists(places)) return;
        builder.Configuration[WebHostDefaults.StaticWebAssetsKey] = places;
        StaticWebAssetsLoader.UseStaticWebAssets(builder.Environment, builder.Configuration);
    }

    public static void MapDashboard(this WebApplication app)
    {
        var files = app.Environment.WebRootFileProvider;
        app.MapGet("/", () => Results.Redirect("/dashboard/"));
        app.MapMethods("/dashboard/{**path}", [HttpMethods.Get, HttpMethods.Head], (RequestDelegate)(http =>
        {
            if (http.Request.Path.Value is { } address && !address.StartsWith("/dashboard/", StringComparison.Ordinal))
            {
                http.Response.Redirect("/dashboard/");
                return Task.CompletedTask;
            }

            return SendAsync(http, files, http.Request.RouteValues["path"] as string ?? "");
        }));
    }

    private static Task SendAsync(HttpContext http, IFileProvider files, string path)
    {
        // Its pages are made in the browser, all from the same file.
        if (!Path.HasExtension(path)) path = Page;

        var file = files.GetFileInfo(path);
        var unchanging = HasFingerprint(path);
        if (!file.Exists && unchanging)
        {
            // Files get their fingerprint only when they are published, those of packages not even then; the page asks for it in every build.
            var end = path.LastIndexOf('.');
            path = path[..path.LastIndexOf('.', end - 1)] + path[end..];
            (file, unchanging) = (files.GetFileInfo(path), false);
        }

        if (!file.Exists || file.IsDirectory)
        {
            http.Response.StatusCode = StatusCodes.Status404NotFound;
            return Task.CompletedTask;
        }

        var headers = http.Response.Headers;
        headers.XContentTypeOptions = "nosniff";
        // No other site may show it in a frame and have people click on things there.
        headers.ContentSecurityPolicy = "frame-ancestors 'none'; object-src 'none'; base-uri 'self'";
        // With a fingerprint in its name it never changes. For others the browser asks each time whether they have.
        headers.CacheControl = unchanging ? "max-age=31536000, immutable" : "no-cache";
        headers.Vary = HeaderNames.AcceptEncoding;

        foreach (var (encoding, extension) in (ReadOnlySpan<(string, string)>)[("br", ".br"), ("gzip", ".gz")])
        {
            if (!Accepts(http.Request, encoding) || files.GetFileInfo(path + extension) is not { Exists: true } compressed) continue;
            file = compressed;
            headers.ContentEncoding = encoding;
            break;
        }

        var etag = $"\"{file.LastModified.UtcTicks:x}-{file.Length:x}\"";
        headers.ETag = etag;
        if (http.Request.Headers.IfNoneMatch.ToString().Contains(etag, StringComparison.Ordinal))
        {
            http.Response.StatusCode = StatusCodes.Status304NotModified;
            return Task.CompletedTask;
        }

        http.Response.ContentType = Path.GetExtension(path) switch
        {
            ".html" => "text/html; charset=utf-8",
            ".js" => "text/javascript; charset=utf-8",
            ".css" => "text/css; charset=utf-8",
            ".wasm" => "application/wasm",
            ".json" or ".map" => "application/json",
            ".svg" => "image/svg+xml",
            _ => "application/octet-stream",
        };
        http.Response.ContentLength = file.Length;
        return HttpMethods.IsHead(http.Request.Method) ? Task.CompletedTask : http.Response.SendFileAsync(file, http.RequestAborted);
    }

    private static bool Accepts(HttpRequest request, string encoding)
    {
        foreach (var accepted in request.GetTypedHeaders().AcceptEncoding)
        {
            if (accepted.Value.Equals(encoding, StringComparison.OrdinalIgnoreCase)) return accepted.Quality is not 0;
        }

        return false;
    }

    /// <summary>Such as "_framework/System.Text.Json.6je2kl2uav.wasm".</summary>
    private static bool HasFingerprint(string path)
    {
        var name = Path.GetFileNameWithoutExtension(path.AsSpan());
        var fingerprint = name[(name.LastIndexOf('.') + 1)..];
        return fingerprint.Length == 10 && fingerprint.Length < name.Length && !fingerprint.ContainsAnyExcept(FingerprintCharacters);
    }
}
