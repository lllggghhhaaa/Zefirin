using System.Globalization;
using System.Text;
using Microsoft.Net.Http.Headers;
using Zefirin.Contracts;
using Zefirin.Storage;

namespace Zefirin.Server.Videos;

/// <summary>
/// Other versions of videos and audio: public ones at /v/{project}/{version}/{name}/{path}, others wherever a file can
/// be read, with ?as=. Until one is ready, its address leads to the original.
/// </summary>
internal static class VideosApi
{
    private const string Forever = "public, max-age=31536000, immutable";

    /// <summary>Makes the address of another version of the same file.</summary>
    private delegate string Link(string name);

    public static void MapVideosApi(this IEndpointRouteBuilder app)
    {
        app.MapMethods("/v/{project}/{version}/{name}/{**path}", ["GET", "HEAD"], async Task<IResult> (
            HttpContext http, string project, string version, string name, string path, Catalog catalog, StorageEngine storage, ServerOptions options) =>
        {
            FilesApi.AllowAnyOrigin(http.Response);
            var (counted, refused) = await http.RequestServices.GetRequiredService<Origins>().EnsurePublicAsync(http, catalog.Find(project), path);
            if (refused is not null) return refused;
            if (catalog.Find(project) is not { } found || found.VideosAt(path) is null || !found.IsPublic(path) || storage.Find(found.Id, path) is not { } entry || VideoRecipe.For(found, options) is var recipe && !recipe.IsKnown(name))
            {
                http.Response.Headers.CacheControl = "no-store";
                return FilesApi.FileNotFound();
            }

            if (!counted && Access.Limit(http, found) is { } limited) return limited;
            if (version != recipe.VersionOf(entry))
            {
                http.Response.Headers.CacheControl = "public, max-age=60";
                return TypedResults.Redirect(PathOf(found, recipe, entry, name));
            }

            return await ServeAsync(http, found, recipe, entry, name, Forever, n => PathOf(found, recipe, entry, n), PublicFiles.PathOf(found, entry));
        }).WithMetadata(FileTraffic.Instance);

        app.MapGet("/v1/projects/{project}/videos", IResult (HttpContext http, string project, Catalog catalog, VideoJobs jobs) =>
            Access.Require(http, catalog, project, KeyScope.Read, "", out var found) ?? TypedResults.Ok(jobs.Queue(found.Id)));

        app.MapGet("/v1/projects/{project}/videos/{**path}", async Task<IResult> (
            HttpContext http, string project, string path, Catalog catalog, StorageEngine storage, ServerOptions options, VideoMaker maker, VideoJobs jobs) =>
        {
            if (Access.Require(http, catalog, project, KeyScope.Read, path, out var found) is { } error) return error;
            await http.RequestServices.GetRequiredService<Origins>().EnsureAsync(found, path, http.RequestAborted);
            if (storage.Find(found.Id, path) is not { } entry) return FilesApi.FileNotFound();
            if (Unavailable(found, path, maker) is { } unavailable) return unavailable;
            var recipe = VideoRecipe.For(found, options);
            return await TryAsync(http, async () =>
            {
                if (await maker.InfoAsync(recipe, entry, http.RequestAborted) is not { } info) return ImagesApi.Unprocessable("This is not a video or audio file that can be processed.");
                var start = found.IsPublic(path) ? found.Cdn?.BaseUrl ?? options.AddressFor(http) : null;
                return TypedResults.Ok(new VideoInfo(path, Math.Round(info.Seconds, 3), info.Width, info.Height, Math.Round(info.FrameRate, 3), info.Video, info.Audio, info.Hdr, jobs.ViewsOf(found.Id, entry),
                    recipe.Of(info).ToDictionary(name => name, name => State(recipe, entry, info, name, start is null ? null : start + PathOf(found, recipe, entry, name), jobs))));
            });
        });
    }

