using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Zefirin.Contracts;
using Zefirin.Storage;

namespace Zefirin.Server.Adapters;

/// <summary>A container of Azure Blob Storage, over its REST API with the account's key.</summary>
internal sealed partial class AzureAdapter(AzureConnection settings, HttpClient http) : HttpAdapter(http), IAdapter
{
    private const string HashHeader = "x-ms-meta-zefirinsha256"; // No hyphens allowed in the name.
    private const string Version = "2023-11-03";
    private const int BlockSize = 16 * 1024 * 1024;
    private const int MaxBlocks = 50_000;

    // Azure goes on only from markers of its own, so these remember which belongs to which path.
    private readonly SortedList<string, string> _markers = new(Comparer<string>.Create(RemoteOrder.Compare));
    private string? _markersFor;

    [GeneratedRegex(@"^[a-z0-9]{3,24}\z")]
    private static partial Regex AccountPattern { get; }

    [GeneratedRegex(@"^(\$root|\$web|[a-z0-9](-?[a-z0-9]){2,62})\z")]
    private static partial Regex ContainerPattern { get; }

    public static string? Check(AzureConnection c)
    {
        if (c.Account is null || !AccountPattern.IsMatch(c.Account)) return "The account's name has 3 to 24 lower-case letters and digits.";
        if (c.Container is null || !ContainerPattern.IsMatch(c.Container) || c.Container.Length > 63) return "The container's name is not valid.";
        if (c.Endpoint is not null && (!Uri.TryCreate(c.Endpoint, UriKind.Absolute, out var uri) || uri.Scheme is not ("https" or "http") || uri.UserInfo.Length > 0 || uri.Query.Length > 0 || uri.Fragment.Length > 0))
            return "The endpoint is not a valid address. Leave it out for Azure itself.";
        return c.AccountKey is not null && !Convert.TryFromBase64String(c.AccountKey, new byte[c.AccountKey.Length], out _) ? "The account key is not valid." : null;
    }

    public async Task<(IReadOnlyList<RemoteFile> Files, bool More)> ListAsync(string prefix, string? after, int limit, CancellationToken cancellationToken)
    {
        if (_markersFor != prefix)
        {
            _markers.Clear();
            _markersFor = prefix;
        }

        // The last known marker that is not past the path; from there, what comes before the path is skipped.
        string? marker = null;
        for (var i = _markers.Count - 1; after is not null && marker is null && i >= 0; i--) // Usually it is the last one.
            if (RemoteOrder.Compare(_markers.GetKeyAtIndex(i), after) <= 0) marker = _markers.GetValueAtIndex(i);

        while (true)
        {
            var query = new SortedDictionary<string, string>(StringComparer.Ordinal)
            {
                ["comp"] = "list", ["maxresults"] = limit.ToString(CultureInfo.InvariantCulture), ["prefix"] = prefix, ["restype"] = "container",
            };
            if (marker is not null) query["marker"] = marker;
            using var response = await SendAsync(HttpMethod.Get, "", query, null, null, cancellationToken);
            var root = await ReadXmlAsync(response, cancellationToken);
            var all = ReadFiles(Children(root, "Blobs").SelectMany(b => Children(b, "Blob")), b =>
            {
                var name = Children(b, "Name").First();
                var properties = Children(b, "Properties").First();
                return new RemoteFile(
                    (string?)name.Attribute("Encoded") == "true" ? Uri.UnescapeDataString(name.Value) : name.Value,
                    long.Parse(Value(properties, "Content-Length")!, CultureInfo.InvariantCulture),
                    DateTimeOffset.Parse(Value(properties, "Last-Modified")!, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal));
            });
            marker = Value(root, "NextMarker") is { Length: > 0 } next ? next : null;
            if (marker is not null && all.Count > 0) _markers[all[^1].Path] = marker;
            var files = after is null ? all : [.. all.Where(f => RemoteOrder.Compare(f.Path, after) > 0)];
            if (files.Count > 0 || marker is null) return (files, marker is not null);
        }
    }

    /// <summary>Azure checks the MD5 and refuses anything else.</summary>
    public async Task PutAsync(string path, ReadOnlyMemory<byte> data, string contentType, BlobHash hash, CancellationToken cancellationToken)
    {
        var headers = new Dictionary<string, string> { ["x-ms-blob-type"] = "BlockBlob", [HashHeader] = hash.ToString(), ["x-ms-blob-content-type"] = contentType };
        (await SendAsync(HttpMethod.Put, path, null, headers, (data, "application/octet-stream", Md5(data.Span)), cancellationToken)).Dispose();
    }

