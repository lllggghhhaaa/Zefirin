using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Zefirin.Contracts;
using FileInfo = Zefirin.Contracts.FileInfo;

namespace Zefirin.Client;

/// <summary>The server refused or could not do something.</summary>
/// <param name="code">Such as "not_found" or "quota_exceeded"; null if the answer didn't come from Zefirin.</param>
public sealed class ZefirinException(HttpStatusCode status, string? code, string message) : Exception(message)
{
    public HttpStatusCode Status { get; } = status;

    public string? Code { get; } = code;
}

/// <param name="Length">Of the whole file, also when only a part is read.</param>
public sealed record FileDownload(string ContentType, long? Length, string? Sha256, Stream Content) : IAsyncDisposable
{
    public ValueTask DisposeAsync() => Content.DisposeAsync();
}

/// <summary>Signs URLs. It ends every URL it signed when it is deleted on the server.</summary>
public sealed class UrlSigningKey(string id, string secret)
{
    public string Id { get; } = id;

    internal string Secret { get; } = secret;
}

/// <summary>The files of one project. Can be used by several threads.</summary>
/// <param name="http">Its BaseAddress must be the server's. Large files may take longer than its Timeout, 100 seconds unless changed.</param>
/// <param name="project">The project's slug.</param>
/// <param name="key">An API key of the project.</param>
public sealed class ZefirinProject(HttpClient http, string project, string key)
{
    private const int Attempts = 4;
    private const int AskFirst = 1024 * 1024; // For smaller content, asking takes about as long as sending it.

    private volatile ProjectInfo? _project;

    private string Root => $"v1/projects/{Uri.EscapeDataString(project)}";

    /// <summary>First wait before trying again; doubles each time, unless the server says how long.</summary>
    public TimeSpan RetryDelay { get; init; } = TimeSpan.FromMilliseconds(500);

    /// <summary>With it, SignAsync signs here instead of asking the server, and for as long as you like.</summary>
    public UrlSigningKey? SigningKey { get; init; }

    /// <summary>Address at which others reach the server, for URLs that are signed here. The BaseAddress if null.</summary>
    public Uri? PublicUrl { get; init; }

    /// <summary>Part of what is signed. If null, the first SignAsync asks the server for it, which a key that is limited to a prefix can't.</summary>
    public Guid? ProjectId { get; init; }

    /// <summary>Stores a file. From 1 MB on, it asks first whether the project has the content already, and then sends only the hash.</summary>
    /// <param name="ifNew">Fails with status 412 if there is a file already.</param>
    /// <param name="ifSha256">Fails with status 412 unless the current file has this content.</param>
    public async Task<FileInfo> PutAsync(
        string path, ReadOnlyMemory<byte> content, string contentType = "application/octet-stream", bool ifNew = false, string? ifSha256 = null, CancellationToken cancellationToken = default)
    {
        var sha256 = Convert.ToHexStringLower(SHA256.HashData(content.Span));
        if (content.Length >= AskFirst && await PutKnownAsync(path, sha256, contentType, ifNew, ifSha256, cancellationToken) is { } known) return known;
        return await ReadAsync(() =>
        {
            var request = new HttpRequestMessage(HttpMethod.Put, FileUrl(path)) { Content = new ReadOnlyMemoryContent(content) };
            request.Content.Headers.TryAddWithoutValidation("Content-Type", contentType);
            // The server refuses it if something changed on the way.
            request.Headers.Add("X-Content-Sha256", sha256);
            return Conditional(request, ifNew, ifSha256);
        }, ZefirinJson.Default.FileInfo, cancellationToken);
    }

    /// <summary>Stores a file without sending it, if the project has its content already. Null if it must be uploaded.</summary>
    /// <param name="sha256">Of the content, in hex.</param>
    public async Task<FileInfo?> PutKnownAsync(
        string path, string sha256, string contentType = "application/octet-stream", bool ifNew = false, string? ifSha256 = null, CancellationToken cancellationToken = default)
    {
        var result = (await BatchAsync([new BatchOperation(BatchAction.Put, path, ContentType: contentType, IfNew: ifNew, IfSha256: ifSha256, Sha256: sha256)], cancellationToken))[0];
        return result.Status is 404 or 400 ? null : Checked(result); // Servers that don't know this yet answer 400.
    }