    private static VideoVersion State(VideoRecipe recipe, FileEntry entry, MediaInfo info, string name, string? url, VideoJobs jobs)
    {
        if (name != VideoVersions.Hls) return jobs.StateOf(recipe, entry, info, name, url);
        // Ready as soon as one of its sizes is.
        var sizes = recipe.ForHls(info).Select(s => jobs.StateOf(recipe, entry, info, s + VideoVersions.Parts, null)).ToList();
        return new VideoVersion(sizes.Exists(s => s.State == VideoVersionState.Ready) ? VideoVersionState.Ready
            : sizes.Exists(s => s.State == VideoVersionState.Waiting) ? VideoVersionState.Waiting
            : sizes.TrueForAll(s => s.State == VideoVersionState.Original) ? VideoVersionState.Original : VideoVersionState.None, Url: url);
    }

    private static IResult Off() => Errors.Create(409, "videos_off", "Processing videos is not turned on for this project or path.");

    private static IResult? Unavailable(Project project, string path, VideoMaker maker) =>
        project.VideosAt(path) is null ? Off()
        : maker.IsAvailable ? null : Errors.Create(409, "videos_off", "This server has no FFmpeg.");

    /// <summary>As they are saved, so that the same settings always look the same.</summary>
    public static VideoSettings Normalize(VideoSettings settings) => settings with
    {
        Early = settings.Early is { Count: > 0 } ? settings.Early : null, Rules = settings.Rules is { Count: > 0 } rules ? [.. rules.OrderBy(r => r.Prefix, StringComparer.Ordinal)] : null,
    };

    /// <summary>What is wrong with these settings; null if nothing.</summary>
    public static string? Check(VideoSettings? settings)
    {
        if (settings is null) return null;
        if (VideoRecipe.Check(settings) is { } problem) return problem;
        var rules = settings.Rules ?? [];
        if (rules.Count > Rules.Max) return $"Videos can have at most {Rules.Max} rules.";
        if (rules.Any(r => string.IsNullOrEmpty(r?.Prefix))) return "A rule for videos has no prefix.";
        if (rules.Select(r => Validation.CheckPrefix(r.Prefix)).FirstOrDefault(p => p is not null) is { } invalid) return invalid;
        if (rules.DistinctBy(r => r.Prefix).Count() != rules.Count) return "Two rules for videos have the same prefix.";
        if (settings.Av1Views < 0 || rules.Any(r => r.Av1Views < 0)) return "av1Views can't be negative.";
        var recipe = VideoRecipe.For(Guid.Empty, settings, new VideoOptions());
        foreach (var name in rules.SelectMany(r => r.Early ?? []).Concat(settings.Early ?? []))
            if (name is null || !recipe.CanBeEarly(name)) return $"'{name}' can't be made from videos. Use poster, {string.Join(", ", recipe.Sizes.Select(s => $"{s}p"))}, hls, av1, opus or aac.";
        return null;
    }

    public static string PathOf(Project project, VideoRecipe recipe, FileEntry entry, string name) =>
        $"/v/{project.Slug}/{recipe.VersionOf(entry)}/{name}/{Validation.EscapePath(entry.Path)}";

    /// <summary>All that caches could have of a file.</summary>
    public static IEnumerable<string> AddressesOf(Project project, FileEntry entry, ServerOptions options)
    {
        if (project.Videos is null) return []; // Also with a rule against it, which may be newer than what caches have.
        var isVideo = entry.ContentType.StartsWith("video/", StringComparison.OrdinalIgnoreCase);
        if (!isVideo && !entry.ContentType.StartsWith("audio/", StringComparison.OrdinalIgnoreCase)) return [];
        var recipe = VideoRecipe.For(project, options);
        string[] names = isVideo
            ? [VideoVersions.Poster, VideoVersions.Av1, VideoVersions.Hls, .. recipe.Sizes.SelectMany(s => new[] { $"{s}p", $"{s}p{VideoVersions.List}", $"{s}p{VideoVersions.Parts}" })]
            : [VideoVersions.Opus, VideoVersions.Aac];
        return names.Select(n => PathOf(project, recipe, entry, n));
    }

