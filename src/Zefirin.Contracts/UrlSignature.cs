using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Zefirin.Contracts;

/// <summary>
/// How URLs are signed, for the server and for backends that sign by themselves. The signature is HMAC-SHA256, in
/// lower-case hex, with the secret of a signing key, over these lines joined by "\n":
/// zefirin-1, method, project ID (32 hex digits), "path" or "prefix", the path or prefix, expiry (Unix seconds),
/// max bytes or nothing, content type or nothing. For an older version of a file, one more line has its number.
/// For uploads that must not replace a file, two more lines follow instead: an empty one, and "new".
/// </summary>
public static class UrlSignature
{
    /// <summary>Null if this can be signed, otherwise what is wrong with it. The path is checked only for line breaks.</summary>
    public static string? Check(SignRequest request)
    {
        if (request.Method is not ("GET" or "PUT")) return "The method must be GET or PUT.";
        if (request.ExpiresIn < 1) return "expiresIn must be at least 1 second.";
        if (request.MaxLength < 0) return "maxLength can't be negative.";
        if (request.Method == "GET" && (request.MaxLength is not null || request.ContentType is not null || request.IfNew)) return "maxLength, contentType and ifNew are for PUT only.";
        if (request.Version is not null && (request.Method != "GET" || request.IsPrefix)) return "version is for GET of a single file only.";
        return HasLineBreak(request.Path) || HasLineBreak(request.ContentType) ? "The path and the content type can't contain line breaks." : null;
    }

    /// <summary>Everything from the "?" on.</summary>
    public static string Query(Guid project, string keyId, string secret, SignRequest request, DateTimeOffset expires)
    {
        var seconds = expires.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        var max = request.MaxLength?.ToString(CultureInfo.InvariantCulture);
        var version = request.Version?.ToString(CultureInfo.InvariantCulture);
        var signature = Compute(secret, project, request.Method, request.IsPrefix, request.Path, seconds, max, request.ContentType, version, request.IfNew);

        var query = new StringBuilder($"?method={request.Method}&expires={seconds}&key={Uri.EscapeDataString(keyId)}");
        if (request.IsPrefix) query.Append("&prefix=").Append(Uri.EscapeDataString(request.Path));
        if (max is not null) query.Append("&max=").Append(max);
        if (request.ContentType is not null) query.Append("&type=").Append(Uri.EscapeDataString(request.ContentType));
        if (version is not null) query.Append("&version=").Append(version);
        if (request.IfNew) query.Append("&new=1");
        return query.Append("&signature=").Append(signature).ToString();
    }

    /// <summary>None of the values may contain a line break, or it could be taken for another line.</summary>
    public static string Compute(
        string secret, Guid project, string method, bool isPrefix, string path, string expires, string? max, string? type, string? version, bool ifNew)
    {
        var text = string.Join('\n', "zefirin-1", method, project.ToString("N"), isPrefix ? "prefix" : "path", path, expires, max, type);
        if (version is not null || ifNew) text += "\n" + version;
        if (ifNew) text += "\nnew";
        return Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes(text)));
    }

    public static bool HasLineBreak(string? value) => value.AsSpan().ContainsAny('\n', '\r');
}
