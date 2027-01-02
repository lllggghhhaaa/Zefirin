using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Zefirin.Contracts;
using Zefirin.Imaging;
using Zefirin.Server.Adapters;

namespace Zefirin.Server;

/// <summary>
/// Tries whether a CDN does what public addresses rely on. It asks the CDN for answers that this server gives only
/// during the test. Each has a number of its own, so one that comes twice was cached.
/// </summary>
internal sealed class CdnTester
{
    private const string Mark = "zefirin-test";
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(10);

    // As browsers send them, the one that knows the fewest formats first.
    private static readonly string[] Browsers =
    [
        "image/png,image/svg+xml,image/*;q=0.8,*/*;q=0.5",
        "image/webp,image/png,image/svg+xml,image/*;q=0.8,*/*;q=0.5",
        "image/webp,image/avif,image/jxl,image/heic,image/heic-sequence,video/*;q=0.8,image/png,image/svg+xml,image/*;q=0.8,*/*;q=0.5",
        "image/avif,image/webp,image/apng,image/svg+xml,image/*,*/*;q=0.8",
    ];

    private sealed class Test
    {
        public required IReadOnlyList<string> Formats { get; init; } // Best first.
        public int Answers;
    }

    private sealed record Answer(int Number, string Format, bool Download);

    private readonly ConcurrentDictionary<string, Test> _running = new();
    private readonly Lazy<HttpClient> _http = new(AdapterFactory.CreateHttp);

