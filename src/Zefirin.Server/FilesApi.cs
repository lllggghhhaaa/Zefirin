using System.Buffers;
using System.Globalization;
using System.Runtime.InteropServices;
using Zefirin.Contracts;
using Zefirin.Imaging;
using Zefirin.Server.Videos;
using Zefirin.Storage;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Net.Http.Headers;

namespace Zefirin.Server;

/// <summary>Uploading, downloading, listing and deleting files, with an API key or a signed URL.</summary>
internal static class FilesApi
{
    private const string ZstdTag = "-zstd", PngTag = "-png";

    // Types a browser can show without running anything in them. Everything else is downloaded.
    private static readonly HashSet<string> InlineTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "image/png", "image/jpeg", "image/gif", "image/webp", "image/avif", "image/jxl", "image/bmp", "image/x-icon",
        "text/plain",
    };

    public static void MapFilesApi(this IEndpointRouteBuilder app)
    {
        var files = app.MapGroup("/v1/projects/{project}/files");

        files.MapGet("", IResult (
            HttpContext http, string project, Catalog catalog, StorageEngine storage, ServerOptions options, string? prefix, string? cursor, string? delimiter, string? contains, int limit = 1000) =>
        {
            prefix ??= "";
            if (Access.Require(http, catalog, project, KeyScope.Read, prefix, out var found) is { } error) return error;
            if (limit is < 1 or > 1000) return Errors.Invalid("limit must be between 1 and 1,000.");
            if (delimiter is not (null or "" or "/")) return Errors.Invalid("The only delimiter is '/'.");

            if (contains is { Length: > 0 } && delimiter == "/") return Errors.Invalid("contains looks through all folders, so it can't be used with a delimiter.");
            if (contains is { Length: > 1024 }) return Errors.Invalid("contains can have at most 1,024 characters.");

            var page = contains is { Length: > 0 } ? storage.Search(found.Id, prefix, contains, cursor, limit) : storage.List(found.Id, prefix, cursor, limit, delimiter == "/");
            return TypedResults.Ok(new FileList([.. page.Files.Select(f => Info(http, options, found, f))], page.Folders, page.Next));
        });

        files.MapMethods("{**path}", ["GET", "HEAD"], async Task<IResult> (
            HttpContext http, string project, string path, Catalog catalog, StorageEngine storage) =>
            // What was deleted or replaced is not for everyone who may read.
            Access.Require(http, catalog, project, http.Request.Query.ContainsKey("version") ? KeyScope.Write : KeyScope.Read, path, out var found)
            ?? await DownloadAsync(http, found, path, storage)).WithMetadata(FileTraffic.Instance);

        files.MapPut("{**path}", async Task<IResult> (
            HttpContext http, string project, string path, Catalog catalog, StorageEngine storage, ServerOptions options) =>
            Access.Require(http, catalog, project, KeyScope.Write, path, out var found)
            ?? await UploadAsync(http, found, path, storage, options, options.MaxFileBytes)).WithMetadata(FileTraffic.Instance);

        files.MapDelete("{**path}", async Task<IResult> (
            HttpContext http, string project, string path, Catalog catalog, StorageEngine storage) =>
        {
            if (Access.Require(http, catalog, project, KeyScope.Write, path, out var found) is { } error) return error;
            if (!TryReadPrecondition(http.Request, out var precondition)) return InvalidPrecondition();
            if (Rules.CheckDelete(found, Access.IsAdmin(http), path) is { } kept) return kept.ToResult();
            return await storage.DeleteAsync(found.Id, path, precondition) ? TypedResults.NoContent() : FileNotFound();
        }).WithMetadata(FileTraffic.Instance);

        MapSigned(app);
    }

    private static void MapSigned(IEndpointRouteBuilder app)
    {
        app.MapMethods("/s/{project}/{**path}", ["GET", "HEAD", "PUT"], async Task<IResult> (
            HttpContext http, string project, string path, Catalog catalog, StorageEngine storage, ServerOptions options) =>
        {
            AllowAnyOrigin(http.Response);
            if (UrlSigner.Verify(catalog.Find(project), http.Request.Method, path, http.Request.Query) is not { } access)
                return Errors.Forbidden("This URL is not valid or has expired.");
            if (Access.Limit(http, access.Project) is { } limited) return limited;
            if (access.Method == "GET") return await DownloadAsync(http, access.Project, path, storage);

            if (access.ContentType is { } type && !string.Equals(type, http.Request.ContentType, StringComparison.OrdinalIgnoreCase))
                return Errors.Forbidden($"This URL is for uploads with the Content-Type '{type}'.");
            return await UploadAsync(http, access.Project, path, storage, options, Math.Min(options.MaxFileBytes, access.MaxLength ?? long.MaxValue), access.IfNew);
        }).WithMetadata(FileTraffic.Instance);

        app.MapMethods("/s/{project}/{**path}", ["OPTIONS"], (HttpContext http) =>
        {
            AllowAnyOrigin(http.Response);
            http.Response.Headers.AccessControlAllowMethods = "GET, HEAD, PUT";
            http.Response.Headers.AccessControlAllowHeaders = "Content-Type, Range, If-Match, If-None-Match, X-Content-Sha256";
            http.Response.Headers.AccessControlMaxAge = "7200";
            return TypedResults.NoContent();
        });
    }

    // The signature is the permission and cookies are never used, so the calling site doesn't matter.
    public static void AllowAnyOrigin(HttpResponse response)
    {
        response.Headers.AccessControlAllowOrigin = "*";
        response.Headers.AccessControlExposeHeaders = "ETag, Content-Range, Content-Disposition, Retry-After";
    }

    public static async Task<IResult> DownloadAsync(
        HttpContext http, Project project, string path, StorageEngine storage, string cacheControl = "private, no-cache", ulong? version = null, bool onlyOriginal = false)
    {
        if (http.Request.Query["version"] is [{ } wanted, ..])
        {
            if (!ulong.TryParse(wanted, NumberStyles.None, CultureInfo.InvariantCulture, out var number)) return Errors.Invalid("The version must be a number.");
            if (http.Request.Query.ContainsKey("preset")) return Errors.Invalid("Presets are for the current file only.");
            if (http.Request.Query.ContainsKey("as")) return Errors.Invalid("Only the current file has other versions of its video or sound.");
            version = number;
        }

        if (version is null) await http.RequestServices.GetRequiredService<Origins>().EnsureAsync(project, path, http.RequestAborted);
        if (!onlyOriginal && http.Request.Query["as"] is [{ } other, ..]) return await VideosApi.ServeAsync(http, project, path, other, storage, cacheControl);
        if (http.Request.Query["preset"] is [{ } preset, ..]) return await ImagesApi.ServeAsync(http, project, path, preset, storage, cacheControl);

        // Who watches an original that was replaced meanwhile goes on with it. The parts of two files must not be mixed.
        if (version is null && http.Request.Headers.IfRange is [{ } part, ..] && storage.Find(project.Id, path) is { IsConverted: true } now
            && storage.OriginalOf(project.Id, now) is { } original && part == $"\"{original.Hash}\"") version = original.Version;

        // Ranges count bytes of the original, so they need it uncompressed.
        var acceptZstd = AcceptsZstd(http.Request) && !http.Request.Headers.ContainsKey(HeaderNames.Range);
        if (await storage.OpenAsync(project.Id, path, acceptZstd, http.RequestAborted, version, rent: true) is not { } content) return FileNotFound();

        var entry = content.Entry;
        var type = entry.ContentType;
        (ImageJobResult Result, byte[] Data)? png = null;
        if (LosslessImages.IsOne(entry))
        {
            type = "image/jxl";
            if (!WantsJxl(http))
            {
                type = "image/png";
                content.Release();
                if (content.Stream is { } unused) await unused.DisposeAsync();
                // Whoever knows the tag got it before, so it need not even be made again.
                var known = ImagesApi.HasAlready(http.Request, new EntityTagHeaderValue($"\"{entry.Hash}{PngTag}\""));
                if (!known)
                {
                    var failed = await ImagesApi.TryAsync(http, async () =>
                    {
                        png = await http.RequestServices.GetRequiredService<ImageService>().GetAsync(project, entry, null, ImageJob.PngUnpack, http.RequestAborted);
                        return ImagesApi.Unprocessable(png.Value.Result.Error ?? "");
                    });
                    if (png is not { Result.Error: null }) return failed;
                }
            }
        }

        if (entry.IsConverted) type = type[..^FileEntry.ConvertedMark.Length];
        if (type.StartsWith("video/", StringComparison.OrdinalIgnoreCase)) VideosApi.Count(http, project, entry);
        var end = type.IndexOf(';');
        var mediaType = end < 0 ? type : type[..end].Trim();
        var inline = !http.Request.Query.ContainsKey("download")
            && (InlineTypes.Contains(mediaType) || mediaType.StartsWith("video/", StringComparison.OrdinalIgnoreCase)
                || mediaType.StartsWith("audio/", StringComparison.OrdinalIgnoreCase));
        var name = inline ? null : path[(path.LastIndexOf('/') + 1)..];
        // The path may end like the other of the two formats, and the saved file must open.
        if (name is not null && LosslessImages.IsOne(entry)
            && (name.EndsWith(".jxl", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".png", StringComparison.OrdinalIgnoreCase)))
            name = name[..^4] + (type == "image/png" ? ".png" : ".jxl");
        if (name?.AsSpan().ContainsAnyExcept(PlainNameCharacters) == false)
        {
            // What ASP.NET Core would write, but with less work.
            http.Response.Headers.ContentDisposition = $"attachment; filename={name}; filename*=UTF-8''{name}";
            name = null;
        }

        // Uploaded content must never act as part of this site.
        http.Response.Headers.XContentTypeOptions = "nosniff";
        http.Response.Headers.ContentSecurityPolicy = "default-src 'none'; sandbox";
        http.Response.Headers.CacheControl = cacheControl;

        if (LosslessImages.IsOne(entry))
        {
            http.Response.Headers.Vary = "Accept";
            if (type == "image/png")
            {
                var pngTag = new EntityTagHeaderValue($"\"{entry.Hash}{PngTag}\"");
                if (png is { } made) return TypedResults.Bytes(made.Data, type, name, enableRangeProcessing: true, entry.Modified, pngTag);
                http.Response.Headers.ETag = pngTag.ToString();
                return TypedResults.StatusCode(StatusCodes.Status304NotModified);
            }
        }

        if (entry.IsCompressed) http.Response.Headers.Vary = "Accept-Encoding";
        if (content.IsZstd)
        {
            http.Response.Headers.ContentEncoding = "zstd";
            FileTraffic.SetSaved(http, entry.Length - content.Bytes.Length);
        }


        // Different bytes need a different tag, or a range could be joined to the wrong ones.
        var tag = new EntityTagHeaderValue($"\"{entry.Hash}{(content.IsZstd ? ZstdTag : "")}\"");
        if (content.Stream is { } stream) return TypedResults.Stream(new DownloadStream(stream, http.Response), type, name, entry.Modified, tag, enableRangeProcessing: true);
        // Sent at once, all of it would be in memory a second time until a slow client took it.
        return !content.IsZstd && content.Bytes.Length > DownloadStream.SmallPiece && MemoryMarshal.TryGetArray(content.Bytes, out var bytes)
            ? new ReleasingResult(TypedResults.Stream(new DownloadStream(new MemoryStream(bytes.Array!, bytes.Offset, bytes.Count, writable: false), http.Response), type, name, entry.Modified, tag, enableRangeProcessing: true), content)
            : new ReleasingResult(TypedResults.Bytes(content.Bytes, type, name, enableRangeProcessing: !content.IsZstd, entry.Modified, tag), content);
    }

    /// <summary>For PNGs stored as JPEG XL. A file that gets saved should open everywhere, so it is a PNG.</summary>
    private static bool WantsJxl(HttpContext http)
    {
        if (http.Request.Query["format"] is [{ } format, ..]) return format.Equals("jxl", StringComparison.OrdinalIgnoreCase);
        return !http.Request.Query.ContainsKey("download")
            && http.Request.GetTypedHeaders().Accept.Any(a => a.Quality != 0 && a.MediaType.Equals("image/jxl", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Gives the memory of the content back once it is sent.</summary>
    private sealed class ReleasingResult(IResult result, FileContent content) : IResult
    {
        public async Task ExecuteAsync(HttpContext http)
        {
            await result.ExecuteAsync(http);
            // Everything was copied to the connection. Not after an error: then it is not certain that nothing reads it.
            content.Release();
        }
    }

    private static readonly SearchValues<char> PlainNameCharacters = SearchValues.Create("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-._");

    private static bool AcceptsZstd(HttpRequest request) =>
        request.Headers.AcceptEncoding.Any(e => e?.Contains("zstd", StringComparison.OrdinalIgnoreCase) == true) && request.GetTypedHeaders().AcceptEncoding.Any(e => e.Quality != 0 && e.Value.Equals("zstd", StringComparison.OrdinalIgnoreCase));

    private static async Task<IResult> UploadAsync(HttpContext http, Project project, string path, StorageEngine storage, ServerOptions options, long maxLength, bool ifNew = false)
    {
        if (Validation.CheckPath(path) is { } problem) return Errors.Invalid(problem);
        var type = string.IsNullOrEmpty(http.Request.ContentType) ? "application/octet-stream" : http.Request.ContentType;
        if (!Validation.IsContentType(type)) return Errors.Invalid("The Content-Type is not valid.");
        if (!TryReadPrecondition(http.Request, out var precondition)) return InvalidPrecondition();
        if (ifNew)
        {
            if (http.Request.Headers.IfMatch.Count > 0) return Errors.Invalid("This URL can't replace a file, so it can't be used with If-Match.");
            precondition = new Precondition(true, null);
        }

        if (Rules.CheckWrite(project, project.Rules is not null && !http.Request.Path.StartsWithSegments("/s") && Access.IsAdmin(http), storage, path, type, ref maxLength, ref precondition) is { } refused)
            return refused.ToResult();

        BlobHash? expected = null;
        if (http.Request.Headers.TryGetValue("X-Content-Sha256", out var header))
        {
            if (!BlobHash.TryParse(header.ToString(), out var hash)) return Errors.Invalid("X-Content-Sha256 must have 64 hex digits.");
            expected = hash;
        }

        if (http.Request.ContentLength > maxLength)
            return Errors.Create(413, "too_large", $"The file is larger than the allowed {maxLength} bytes.");

        // The engine enforces the limit; Kestrel's own default is only 30 MB.
        http.Features.Get<IHttpMaxRequestBodySizeFeature>()?.MaxRequestBodySize = null;

        var (entry, created) = await storage.PutAsync(project.Id, path, type, http.Request.Body, new PutOptions
        {
            MaxLength = maxLength,
            ExpectedHash = expected,
            Quota = project.Quota,
            Precondition = precondition,
            SkipUnchanged = true,
            AcceptConverted = project.AcceptsConverted(path),
            Metadata = Rules.Metadata(project, path),
        }, http.RequestAborted);

        FileTraffic.SetReceived(http, entry.Length);
        http.Response.Headers.ETag = $"\"{entry.Hash}\"";
        return TypedResults.Json(Info(http, options, project, entry), ZefirinJson.Default.FileInfo, statusCode: created ? 201 : 200);
    }

    public static bool TryReadPrecondition(HttpRequest request, out Precondition precondition)
    {
        precondition = Precondition.None;
        if (request.Headers.TryGetValue(HeaderNames.IfNoneMatch, out var none))
        {
            // Only "create, don't replace" makes sense for writes.
            if (none.ToString().Trim() != "*") return false;
            precondition = new Precondition(true, null);
        }

        if (!request.Headers.TryGetValue(HeaderNames.IfMatch, out var match)) return true;
        if (precondition.MustNotExist) return false;
        if (match.ToString().Trim() == "*")
        {
            precondition = new Precondition(false, []);
            return true;
        }

        var hashes = new List<BlobHash>();
        foreach (var tag in match.ToString().Split(',', StringSplitOptions.TrimEntries))
        {
            if (tag.Length < 2 || tag[0] != '"' || tag[^1] != '"') return false;
            var value = tag.AsSpan(1, tag.Length - 2);
            if (value.EndsWith(ZstdTag)) value = value[..^ZstdTag.Length];
            else if (value.EndsWith(PngTag)) value = value[..^PngTag.Length];
            // A well-formed tag of something else simply doesn't match.
            hashes.Add(BlobHash.TryParse(value, out var hash) ? hash : default);
        }

        precondition = new Precondition(false, hashes);
        return true;
    }

    public static IResult InvalidPrecondition() =>
        Errors.Invalid("Use either If-None-Match: * to only create, or If-Match with the ETags to replace.");

    public static IResult FileNotFound() => Errors.NotFound("There is no such file.");

    public static Contracts.FileInfo Info(HttpContext http, ServerOptions options, Project project, FileEntry entry) =>
        new(entry.Path, entry.ContentType, entry.Length, entry.StoredLength, entry.Hash.ToString(), entry.Modified,
            project.IsPublic(entry.Path) ? (project.Cdn?.BaseUrl ?? options.AddressFor(http)) + PublicFiles.PathOf(project, entry) : null, entry.IsCold,
            entry.WasChanged ? entry.SentHash.ToString() : null);
}
