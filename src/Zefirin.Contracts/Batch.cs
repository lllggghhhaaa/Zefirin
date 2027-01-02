namespace Zefirin.Contracts;

/// <summary>What happens to the metadata of photos and videos when they are stored. Pictures and sound never change.</summary>
public enum MetadataHandling
{
    /// <summary>Where it was made, serial numbers and the owner's name are removed.</summary>
    RemovePrivate,
    /// <summary>All that isn't needed to show it is removed.</summary>
    RemoveAll,
    /// <summary>It stays exactly as it was sent.</summary>
    Keep,
}

/// <summary>What may be uploaded under a path. Of several that fit, only the one with the longest prefix counts.</summary>
/// <param name="Prefix">For files whose path starts with this; for all if empty.</param>
/// <param name="MaxFileBytes">Largest file.</param>
/// <param name="ContentTypes">Allowed types, such as "image/png" or "image/*". All if null.</param>
/// <param name="WriteOnce">Files can't be replaced or deleted, except with a key of scope Admin.</param>
/// <param name="Metadata">Of photos and videos. RemovePrivate if null.</param>
public sealed record PathRule(string Prefix, long? MaxFileBytes = null, IReadOnlyList<string>? ContentTypes = null, bool WriteOnce = false,
    MetadataHandling? Metadata = null);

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
/// <param name="Sha256">Put: the hash of the content. Without Data, a file of the project with that content is used; if there is none, the result is 404.</param>
public sealed record BatchOperation(BatchAction Action, string Path, string? To = null, byte[]? Data = null, string? ContentType = null, bool IfNew = false, string? IfSha256 = null,
    string? Sha256 = null);

/// <param name="Operations">Up to 1,000, done in any order. A path that is changed may appear only once.</param>
public sealed record BatchRequest(IReadOnlyList<BatchOperation> Operations);

/// <param name="Status">What the single request would have answered, e.g. 200, 404 or 412.</param>
/// <param name="File">The file that is there now.</param>
public sealed record BatchResult(int Status, FileInfo? File = null, string? Error = null, string? Message = null);

/// <param name="Results">One for each operation, in their order.</param>
public sealed record BatchResponse(IReadOnlyList<BatchResult> Results);

/// <summary>Does something with every file in a folder and its subfolders.</summary>
/// <param name="Action">Delete, Copy or Move.</param>
/// <param name="Path">The folder, ending in "/".</param>
/// <param name="To">Copy and Move: the new folder, ending in "/", or "" for the top of the project.</param>
/// <param name="IfNew">Copy and Move: files that are there already stay, and are reported as problems. Otherwise they are replaced.</param>
/// <param name="DryRun">Only counts the files.</param>
/// <param name="Cursor">Next of the last answer.</param>
public sealed record FolderRequest(BatchAction Action, string Path, string? To = null, bool IfNew = false, bool DryRun = false, string? Cursor = null);

/// <param name="Files">How many it was done with, in this request.</param>
/// <param name="Bytes">Their size.</param>
/// <param name="Failed">How many stay as they were.</param>
/// <param name="Problems">Why; at most 100 of them.</param>
/// <param name="Next">There is more to do: send the same request with this as Cursor. Null at the end.</param>
public sealed record FolderResult(long Files, long Bytes, long Failed, IReadOnlyList<FolderProblem> Problems, string? Next = null);

public sealed record FolderProblem(string Path, int Status, string Error, string Message);
