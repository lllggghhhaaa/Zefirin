namespace Zefirin.Storage;

/// <summary>What a project may store; null means no limit.</summary>
/// <param name="Bytes">Of content before compression, including the parts of unfinished uploads.</param>
public sealed record Quota(long? Bytes = null, long? Files = null);

/// <summary>
/// Room held for data on its way in, so that writes at the same time can't exceed a quota together. Whatever is
/// not used is given back at the end.
/// </summary>
internal sealed class Reservation(ProjectIndex index) : IDisposable
{
    // Both belong to the index and change under its lock.
    public long Bytes { get; set; }

    public int Files { get; set; }

    /// <summary>Changes the reservation, or throws if it would grow beyond the quota.</summary>
    /// <param name="replaced">The file that will be replaced: its room becomes free again.</param>
    /// <param name="whole">Bytes is the size of the whole file. If that isn't larger than the replaced one, it always fits.</param>
    public void Resize(Quota? quota, long bytes, FileEntry? replaced, bool whole = true) => index.Reserve(this, quota, bytes, replaced, whole);

    public void Dispose() => index.Release(this);
}
