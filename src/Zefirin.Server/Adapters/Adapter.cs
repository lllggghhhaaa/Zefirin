using System.Net;
using Zefirin.Contracts;
using Zefirin.Storage;

namespace Zefirin.Server.Adapters;

/// <param name="Path">Its full name there.</param>
public sealed record RemoteFile(string Path, long Length, DateTimeOffset Modified);

/// <param name="Hash">SHA-256 of the content, if Zefirin uploaded it.</param>
public sealed record RemoteHead(long Length, string? ContentType, string? ContentEncoding, string? ETag, BlobHash? Hash);

/// <param name="status">Null if the service can't be reached. Adapters without HTTP use the status that fits best.</param>
/// <param name="code">The service's own code, such as NoSuchBucket.</param>
public sealed class AdapterException(HttpStatusCode? status, string? code, string message, Exception? inner = null) : Exception(message, inner)
{
    public HttpStatusCode? Status { get; } = status;

    public string? Code { get; } = code;

    public bool Unreachable => Status is null;

    /// <summary>Worth trying again: a broken connection, or a service that is busy.</summary>
    public bool Temporary => Status is null or HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests or >= HttpStatusCode.InternalServerError
        || Code is "RequestTimeout" or "SlowDown";
}

/// <summary>
/// Storage outside of Zefirin that a project is connected to. Adapters try again by themselves after temporary
/// failures, and throw <see cref="AdapterException"/> for all others.
/// </summary>
internal interface IAdapter
{
    /// <summary>Files whose path starts with the prefix, sorted by the UTF-8 bytes of their paths. May return fewer than the limit.</summary>
    Task<(IReadOnlyList<RemoteFile> Files, bool More)> ListAsync(string prefix, string? after, int limit, CancellationToken cancellationToken);

    /// <summary>Null if there is no such file.</summary>
    Task<RemoteHead?> HeadAsync(string path, CancellationToken cancellationToken);

    /// <summary>Opens a file. If the connection breaks, reading goes on from there with a new one.</summary>
    Task<(RemoteHead Head, Stream Content)> OpenAsync(string path, CancellationToken cancellationToken);

    /// <summary>Stores a file with its hash. Afterwards it is there completely, or an exception was thrown.</summary>
    Task PutAsync(string path, ReadOnlyMemory<byte> data, string contentType, BlobHash hash, CancellationToken cancellationToken);

    /// <summary>Does nothing if there is no such file.</summary>
    Task DeleteAsync(string path, CancellationToken cancellationToken);

    /// <summary>For files too large for memory. Nothing appears there if the content doesn't have this hash.</summary>
    Task PutAsync(string path, Stream content, long length, string contentType, BlobHash hash, CancellationToken cancellationToken);
}

/// <summary>Knows which adapter belongs to which connection. A new kind of storage is added here.</summary>
internal static class AdapterFactory
{
    public static IAdapter Create(Connection connection, HttpClient http, TimeSpan retryDelay) => connection switch
    {
        S3Connection s3 => new S3Adapter(s3, http) { RetryDelay = retryDelay },
        AzureConnection azure => new AzureAdapter(azure, http) { RetryDelay = retryDelay },
        SftpConnection sftp => new SftpAdapter(sftp) { RetryDelay = retryDelay },
        _ => throw new NotSupportedException($"There is no adapter for {connection.GetType().Name}."),
    };

    /// <summary>Null if the settings can be used, otherwise what is wrong.</summary>
    public static string? Check(Connection connection) => connection switch
    {
        S3Connection s3 => S3Adapter.Check(s3),
        AzureConnection azure => AzureAdapter.Check(azure),
        SftpConnection sftp => SftpAdapter.Check(sftp),
        _ => "Unknown type of connection.",
    };

    /// <summary>For all connections. Redirects are errors: they would carry the request to a host nobody chose.</summary>
    public static HttpClient CreateHttp() => new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        ConnectTimeout = TimeSpan.FromSeconds(10),
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
    })
    { Timeout = Timeout.InfiniteTimeSpan };

    public static string? CheckEndpoint(string? endpoint, string example) =>
        !Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) || uri.Scheme is not ("https" or "http") || uri.UserInfo.Length > 0
            || uri.AbsolutePath != "/" || uri.Query.Length > 0 || uri.Fragment.Length > 0
            ? $"The endpoint must be an address without a path, such as {example}." : null;

    public static bool IsKey(string? key) => key is { Length: > 0 and <= 512 } && key.All(ch => ch is > ' ' and < '\x7f');
}
