using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Zefirin.Contracts;
using Zefirin.Storage;

namespace Zefirin.Server.Updates;

/// <summary>The message is fit to show.</summary>
internal sealed class UpdateException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>What a release is, in its file release.json. The signature beside it is what makes an update trustworthy.</summary>
/// <param name="Database">Formats it writes.</param>
internal sealed record ReleaseManifest(string Version, int Database, int Storage, IReadOnlyList<ReleaseFile> Files);

internal sealed record ReleaseFile(string Name, long Size, string Sha256);

internal sealed record Release(ReleaseManifest Manifest, DateTimeOffset Published, string Notes, string Url, IReadOnlyDictionary<string, string> Addresses)
{
    public ReleaseInfo Info => new(Manifest.Version, Published, Notes, Url, Manifest.Database > Database.NewestFormat || Manifest.Storage > StorageOptions.NewestFormat);

    /// <summary>The download for this computer.</summary>
    public ReleaseFile File
    {
        get
        {
            var system = Releases.System;
            return Manifest.Files.FirstOrDefault(f => f.Name == $"zefirin-{Manifest.Version}-{system}{(system.StartsWith("win", StringComparison.Ordinal) ? ".zip" : ".tar.gz")}")
                ?? throw new UpdateException($"Version {Manifest.Version} has no download for {system}.");
        }
    }
}

/// <summary>Finds new versions. Nothing of a release is used before its signature was checked, except for the notes.</summary>
internal sealed class Releases(UpdateOptions options) : IDisposable
{
    public const string ManifestName = "release.json", SignatureName = "release.json.sig";
    private const int MaxTextBytes = 1024 * 1024;

    private readonly HttpClient _http = new(new SocketsHttpHandler { ConnectTimeout = TimeSpan.FromSeconds(15), PooledConnectionIdleTimeout = TimeSpan.FromSeconds(5) })
    {
        Timeout = Timeout.InfiniteTimeSpan,
        DefaultRequestHeaders = { { "User-Agent", "Zefirin" } }, // GitHub refuses requests without one.
    };

    public static string Current { get; } = typeof(Releases).Assembly.GetName().Version!.ToString(3);

    /// <summary>Such as "linux-arm64".</summary>
    public static string System { get; } =
        $"{(OperatingSystem.IsWindows() ? "win" : OperatingSystem.IsMacOS() ? "osx" : "linux")}-{RuntimeInformation.OSArchitecture.ToString().ToLowerInvariant()}";

    public static bool IsNewer(string version, string than) => Parse(version) > Parse(than);

    /// <summary>Three numbers and nothing else, as it becomes the name of a folder.</summary>
    public static Version Parse(string version) =>
        Version.TryParse(version, out var parsed) && parsed is { Build: >= 0, Revision: < 0 } && parsed.ToString(3) == version ? parsed : throw new UpdateException("This is not a version, such as 1.2.3.");

