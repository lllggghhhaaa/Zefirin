using System.Net;

namespace Zefirin.Server.Updates;

/// <summary>How to reach the server from the same computer, going by its settings.</summary>
internal static class LocalServer
{
    public static Uri AddressIn(IConfiguration settings)
    {
        var url = (settings["Urls"] ?? "http://127.0.0.1:5000").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault() ?? "";
        // These stand for all addresses, and are none themselves.
        url = url.Replace("//*", "//127.0.0.1", StringComparison.Ordinal).Replace("//+", "//127.0.0.1", StringComparison.Ordinal).Replace("//0.0.0.0", "//127.0.0.1", StringComparison.Ordinal).Replace("//[::]", "//[::1]", StringComparison.Ordinal);
        return Uri.TryCreate(url, UriKind.Absolute, out var address) ? address : throw new UpdateException($"\"Urls\" in the settings is not an address: {url}");
    }

    /// <param name="host">What the server takes itself for, if it only answers to certain names.</param>
    public static HttpClient Client(Uri address, string? host = null)
    {
        // It is this computer, where the certificate is for the server's public name.
        var http = new HttpClient(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false, SslOptions = { RemoteCertificateValidationCallback = (_, _, _, _) => true } })
        {
            BaseAddress = address,
            Timeout = TimeSpan.FromSeconds(60),
        };
        if (host is not null) http.DefaultRequestHeaders.Host = host;
        return http;
    }

    /// <summary>A name the server answers to; null if any will do.</summary>
    public static string? HostIn(IConfiguration settings) =>
        settings["AllowedHosts"] is { Length: > 0 } hosts && hosts != "*" ? hosts.Split(';')[0].Replace("*.", "local.", StringComparison.Ordinal) : null;

    /// <summary>Whether something answers there already.</summary>
    public static bool IsTaken(int port)
    {
        try
        {
            using var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, port);
            listener.Start();
            return false;
        }
        catch (System.Net.Sockets.SocketException)
        {
            return true;
        }
    }
}
