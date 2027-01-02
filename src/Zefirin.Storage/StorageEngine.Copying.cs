using System.Runtime.InteropServices;

namespace Zefirin.Storage;

/// <summary>
/// Files whose content is in the project already: copied, moved, or uploaded once more. Their data is not written
/// again: a large file is used by both paths, as after deduplication, and a small one is copied as it is stored.
/// </summary>
public sealed partial class StorageEngine
{
    /// <summary>Smaller files are not found by their hash: sending them takes no longer than asking.</summary>
    public const int MinKnownLength = 64 * 1024;

    /// <summary>Copies a file to another path. Null if there is none.</summary>
    /// <param name="options">For the new path.</param>
    /// <param name="source">What must hold for the file that is copied.</param>
    public async Task<(FileEntry Entry, bool Created)?> CopyFileAsync(
        Guid project, string path, string to, PutOptions? options = null, Precondition? source = null, CancellationToken cancellationToken = default) =>
        await CopyFileAsync(project, path, to, options ?? new PutOptions(), source, _options.Deduplicate, cancellationToken) is var (copy, created, _) ? (copy, created) : null;

    /// <summary>
    /// Gives a file another path. Null if there is none. If the file is replaced meanwhile, the new one stays. After a
    /// crash in between, both paths have the file.
    /// </summary>
    public async Task<(FileEntry Entry, bool Created)?> MoveFileAsync(
        Guid project, string path, string to, PutOptions? options = null, Precondition? source = null, CancellationToken cancellationToken = default)
    {
        options ??= new PutOptions();
        if (Find(project, path) is not { } file) return null;
        // It is there twice only for a moment, so a full project can still be tidied up.
        if (path != to && options.Quota is { } quota)
            options = options with { Quota = new Quota(quota.Bytes is { } bytes ? bytes + Math.Min(file.Length, long.MaxValue - bytes) : null, quota.Files is { } files and < long.MaxValue ? files + 1 : quota.Files) };
        if (await CopyFileAsync(project, path, to, options, source, share: true, cancellationToken) is not var (copy, created, from)) return null;
        if (path == to) return (copy, created);
        try
        {
            await DeleteAsync(project, path, new Precondition(false, [from]));
        }
        catch (StorageException e) when (e.Error == StorageError.PreconditionFailed)
        {
        }

        return (copy, created);
    }

    /// <summary>
    /// Stores a file of which only the hash is known, if the project has its content. Null if it must be uploaded:
    /// also if the only file with it is small, very large, damaged or in cold storage.
    /// </summary>
    /// <param name="within">Only files under this prefix are looked at. Who knows a hash must not get a file they may not read.</param>
    public async Task<(FileEntry Entry, bool Created)?> PutKnownAsync(Guid project, string path, string contentType, BlobHash hash, PutOptions? options = null, string within = "")
    {
        options ??= new PutOptions();
        var index = Index(project);
        options.Precondition.Check(index.Find(path));
        if (!_options.Deduplicate) return null;

        // The client may delete its own copy after this, so what is here must be good. Reading a very large file would keep it waiting for too long.
        // One from which something was removed is not what the client has, unless the same would be removed from that.
        var candidates = index.WithContent(hash).Where(f => (f.Hash == hash || (f.IsConverted ? options.AcceptConverted : options.Metadata != MetadataRemoval.None)) && f is { IsCold: false, Length: <= MaxCheckedBeforeUpload } && f.Path.StartsWith(within, StringComparison.Ordinal))
            .DistinctBy(f => f.IsExternal ? f.ExternalId.ToString() : f.Path).Take(3);
        foreach (var file in candidates)
        {
            if (file.Length > options.MaxLength) throw TooLarge(options);
            if (await HasGoodCopiesAsync(project, file) && await LinkAsync(index, project, file, path, file.IsConverted ? file.ContentType : contentType, hash, options) is { } stored) return stored;
        }

        return null;
    }