    /// <summary>Counts somebody who begins to watch, not each part that a player asks for.</summary>
    public static void Count(HttpContext http, Project project, FileEntry entry)
    {
        if (project.VideosAt(entry.Path) is null || !HttpMethods.IsGet(http.Request.Method)) return;
        if (http.Request.Headers.Range is [{ } range, ..] && !range.StartsWith("bytes=0-", StringComparison.Ordinal)) return;
        http.RequestServices.GetRequiredService<VideoJobs>().Count(project, entry);
    }

    /// <summary>For addresses whose right to read the file has been checked.</summary>
    public static async Task<IResult> ServeAsync(HttpContext http, Project project, string path, string name, StorageEngine storage, string cacheControl)
    {
        if (storage.Find(project.Id, path) is not { } entry) return FilesApi.FileNotFound();
        var recipe = VideoRecipe.For(project, http.RequestServices.GetRequiredService<ServerOptions>());
        if (!recipe.IsKnown(name)) return Errors.Invalid("There is no such version of videos or audio.");
        if (project.VideosAt(path) is null) return Off();
        // The signature in an address holds for all versions of its file, so it goes along.
        string With(string? other) => $"{http.Request.PathBase}{http.Request.Path.ToUriComponent()}" + QueryString.Create(
            http.Request.Query.Where(q => q.Key != "as").SelectMany(q => q.Value, (q, value) => KeyValuePair.Create(q.Key, value)).Concat(other is null ? [] : [KeyValuePair.Create("as", (string?)other)]));
        return await ServeAsync(http, project, recipe, entry, name, cacheControl, With, With(null));
    }

