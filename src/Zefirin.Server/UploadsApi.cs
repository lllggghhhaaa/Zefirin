using Zefirin.Contracts;
using Zefirin.Storage;
using Microsoft.AspNetCore.Http.Features;

namespace Zefirin.Server;

/// <summary>Uploads in parts: faster over several connections, and able to continue after an interruption.</summary>
internal static class UploadsApi
{
    private const int MaxParts = 10_000;
    private const long MinPartSize = 1024 * 1024;
    private const long MaxPartSize = 1024 * 1024 * 1024;
    private const long DefaultPartSize = 16 * 1024 * 1024;

    /// <summary>Whole MiB, as only such parts can be compressed as they arrive.</summary>
    internal static long PartSizeFor(long length)
    {
        const long mib = 1024 * 1024;
        return Math.Max(DefaultPartSize, ((length + MaxParts - 1) / MaxParts + mib - 1) / mib * mib);
    }

    public static void MapUploadsApi(this IEndpointRouteBuilder app)
    {
        var uploads = app.MapGroup("/v1/projects/{project}/uploads");

        uploads.MapPost("", IResult (HttpContext http, string project, CreateUpload request, Catalog catalog, StorageEngine storage, ServerOptions options) =>
        {
            if (Access.Require(http, catalog, project, KeyScope.Write, request.Path, out var found) is { } error) return error;
            if (Validation.CheckPath(request.Path) is { } problem) return Errors.Invalid(problem);
            var type = string.IsNullOrEmpty(request.ContentType) ? "application/octet-stream" : request.ContentType;
            if (!Validation.IsContentType(type)) return Errors.Invalid("The content type is not valid.");
            if (request.Length < 1) return Errors.Invalid("The length must be at least 1. Send empty files with a single PUT.");
            var (max, condition) = (options.MaxFileBytes, Precondition.None);
            if (Rules.CheckWrite(found, Access.IsAdmin(http), storage, request.Path, type, ref max, ref condition) is { } refused) return refused.ToResult();
            if (request.Length > max) return Errors.Create(413, "too_large", $"The file is larger than the allowed {max} bytes.");

            var length = request.Length ?? 0;
            var partSize = request.PartSize ?? PartSizeFor(length);
            if (partSize is < MinPartSize or > MaxPartSize) return Errors.Invalid($"partSize must be between {MinPartSize} and {MaxPartSize} bytes.");
            if (length > partSize * MaxParts) return Errors.Invalid($"The file would have more than {MaxParts} parts. Use a larger partSize.");

            var upload = storage.CreateUpload(found.Id, request.Path, type, partSize, length, found.Quota);
            return TypedResults.Created($"/v1/projects/{project}/uploads/{upload.Id}", Info(upload, storage, options));
        });

        uploads.MapGet("", IResult (HttpContext http, string project, Catalog catalog, StorageEngine storage, ServerOptions options) =>
        {
            if (Access.Require(http, catalog, project, KeyScope.Write, null, out var found) is { } error) return error;
            IReadOnlyList<Contracts.UploadInfo> list = [.. storage.Uploads(found.Id).Select(u => Info(u, storage, options))];
            return TypedResults.Ok(list);
        });

        uploads.MapGet("{id:guid}", IResult (HttpContext http, string project, Guid id, Catalog catalog, StorageEngine storage, ServerOptions options) =>
            Require(http, catalog, storage, project, id, out _, out var upload) ?? TypedResults.Ok(Info(upload, storage, options)));

        uploads.MapPut("{id:guid}/parts/{number:int}", async Task<IResult> (
            HttpContext http, string project, Guid id, int number, Catalog catalog, StorageEngine storage, ServerOptions options) =>
            Require(http, catalog, storage, project, id, out var found, out _)
            ?? await PutPartAsync(http, found, id, number, storage, options)).WithMetadata(FileTraffic.Instance);

        uploads.MapPost("{id:guid}/complete", async Task<IResult> (
            HttpContext http, string project, Guid id, CompleteUpload? request, Catalog catalog, StorageEngine storage, ServerOptions options) =>
        {
            if (Require(http, catalog, storage, project, id, out var found, out var upload) is { } error) return error;
            if (!FilesApi.TryReadPrecondition(http.Request, out var precondition)) return FilesApi.InvalidPrecondition();
            BlobHash? expected = null;
            if (request?.Sha256 is { } text)
            {
                if (!BlobHash.TryParse(text, out var hash)) return Errors.Invalid("sha256 must have 64 hex digits.");
                expected = hash;
            }

            var max = options.MaxFileBytes;
            if (Rules.CheckWrite(found, Access.IsAdmin(http), storage, upload.Path, upload.ContentType, ref max, ref precondition) is { } refused) return refused.ToResult();

            var (entry, created) = await storage.CompleteUploadAsync(found.Id, id, new PutOptions
            {
                MaxLength = max,
                ExpectedHash = expected,
                Quota = found.Quota,
                Precondition = precondition,
            }, http.RequestAborted);
            http.Response.Headers.ETag = $"\"{entry.Hash}\"";
            return TypedResults.Json(FilesApi.Info(http, options, found, entry), ZefirinJson.Default.FileInfo, statusCode: created ? 201 : 200);
        });

        uploads.MapDelete("{id:guid}", async Task<IResult> (HttpContext http, string project, Guid id, Catalog catalog, StorageEngine storage) =>
            Require(http, catalog, storage, project, id, out var found, out _)
            ?? (await storage.CancelUploadAsync(found.Id, id) ? TypedResults.NoContent() : NotFound()));

        MapSigned(app, uploads);
    }

