using Zefirin.Client;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>For AddZefirin. The names fit a section of the app's configuration.</summary>
public sealed class ZefirinOptions
{
    /// <summary>Address at which this app reaches the server.</summary>
    public string? Url { get; set; }

    /// <summary>Address at which others reach it, for signed URLs. Url if null.</summary>
    public string? PublicUrl { get; set; }

    /// <summary>The project's slug.</summary>
    public string? Project { get; set; }

    /// <summary>An API key of the project. The scope Write is enough if there is a signing key.</summary>
    public string? Key { get; set; }

    /// <summary>With SigningKeySecret, URLs are signed here, without asking the server.</summary>
    public string? SigningKeyId { get; set; }

    public string? SigningKeySecret { get; set; }

    /// <summary>Only needed to sign with a key that is limited to a prefix, see ZefirinProject.ProjectId.</summary>
    public Guid? ProjectId { get; set; }

    /// <summary>Sends the requests, e.g. through a proxy. Null for the usual way.</summary>
    public HttpMessageHandler? Handler { get; set; }
}

public static class ZefirinServices
{
    /// <summary>Adds a ZefirinProject that the whole app shares. Fails at once if a setting is missing or not valid.</summary>
    public static IServiceCollection AddZefirin(this IServiceCollection services, Action<ZefirinOptions> configure)
    {
        var options = new ZefirinOptions();
        configure(options);

        var url = Address(options.Url, nameof(options.Url)) ?? throw Missing(nameof(options.Url));
        var publicUrl = Address(options.PublicUrl, nameof(options.PublicUrl));
        var project = options.Project is { Length: > 0 } slug ? slug : throw Missing(nameof(options.Project));
        var key = options.Key is { Length: > 0 } secret ? secret : throw Missing(nameof(options.Key));
        var signingKey = (options.SigningKeyId, options.SigningKeySecret) switch
        {
            (null or "", null or "") => null,
            (null or "", _) => throw Missing(nameof(options.SigningKeyId)),
            (_, null or "") => throw Missing(nameof(options.SigningKeySecret)),
            var (id, signingSecret) => new UrlSigningKey(id, signingSecret),
        };

        return services.AddSingleton(_ =>
        {
            // One client for the life of the app; new connections now and then notice when the server's address changes.
            var http = new HttpClient(options.Handler ?? new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5), UseCookies = false }) { BaseAddress = url };
            return new ZefirinProject(http, project, key) { SigningKey = signingKey, PublicUrl = publicUrl, ProjectId = options.ProjectId };
        });
    }

    // Without the slash, the last part of a path would be cut off.
    private static Uri? Address(string? value, string name) => string.IsNullOrEmpty(value) ? null
        : Uri.TryCreate(value.TrimEnd('/') + "/", UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" ? uri
        : throw new ArgumentException($"Zefirin: {name} must be an address that starts with http:// or https://.");

    private static ArgumentException Missing(string name) => new($"Zefirin: {name} is not set.");
}
