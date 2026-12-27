using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Zefirin.Contracts;
using Zefirin.Storage;

namespace Zefirin.Server.Adapters;

/// <summary>The few requests of the S3 API that copying files takes.</summary>
internal sealed partial class S3Adapter(S3Connection settings, HttpClient http) : HttpAdapter(http), IAdapter
{
    private const string HashHeader = "x-amz-meta-zefirin-sha256";
    private const int DefaultPartSize = 16 * 1024 * 1024;
    private const int MaxParts = 10_000;
    private static readonly string EmptyHash = Convert.ToHexStringLower(SHA256.HashData([]));

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9._-]{1,62}\z")]
    private static partial Regex BucketPattern { get; }

    [GeneratedRegex(@"^[A-Za-z0-9-]{1,64}\z")]
    private static partial Regex RegionPattern { get; }

    public static string? Check(S3Connection c)
    {
        if (AdapterFactory.CheckEndpoint(c.Endpoint, "https://s3.eu-central-1.amazonaws.com") is { } problem) return problem;
        if (c.Region is null || !RegionPattern.IsMatch(c.Region)) return "The region is not valid. If the service has none, try us-east-1 or auto.";
        if (c.Bucket is null || !BucketPattern.IsMatch(c.Bucket) || c.Bucket.Contains("..")) return "The bucket's name is not valid.";
        if (!AdapterFactory.IsKey(c.AccessKeyId) || c.AccessKeyId.Contains('/') || c.AccessKeyId.Contains(',')) return "The access key ID is not valid.";
        return c.SecretAccessKey is not null && !AdapterFactory.IsKey(c.SecretAccessKey) ? "The secret access key is not valid." : null;
    }

    /// <summary>Up to 1,000 objects in key order.</summary>
    public async Task<(IReadOnlyList<RemoteFile> Files, bool More)> ListAsync(string prefix, string? after, int limit, CancellationToken cancellationToken)
    {
        var query = new SortedDictionary<string, string>(StringComparer.Ordinal)
        {
            ["encoding-type"] = "url", ["list-type"] = "2", ["max-keys"] = limit.ToString(CultureInfo.InvariantCulture), ["prefix"] = prefix,
        };
        if (after is not null) query["start-after"] = after;
        using var response = await SendAsync(HttpMethod.Get, "", query, null, null, cancellationToken);
        var root = await ReadXmlAsync(response, cancellationToken);
        var encoded = Value(root, "EncodingType") == "url"; // Not every service knows it.
        var objects = ReadFiles(Children(root, "Contents"), o => new RemoteFile(
            encoded ? WebUtility.UrlDecode(Value(o, "Key")!) : Value(o, "Key")!,
            long.Parse(Value(o, "Size")!, CultureInfo.InvariantCulture),
            DateTimeOffset.Parse(Value(o, "LastModified")!, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal)));
        return (objects, Value(root, "IsTruncated") == "true");
    }

    /// <summary>The service checks the hash and refuses anything else.</summary>
    public async Task PutAsync(string key, ReadOnlyMemory<byte> data, string contentType, BlobHash hash, CancellationToken cancellationToken)
    {
        var headers = new Dictionary<string, string> { [HashHeader] = hash.ToString() };
        (await SendAsync(HttpMethod.Put, key, null, headers, (data, contentType, hash.ToString()), cancellationToken)).Dispose();
    }

    public async Task PutAsync(string key, Stream content, long length, string contentType, BlobHash hash, CancellationToken cancellationToken)
    {
        var id = await StartUploadAsync(key, contentType, hash, cancellationToken);
        try
        {
            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = new byte[(int)Math.Max(DefaultPartSize, (length + MaxParts - 1) / MaxParts)];
            var tags = new List<string>();
            while (await content.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, cancellationToken) is > 0 and var read)
            {
                sha.AppendData(buffer, 0, read);
                tags.Add(await PutPartAsync(key, id, tags.Count + 1, buffer.AsMemory(0, read), cancellationToken));
            }

            // The service checked each part; this checks what was read from the drive.
            if (BlobHash.Read(sha.GetHashAndReset()) != hash) throw new StorageException(StorageError.Corrupt, "The file is damaged.");
            try
            {
                await CompleteUploadAsync(key, id, tags, cancellationToken);
            }
            catch (AdapterException e) when (e.Code == "NoSuchUpload")
            {
                // It was finished, but the answer got lost, and trying again found no upload any more.
                if (await HeadAsync(key, cancellationToken) is not { } head || head.Length != length || head.Hash != hash) throw;
            }
        }
        catch
        {
            // Or the parts would stay there, invisible, and cost money.
            using var patience = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            try
            {
                await CancelUploadAsync(key, id, patience.Token);
            }
            catch (Exception e) when (e is AdapterException or OperationCanceledException)
            {
            }

            throw;
        }
    }

    private async Task<string> StartUploadAsync(string key, string contentType, BlobHash hash, CancellationToken cancellationToken)
    {
        var headers = new Dictionary<string, string> { [HashHeader] = hash.ToString() };
        using var response = await SendAsync(HttpMethod.Post, key, new() { ["uploads"] = "" }, headers, (default, contentType, EmptyHash), cancellationToken);
        return Value(await ReadXmlAsync(response, cancellationToken), "UploadId") ?? throw Unexpected();
    }

    /// <summary>Returns the part's ETag, which finishing the upload takes.</summary>
    private async Task<string> PutPartAsync(string key, string uploadId, int number, ReadOnlyMemory<byte> data, CancellationToken cancellationToken)
    {
        var query = new SortedDictionary<string, string>(StringComparer.Ordinal)
        {
            ["partNumber"] = number.ToString(CultureInfo.InvariantCulture), ["uploadId"] = uploadId,
        };
        var hash = Convert.ToHexStringLower(SHA256.HashData(data.Span));
        using var response = await SendAsync(HttpMethod.Put, key, query, null, (data, null, hash), cancellationToken);
        return RawETag(response) ?? throw Unexpected();
    }

    private async Task CompleteUploadAsync(string key, string uploadId, IReadOnlyList<string> parts, CancellationToken cancellationToken)
    {
        var xml = new XElement("CompleteMultipartUpload", parts.Select((tag, i) => new XElement("Part", new XElement("PartNumber", i + 1), new XElement("ETag", tag))));
        var data = Encoding.UTF8.GetBytes(xml.ToString(SaveOptions.DisableFormatting));
        using var response = await SendAsync(
            HttpMethod.Post, key, new() { ["uploadId"] = uploadId }, null, (data, "application/xml", Convert.ToHexStringLower(SHA256.HashData(data))), cancellationToken);

        // This one can fail after it has begun to answer with 200.
        var root = await ReadXmlAsync(response, cancellationToken);
        if (root.Name.LocalName == "Error") throw new AdapterException(HttpStatusCode.InternalServerError, Value(root, "Code"), Value(root, "Message") ?? "Finishing the upload failed.");
    }

    private async Task CancelUploadAsync(string key, string uploadId, CancellationToken cancellationToken) =>
        (await SendAsync(HttpMethod.Delete, key, new() { ["uploadId"] = uploadId }, null, null, cancellationToken)).Dispose();

    /* ---- Requests ---- */

    protected override Uri Address(string key, SortedDictionary<string, string>? query)
    {
        var endpoint = new Uri(settings.Endpoint);
        var host = settings.PathStyle ? endpoint.Authority : $"{settings.Bucket}.{endpoint.Authority}";
        var path = (settings.PathStyle ? $"/{Uri.EscapeDataString(settings.Bucket)}/" : "/") + string.Join('/', key.Split('/').Select(Uri.EscapeDataString));
        var text = query is null ? "" : "?" + string.Join('&', query.Select(q => $"{Uri.EscapeDataString(q.Key)}={Uri.EscapeDataString(q.Value)}"));
        return new Uri($"{endpoint.Scheme}://{host}{path}{text}");
    }

    protected override void Sign(HttpRequestMessage request, string? hash) => Sign(request, settings, hash ?? EmptyHash, DateTimeOffset.UtcNow);

    /// <summary>AWS Signature Version 4. The address must have its query sorted and escaped already.</summary>
    internal static void Sign(HttpRequestMessage request, S3Connection settings, string contentHash, DateTimeOffset now)
    {
        var time = now.UtcDateTime.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);
        var date = time[..8];
        request.Headers.TryAddWithoutValidation("x-amz-content-sha256", contentHash);
        request.Headers.TryAddWithoutValidation("x-amz-date", time);

        var uri = request.RequestUri!;
        var headers = new SortedDictionary<string, string>(StringComparer.Ordinal) { ["host"] = uri.Authority };
        foreach (var (name, values) in request.Headers.NonValidated) headers[name.ToLowerInvariant()] = values.ToString().Trim();
        var names = string.Join(';', headers.Keys);
        var canonical = $"{request.Method}\n{uri.AbsolutePath}\n{uri.Query.TrimStart('?')}\n{string.Concat(headers.Select(h => $"{h.Key}:{h.Value}\n"))}\n{names}\n{contentHash}";

        var scope = $"{date}/{settings.Region}/s3/aws4_request";
        var text = $"AWS4-HMAC-SHA256\n{time}\n{scope}\n{Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)))}";
        var key = Encoding.UTF8.GetBytes("AWS4" + settings.SecretAccessKey!);
        foreach (var part in new[] { date, settings.Region, "s3", "aws4_request" }) key = HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(part));
        var signature = Convert.ToHexStringLower(HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(text)));
        request.Headers.TryAddWithoutValidation(
            "Authorization", $"AWS4-HMAC-SHA256 Credential={settings.AccessKeyId}/{scope},SignedHeaders={names},Signature={signature}");
    }

    /* ---- Answers ---- */

    protected override RemoteHead Head(HttpResponseMessage response)
    {
        var headers = response.Content.Headers.NonValidated;
        BlobHash? hash = response.Headers.NonValidated.TryGetValues(HashHeader, out var text) && BlobHash.TryParse(text.ToString(), out var parsed) ? parsed : null;
        return new RemoteHead(
            response.Content.Headers.ContentLength ?? 0,
            headers.TryGetValues("Content-Type", out var type) ? type.ToString() : null,
            headers.TryGetValues("Content-Encoding", out var encoding) ? encoding.ToString() : null,
            RawETag(response), hash);
    }
}
