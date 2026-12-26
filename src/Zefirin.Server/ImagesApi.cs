using System.Collections.Immutable;
using Zefirin.Contracts;
using Zefirin.Imaging;
using Zefirin.Storage;
using Microsoft.Net.Http.Headers;

namespace Zefirin.Server;

/// <summary>
/// Images resized and converted by the project's presets: public ones at /i/{project}/{version}/{preset}/{path}, others
/// wherever a file can be read, with ?preset=. The best format the browser accepts is sent; ?format= asks for one.
/// </summary>
internal static class ImagesApi
{
    private const int MaxPresets = 50;
    private const int MaxFocus = 10_000;
    private const int MaxSide = 8192;

    private static readonly ImageFormat[] AllFormats = [ImageFormat.Jxl, ImageFormat.Avif, ImageFormat.WebP];

    public static void MapImagesApi(this IEndpointRouteBuilder app)
    {
        app.MapMethods("/i/{project}/{version}/{preset}/{**path}", ["GET", "HEAD"], async Task<IResult> (
            HttpContext http, string project, string version, string preset, string path, Catalog catalog, StorageEngine storage) =>
        {
            FilesApi.AllowAnyOrigin(http.Response);
            var (counted, refused) = await http.RequestServices.GetRequiredService<Origins>().EnsurePublicAsync(http, catalog.Find(project), path);
            if (refused is not null) return refused;
            if (catalog.Find(project) is not { } found || !found.IsPublic(path) || storage.Find(found.Id, path) is not { } entry
                || found.Presets?.GetValueOrDefault(preset) is not { } settings || !settings.IsFor(path))
            {
                http.Response.Headers.CacheControl = "no-store";
                return FilesApi.FileNotFound();
            }

            if (!counted && Access.Limit(http, found) is { } limited) return limited;

            if (version == ImageService.Version(found, entry, settings))
                return await ServeAsync(http, found, entry, settings, "public, max-age=31536000, immutable");

            http.Response.Headers.CacheControl = "public, max-age=60";
            var format = http.Request.Query["format"] is [{ } value, ..] ? $"?format={Uri.EscapeDataString(value)}" : "";
            return TypedResults.Redirect(PathOf(found, entry, preset, settings) + format);
        }).WithMetadata(FileTraffic.Instance);

        app.MapGet("/v1/projects/{project}/images/{**path}", async Task<IResult> (
            HttpContext http, string project, string path, Catalog catalog, StorageEngine storage, ImageService images, ServerOptions options) =>
        {
            if (Access.Require(http, catalog, project, KeyScope.Read, path, out var found) is { } error) return error;
            await http.RequestServices.GetRequiredService<Origins>().EnsureAsync(found, path, http.RequestAborted);
            if (storage.Find(found.Id, path) is not { } entry) return FilesApi.FileNotFound();
            return await TryAsync(http, async () =>
            {
                var (result, hash) = await images.GetAsync(found, entry, null, ImageJob.Info, http.RequestAborted);
                if (result.Error is not null) return Unprocessable(result.Error);
                var urls = found.IsPublic(path)
                    ? found.Presets?.Where(p => p.Value.IsFor(path)).ToDictionary(p => p.Key, p => (found.Cdn?.BaseUrl ?? options.AddressFor(http)) + PathOf(found, entry, p.Key, p.Value))
                    : null;
                return TypedResults.Ok(new ImageInfo(path, result.SourceWidth, result.SourceHeight, Convert.ToBase64String(hash), urls, found.FocusOf(entry)));
            });
        });

        app.MapPut("/v1/projects/{project}/images/{**path}", IResult (HttpContext http, string project, string path, FocusPoint request, Catalog catalog, StorageEngine storage) =>
        {
            if (Access.Require(http, catalog, project, KeyScope.Write, path, out var found) is { } error) return error;
            if (request is not { X: >= 0 and <= 1, Y: >= 0 and <= 1 }) return Errors.Invalid("x and y must be between 0 and 1.");
            if (storage.Find(found.Id, path) is not { } entry) return FilesApi.FileNotFound();
            // A thousandth of the image is exact enough, and gives fewer different ones.
            var focus = new StoredFocus(new FocusPoint(Math.Round(request.X, 3), Math.Round(request.Y, 3)), entry.Hash.ToString());
            var full = false;
            var saved = catalog.Update(found.Id, p =>
            {
                var all = p.Focus ?? ImmutableDictionary.Create<string, StoredFocus>(StringComparer.Ordinal);
                if (all.Count >= MaxFocus && !all.ContainsKey(path))
                    foreach (var (old, stored) in all)
                        if (storage.Find(p.Id, old)?.Hash.ToString() != stored.Sha256) all = all.Remove(old);
                all = all.SetItem(path, focus);
                full = all.Count > MaxFocus;
                return full ? null : p with { Focus = all };
            });
            if (full) return Errors.Invalid($"A project can have a focus point for at most {MaxFocus:N0} images.");
            return saved ? TypedResults.NoContent() : Errors.NotFound("There is no such project.");
        });

        app.MapDelete("/v1/projects/{project}/images/{**path}", IResult (HttpContext http, string project, string path, Catalog catalog) =>
        {
            if (Access.Require(http, catalog, project, KeyScope.Write, path, out var found) is { } error) return error;
            return catalog.Update(found.Id, p => p.Focus?.ContainsKey(path) == true ? p with { Focus = p.Focus.Remove(path) } : null)
                ? TypedResults.NoContent() : Errors.NotFound("The image has no focus point.");
        });

        app.MapPut("/v1/projects/{project}/presets/{name}", IResult (
            HttpContext http, string project, string name, ImagePreset request, Catalog catalog, StorageEngine storage) =>
        {
            if (Access.Require(http, catalog, project, KeyScope.Admin, null, out var found) is { } error) return error;
            if (request.Prefix?.Length == 0) request = request with { Prefix = null };
            if (Check(name, request) is { } problem) return Errors.Invalid(problem);

            var full = false;
            var changed = catalog.Update(found.Id, p =>
            {
                var presets = new SortedDictionary<string, ImagePreset>(p.Presets?.ToDictionary() ?? [], StringComparer.Ordinal) { [name] = request };
                full = presets.Count > MaxPresets;
                return full ? null : p with { Presets = presets };
            });
            if (full) return Errors.Invalid($"A project can have at most {MaxPresets} presets.");
            return changed && catalog.Find(project) is { } current ? TypedResults.Ok(ManagementApi.Info(current, storage)) : Errors.NotFound("There is no such project.");
        });

        app.MapDelete("/v1/projects/{project}/presets/{name}", IResult (HttpContext http, string project, string name, Catalog catalog) =>
        {
            if (Access.Require(http, catalog, project, KeyScope.Admin, null, out var found) is { } error) return error;
            return catalog.Update(found.Id, p => p.Presets?.ContainsKey(name) == true
                    ? p with { Presets = p.Presets.Where(x => x.Key != name).ToDictionary() } : null)
                ? TypedResults.NoContent()
                : Errors.NotFound("There is no such preset.");
        });
    }

