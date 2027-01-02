using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Logging;

namespace Zefirin.Tests;

/// <summary>
/// Acts like S3 for one bucket. Checks each signature from what really arrived, on its own, and is strict: a wrong
/// hash, a small part or an unknown request is an error.
/// </summary>
public sealed class FakeS3 : IAsyncDisposable
{
    public const string Bucket = "test-bucket", KeyId = "test-id", Secret = "test/secret+key", Region = "eu-test-1";

    public sealed record Item(byte[] Data, string ContentType, DateTimeOffset Modified, string? Meta = null, string? Encoding = null)
    {
        public string ETag { get; } = $"\"{Convert.ToHexStringLower(MD5.HashData(Data))}\"";
    }

    private readonly WebApplication _app;
    private readonly ConcurrentDictionary<string, (string Key, string Type, string? Meta, ConcurrentDictionary<int, byte[]> Parts)> _uploads = new();

    public ConcurrentDictionary<string, Item> Items { get; } = new();

    public int Uploads => _uploads.Count;

    public int Requests;

    private readonly ConcurrentDictionary<int, (string Request, long Begun)> _open = new();

    /// <summary>The requests that are not answered yet, and how long they take already.</summary>
    public string Open => string.Join(", ", _open.Values.Select(o => $"{o.Request} for {Environment.TickCount64 - o.Begun} ms"));

    /// <summary>Files per page of a list. Services may return fewer than asked for.</summary>
    public int PageSize { get; set; } = 300;

    /// <summary>May answer a request itself, for example with an error; true if it did.</summary>
    public Func<HttpContext, string, Task<bool>>? Intercept { get; set; }

    public string Url { get; }

    /// <summary>1: the next finished multipart upload is stored, but the connection breaks before the answer.</summary>
    public int LoseAnswer;