    /// <returns>Also the hash of what was copied.</returns>
    private async Task<(FileEntry Entry, bool Created, BlobHash From)?> CopyFileAsync(
        Guid project, string path, string to, PutOptions options, Precondition? source, bool share, CancellationToken cancellationToken)
    {
        var index = Index(project);
        for (var attempt = 0; ; attempt++)
        {
            if (index.Find(path) is not { } file) return null;
            source?.Check(file);
            if (file.Length > options.MaxLength) throw TooLarge(options);
            if (path == to)
            {
                options.Precondition.Check(file);
                return (file, false, file.Hash);
            }

            // Not where a cold file is: what isn't needed there is deleted, and that doesn't know of files on the move.
            if (!file.IsCold && (share || !file.IsExternal))
            {
                if (await LinkAsync(index, project, file, to, file.ContentType, file.SentHash, options) is var (linked, isNew)) return (linked, isNew, file.Hash);
                if (attempt < 3 && !IsKnown(project, file)) continue; // Changed or moved meanwhile.
            }

            if (await OpenAsync(project, path, cancellationToken: cancellationToken) is not { } content) return null;
            await using var stream = content.Stream ?? (MemoryMarshal.TryGetArray(content.Bytes, out var bytes)
                ? new MemoryStream(bytes.Array!, bytes.Offset, bytes.Count, writable: false) : new MemoryStream(content.Bytes.ToArray()));
            source?.Check(content.Entry);
            var (entry, created) = await PutAsync(project, to, content.Entry.ContentType, stream, options with { ExpectedHash = content.Entry.Hash, SentHash = content.Entry.SentHash }, cancellationToken);
            return (entry, created, content.Entry.Hash);
        }
    }

    /// <summary>Stores the content of a file under another path too. Null if the file is gone, or no drive that has it can be written to.</summary>
    /// <param name="sent">The hash that the content was sent with.</param>
    private async Task<(FileEntry Entry, bool Created)?> LinkAsync(ProjectIndex index, Guid project, FileEntry file, string to, string contentType, BlobHash sent, PutOptions options)
    {
        var current = index.Find(to);
        options.Precondition.Check(current);
        if (options.Metadata != MetadataRemoval.None)
        {
            if (await OpenAsync(project, file.Path, version: file.Version) is not { } content) return null;
            await using var stream = content.Stream ?? new MemoryStream(content.Bytes.ToArray());
            if (await ScanAsync(content, options.Metadata) is { Patches.Count: > 0 })
            {
                stream.Position = 0;
                return await PutAsync(project, to, contentType, stream, options with { ExpectedHash = file.Hash, SentHash = sent });
            }
        }

        if (options.SkipUnchanged && IsSame(current, file.Hash, contentType))
        {
            var shared = file.IsExternal && current!.ExternalId == file.ExternalId;
            if ((shared || file.Length <= MaxCheckedBeforeUpload) && await KeepUnchangedAsync(index, project, to, contentType, file.Hash, options, check: !shared) is { } same) return (same, false);
        }

        var record = ToRecord(project, file) with { Path = to, ContentType = contentType, Time = DateTimeOffset.UtcNow, Generation = 0, RestoredFrom = 0, SentHash = OtherThan(file.Hash, sent) };
        if (!file.IsExternal)
        {
            byte[] data;
            try
            {
                data = await ReadStoredAsync(index, file);
            }
            catch (StorageException) when (!IsKnown(project, file))
            {
                return null;
            }

            return await CommitAsync(index, PickDrives(data.Length), options, record, data);
        }

        // Held, it stays even if its own path is deleted at this moment. Should a copy be missing, it follows later.
        var held = file.Locations.Select(l => l.Drive).Where(d => d.Healthy && d.TryHold(file.ExternalId)).ToList();
        try
        {
            return held.Count == 0 ? null : await CommitAsync(index, held, options, record, default);
        }
        finally
        {
            foreach (var drive in held) drive.Release(project, file.ExternalId);
        }
    }
}