    internal static string? CheckPresets(IReadOnlyDictionary<string, ImagePreset>? presets) =>
        presets is { Count: > MaxPresets } ? $"A project can have at most {MaxPresets} presets."
        : presets?.Select(p => (p.Key, Problem: p.Value is null ? "It has no settings." : Check(p.Key, p.Value))).Where(p => p.Problem is not null).Select(p => $"Preset '{p.Key}': {p.Problem}").FirstOrDefault();

    private static string? Check(string name, ImagePreset preset) =>
        !Validation.IsSlug(name) ? "A preset's name has 1 to 63 lower-case letters, digits and hyphens, and no hyphen at either end." : Check(preset);

    // Every project has it, for the dashboard. No other preset can have this name, because of the underscore.
    private const string PreviewPreset = "_preview";
    private static readonly ImagePreset Preview = new(1600, 1200);

    /// <summary>For addresses whose right to read the file has been checked.</summary>
    public static async Task<IResult> ServeAsync(HttpContext http, Project project, string path, string preset, StorageEngine storage, string cacheControl)
    {
        if (storage.Find(project.Id, path) is not { } entry) return FilesApi.FileNotFound();
        if ((preset == PreviewPreset ? Preview : project.Presets?.GetValueOrDefault(preset)) is not { } settings) return Errors.NotFound("There is no such preset.");
        return settings.IsFor(path)
            ? await ServeAsync(http, project, entry, settings, cacheControl)
            : Errors.NotFound($"This preset is only for paths starting with '{settings.Prefix}'.");
    }

