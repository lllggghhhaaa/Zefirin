namespace Zefirin.Storage;

public enum StorageError
{
    PreconditionFailed,
    TooLarge,
    /// <summary>The project has reached its limit.</summary>
    QuotaExceeded,
    HashMismatch,
    ProjectDeleted,
    /// <summary>There is no such upload, or it was completed, canceled or has expired.</summary>
    UploadNotFound,
    /// <summary>The parts sent so far do not make up a file.</summary>
    UploadIncomplete,
    /// <summary>No drive can take writes: all are full or have failed.</summary>
    Unavailable,
    /// <summary>Stored data does not match its checksum.</summary>
    Corrupt,
}

public sealed class StorageException(StorageError error, string message, Exception? inner = null) : Exception(message, inner)
{
    public StorageError Error { get; } = error;
}
