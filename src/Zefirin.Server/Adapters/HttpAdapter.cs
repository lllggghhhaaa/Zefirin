using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Xml;
using System.Xml.Linq;
using Zefirin.Storage;

namespace Zefirin.Server.Adapters;

/// <summary>What adapters for services with HTTP and XML have in common: sending, trying again and reading on after an interruption.</summary>
internal abstract class HttpAdapter(HttpClient http)
{
    private const int Attempts = 5;
    private static readonly TimeSpan AnswerTimeout = TimeSpan.FromSeconds(100);
    private static readonly TimeSpan StallTimeout = TimeSpan.FromSeconds(60);

    /// <summary>First wait before trying again; doubles each time.</summary>
    public TimeSpan RetryDelay { get; init; } = TimeSpan.FromMilliseconds(500);

    /// <param name="query">Sorted by name.</param>
    protected abstract Uri Address(string key, SortedDictionary<string, string>? query);

    /// <param name="hash">What the body was sent with; null without a body.</param>
    protected abstract void Sign(HttpRequestMessage request, string? hash);

    protected abstract RemoteHead Head(HttpResponseMessage response);

    /// <summary>Null if there is no such file.</summary>
    public async Task<RemoteHead?> HeadAsync(string key, CancellationToken cancellationToken)
    {
        try
        {
            using var response = await SendAsync(HttpMethod.Head, key, null, null, null, cancellationToken);
            return Head(response);
        }
        catch (AdapterException e) when (e.Status == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    public async Task DeleteAsync(string key, CancellationToken cancellationToken)
    {
        try
        {
            (await SendAsync(HttpMethod.Delete, key, null, null, null, cancellationToken)).Dispose();
        }
        catch (AdapterException e) when (e.Status == HttpStatusCode.NotFound && e.Code is not ("NoSuchBucket" or "ContainerNotFound"))
        {
        }
    }

    /// <summary>Opens an object. If the connection breaks, reading goes on from there with a new one.</summary>
    public async Task<(RemoteHead Head, Stream Content)> OpenAsync(string key, CancellationToken cancellationToken)
    {
        var response = await SendAsync(HttpMethod.Get, key, null, null, null, cancellationToken);
        if (response.Content.Headers.ContentLength is null)
        {
            response.Dispose();
            throw Unexpected(); // An early end of the file would go unnoticed.
        }

        var head = Head(response);
        return (head, new ResumingStream(this, key, head, response, await response.Content.ReadAsStreamAsync(cancellationToken)));
    }

    protected async Task<HttpResponseMessage> SendAsync(
        HttpMethod method, string key, SortedDictionary<string, string>? query, Dictionary<string, string>? headers,
        (ReadOnlyMemory<byte> Data, string? ContentType, string Hash)? body, CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await SendOnceAsync(method, key, query, headers, body, cancellationToken);
            }
            catch (AdapterException e) when (e.Temporary && attempt < Attempts)
            {
                await WaitAsync(attempt, cancellationToken);
            }
        }
    }

    private Task WaitAsync(int attempt, CancellationToken cancellationToken) =>
        Task.Delay(RetryDelay * Math.Pow(2, attempt - 1) * (0.5 + Random.Shared.NextDouble()), cancellationToken);