    private static async Task<IResult> ServeAsync(HttpContext http, Project project, FileEntry entry, ImagePreset preset, string cacheControl)
    {
        var formats = preset.Formats ?? AllFormats;
        string format;
        if (http.Request.Query["format"] is [{ } wanted, ..])
        {
            format = wanted.ToLowerInvariant();
            if (format != ImageJob.Basic && !formats.Any(f => Name(f) == format)) return Errors.Invalid($"format must be one of the preset's or '{ImageJob.Basic}'.");
        }
        else
        {
            var accepted = http.Request.GetTypedHeaders().Accept;
            // Only what is named: "*/*" is sent by programs that know none of these too.
            format = formats.Select(Name).FirstOrDefault(name =>
                accepted.Any(a => a.Quality != 0 && a.MediaType.Equals($"image/{name}", StringComparison.OrdinalIgnoreCase))) ?? ImageJob.Basic;
            http.Response.Headers.Vary = "Accept";
        }

        return await TryAsync(http, async () =>
        {
            var images = http.RequestServices.GetRequiredService<ImageService>();
            FileTraffic.SetOperation(http, FileOperation.Image);
            var tag = new EntityTagHeaderValue($"\"{ImageService.Version(project, entry, preset)}-{format}-{entry.Hash.ToString()[..16]}\"");
            http.Response.Headers.XContentTypeOptions = "nosniff";
            http.Response.Headers.ContentSecurityPolicy = "default-src 'none'; sandbox";
            if (HasAlready(http.Request, tag))
            {
                // Whoever knows the tag got the image before, so it need not even be made again.
                http.Response.Headers.ETag = tag.ToString();
                http.Response.Headers.CacheControl = cacheControl;
                return TypedResults.StatusCode(StatusCodes.Status304NotModified);
            }

            var (result, data) = await images.GetAsync(project, entry, preset, format, http.RequestAborted);
            if (result.Error is not null) return Unprocessable(result.Error);

            http.Response.Headers.CacheControl = cacheControl;
            return TypedResults.Bytes(data, result.ContentType, lastModified: entry.Modified, entityTag: tag);
        });
    }

    internal static bool HasAlready(HttpRequest request, EntityTagHeaderValue tag)
    {
        // Other conditions come before this one, and are left to the result.
        if (request.Headers.IfNoneMatch.Count == 0 || request.Headers.IfMatch.Count > 0 || request.Headers.IfUnmodifiedSince.Count > 0) return false;
        return request.GetTypedHeaders().IfNoneMatch.Any(known => known.Compare(tag, useStrongComparison: false));
    }

    internal static async Task<IResult> TryAsync(HttpContext http, Func<Task<IResult>> action)
    {
        try
        {
            var result = await action();
            if (http.Response.Headers.CacheControl.Count == 0) http.Response.Headers.CacheControl = "no-store";
            return result;
        }
        catch (ImageWorkerException e)
        {
            http.Response.Headers.CacheControl = "no-store";
            if (!e.Busy) return Unprocessable(e.Message);
            http.Response.Headers.RetryAfter = "2";
            return Errors.Create(503, "busy", e.Message);
        }
    }

    internal static IResult Unprocessable(string message) => Errors.Create(422, "not_processable", message);

    internal static string PathOf(Project project, FileEntry entry, string name, ImagePreset preset) =>
        $"/i/{project.Slug}/{ImageService.Version(project, entry, preset)}/{name}/{Validation.EscapePath(entry.Path)}";

    public static IEnumerable<string> FormatsOf(ImagePreset preset) => (preset.Formats ?? AllFormats).Select(Name);

    private static string Name(ImageFormat format) => format.ToString().ToLowerInvariant();

    private static string? Check(ImagePreset preset)
    {
        if (preset.Width is < 1 or > MaxSide || preset.Height is < 1 or > MaxSide) return $"Width and height must be between 1 and {MaxSide}.";
        if (preset.Quality is < 1 or > 100) return "The quality must be between 1 and 100.";
        if (!Enum.IsDefined(preset.Fit) || !Enum.IsDefined(preset.Position)) return "Unknown fit or position.";
        if (preset.Fit == ImageFit.Cover && (preset.Width is null || preset.Height is null)) return "The fit 'Cover' needs both width and height.";
        if (preset.Prefix is { } prefix && Validation.CheckPrefix(prefix) is { } wrong) return wrong;
        return preset.Formats is { } formats && (formats.Distinct().Count() != formats.Count || !formats.All(Enum.IsDefined))
            ? "The formats have a duplicate or unknown one." : null;
    }
}