    private FakeS3()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0").ConfigureKestrel(k => k.Limits.MaxRequestBodySize = null);
        _app = builder.Build();
        _app.Run(HandleAsync);
        _app.StartAsync().GetAwaiter().GetResult();
        Url = _app.Services.GetService(typeof(Microsoft.AspNetCore.Hosting.Server.IServer)) is Microsoft.AspNetCore.Hosting.Server.IServer server
            ? server.Features.Get<IServerAddressesFeature>()!.Addresses.Single() : throw new InvalidOperationException();
    }

    public static FakeS3 Start() => new();

    public void Add(string key, byte[] data, string type = "text/plain") => Items[key] = new Item(data, type, DateTimeOffset.UtcNow);

    public ValueTask DisposeAsync() => _app.DisposeAsync();

    private async Task HandleAsync(HttpContext http)
    {
        var number = Interlocked.Increment(ref Requests);
        _open[number] = ($"{number}: {http.Request.Method} {http.Request.Path} {http.Request.Headers.Range}", Environment.TickCount64);
        try
        {
            await AnswerAsync(http);
        }
        finally
        {
            _open.TryRemove(number, out _);
        }
    }

    private async Task AnswerAsync(HttpContext http)
    {
        var body = new MemoryStream();
        await http.Request.Body.CopyToAsync(body);
        var data = body.ToArray();
        var target = http.Features.Get<IHttpRequestFeature>()!.RawTarget.Split('?');
        if (Problem(http, target, data) is { } problem)
        {
            await Error(http, 403, "SignatureDoesNotMatch", problem);
            return;
        }

        var path = target[0];
        if (!path.StartsWith($"/{Bucket}/", StringComparison.Ordinal))
        {
            await Error(http, 404, "NoSuchBucket", "The specified bucket does not exist");
            return;
        }

        var key = Uri.UnescapeDataString(path[(Bucket.Length + 2)..]);
        if (Intercept is { } intercept && await intercept(http, key)) return;
        var query = http.Request.Query;
        var type = http.Request.ContentType ?? "binary/octet-stream";
        var meta = http.Request.Headers["x-amz-meta-zefirin-sha256"].FirstOrDefault();
        switch (http.Request.Method)
        {
            case "GET" when key.Length == 0 && query["list-type"] == "2":
                await List(http);
                break;
            case "GET" or "HEAD":
                await Read(http, key);
                break;
            case "POST" when query.ContainsKey("uploads"):
                var id = Guid.NewGuid().ToString("N") + "+/=";
                _uploads[id] = (key, type, meta, new());
                await Xml(http, new XElement(Name("InitiateMultipartUploadResult"), new XElement(Name("UploadId"), id)));
                break;
            case "PUT" when _uploads.TryGetValue(query["uploadId"].ToString(), out var upload):
                upload.Parts[int.Parse(query["partNumber"]!)] = data;
                http.Response.Headers.ETag = $"\"{Convert.ToHexStringLower(MD5.HashData(data))}\"";
                break;
            case "PUT" when query.Count == 0:
                Items[key] = new Item(data, type, DateTimeOffset.UtcNow, meta);
                http.Response.Headers.ETag = Items[key].ETag;
                break;
            case "POST" when _uploads.TryGetValue(query["uploadId"].ToString(), out var upload):
                var sent = XElement.Parse(Encoding.UTF8.GetString(data)).Elements("Part").Select(p => (int.Parse(p.Element("PartNumber")!.Value), p.Element("ETag")!.Value)).ToList();
                var stored = upload.Parts.OrderBy(p => p.Key).Select(p => (p.Key, $"\"{Convert.ToHexStringLower(MD5.HashData(p.Value))}\"")).ToList();
                if (!sent.SequenceEqual(stored) || upload.Parts.Any(p => p.Key < upload.Parts.Count && p.Value.Length < 5 * 1024 * 1024))
                {
                    http.Response.StatusCode = 200; // The real one does this too.
                    await Xml(http, new XElement("Error", new XElement("Code", "InvalidPart"), new XElement("Message", "Wrong parts")));
                    break;
                }

                Items[key] = new Item([.. upload.Parts.OrderBy(p => p.Key).SelectMany(p => p.Value)], upload.Type, DateTimeOffset.UtcNow, upload.Meta);
                _uploads.TryRemove(query["uploadId"].ToString(), out _);
                if (Interlocked.Exchange(ref LoseAnswer, 0) == 1)
                {
                    http.Abort();
                    break;
                }

                await Xml(http, new XElement(Name("CompleteMultipartUploadResult"), new XElement(Name("Key"), key)));
                break;
            case "DELETE" when _uploads.TryRemove(query["uploadId"].ToString(), out _):
                http.Response.StatusCode = 204;
                break;
            case "DELETE" when query.Count == 0:
                Items.TryRemove(key, out _);
                http.Response.StatusCode = 204;
                break;
            case "POST" when query.ContainsKey("uploadId"):
                await Error(http, 404, "NoSuchUpload", "The specified upload does not exist.");
                break;
            default:
                await Error(http, 400, "NotImplemented", "Unexpected request");
                break;
        }
    }

    private async Task Read(HttpContext http, string key)
    {
        if (!Items.TryGetValue(key, out var item))
        {
            await Error(http, 404, "NoSuchKey", "The specified key does not exist.");
            return;
        }

        if (http.Request.Headers.IfMatch.FirstOrDefault() is { } tag && tag != item.ETag)
        {
            await Error(http, 412, "PreconditionFailed", "Changed");
            return;
        }

        var from = 0;
        if (http.Request.Headers.Range.FirstOrDefault() is { } range)
        {
            from = int.Parse(range["bytes=".Length..^1]);
            http.Response.StatusCode = 206;
            http.Response.Headers.ContentRange = $"bytes {from}-{item.Data.Length - 1}/{item.Data.Length}";
        }

        http.Response.ContentType = item.ContentType;
        http.Response.ContentLength = item.Data.Length - from;
        http.Response.Headers.ETag = item.ETag;
        if (item.Meta is not null) http.Response.Headers["x-amz-meta-zefirin-sha256"] = item.Meta;
        if (item.Encoding is not null) http.Response.Headers.ContentEncoding = item.Encoding;
        if (http.Request.Method == "GET") await http.Response.Body.WriteAsync(item.Data.AsMemory(from));
    }

    private static readonly Comparer<string> Utf8Order = Comparer<string>.Create((a, b) => Encoding.UTF8.GetBytes(a).AsSpan().SequenceCompareTo(Encoding.UTF8.GetBytes(b)));

    private Task List(HttpContext http)
    {
        var query = http.Request.Query;
        string prefix = query["prefix"].ToString(), after = query["start-after"].ToString();
        var limit = Math.Min(int.Parse(query["max-keys"]!), PageSize);
        var found = Items.Where(i => i.Key.StartsWith(prefix, StringComparison.Ordinal) && Utf8Order.Compare(i.Key, after) > 0).OrderBy(i => i.Key, Utf8Order).ToList();
        return Xml(http, new XElement(Name("ListBucketResult"),
            new XElement(Name("EncodingType"), "url"),
            new XElement(Name("IsTruncated"), found.Count > limit ? "true" : "false"),
            found.Take(limit).Select(i => new XElement(Name("Contents"),
                new XElement(Name("Key"), WebUtility.UrlEncode(i.Key).Replace("%2F", "/")),
                new XElement(Name("LastModified"), i.Value.Modified.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture)),
                new XElement(Name("Size"), i.Value.Data.Length)))));
    }

    private static XName Name(string name) => XName.Get(name, "http://s3.amazonaws.com/doc/2006-03-01/");

    private static Task Xml(HttpContext http, XElement root)
    {
        http.Response.ContentType = "application/xml";
        return http.Response.WriteAsync($"<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n{root}");
    }

    public static Task Error(HttpContext http, int status, string code, string message)
    {
        http.Response.StatusCode = status;
        return http.Request.Method == "HEAD" ? Task.CompletedTask : Xml(http, new XElement("Error", new XElement("Code", code), new XElement("Message", message)));
    }

    private static string? Problem(HttpContext http, string[] target, byte[] body)
    {
        var headers = http.Request.Headers;
        var claimed = headers["x-amz-content-sha256"].ToString();
        if (claimed != Convert.ToHexStringLower(SHA256.HashData(body))) return "The hash is wrong";
        var fields = headers.Authorization.ToString()["AWS4-HMAC-SHA256 ".Length..].Split(',').Select(f => f.Split('=', 2)).ToDictionary(f => f[0].Trim(), f => f[1]);
        var scope = fields["Credential"].Split('/');
        if (scope[0] != KeyId || scope[2] != Region) return "Unknown key or region";
        var signed = fields["SignedHeaders"].Split(';');
        if (headers.Keys.Any(k => k.StartsWith("x-amz-", StringComparison.OrdinalIgnoreCase) && !signed.Contains(k.ToLowerInvariant())) || !signed.Contains("host")) return "A header is not signed";

        var query = string.Join('&', (target.Length > 1 ? target[1] : "").Split('&').Order(StringComparer.Ordinal));
        var canonical = new StringBuilder().Append(http.Request.Method).Append('\n').Append(target[0]).Append('\n').Append(query).Append('\n');
        foreach (var name in signed) canonical.Append(name).Append(':').Append(headers[name].ToString().Trim()).Append('\n');
        canonical.Append('\n').Append(fields["SignedHeaders"]).Append('\n').Append(claimed);
        var time = headers["x-amz-date"].ToString();
        var text = string.Join('\n', "AWS4-HMAC-SHA256", time, string.Join('/', scope[1..]), Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(canonical.ToString()))));
        var key = Encoding.UTF8.GetBytes("AWS4" + Secret);
        foreach (var part in scope[1..]) key = HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(part));
        return Convert.ToHexStringLower(HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(text))) == fields["Signature"] ? null : "The signature is wrong";
    }
}
