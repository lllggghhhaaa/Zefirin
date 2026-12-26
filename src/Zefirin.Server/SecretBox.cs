using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace Zefirin.Server;

/// <summary>
/// Encrypts the secrets in the catalog with a key that is not kept beside it, so that a copy of the metadata folder
/// gives nobody access to connected storages. Everything else stays readable: should the key get lost, only the
/// secrets are.
/// </summary>
internal sealed class SecretBox
{
    public const int MinKeyLength = 32;
    private const string Prefix = "enc1:";

    // Of all types in the catalog. A test looks for secrets that are missing here.
    private static readonly HashSet<string> Names = ["Secret", "Token", "SecretAccessKey", "AccountKey", "Password", "PrivateKey"];

    private readonly byte[]? _key;
    private readonly byte[]? _oldKey;

    /// <param name="key">Null keeps secrets as they are.</param>
    /// <param name="oldKey">Only for reading, while changing to another key or to none.</param>
    public SecretBox(string? key, string? oldKey = null)
    {
        if (key is { Length: > 0 and < MinKeyLength } || oldKey is { Length: > 0 and < MinKeyLength })
            throw new ArgumentException($"SecretsKey must have at least {MinKeyLength} random characters.");
        (_key, _oldKey) = (Derive(key), Derive(oldKey));
    }

    /// <summary>Tells whether the key is still the same, without giving it away. Empty without a key.</summary>
    public string KeyId => _key is null ? "" : Convert.ToHexStringLower(HKDF.DeriveKey(HashAlgorithmName.SHA256, _key, 8, info: "zefirin key id"u8.ToArray()));

    private static byte[]? Derive(string? key) =>
        string.IsNullOrEmpty(key) ? null : HKDF.DeriveKey(HashAlgorithmName.SHA256, Encoding.UTF8.GetBytes(key), 32, info: "zefirin secrets"u8.ToArray());

    public JsonNode Lock(JsonNode node) => _key is null ? node : Change(node, text => text.StartsWith(Prefix, StringComparison.Ordinal) ? text : Encrypt(text, _key));

    /// <exception cref="CryptographicException">The key is missing or another one.</exception>
    public JsonNode Unlock(JsonNode node) => Change(node, text => text.StartsWith(Prefix, StringComparison.Ordinal) ? Decrypt(text) : text);

    private static JsonNode Change(JsonNode node, Func<string, string> change)
    {
        if (node is JsonArray list)
        {
            foreach (var item in list) if (item is not null) Change(item, change);
        }
        else if (node is JsonObject all)
        {
            foreach (var (name, value) in all.ToList())
            {
                if (value is JsonValue text && Names.Contains(name, StringComparer.OrdinalIgnoreCase) && text.TryGetValue<string>(out var secret)) all[name] = change(secret);
                else if (value is not null) Change(value, change);
            }
        }

        return node;
    }

    private static string Encrypt(string text, byte[] key)
    {
        var data = Encoding.UTF8.GetBytes(text);
        var result = new byte[12 + data.Length + 16];
        RandomNumberGenerator.Fill(result.AsSpan(0, 12));
        using var aes = new AesGcm(key, 16);
        aes.Encrypt(result.AsSpan(0, 12), data, result.AsSpan(12, data.Length), result.AsSpan(12 + data.Length));
        return Prefix + Convert.ToBase64String(result);
    }

    private string Decrypt(string text)
    {
        foreach (var key in new[] { _key, _oldKey })
        {
            if (key is null) continue;
            try
            {
                var bytes = Convert.FromBase64String(text[Prefix.Length..]);
                if (bytes.Length < 28) break;
                var data = new byte[bytes.Length - 28];
                using var aes = new AesGcm(key, 16);
                aes.Decrypt(bytes.AsSpan(0, 12), bytes.AsSpan(12, data.Length), bytes.AsSpan(12 + data.Length), data);
                return Encoding.UTF8.GetString(data);
            }
            catch (Exception e) when (e is AuthenticationTagMismatchException or FormatException)
            {
                // Perhaps the other one.
            }
        }

        throw new CryptographicException(_key is null && _oldKey is null
            ? "The secrets are encrypted. Set Zefirin:SecretsKey to the key they were encrypted with."
            : "The secrets were encrypted with another key than Zefirin:SecretsKey. Set the old one as Zefirin:OldSecretsKey to change it.");
    }
}