    /// <summary>Uploads in parts over several connections. Each part is tried again on its own if the connection fails.</summary>
    /// <param name="length">If known, lets the server pick a drive with enough space.</param>
    /// <param name="connections">Each holds one part in memory, usually 16 MB.</param>
    /// <param name="sha256">If you know it already: nothing is sent if the project has this content. Otherwise the upload must have it.</param>
    public async Task<FileInfo> PutLargeAsync(
        string path, Stream content, string contentType = "application/octet-stream", long? length = null, bool ifNew = false, string? ifSha256 = null, int connections = 4,
        string? sha256 = null, CancellationToken cancellationToken = default)
    {
        if (sha256 is not null && await PutKnownAsync(path, sha256, contentType, ifNew, ifSha256, cancellationToken) is { } known) return known;
        length ??= content.CanSeek ? content.Length - content.Position : null;
        if (length == 0) return await PutAsync(path, default, contentType, ifNew, ifSha256, cancellationToken);
        var create = new CreateUpload(path, contentType, length);
        var upload = await ReadAsync(() => Json(HttpMethod.Post, $"{Root}/uploads", create, ZefirinJson.Default.CreateUpload), ZefirinJson.Default.UploadInfo, cancellationToken);
        try
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var sending = new List<Task<byte[]?>>();
            byte[]? free = null;
            try
            {
                for (var number = 1; ; number++)
                {
                    var part = free ?? new byte[upload.PartSize];
                    free = null;
                    var read = await content.ReadAtLeastAsync(part, part.Length, throwOnEndOfStream: false, stop.Token);
                    if (read == 0) break;
                    hash.AppendData(part, 0, read);
                    if (sending.Count >= connections)
                    {
                        var done = await Task.WhenAny(sending);
                        sending.Remove(done);
                        free = await done;
                    }

                    sending.Add(PutPartAsync(upload.Id, number, part, read, stop.Token));
                    if (read < part.Length) break;
                }

                await Task.WhenAll(sending);
            }
            catch
            {
                await stop.CancelAsync();
                await Task.WhenAll(sending).ContinueWith(_ => { }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
                throw;
            }

            var complete = new CompleteUpload(sha256 ?? Convert.ToHexStringLower(hash.GetHashAndReset()));
            return await ReadAsync(
                () => Conditional(Json(HttpMethod.Post, $"{Root}/uploads/{upload.Id}/complete", complete, ZefirinJson.Default.CompleteUpload), ifNew, ifSha256), ZefirinJson.Default.FileInfo, cancellationToken);
        }
        catch
        {
            try
            {
                (await SendAsync(() => new HttpRequestMessage(HttpMethod.Delete, $"{Root}/uploads/{upload.Id}"), CancellationToken.None)).Dispose();
            }
            catch (Exception e) when (e is ZefirinException or HttpRequestException or TaskCanceledException)
            {
                // The server removes it by itself after some days.
            }

            throw;
        }
    }

    /// <summary>Returns the buffer if it can be used for another part. After a failed attempt, something might still be reading it.</summary>
    private async Task<byte[]?> PutPartAsync(Guid upload, int number, byte[] buffer, int length, CancellationToken cancellationToken)
    {
        var attempts = 0;
        (await SendAsync(() =>
        {
            attempts++;
            return new HttpRequestMessage(HttpMethod.Put, $"{Root}/uploads/{upload}/parts/{number}") { Content = new ReadOnlyMemoryContent(buffer.AsMemory(0, length)) };
        }, cancellationToken)).Dispose();
        return attempts == 1 ? buffer : null;
    }

