using System.Text;
using System.Text.RegularExpressions;

namespace Zefirin.Server;

internal static partial class Validation
{
    // Not $, which would also allow a line break at the end.
    [GeneratedRegex(@"^[a-z0-9]([a-z0-9-]{0,61}[a-z0-9])?\z")]
    private static partial Regex SlugPattern { get; }

    public static bool IsSlug(string? slug) => slug is not null && SlugPattern.IsMatch(slug);

    /// <summary>The path as it appears in an address.</summary>
    public static string EscapePath(string path) => string.Join('/', path.Split('/').Select(Uri.EscapeDataString));

    /// <summary>Null if the path is fine, otherwise what is wrong with it.</summary>
    public static string? CheckPath(string? path)
    {
        if (string.IsNullOrEmpty(path)) return "The path is empty.";
        if (path.Split('/').Any(part => part is "" or "." or "..")) return "The path has an empty, '.' or '..' part.";
        return CheckPrefix(path);
    }

    /// <summary>Like CheckPath, for the start of a path.</summary>
    public static string? CheckPrefix(string prefix)
    {
        if (prefix.StartsWith('/')) return "Paths don't start with '/'.";
        // The server leaves %2F encoded, so such a name would have two spellings.
        if (prefix.Contains("%2F", StringComparison.OrdinalIgnoreCase)) return "The path contains an encoded slash.";
        if (prefix.Any(c => char.IsControl(c) || c is '\\' or '\uffff' or '\ufffd')) return "The path contains a character that is not allowed.";
        return Encoding.UTF8.GetByteCount(prefix) > 1024 ? "The path is longer than 1,024 bytes." : null;
    }

    public static bool IsContentType(string type) => type.Length <= 255 && type.Contains('/') && type.All(c => c is >= ' ' and < '\x7f');
}