    // One signature covers all parts of one upload, and nothing else: finishing it takes a key.
    private static void MapSigned(IEndpointRouteBuilder app, RouteGroupBuilder uploads)
    {
        uploads.MapPost("{id:guid}/sign", IResult (
            HttpContext http, string project, Guid id, SignParts request, Catalog catalog, StorageEngine storage, ServerOptions options) =>
        {
            if (Access.Require(http, catalog, project, KeyScope.Admin, null, out var found) is { } error) return error;
            if (storage.FindUpload(found.Id, id) is null) return NotFound();
            if (request.ExpiresIn is < 1 or > ManagementApi.MaxSignedSeconds)
                return Errors.Invalid($"expiresIn must be between 1 and {ManagementApi.MaxSignedSeconds} seconds.");
            if (found.SigningKeys.Count == 0) return Errors.Create(409, "no_signing_key", "The project has no signing key. Create one first.");

            var expires = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds() + request.ExpiresIn);
            var query = UrlSigner.Query(found, found.SigningKeys[^1], new SignRequest(UrlSigner.PartMethod, $"{id}/", request.ExpiresIn, IsPrefix: true), expires);
            return TypedResults.Ok(new SignedPartsUrl($"{options.AddressFor(http)}/u/{found.Slug}/{id}/{{part}}{query}", expires));
        });

        app.MapPut("/u/{project}/{id:guid}/{number:int}", async Task<IResult> (
            HttpContext http, string project, Guid id, int number, Catalog catalog, StorageEngine storage, ServerOptions options) =>
        {
            FilesApi.AllowAnyOrigin(http.Response);
            return UrlSigner.Verify(catalog.Find(project), UrlSigner.PartMethod, $"{id}/{number}", http.Request.Query) is { } access
                ? Access.Limit(http, access.Project) ?? await PutPartAsync(http, access.Project, id, number, storage, options)
                : Errors.Forbidden("This URL is not valid or has expired.");
        }).WithMetadata(FileTraffic.Instance);

        app.MapMethods("/u/{project}/{id:guid}/{number:int}", ["OPTIONS"], (HttpContext http) =>
        {
            FilesApi.AllowAnyOrigin(http.Response);
            http.Response.Headers.AccessControlAllowMethods = "PUT";
            http.Response.Headers.AccessControlAllowHeaders = "Content-Type";
            http.Response.Headers.AccessControlMaxAge = "7200";
            return TypedResults.NoContent();
        });
    }

    private static async Task<IResult> PutPartAsync(HttpContext http, Project project, Guid id, int number, StorageEngine storage, ServerOptions options)
    {
        if (number is < 1 or > MaxParts) return Errors.Invalid($"Parts are numbered from 1 to {MaxParts}.");

        // The engine enforces the limit; Kestrel's own default is only 30 MB.
        http.Features.Get<IHttpMaxRequestBodySizeFeature>()?.MaxRequestBodySize = null;
        var part = await storage.PutPartAsync(project.Id, id, number, http.Request.Body, options.MaxFileBytes, project.Quota, http.RequestAborted);
        FileTraffic.SetReceived(http, part.Length);
        http.Response.Headers.ETag = $"\"{part.Crc:x8}\"";
        return TypedResults.NoContent();
    }

    /// <summary>Finds the upload if the key may write to its path.</summary>
    private static IResult? Require(
        HttpContext http, Catalog catalog, StorageEngine storage, string slug, Guid id, out Project project, out Storage.UploadInfo upload)
    {
        upload = null!;
        project = null!;
        if (Access.Identify(http, catalog) is null) return Errors.Unauthorized(http);
        if (catalog.Find(slug) is { } known && storage.FindUpload(known.Id, id) is { } found) upload = found;

        // With no path to check, a limited key is refused, whether or not the upload exists.
        return Access.Require(http, catalog, slug, KeyScope.Write, upload?.Path, out project) ?? (upload is null ? NotFound() : null);
    }

    private static IResult NotFound() => Errors.NotFound("There is no such upload. It may be completed, canceled or expired.");

    private static Contracts.UploadInfo Info(Storage.UploadInfo upload, StorageEngine storage, ServerOptions options)
    {
        IReadOnlyList<UploadPartInfo> parts;
        try
        {
            parts = [.. storage.UploadParts(upload.Project, upload.Id).Select(p => new UploadPartInfo(p.Number, p.Length))];
        }
        catch (StorageException e) when (e.Error == StorageError.UploadNotFound)
        {
            parts = []; // Finished a moment ago.
        }

        return new Contracts.UploadInfo(upload.Id, upload.Path, upload.ContentType, upload.PartSize, upload.Created + options.Storage.UploadLifetime, parts);
    }
}