    /// <exception cref="UpdateException">It can't be reached, or is not a genuine release.</exception>
    public async Task<Release> LatestAsync(CancellationToken cancellationToken)
    {
        if (!options.Enabled) throw new UpdateException("Updates are turned off in the settings (Zefirin:Updates:Enabled).");
        using var key = Key();
        using var patience = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        patience.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            var found = JsonSerializer.Deserialize(await TextAsync(options.Source, patience.Token), UpdateJson.Default.GitHubRelease) ?? throw new JsonException("It is empty.");
            var addresses = found.Assets.DistinctBy(a => a.Name).ToDictionary(a => a.Name, a => a.Url);
            if (!addresses.TryGetValue(ManifestName, out var manifestUrl) || !addresses.TryGetValue(SignatureName, out var signatureUrl))
                throw new UpdateException($"The newest release, {found.Tag}, is not signed, so it can't be installed from here.");
            var bytes = await TextAsync(manifestUrl, patience.Token);
            if (!IsGenuine(key, bytes, await TextAsync(signatureUrl, patience.Token)))
                throw new UpdateException($"The signature of the newest release, {found.Tag}, is wrong. Don't install it, and report this.");
            var manifest = JsonSerializer.Deserialize(bytes, UpdateJson.Default.ReleaseManifest) ?? throw new JsonException("It is empty.");
            Parse(manifest.Version);
            return new Release(manifest, found.Published, found.Notes ?? "", found.Page, addresses);
        }
        catch (Exception e) when (e is HttpRequestException or IOException or JsonException or OperationCanceledException or InvalidOperationException && !cancellationToken.IsCancellationRequested)
        {
            throw new UpdateException($"The newest version can't be found out: {(e is OperationCanceledException ? "it took too long." : e.Message)}", e);
        }
    }

    /// <summary>Downloads a file of a release and checks it. Nothing stays behind if that fails.</summary>
    public async Task DownloadAsync(Release release, ReleaseFile file, string path, CancellationToken cancellationToken)
    {
        if (!release.Addresses.TryGetValue(file.Name, out var url)) throw new UpdateException($"The release has no file {file.Name}.");
        try
        {
            using var unanswered = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            unanswered.CancelAfter(TimeSpan.FromMinutes(1));
            using var response = await _http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, unanswered.Token);
            response.EnsureSuccessStatusCode();
            await using var from = await response.Content.ReadAsStreamAsync(cancellationToken);
            await using var to = File.Create(path);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = new byte[128 * 1024];
            long length = 0;
            while (true)
            {
                using var stalled = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                stalled.CancelAfter(TimeSpan.FromMinutes(1));
                var read = await from.ReadAsync(buffer, stalled.Token);
                if (read == 0) break;
                if ((length += read) > file.Size) break;
                hash.AppendData(buffer, 0, read);
                await to.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
            }

            if (length != file.Size || !Convert.ToHexStringLower(hash.GetHashAndReset()).Equals(file.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new UpdateException($"{file.Name} is not the file that was signed.");
            to.Flush(flushToDisk: true);
        }
        catch (Exception e)
        {
            File.Delete(path);
            if (e is HttpRequestException or IOException or OperationCanceledException && !cancellationToken.IsCancellationRequested)
                throw new UpdateException($"Downloading {file.Name} failed: {(e is OperationCanceledException ? "nothing came for a minute." : e.Message)}", e);
            throw;
        }
    }

    /// <summary>The release.json for the downloads in a folder.</summary>
    public static byte[] Describe(string folder)
    {
        var files = new List<ReleaseFile>();
        foreach (var path in Directory.EnumerateFiles(folder, "zefirin-*").Order(StringComparer.Ordinal))
        {
            using var file = File.OpenRead(path);
            files.Add(new ReleaseFile(Path.GetFileName(path), file.Length, Convert.ToHexStringLower(SHA256.HashData(file))));
        }

        return JsonSerializer.SerializeToUtf8Bytes(new ReleaseManifest(Current, Database.NewestFormat, StorageOptions.NewestFormat, files), UpdateJson.Default.ReleaseManifest);
    }

    /// <param name="signature">Base64, of ECDSA with SHA-256, in DER.</param>
    private static bool IsGenuine(ECDsa key, byte[] manifest, byte[] signature)
    {
        try
        {
            return key.VerifyData(manifest, Convert.FromBase64String(global::System.Text.Encoding.ASCII.GetString(signature).Trim()), HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
        }
        catch (Exception e) when (e is FormatException or CryptographicException)
        {
            return false;
        }
    }

    private ECDsa Key()
    {
        var pem = options.PublicKey;
        if (string.IsNullOrWhiteSpace(pem))
        {
            using var resource = typeof(Releases).Assembly.GetManifestResourceStream("release-key.pem")
                ?? throw new UpdateException("This build has no key to check new versions with, so it can't update itself.");
            pem = new StreamReader(resource).ReadToEnd();
        }

        var key = ECDsa.Create();
        try
        {
            key.ImportFromPem(pem);
            return key;
        }
        catch (Exception e) when (e is ArgumentException or CryptographicException)
        {
            key.Dispose();
            throw new UpdateException("Zefirin:Updates:PublicKey is not a public key in PEM.", e);
        }
    }

    private async Task<byte[]> TextAsync(string url, CancellationToken cancellationToken)
    {
        using var response = await _http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        response.EnsureSuccessStatusCode();
        await response.Content.LoadIntoBufferAsync(MaxTextBytes, cancellationToken);
        return await response.Content.ReadAsByteArrayAsync(cancellationToken);
    }

    public void Dispose() => _http.Dispose();
}

internal sealed record GitHubRelease(
    [property: JsonPropertyName("tag_name")] string Tag, [property: JsonPropertyName("html_url")] string Page, [property: JsonPropertyName("body")] string? Notes,
    [property: JsonPropertyName("published_at")] DateTimeOffset Published, [property: JsonPropertyName("assets")] IReadOnlyList<GitHubAsset> Assets);

internal sealed record GitHubAsset([property: JsonPropertyName("name")] string Name, [property: JsonPropertyName("browser_download_url")] string Url);

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, WriteIndented = true, UseStringEnumConverter = true)]
[JsonSerializable(typeof(GitHubRelease))]
[JsonSerializable(typeof(ReleaseManifest))]
[JsonSerializable(typeof(UpdateStatus))]
[JsonSerializable(typeof(Dictionary<string, JsonElement>))]
internal sealed partial class UpdateJson : JsonSerializerContext;
