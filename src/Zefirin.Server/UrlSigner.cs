using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Zefirin.Contracts;

namespace Zefirin.Server;

/// <summary>What a signed URL allows.</summary>
/// <param name="IfNew">Only an upload to a path that has no file.</param>
public sealed record SignedAccess(Project Project, string Method, long? MaxLength, string? ContentType, bool IfNew);

/// <summary>Creates and checks signed URLs. UrlSignature describes the signature.</summary>
public static class UrlSigner
{
    /// <summary>
    /// Stands in for the method in URLs for the parts of one upload, whose path is "upload ID/part number". It can't
    /// be asked for in a SignRequest, so nothing else can be mistaken for it.
    /// </summary>
    public const string PartMethod = "PART";

    public static string Query(Project project, SigningKey key, SignRequest request, DateTimeOffset expires) =>
        UrlSignature.Query(project.Id, key.Id, key.Secret, request, expires);

    /// <summary>Null if the URL is not valid, has expired or was made for something else.</summary>
    public static SignedAccess? Verify(Project? project, string method, string path, IQueryCollection query)
    {
        if (project is null) return null;
        if (HttpMethods.IsHead(method)) method = "GET";
        if (query["method"] != method) return null;

        string? prefix = query["prefix"], seconds = query["expires"], max = query["max"], type = query["type"], version = query["version"], onlyNew = query["new"], signature = query["signature"];
        if (prefix is not null && !path.StartsWith(prefix, StringComparison.Ordinal)) return null;
        // With a line break in it, one value could pass for two others that were signed.
        if (UrlSignature.HasLineBreak(prefix ?? path) || UrlSignature.HasLineBreak(type)) return null;
        if (!long.TryParse(seconds, NumberStyles.None, CultureInfo.InvariantCulture, out var expires)) return null;
        if (expires < DateTimeOffset.UtcNow.ToUnixTimeSeconds()) return null;
        long maxLength = 0;
        if (max is not null && !long.TryParse(max, NumberStyles.None, CultureInfo.InvariantCulture, out maxLength)) return null;
        if (version is not null && !ulong.TryParse(version, NumberStyles.None, CultureInfo.InvariantCulture, out _)) return null;
        if (onlyNew is not (null or "1")) return null;

        var keyId = query["key"].ToString();
        if (signature is null || project.SigningKeys.FirstOrDefault(k => k.Id == keyId) is not { } key) return null;

        var expected = UrlSignature.Compute(key.Secret, project.Id, method, prefix is not null, prefix ?? path, seconds, max, type, version, onlyNew is not null);
        return CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(expected), Encoding.UTF8.GetBytes(signature))
            ? new SignedAccess(project, method, max is null ? null : maxLength, type, onlyNew is not null)
            : null;
    }
}
