namespace Zefirin.Contracts;

/// <summary>What may be uploaded under a path. Of several that fit, only the one with the longest prefix counts.</summary>
/// <param name="Prefix">For files whose path starts with this; for all if empty.</param>
/// <param name="MaxFileBytes">Largest file.</param>
/// <param name="ContentTypes">Allowed types, such as "image/png" or "image/*". All if null.</param>
/// <param name="WriteOnce">Files can't be replaced or deleted, except with a key of scope Admin.</param>
public sealed record PathRule(string Prefix, long? MaxFileBytes = null, IReadOnlyList<string>? ContentTypes = null, bool WriteOnce = false);

public enum BatchAction
{
    Info,
    /// <summary>Stores Data. For small files; large ones are better sent on their own.</summary>
    Put,
    Delete,
    /// <summary>To another path of the project.</summary>
    Copy,
    Move,
}

/// <param name="To">Copy and Move: the new path.</param>
/// <param name="Data">Put: the content; Base64 in JSON.</param>
/// <param name="ContentType">Put only.</param>
/// <param name="IfNew">Put, Copy and Move: fails if there is a file already.</param>
/// <param name="IfSha256">Fails if the file at Path has another content.</param>
public sealed record BatchOperation(BatchAction Action, string Path, string? To = null, byte[]? Data = null, string? ContentType = null, bool IfNew = false, string? IfSha256 = null);

/// <param name="Operations">Up to 1,000, done in any order. A path that is changed may appear only once.</param>
public sealed record BatchRequest(IReadOnlyList<BatchOperation> Operations);

/// <param name="Status">What the single request would have answered, e.g. 200, 404 or 412.</param>
/// <param name="File">The file that is there now.</param>
public sealed record BatchResult(int Status, FileInfo? File = null, string? Error = null, string? Message = null);

/// <param name="Results">One for each operation, in their order.</param>
public sealed record BatchResponse(IReadOnlyList<BatchResult> Results);