    public async Task PutAsync(string path, Stream content, long length, string contentType, BlobHash hash, CancellationToken cancellationToken)
    {
        // Blocks that are never put together disappear by themselves after a week.
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[(int)Math.Max(BlockSize, (length + MaxBlocks - 1) / MaxBlocks)];
        var upload = Guid.NewGuid().ToString("N");
        var ids = new List<string>();
        while (await content.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, cancellationToken) is > 0 and var read)
        {
            sha.AppendData(buffer, 0, read);
            var id = Convert.ToBase64String(Encoding.ASCII.GetBytes($"{upload}{ids.Count:00000}"));
            var data = buffer.AsMemory(0, read);
            (await SendAsync(HttpMethod.Put, path, new(StringComparer.Ordinal) { ["blockid"] = id, ["comp"] = "block" }, null, (data, "application/octet-stream", Md5(data.Span)), cancellationToken)).Dispose();
            ids.Add(id);
        }

        if (BlobHash.Read(sha.GetHashAndReset()) != hash) throw new StorageException(StorageError.Corrupt, "The file is damaged.");
        var xml = Encoding.UTF8.GetBytes(new XElement("BlockList", ids.Select(id => new XElement("Latest", id))).ToString(SaveOptions.DisableFormatting));
        var headers = new Dictionary<string, string> { [HashHeader] = hash.ToString(), ["x-ms-blob-content-type"] = contentType };
        (await SendAsync(HttpMethod.Put, path, new(StringComparer.Ordinal) { ["comp"] = "blocklist" }, headers, (xml, "application/xml", Md5(xml)), cancellationToken)).Dispose();
    }

    private static string Md5(ReadOnlySpan<byte> data) => Convert.ToBase64String(MD5.HashData(data));

    protected override Uri Address(string key, SortedDictionary<string, string>? query)
    {
        var start = settings.Endpoint?.TrimEnd('/') ?? $"https://{settings.Account}.blob.core.windows.net";
        var path = key.Length == 0 ? "" : "/" + string.Join('/', key.Split('/').Select(Uri.EscapeDataString));
        var text = query is null ? "" : "?" + string.Join('&', query.Select(q => $"{q.Key}={Uri.EscapeDataString(q.Value)}"));
        return new Uri($"{start}/{Uri.EscapeDataString(settings.Container)}{path}{text}");
    }

    protected override void Sign(HttpRequestMessage request, string? hash)
    {
        if (hash is not null) request.Content!.Headers.TryAddWithoutValidation("Content-MD5", hash);
        Sign(request, settings.Account, settings.AccountKey!, DateTimeOffset.UtcNow);
    }

    /// <summary>"Shared Key" for the Blob service, as of version 2015-02-21.</summary>
    internal static void Sign(HttpRequestMessage request, string account, string accountKey, DateTimeOffset now)
    {
        request.Headers.TryAddWithoutValidation("x-ms-date", now.UtcDateTime.ToString("R", CultureInfo.InvariantCulture));
        request.Headers.TryAddWithoutValidation("x-ms-version", Version);

        string Of(string name) => request.Headers.NonValidated.TryGetValues(name, out var value) || request.Content?.Headers.NonValidated.TryGetValues(name, out value) == true ? value.ToString() : "";
        var length = request.Content?.Headers.ContentLength is > 0 and var n ? n.ToString(CultureInfo.InvariantCulture) : "";
        var own = request.Headers.NonValidated.Select(h => (Name: h.Key.ToLowerInvariant(), Value: h.Value.ToString().Trim()))
            .Where(h => h.Name.StartsWith("x-ms-", StringComparison.Ordinal)).OrderBy(h => h.Name, StringComparer.Ordinal);
        var resource = new StringBuilder($"/{account}{request.RequestUri!.AbsolutePath}");
        foreach (var part in request.RequestUri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries).Order(StringComparer.Ordinal))
            resource.Append('\n').Append(part[..part.IndexOf('=')]).Append(':').Append(Uri.UnescapeDataString(part[(part.IndexOf('=') + 1)..]));

        var text = string.Join('\n', request.Method.Method, Of("Content-Encoding"), Of("Content-Language"), length, Of("Content-MD5"), Of("Content-Type"), "",
            Of("If-Modified-Since"), Of("If-Match"), Of("If-None-Match"), Of("If-Unmodified-Since"), Of("Range"))
            + "\n" + string.Concat(own.Select(h => $"{h.Name}:{h.Value}\n")) + resource;
        var signature = Convert.ToBase64String(HMACSHA256.HashData(Convert.FromBase64String(accountKey), Encoding.UTF8.GetBytes(text)));
        request.Headers.TryAddWithoutValidation("Authorization", $"SharedKey {account}:{signature}");
    }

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

/// <summary>The order in which adapters list: by the UTF-8 bytes of the paths.</summary>
internal static class RemoteOrder
{
    public static int Compare(string a, string b)
    {
        var same = a.AsSpan().CommonPrefixLength(b);
        if (same == a.Length || same == b.Length) return a.Length.CompareTo(b.Length);
        return Rank(a[same]).CompareTo(Rank(b[same]));

        // UTF-16 is in the same order, except that the characters it needs two units for come last in UTF-8.
        static int Rank(char c) => char.IsSurrogate(c) ? c + 0x10000 : c;
    }
}