    /// <summary>Null if there is no such file. Dispose the result.</summary>
    /// <param name="from">First byte to read.</param>
    /// <param name="to">Last byte to read; the end of the file if null.</param>
    /// <param name="preset">For images: gives the image in the size of this preset.</param>
    /// <param name="version">For videos and audio: such as "720p", "poster" or "opus". Gives the original until it is ready.</param>
    public async Task<FileDownload?> OpenAsync(string path, long? from = null, long? to = null, string? preset = null, string? version = null, CancellationToken cancellationToken = default)
    {
        var query = preset is not null ? $"?preset={Uri.EscapeDataString(preset)}" : version is not null ? $"?as={Uri.EscapeDataString(version)}" : "";
        var url = FileUrl(path) + query;
        try
        {
            var response = await SendAsync(() =>
            {
                var request = new HttpRequestMessage(HttpMethod.Get, url);
                if (from is not null || to is not null) request.Headers.Range = new RangeHeaderValue(from ?? 0, to);
                return request;
            }, cancellationToken);
            var headers = response.Content.Headers;
            return new FileDownload(
                headers.ContentType?.ToString() ?? "application/octet-stream", headers.ContentRange?.Length ?? headers.ContentLength, query.Length == 0 ? response.Headers.ETag?.Tag.Trim('"').Split('-')[0] : null, // Without how it was sent, such as "-png".
                await response.Content.ReadAsStreamAsync(cancellationToken));
        }
        catch (ZefirinException e) when (e.Status == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    /// <summary>Null if there is no such file.</summary>
    public async Task<byte[]?> GetAsync(string path, CancellationToken cancellationToken = default)
    {
        await using var file = await OpenAsync(path, cancellationToken: cancellationToken);
        if (file is null) return null;
        var bytes = new MemoryStream();
        await file.Content.CopyToAsync(bytes, cancellationToken);
        return bytes.ToArray();
    }

    /// <summary>Null if there is no such file.</summary>
    public async Task<FileInfo?> InfoAsync(string path, CancellationToken cancellationToken = default)
    {
        var result = (await BatchAsync([new BatchOperation(BatchAction.Info, path)], cancellationToken))[0];
        return result.Status == 404 ? null : Checked(result);
    }

    /// <summary>False if there was no such file.</summary>
    public async Task<bool> DeleteAsync(string path, string? ifSha256 = null, CancellationToken cancellationToken = default)
    {
        try
        {
            (await SendAsync(() => Conditional(new HttpRequestMessage(HttpMethod.Delete, FileUrl(path)), false, ifSha256), cancellationToken)).Dispose();
            return true;
        }
        catch (ZefirinException e) when (e.Status == HttpStatusCode.NotFound)
        {
            return false;
        }
    }

    public async Task<FileInfo> CopyAsync(string path, string to, bool ifNew = false, CancellationToken cancellationToken = default) =>
        Checked((await BatchAsync([new BatchOperation(BatchAction.Copy, path, to, IfNew: ifNew)], cancellationToken))[0])!;

    public async Task<FileInfo> MoveAsync(string path, string to, bool ifNew = false, CancellationToken cancellationToken = default) =>
        Checked((await BatchAsync([new BatchOperation(BatchAction.Move, path, to, IfNew: ifNew)], cancellationToken))[0])!;

    /// <summary>Deletes everything in a folder and its subfolders. One file that can't be deleted doesn't stop the others: look at Failed.</summary>
    /// <param name="folder">Ends in "/".</param>
    /// <param name="dryRun">Only counts the files.</param>
    public Task<FolderResult> DeleteFolderAsync(string folder, bool dryRun = false, CancellationToken cancellationToken = default) =>
        FolderAsync(new FolderRequest(BatchAction.Delete, folder, DryRun: dryRun), cancellationToken);

    /// <param name="folder">Ends in "/", as does to.</param>
    /// <param name="to">"" for the top of the project.</param>
    /// <param name="ifNew">Files that are there already stay, and count as failed. Otherwise they are replaced.</param>
    /// <param name="dryRun">Only counts the files.</param>
    public Task<FolderResult> CopyFolderAsync(string folder, string to, bool ifNew = false, bool dryRun = false, CancellationToken cancellationToken = default) =>
        FolderAsync(new FolderRequest(BatchAction.Copy, folder, to, ifNew, dryRun), cancellationToken);

    /// <inheritdoc cref="CopyFolderAsync"/>
    public Task<FolderResult> MoveFolderAsync(string folder, string to, bool ifNew = false, bool dryRun = false, CancellationToken cancellationToken = default) =>
        FolderAsync(new FolderRequest(BatchAction.Move, folder, to, ifNew, dryRun), cancellationToken);

    // The server does what it can in some seconds, and says where to go on.
    private async Task<FolderResult> FolderAsync(FolderRequest request, CancellationToken cancellationToken)
    {
        var all = new FolderResult(0, 0, 0, []);
        while (true)
        {
            var result = await ReadAsync(() => Json(HttpMethod.Post, $"{Root}/folders", request, ZefirinJson.Default.FolderRequest), ZefirinJson.Default.FolderResult, cancellationToken);
            all = new FolderResult(all.Files + result.Files, all.Bytes + result.Bytes, all.Failed + result.Failed, [.. all.Problems.Concat(result.Problems).Take(100)]);
            if (result.Next is null) return all;
            request = request with { Cursor = result.Next };
        }
    }

    /// <summary>All files whose path starts with the prefix, in path order. Loads them page by page.</summary>
    public async IAsyncEnumerable<FileInfo> ListAsync(string prefix = "", [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        for (string? cursor = null; ;)
        {
            var page = await ListPageAsync(prefix, cursor, folders: false, cancellationToken);
            foreach (var file in page.Files) yield return file;
            if ((cursor = page.Next) is null) yield break;
        }
    }

    /// <param name="folders">Only the files directly under the prefix, and the names of the folders there.</param>
    public Task<FileList> ListPageAsync(string prefix = "", string? cursor = null, bool folders = false, CancellationToken cancellationToken = default) => ReadAsync(
        () => new HttpRequestMessage(HttpMethod.Get, $"{Root}/files?prefix={Uri.EscapeDataString(prefix)}{(cursor is null ? "" : $"&cursor={Uri.EscapeDataString(cursor)}")}{(folders ? "&delimiter=/" : "")}"),
        ZefirinJson.Default.FileList, cancellationToken);

    /// <summary>All files with this text anywhere in their path, in path order. Loads them page by page; the server looks at every path for this.</summary>
    public async IAsyncEnumerable<FileInfo> SearchAsync(string text, string prefix = "", [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        for (string? cursor = null; ;)
        {
            var url = $"{Root}/files?contains={Uri.EscapeDataString(text)}&prefix={Uri.EscapeDataString(prefix)}{(cursor is null ? "" : $"&cursor={Uri.EscapeDataString(cursor)}")}";
            var page = await ReadAsync(() => new HttpRequestMessage(HttpMethod.Get, url), ZefirinJson.Default.FileList, cancellationToken);
            foreach (var file in page.Files) yield return file;
            if ((cursor = page.Next) is null) yield break;
        }
    }

    /// <summary>The project itself: its number of files, their size and its settings. Not for keys that are limited to a prefix.</summary>
    public Task<ProjectInfo> ProjectAsync(CancellationToken cancellationToken = default) =>
        ReadAsync(() => new HttpRequestMessage(HttpMethod.Get, Root), ZefirinJson.Default.ProjectInfo, cancellationToken);

    /// <summary>Requests and traffic of this month.</summary>
    public Task<UsageInfo> UsageAsync(CancellationToken cancellationToken = default) =>
        ReadAsync(() => new HttpRequestMessage(HttpMethod.Get, $"{Root}/usage"), ZefirinJson.Default.UsageInfo, cancellationToken);

    /// <summary>Requests, traffic and size for each of the last days (UTC), today last.</summary>
    /// <param name="days">Up to 90.</param>
    public Task<IReadOnlyList<UsageDay>> UsageDaysAsync(int days = 30, CancellationToken cancellationToken = default) =>
        ReadAsync(() => new HttpRequestMessage(HttpMethod.Get, $"{Root}/usage/days?days={days}"), ZefirinJson.Default.IReadOnlyListUsageDay, cancellationToken);

    /// <summary>Length, size and versions of a video or audio file. The project's videos must be processed.</summary>
    public Task<VideoInfo> VideoAsync(string path, CancellationToken cancellationToken = default) =>
        ReadAsync(() => new HttpRequestMessage(HttpMethod.Get, $"{Root}/videos/{EscapePath(path)}"), ZefirinJson.Default.VideoInfo, cancellationToken);

    /// <summary>What is made from the project's videos, and what waits.</summary>
    public Task<VideoQueue> VideosAsync(CancellationToken cancellationToken = default) =>
        ReadAsync(() => new HttpRequestMessage(HttpMethod.Get, $"{Root}/videos"), ZefirinJson.Default.VideoQueue, cancellationToken);

    /// <summary>All settings but those with secrets. Needs a key of scope Admin.</summary>
    public Task<ProjectConfig> ConfigAsync(CancellationToken cancellationToken = default) =>
        ReadAsync(() => new HttpRequestMessage(HttpMethod.Get, $"{Root}/config"), ZefirinJson.Default.ProjectConfig, cancellationToken);

    /// <summary>Makes the project's settings exactly these: what is null is turned off. Needs a key of scope Admin.</summary>
    /// <param name="dryRun">Only tells what would change.</param>
    public Task<ConfigResult> SetConfigAsync(ProjectConfig config, bool dryRun = false, CancellationToken cancellationToken = default) =>
        ReadAsync(() => Json(HttpMethod.Put, $"{Root}/config{(dryRun ? "?dryRun=true" : "")}", config, ZefirinJson.Default.ProjectConfig), ZefirinJson.Default.ConfigResult, cancellationToken);

    /// <summary>Up to 1,000 small operations in one request. One that fails doesn't stop the others: look at each result's Status.</summary>
    public async Task<IReadOnlyList<BatchResult>> BatchAsync(IReadOnlyList<BatchOperation> operations, CancellationToken cancellationToken = default) =>
        (await ReadAsync(() => Json(HttpMethod.Post, $"{Root}/batch", new BatchRequest(operations), ZefirinJson.Default.BatchRequest), ZefirinJson.Default.BatchResponse, cancellationToken)).Results;

    /// <summary>An address that works without a key for some time. The server signs what the key itself may do, for up to an hour; longer needs a SigningKey or a key of scope Admin.</summary>
    /// <remarks>With a SigningKey, it counts from the time of this computer, and only the server finds out if the path or the content type is not valid.</remarks>
    public async Task<SignedUrl> SignAsync(SignRequest request, CancellationToken cancellationToken = default)
    {
        if (SigningKey is not { } signingKey)
            return await ReadAsync(() => Json(HttpMethod.Post, $"{Root}/sign", request, ZefirinJson.Default.SignRequest), ZefirinJson.Default.SignedUrl, cancellationToken);

        if (UrlSignature.Check(request) is { } problem) throw new ArgumentException(problem, nameof(request));
        var server = PublicUrl ?? http.BaseAddress ?? throw new InvalidOperationException("Set PublicUrl, or the BaseAddress of the HttpClient.");
        var id = ProjectId ?? (_project ??= await ProjectAsync(cancellationToken)).Id;
        var expires = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds() + request.ExpiresIn);
        return new SignedUrl(
            $"{server.AbsoluteUri.TrimEnd('/')}/s/{project}/{EscapePath(request.Path)}{UrlSignature.Query(id, signingKey.Id, signingKey.Secret, request, expires)}", expires);
    }

    /// <summary>Whether a webhook's message comes from the server. Check this before trusting it.</summary>
    /// <param name="secret">Shown when the webhook was created.</param>
    /// <param name="signature">The header Zefirin-Signature.</param>
    /// <param name="body">Exactly the bytes that arrived.</param>
    /// <param name="maxAge">Older ones may be recorded and sent again by someone. 5 minutes if null.</param>
    public static bool IsWebhookValid(string secret, string? signature, ReadOnlySpan<byte> body, TimeSpan? maxAge = null)
    {
        var parts = signature?.Split(',', StringSplitOptions.TrimEntries) ?? [];
        var time = parts.FirstOrDefault(p => p.StartsWith("t=", StringComparison.Ordinal))?[2..];
        var given = parts.FirstOrDefault(p => p.StartsWith("v1=", StringComparison.Ordinal))?[3..];
        if (given is null || !long.TryParse(time, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds)) return false;
        if (Math.Abs(DateTimeOffset.UtcNow.ToUnixTimeSeconds() - seconds) > (maxAge ?? TimeSpan.FromMinutes(5)).TotalSeconds) return false;
        var expected = Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), (byte[])[.. Encoding.ASCII.GetBytes(time + "."), .. body]));
        return CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(expected), Encoding.UTF8.GetBytes(given));
    }

    private string FileUrl(string path) => $"{Root}/files/{EscapePath(path)}";

    private static string EscapePath(string path) => string.Join('/', path.Split('/').Select(Uri.EscapeDataString));

    private static FileInfo? Checked(BatchResult result) =>
        result.Status < 300 ? result.File : throw new ZefirinException((HttpStatusCode)result.Status, result.Error, result.Message ?? $"The server answered {result.Status}.");

    private static HttpRequestMessage Json<T>(HttpMethod method, string url, T body, JsonTypeInfo<T> type) => new(method, url) { Content = JsonContent.Create(body, type) };

    private static HttpRequestMessage Conditional(HttpRequestMessage request, bool ifNew, string? ifSha256)
    {
        if (ifNew) request.Headers.IfNoneMatch.Add(EntityTagHeaderValue.Any);
        if (ifSha256 is not null) request.Headers.IfMatch.Add(new EntityTagHeaderValue($"\"{ifSha256}\""));
        return request;
    }

    private async Task<T> ReadAsync<T>(Func<HttpRequestMessage> request, JsonTypeInfo<T> type, CancellationToken cancellationToken)
    {
        using var response = await SendAsync(request, cancellationToken);
        return await response.Content.ReadFromJsonAsync(type, cancellationToken) ?? throw new ZefirinException(response.StatusCode, null, "The server sent an empty answer.");
    }

    // Trying again is safe: the same content is stored again, and what is conditional is refused at worst.
    private async Task<HttpResponseMessage> SendAsync(Func<HttpRequestMessage> create, CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            using var request = create();
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
            TimeSpan? wait = null;
            try
            {
                var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
                if (response.IsSuccessStatusCode) return response;
                using (response)
                {
                    wait = response.Headers.RetryAfter?.Delta;
                    var busy = response.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout;
                    if (!busy || attempt == Attempts || wait > TimeSpan.FromMinutes(1)) throw await ErrorAsync(response, cancellationToken);
                }
            }
            catch (HttpRequestException) when (attempt < Attempts)
            {
            }

            await Task.Delay(wait ?? RetryDelay * Math.Pow(2, attempt - 1), cancellationToken);
        }
    }

    private static async Task<ZefirinException> ErrorAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        ApiError? error = null;
        try
        {
            error = await response.Content.ReadFromJsonAsync(ZefirinJson.Default.ApiError, cancellationToken);
        }
        catch (Exception e) when (e is JsonException or HttpRequestException)
        {
            // Not from Zefirin itself, e.g. a proxy in between.
        }

        return new ZefirinException(response.StatusCode, error?.Error, error?.Message ?? $"The server answered {(int)response.StatusCode}.");
    }
}
