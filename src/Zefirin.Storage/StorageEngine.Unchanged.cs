using System.Buffers;
using System.Security.Cryptography;

namespace Zefirin.Storage;

/// <summary>Uploads of what a path has already. They need no writing.</summary>
public sealed partial class StorageEngine
{
    // Before the body is read, the stored file is, and the client waits for that.
    private const long MaxCheckedBeforeUpload = 1024L * 1024 * 1024;

    private static bool IsSame(FileEntry? current, BlobHash hash, string contentType) =>
        current is { IsCold: false } && current.Hash == hash && current.ContentType == contentType;

    /// <summary>The current file if it is the same and in good order, otherwise null.</summary>
    /// <param name="check">False if its copies were just read.</param>
    private async ValueTask<FileEntry?> KeepUnchangedAsync(ProjectIndex index, Guid project, string path, string contentType, BlobHash hash, PutOptions options, bool check = true)
    {
        var pathLock = PathLock(project, path);
        await pathLock.WaitAsync();
        try
        {
            if (index.Dropped) throw ProjectDeleted();
            var current = index.Find(path);
            options.Precondition.Check(current);
            if (!IsSame(current, hash, contentType) || check && !await HasGoodCopiesAsync(project, current!)) return null;
            try
            {
                Changed?.Invoke(project, current!, current); // Someone may wait for the message that it is there.
            }
            catch (Exception e)
            {
                _onProblem?.Invoke($"Reporting the upload of '{path}' failed.", e);
            }

            return current;
        }
        finally
        {
            pathLock.Release();
        }
    }

    // Uploading a damaged file again must repair it.
    private async ValueTask<bool> HasGoodCopiesAsync(Guid project, FileEntry entry)
    {
        foreach (var location in entry.Locations)
            if (!location.Drive.Healthy || await IsIntactAsync(project, entry, location, null) != true) return false;
        return true;
    }

    /// <summary>
    /// For a large upload whose hash is known beforehand: if the path has that content, the upload is only read and
    /// compared. Null if it must be stored; then nothing of it was read.
    /// </summary>
    private async Task<(FileEntry, bool)?> PutUnchangedAsync(
        ProjectIndex index, Guid project, string path, string contentType, ReadOnlyMemory<byte> start, Stream content, PutOptions options, BlobHash expected, CancellationToken cancellationToken)
    {
        if (index.Find(path) is not { IsExternal: true, Length: <= MaxCheckedBeforeUpload } kept || kept.IsCold || (kept.Hash != expected && kept.SentHash != expected)) return null;
        if (kept.IsConverted && options.AcceptConverted) contentType = kept.ContentType;
        if (kept.ContentType != contentType) return null;

        // Another upload may replace it meanwhile. Held, its data can still be used for this one.
        var held = kept.Locations.Select(l => l.Drive).Where(d => d.TryHold(kept.ExternalId)).ToList();
        try
        {
            if (held.Count < kept.Locations.Length || !await IsResultAsync(project, kept, expected, options.Metadata) || !await HasGoodCopiesAsync(project, kept)) return null;

            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            sha.AppendData(start.Span);
            long length = start.Length;
            var buffer = ArrayPool<byte>.Shared.Rent(SmallUploadBuffer);
            try
            {
                while (await content.ReadAsync(buffer, cancellationToken) is > 0 and var read)
                {
                    if ((length += read) > options.MaxLength) throw TooLarge(options);
                    sha.AppendData(buffer, 0, read);
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }

            CheckHash(BlobHash.Read(sha.GetHashAndReset()), options);
            if (await KeepUnchangedAsync(index, project, path, contentType, kept.Hash, options, check: false) is { } same) return (same, false);
            return await CommitAsync(index, held, options, ToRecord(project, kept) with { Time = DateTimeOffset.UtcNow, Generation = 0, RestoredFrom = 0, SentHash = OtherThan(kept.Hash, options.SentHash ?? expected) }, default);
        }
        finally
        {
            foreach (var drive in held) drive.Release(project, kept.ExternalId);
        }
    }
}