    private static Task<IResult> ServeAsync(HttpContext http, Project project, VideoRecipe recipe, FileEntry entry, string name, string cacheControl, Link link, string original) =>
        TryAsync(http, async () =>
    {
        var cache = http.RequestServices.GetRequiredService<VideoCache>();
        var maker = http.RequestServices.GetRequiredService<VideoMaker>();
        var jobs = http.RequestServices.GetRequiredService<VideoJobs>();
        var isPublic = cacheControl.StartsWith("public", StringComparison.Ordinal);
        if (name == VideoVersions.Poster)
        {
            // Quick enough to wait for.
            if (cache.Find(recipe, entry, name) is null)
            {
                if (Unavailable(project, entry.Path, maker) is { } unavailable) return unavailable;
                if (await maker.InfoAsync(recipe, entry, http.RequestAborted, poster: true) is not { Video: not null }) return ImagesApi.Unprocessable("There is no picture in it.");
            }

            if (cache.HasNoPoster(recipe, entry)) return ImagesApi.Unprocessable("No preview image could be made from this video.");
            return Send(name) ?? throw new VideoException("The preview image was deleted in the meantime. Try again.", busy: true);
        }

        var info = cache.Info(recipe, entry).Info;
        if (name == VideoVersions.Hls) return Master();
        if (info is not null) name = recipe.Fitting(name, info);
        if (name.EndsWith(VideoVersions.List, StringComparison.Ordinal))
        {
            var parts = VideoVersions.WithoutEnd(name) + VideoVersions.Parts;
            if (cache.Find(recipe, entry, parts) is not { } file || HlsList.Read(file) is not { } list) throw NotYet(parts);
            VideoCache.Touch(file);
            http.Response.Headers.CacheControl = cacheControl;
            return Text(list.ToText(link(parts)));
        }

        // Many clients don't send the key again after a redirect. And who began with the original goes on with it.
        var withKey = !isPublic && http.Request.Headers.Authorization.Count > 0;
        var storage = http.RequestServices.GetRequiredService<StorageEngine>();
        if (withKey && http.Request.Headers.IfRange == $"\"{entry.Hash}\"") return await FilesApi.DownloadAsync(http, project, entry.Path, storage, cacheControl, onlyOriginal: true);

        if (Send(name) is { } ready) return ready;
        if (name.EndsWith(VideoVersions.Parts, StringComparison.Ordinal)) throw NotYet(name);

        // For those who watch it now. The next ones get the new version.
        var isFinal = cache.IsOriginal(recipe, entry, name) || !jobs.Ask(project, entry, name);
        if (withKey) return await FilesApi.DownloadAsync(http, project, entry.Path, storage, cacheControl, onlyOriginal: true);
        http.Response.Headers.CacheControl = !isPublic ? "private, no-store" : isFinal ? "public, max-age=3600" : "public, max-age=30";
        return TypedResults.Redirect(original);

        VideoException NotYet(string wanted)
        {
            if (cache.IsOriginal(recipe, entry, wanted) || !jobs.Ask(project, entry, wanted)) return new VideoException("This can't be made from the file.", busy: false);
            return new VideoException("It is being made. Use the original until then.", busy: true);
        }

        IResult Master()
        {
            if (info is null)
            {
                // It is looked at when they are made. All are asked for now, so that this happens together.
                throw recipe.JobsFor(name).Select(NotYet).ToList()[0];
            }

            if (info.Video is null) return ImagesApi.Unprocessable("There is no picture in it.");
            var text = new StringBuilder("#EXTM3U\n#EXT-X-VERSION:7\n#EXT-X-INDEPENDENT-SEGMENTS\n");
            VideoException? missing = null;
            var some = false;
            foreach (var size in recipe.ForHls(info))
            {
                if (cache.Find(recipe, entry, size + VideoVersions.Parts) is not { } file || HlsList.Read(file) is not { } list)
                {
                    var why = NotYet(size + VideoVersions.Parts);
                    if (missing is null || why.Busy) missing = why;
                    continue;
                }

                var (width, height) = FFmpeg.SizeFor(info, VideoVersions.SizeOf(size)!.Value);
                text.Append(CultureInfo.InvariantCulture, $"#EXT-X-STREAM-INF:BANDWIDTH={list.Bandwidth.Most},AVERAGE-BANDWIDTH={list.Bandwidth.Average},RESOLUTION={width}x{height}\n{link(size + VideoVersions.List)}\n");
                some = true;
            }

            if (!some) throw missing!;
            VideosApi.Count(http, project, entry);
            // More sizes may come.
            http.Response.Headers.CacheControl = !isPublic ? "private, no-cache" : missing is { Busy: true } ? "public, max-age=30" : "public, max-age=3600";
            return Text(text.ToString());
        }

        IResult Text(string list)
        {
            http.Response.Headers.XContentTypeOptions = "nosniff";
            return TypedResults.Text(list, "application/vnd.apple.mpegurl", new UTF8Encoding(false));
        }

        IResult? Send(string version)
        {
            if (cache.Find(recipe, entry, version) is not { } file) return null;
            FileStream stream;
            try
            {
                stream = new FileStream(file, new FileStreamOptions { Share = FileShare.Read | FileShare.Delete, Options = FileOptions.Asynchronous | FileOptions.SequentialScan, BufferSize = 0 });
            }
            catch (IOException)
            {
                return null; // Deleted in this moment.
            }

            VideoCache.Touch(file);
            if (version is not VideoVersions.Poster && !version.EndsWith(VideoVersions.Parts, StringComparison.Ordinal)) VideosApi.Count(http, project, entry);
            http.Response.Headers.XContentTypeOptions = "nosniff";
            http.Response.Headers.ContentSecurityPolicy = "default-src 'none'; sandbox";
            http.Response.Headers.CacheControl = cacheControl;
            // The length tells apart two that were made one after the other, as encoders don't always give the same.
            var tag = new EntityTagHeaderValue($"\"{recipe.VersionOf(entry)}-{version}-{stream.Length}\"");
            return TypedResults.Stream(new DownloadStream(stream, http.Response), VideoVersions.FileOf(version).ContentType, null, entry.Modified, tag, enableRangeProcessing: true);
        }
    });

    private static async Task<IResult> TryAsync(HttpContext http, Func<Task<IResult>> action)
    {
        try
        {
            var result = await action();
            if (http.Response.Headers.CacheControl.Count == 0) http.Response.Headers.CacheControl = "no-store";
            return result;
        }
        catch (VideoException e)
        {
            http.Response.Headers.CacheControl = "no-store";
            if (!e.Busy) return ImagesApi.Unprocessable(e.Message);
            http.Response.Headers.RetryAfter = "5";
            return Errors.Create(503, "busy", e.Message);
        }
    }
}