    private async Task<HttpResponseMessage> SendOnceAsync(
        HttpMethod method, string key, SortedDictionary<string, string>? query, Dictionary<string, string>? headers,
        (ReadOnlyMemory<byte> Data, string? ContentType, string Hash)? body, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(method, Address(key, query));
        foreach (var (name, value) in headers ?? []) request.Headers.TryAddWithoutValidation(name, value);
        if (body is { } content)
        {
            request.Content = new ReadOnlyMemoryContent(content.Data);
            if (content.ContentType is not null) request.Content.Headers.TryAddWithoutValidation("Content-Type", content.ContentType);
        }

        Sign(request, body?.Hash);

        // Large parts take a while to send, so the time allowed grows with the size: at least 100 KB/s.
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(AnswerTimeout + TimeSpan.FromSeconds((body?.Data.Length ?? 0) / 100_000));
        HttpResponseMessage response;
        try
        {
            response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        }
        catch (Exception e) when (e is HttpRequestException or IOException || (e is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            throw new AdapterException(null, null, $"The storage service at {request.RequestUri!.Host} can't be reached, or the connection broke.", e);
        }

        if (response.IsSuccessStatusCode) return response;
        using (response)
        {
            XElement? error = null;
            try
            {
                error = await ReadXmlAsync(response, cancellationToken);
            }
            catch (AdapterException)
            {
                // HEAD has no body, and a proxy in between may answer with something else.
            }

            var code = error is null ? response.Headers.NonValidated.TryGetValues("x-ms-error-code", out var header) ? header.ToString() : null : Value(error, "Code");
            var message = error is null ? null : Value(error, "Message");
            throw new AdapterException(response.StatusCode, code, (int)response.StatusCode is >= 300 and < 400
                ? "The storage is at another address. Check the settings."
                : $"{message ?? "The storage service refused the request."} ({code ?? ((int)response.StatusCode).ToString(CultureInfo.InvariantCulture)})");
        }
    }

    protected static string? RawETag(HttpResponseMessage response) =>
        response.Headers.NonValidated.TryGetValues("ETag", out var tag) ? tag.ToString() : null;

    protected static async Task<XElement> ReadXmlAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(AnswerTimeout);
        try
        {
            await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
            using var reader = XmlReader.Create(stream, new XmlReaderSettings
            {
                Async = true, DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 20_000_000,
            });
            return await XElement.LoadAsync(reader, LoadOptions.None, timeout.Token);
        }
        catch (Exception e) when (e is XmlException or IOException or HttpRequestException || (e is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            throw Unexpected(e);
        }
    }

    // Services differ in whether they use the XML namespace.
    protected static IEnumerable<XElement> Children(XElement parent, string name) => parent.Elements().Where(e => e.Name.LocalName == name);

    protected static string? Value(XElement parent, string name) => Children(parent, name).FirstOrDefault()?.Value;

    /// <summary>Reads a list whose parts may be missing or not be what they should.</summary>
    protected static List<RemoteFile> ReadFiles(IEnumerable<XElement> items, Func<XElement, RemoteFile> read)
    {
        try
        {
            return [.. items.Select(read)];
        }
        catch (Exception e) when (e is FormatException or OverflowException or ArgumentNullException or InvalidOperationException)
        {
            throw Unexpected(e);
        }
    }

    protected static AdapterException Unexpected(Exception? inner = null) => new(HttpStatusCode.BadGateway, null, "The storage service sent an unexpected answer.", inner);

    private sealed class ResumingStream(HttpAdapter client, string key, RemoteHead head, HttpResponseMessage response, Stream content) : Stream
    {
        private HttpResponseMessage? _response = response;
        private Stream? _content = content;
        private long _position;
        private int _failures;

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (buffer.Length == 0 || _position == head.Length) return 0;
            while (true)
            {
                try
                {
                    if (_content is null) await ReopenAsync(cancellationToken);
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    timeout.CancelAfter(StallTimeout);
                    var read = await _content!.ReadAsync(buffer, timeout.Token);
                    if (read == 0) throw new IOException("The connection ended early.");
                    _position += read;
                    _failures = 0;
                    return read;
                }
                catch (Exception e) when (e is IOException or HttpRequestException || (e is OperationCanceledException && !cancellationToken.IsCancellationRequested))
                {
                    Close();
                    if (++_failures >= Attempts) throw new AdapterException(null, null, "The connection to the storage service keeps breaking.", e);
                    await client.WaitAsync(_failures, cancellationToken);
                }
            }
        }

        private async Task ReopenAsync(CancellationToken cancellationToken)
        {
            // Only the same version may be continued.
            var headers = new Dictionary<string, string> { ["Range"] = string.Create(CultureInfo.InvariantCulture, $"bytes={_position}-") };
            if (head.ETag is not null) headers["If-Match"] = head.ETag;
            _response = await client.SendAsync(HttpMethod.Get, key, null, headers, null, cancellationToken);
            if (_response.StatusCode != HttpStatusCode.PartialContent || _response.Content.Headers.ContentRange?.From != _position)
                throw new AdapterException(HttpStatusCode.BadGateway, null, "The storage service can't continue an interrupted download.");
            _content = await _response.Content.ReadAsStreamAsync(cancellationToken);
        }

        private new void Close()
        {
            _response?.Dispose();
            (_response, _content) = (null, null);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) Close();
            base.Dispose(disposing);
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => head.Length;

        public override long Position { get => _position; set => throw new NotSupportedException(); }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