    /// <summary>How long a purge may take.</summary>
    internal TimeSpan PurgeTime { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary>Between two requests for the same.</summary>
    internal TimeSpan Pause { get; set; } = TimeSpan.FromMilliseconds(300);

    public static void Map(IEndpointRouteBuilder app) =>
        app.MapGet("/f/{project}/_test/{name}.png", (HttpContext http, string name, CdnTester tester) => tester.Serve(http, name));

    private IResult Serve(HttpContext http, string name)
    {
        var (token, isImage) = name.EndsWith("-image", StringComparison.Ordinal) ? (name[..^"-image".Length], true) : (name, false);
        if (!_running.TryGetValue(token, out var test))
        {
            http.Response.Headers.CacheControl = "no-store";
            return FilesApi.FileNotFound();
        }

        http.Response.Headers.CacheControl = "public, max-age=3600";
        http.Response.Headers.XContentTypeOptions = "nosniff";
        http.Response.Headers.ContentSecurityPolicy = "default-src 'none'; sandbox";
        var format = ImageJob.Basic;
        if (isImage)
        {
            http.Response.Headers.Vary = "Accept";
            format = FormatFor(test.Formats, http.Request.Headers.Accept.ToString());
        }

        var text = string.Create(CultureInfo.InvariantCulture, $"{Mark} {Interlocked.Increment(ref test.Answers)} {format} {(http.Request.Query.ContainsKey("download") ? "download" : "show")}");
        return TypedResults.Bytes(Encoding.ASCII.GetBytes(text), format == ImageJob.Basic ? "image/png" : $"image/{format}");
    }

    private static string FormatFor(IReadOnlyList<string> formats, string accept) =>
        formats.FirstOrDefault(f => accept.Contains($"image/{f}", StringComparison.OrdinalIgnoreCase)) ?? ImageJob.Basic;

    public async Task<CdnTest> RunAsync(Project project, CdnSettings cdn, CancellationToken cancellationToken)
    {
        var token = RandomNumberGenerator.GetHexString(32, lowercase: true);
        var used = (project.Presets?.Values ?? []).SelectMany(ImagesApi.FormatsOf).ToHashSet();
        if (project.StorePngAsJxl) used.Add("jxl");
        var test = new Test { Formats = [.. new[] { "jxl", "avif", "webp" }.Where(used.Contains)] };
        _running[token] = test;
        try
        {
            return new CdnTest(await CheckAsync(project, cdn, test, token, cancellationToken));
        }
        finally
        {
            _running.TryRemove(token, out _);
        }
    }

    private async Task<IReadOnlyList<CdnCheck>> CheckAsync(Project project, CdnSettings cdn, Test test, string token, CancellationToken cancellationToken)
    {
        var checks = new List<CdnCheck>();
        void Add(CdnCheckType type, CdnCheckState state, string text) => checks.Add(new CdnCheck(type, state, text));
        string file = $"/f/{project.Slug}/_test/{token}.png", image = $"/f/{project.Slug}/_test/{token}-image.png";
        Task<(Answer? Answer, string? Problem)> Get(string path, string? accept = null) => GetAsync(cdn.BaseUrl.TrimEnd('/') + path, accept ?? Browsers[0], cancellationToken);

        var (first, problem) = await Get(file);
        if (first is null)
        {
            Add(CdnCheckType.Reach, CdnCheckState.Bad, problem!);
            foreach (var type in Enum.GetValues<CdnCheckType>().Where(t => t != CdnCheckType.Reach)) Add(type, CdnCheckState.Skipped, "Not tried, because the CDN doesn't answer as it should.");
            return checks;
        }

        Add(CdnCheckType.Reach, CdnCheckState.Good, "The CDN gets files from this server.");

        // Some keep only what is asked for more than once, or have several caches that take turns.
        async Task<bool> IsCachedAsync(string path, params IEnumerable<int> known)
        {
            var seen = known.ToHashSet();
            for (var i = 0; i < 5; i++)
            {
                if (i > 0) await Task.Delay(Pause, cancellationToken);
                if ((await Get(path)).Answer is { } answer && !seen.Add(answer.Number)) return true;
            }

            return false;
        }

        var cached = await IsCachedAsync(file, first.Number);
        Add(CdnCheckType.Cache, cached ? CdnCheckState.Good : CdnCheckState.Bad, cached
            ? "The CDN keeps files."
            : "The CDN keeps nothing, so each request reaches this server. It should follow the Cache-Control header of the answers.");

        // In both orders, as the first of the two could be the one that is kept.
        var download = (await Get(file + "?download")).Answer;
        var again = (await Get(file)).Answer;
        Add(CdnCheckType.Query, download is { Download: true } && again is { Download: false } ? CdnCheckState.Good : download is null || again is null ? CdnCheckState.Skipped : CdnCheckState.Bad,
            download is null || again is null ? "The CDN stopped answering."
            : download.Download && !again.Download ? "Addresses with and without a query string are kept apart."
            : "The CDN ignores the query string, so ?download, ?format=, ?preset= and ?as= can give the wrong answer. It has to be part of the cache key.");

        var imagesCached = false;
        if (test.Formats.Count == 0)
        {
            Add(CdnCheckType.Formats, CdnCheckState.Skipped, "This project has no images in different formats.");
        }
        else
        {
            var wrong = new SortedSet<string>(StringComparer.Ordinal);
            var failed = false;
            // The first one once more at the end: it could get what was kept for the others.
            foreach (var browser in Browsers.Append(Browsers[0]))
            {
                var wanted = FormatFor(test.Formats, browser);
                if ((await Get(image, browser)).Answer is not { } answer) failed = true;
                else if (answer.Format != wanted) wrong.Add($"{Name(answer.Format)} instead of {Name(wanted)}");
            }

            imagesCached = await IsCachedAsync(image);
            Add(CdnCheckType.Formats, failed ? CdnCheckState.Skipped : wrong.Count > 0 || (cached && !imagesCached) ? CdnCheckState.Bad : CdnCheckState.Good,
                failed ? "The CDN stopped answering."
                : wrong.Count > 0 ? $"The CDN ignores \"Vary: Accept\", so browsers can get images they can't show: {string.Join(", ", wrong)}. Set it up to vary by Accept, or add ?format= to the addresses of images."
                : cached && !imagesCached ? "The CDN doesn't keep images that come in different formats. Set it up to vary by Accept, or add ?format= to their addresses."
                : "Each browser gets a format it can show.");
        }

        var before = Volatile.Read(ref test.Answers);
        if (await CdnPurger.PurgeAsync(_http.Value, cdn, [file, image], cancellationToken) is { } refused)
        {
            Add(CdnCheckType.Purge, CdnCheckState.Bad, $"Files can't be removed from the CDN. {refused.Text}");
            return checks;
        }

        if (!cached && !imagesCached)
        {
            Add(CdnCheckType.Purge, CdnCheckState.Skipped, "The CDN took the request to remove files, but kept none to try it with.");
            return checks;
        }

        // All that may be cached, as one of them could stay while others go.
        List<(string Path, string Accept)> left = [(file, Browsers[0]), (file + "?download", Browsers[0]), .. test.Formats.Count > 0 ? Browsers.Select(b => (image, b)) : []];
        var time = Stopwatch.StartNew();
        while (true)
        {
            foreach (var one in left.ToArray())
                if ((await Get(one.Path, one.Accept)).Answer is { } answer && answer.Number > before) left.Remove(one);
            if (left.Count == 0 || time.Elapsed > PurgeTime) break;
            await Task.Delay(Pause, cancellationToken);
        }

        Add(CdnCheckType.Purge, left.Count == 0 ? CdnCheckState.Good : CdnCheckState.Bad, left.Count == 0
            ? "Files are removed from the CDN."
            : string.Create(CultureInfo.InvariantCulture, $"The CDN took the request to remove files, but still had some of them after {PurgeTime.TotalSeconds:0} seconds."));
        return checks;
    }

    private static string Name(string format) => format == ImageJob.Basic ? "png" : format;

    private async Task<(Answer? Answer, string? Problem)> GetAsync(string url, string accept, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(RequestTimeout);
        var host = new Uri(url).Host;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.TryAddWithoutValidation("Accept", accept);
            request.Headers.TryAddWithoutValidation("User-Agent", "Zefirin"); // Some refuse requests without one.
            using var response = await _http.Value.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            if (!response.IsSuccessStatusCode) return (null, $"{host} answered with {(int)response.StatusCode}.");
            // No more than our own answers have: this may be any site.
            var buffer = new byte[100];
            await using var content = await response.Content.ReadAsStreamAsync(timeout.Token);
            var length = await content.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, timeout.Token);
            return Encoding.ASCII.GetString(buffer, 0, length).Split(' ') is [Mark, var number, var format, var kind] && int.TryParse(number, NumberStyles.None, CultureInfo.InvariantCulture, out var n)
                ? (new Answer(n, format, kind == "download"), null)
                : (null, $"{host} answers, but not with what this server sends. It must get its files from here, and leave them as they are.");
        }
        catch (Exception e) when (e is HttpRequestException or IOException || (e is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            return (null, $"{host} can't be reached or takes too long.");
        }
    }
}
