using System.Buffers;
using System.Collections.Concurrent;

namespace Zefirin.Storage;

/// <summary>Uploads in parts, which can continue after an interruption.</summary>
public sealed partial class StorageEngine
{
    private readonly ConcurrentDictionary<Guid, Upload> _uploads = new();

    /// <param name="expectedLength">If known, only drives with that much room are used.</param>
    public UploadInfo CreateUpload(Guid project, string path, string contentType, long partSize, long expectedLength = 0, Quota? quota = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(partSize, 1);
        var index = Index(project);
        using (var room = new Reservation(index)) room.Resize(quota, expectedLength, index.Find(path)); // Fails early; what counts are the parts.
        var info = new UploadInfo(Guid.CreateVersion7(), project, path, contentType, partSize, DateTimeOffset.UtcNow);
        var upload = Storage.Upload.Create(PickDrives(expectedLength)[0], info);
        upload.Attach(index);
        _uploads[info.Id] = upload;
        NoteInUse(upload.Drive);
        if (!index.Dropped) return info;

        // The project was deleted meanwhile, perhaps too early to notice this upload.
        if (_uploads.TryRemove(info.Id, out _)) upload.Delete();
        throw ProjectDeleted();
    }

    public UploadInfo? FindUpload(Guid project, Guid id) => _uploads.GetValueOrDefault(id) is { } upload && upload.Project == project ? upload.Info : null;

    public IReadOnlyList<UploadInfo> Uploads(Guid project) =>
        [.. _uploads.Values.Where(u => u.Project == project).Select(u => u.Info).OrderBy(u => u.Id)];

    /// <summary>The parts that are safely stored, in order.</summary>
    public IReadOnlyList<UploadPart> UploadParts(Guid project, Guid id) => Upload(project, id).Parts;

    /// <summary>Stores a part, replacing an earlier one with the same number. Parts can come in any order and at the same time.</summary>
    /// <param name="maxLength">Limit for the whole file.</param>
    public async Task<UploadPart> PutPartAsync(
        Guid project, Guid id, int number, Stream content, long maxLength = long.MaxValue, Quota? quota = null, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(number, 1);
        var upload = Upload(project, id);
        var index = Index(project);
        var start = (number - 1) * upload.Info.PartSize;
        var limit = Math.Min(upload.Info.PartSize, maxLength - start);
        if (limit <= 0) throw PartTooLarge();
        var callers = cancellationToken;
        using var ending = CancellationTokenSource.CreateLinkedTokenSource(callers, upload.Removing.Token);

        var partLock = upload.LockOf(number);
        await partLock.WaitAsync(cancellationToken);
        cancellationToken = ending.Token;
        var buffer = ArrayPool<byte>.Shared.Rent(CopyBufferSize);
        using var reservation = new Reservation(index);
        try
        {
            if (upload.Finished) throw UploadNotFound();
            upload.ForgetPart(number);

            long length = 0;
            uint crc = 0;
            var read = await content.ReadAtLeastAsync(buffer.AsMemory(0, CopyBufferSize), CopyBufferSize, throwOnEndOfStream: false, cancellationToken);
            if (read > 0 && (upload.Packed ?? ShouldPack(upload, buffer.AsSpan(0, read))))
            {
                var packed = await StorePackedAsync(upload, number, buffer.AsMemory(0, read), content, received =>
                {
                    if (received > limit) throw PartTooLarge();
                    reservation.Resize(quota, received, index.Find(upload.Info.Path), whole: false);
                }, cancellationToken);
                try
                {
                    await FlushAsync(upload);
                    upload.AddPart(packed, reservation);
                    return packed;
                }
                catch
                {
                    upload.Free(packed.Chunks!);
                    throw;
                }
            }

            for (; read > 0; read = await content.ReadAtLeastAsync(buffer.AsMemory(0, CopyBufferSize), CopyBufferSize, throwOnEndOfStream: false, cancellationToken))
            {
                if (length + read > limit) throw PartTooLarge(); // Before it could run into the next part.
                reservation.Resize(quota, length + read, index.Find(upload.Info.Path), whole: false);
                crc = Crc32C.Continue(crc, buffer.AsSpan(0, read));
                await RandomAccess.WriteAsync(upload.Data, buffer.AsMemory(0, read), start + length, cancellationToken);
                length += read;
            }

            if (length == 0) throw new StorageException(StorageError.UploadIncomplete, "The part is empty.");
            await FlushAsync(upload);
            var part = new UploadPart(number, length, crc);
            upload.AddPart(part, reservation);
            return part;
        }
        catch (OperationCanceledException) when (upload.Removing.IsCancellationRequested && !callers.IsCancellationRequested)
        {
            throw UploadNotFound();
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
            partLock.Release();
        }

        StorageException PartTooLarge() => new(StorageError.TooLarge, $"Part {number} is larger than the allowed {Math.Max(0, limit)} bytes.");
    }

    /// <summary>Turns the parts into a file. Reads all of it once, for its hash and to check every part.</summary>
    public async Task<(FileEntry Entry, bool Created)> CompleteUploadAsync(
        Guid project, Guid id, PutOptions? options = null, CancellationToken cancellationToken = default)
    {
        options ??= new PutOptions();
        var upload = Upload(project, id);
        var index = Index(project);
        await upload.LockAllAsync();
        try
        {
            if (upload.Finished) throw UploadNotFound();
            options.Precondition.Check(index.Find(upload.Info.Path));

            var parts = upload.Parts;
            CheckParts(parts, upload.Info.PartSize);
            var length = parts.Sum(p => p.Length);
            if (length > options.MaxLength) throw TooLarge(options);
            using var reservation = upload.BeginCompletion();
            var cleaning = await ScanUploadAsync(upload, parts, length, options.Metadata, cancellationToken);
            if (upload.Packed == true ? cleaning is not null : await ShouldCompressAsync(upload, parts[0], length, cancellationToken))
            {
                var compressed = await CompleteCompressedAsync(index, upload, parts, cleaning, options, reservation, cancellationToken);
                Finish(upload);
                return compressed;
            }

            // The other copies are made while reading. Where that fails, the file is copied later.
            var drive = upload.Drive;
            var others = PickDrives(length, drive).Skip(1).ToList();
            var moved = false;
            var (keep, cleaned) = (false, false);
            try
            {
                BlobHash hash, sent;
                long packedLength = 0;
                using (var writer = new LargeFileWriter(others, project, id, false, 0, optional: true))
                {
                    if (upload.Packed == true)
                    {
                        (hash, packedLength) = await FinishPackedAsync(upload, parts, options, writer, cancellationToken);
                        if (!writer.Failed) await writer.FinishAsync(cancellationToken);
                        sent = hash;
                    }
                    else
                    {
                        using var copy = cleaning is null ? null : new CleaningCopy(cleaning);
                        await CopyPartsAsync(upload, parts, writer, copy, cancellationToken);
                        hash = await writer.FinishAsync(cancellationToken);
                        CheckHash(sent = copy?.SentHash() ?? hash, options);
                        // The last part may have been longer in an earlier attempt.
                        RandomAccess.SetLength(upload.Data, length);
                    }

                    others = [.. writer.Drives];
                }

                if (cleaning is not null)
                {
                    // A crash before the end leaves parts that are damaged, which then have to be sent again.
                    cleaned = true;
                    cleaning.Write(upload.Data, undo: false);
                }

                await FlushAsync(upload);
                upload.CloseData();

                try
                {
                    drive.MoveIntoPlace(project, id);
                    moved = true;
                    var result = await CommitAsync(index, [drive, .. others], options, new LogRecord
                    {
                        Kind = RecordKind.PutExternal,
                        Sequence = 0,
                        Project = project,
                        Time = DateTimeOffset.UtcNow,
                        Path = upload.Info.Path,
                        ContentType = upload.Info.ContentType,
                        Length = length,
                        CompressedLength = packedLength,
                        ExternalId = id,
                        Hash = hash,
                        SentHash = OtherThan(hash, options.SentHash ?? sent),
                    }, default, reservation);
                    keep = true;
                    Finish(upload);
                    return result;
                }
                catch (StorageException e) when (e.Error == StorageError.Unavailable)
                {
                    // Whether the record reached the drive shows at the next start. Until then nothing may change.
                    keep = true;
                    upload.Finished = true;
                    upload.Close();
                    _uploads.TryRemove(id, out _);
                    throw;
                }
                catch
                {
                    if (moved) File.Move(drive.ExternalPath(project, id), drive.IncomingPath(id));
                    upload.OpenData();
                    throw;
                }
            }
            finally
            {
                if (!keep)
                {
                    foreach (var other in others) other.DeleteExternal(project, id);
                    if (cleaned) cleaning!.Write(upload.Data, undo: true); // The parts must be as they were sent for another attempt.
                }
            }
        }
        finally
        {
            upload.EndCompletion();
            upload.ReleaseAll();
        }
    }

    private async Task<bool> ShouldCompressAsync(Upload upload, UploadPart first, long length, CancellationToken cancellationToken)
    {
        // For a moment both versions are on the drive.
        if (_options.CompressionLevel == 0 || upload.Drive.Available < length) return false;

        var sample = new byte[(int)Math.Min(first.Length, Compression.SampleSize)];
        var read = await RandomAccess.ReadAsync(upload.Data, sample, 0, cancellationToken);
        return Compression.IsWorthwhile(upload.Info.ContentType, sample.AsSpan(0, read), _options.CompressionLevel);
    }

    /// <summary>Writes a compressed copy with an ID of its own, and leaves the upload as it is.</summary>
    private async Task<(FileEntry, bool)> CompleteCompressedAsync(
        ProjectIndex index, Upload upload, IReadOnlyList<UploadPart> parts, Cleaning? cleaning, PutOptions options, Reservation reservation, CancellationToken cancellationToken)
    {
        var (info, id) = (upload.Info, Guid.CreateVersion7());
        IReadOnlyList<Drive> drives = PickDrives(parts.Sum(p => p.Length), upload.Drive);
        var keep = false;
        try
        {
            BlobHash hash, sent;
            long length, storedLength;
            using (var copy = cleaning is null ? null : new CleaningCopy(cleaning))
            using (var writer = new LargeFileWriter(drives, info.Project, id, true, _options.CompressionLevel))
            {
                await CopyPartsAsync(upload, parts, writer, copy, cancellationToken);
                hash = await writer.FinishAsync(cancellationToken);
                sent = copy?.SentHash() ?? hash;
                (length, storedLength) = (writer.Length, writer.StoredLength);
                drives = writer.Drives;
            }

            CheckHash(sent, options);
            var result = await CommitAsync(index, drives, options, new LogRecord
            {
                Kind = RecordKind.PutExternal,
                Sequence = 0,
                Project = info.Project,
                Time = DateTimeOffset.UtcNow,
                Path = info.Path,
                ContentType = info.ContentType,
                Length = length,
                CompressedLength = storedLength,
                ExternalId = id,
                Hash = hash,
                SentHash = OtherThan(hash, options.SentHash ?? sent),
            }, default, reservation);
            keep = true;
            return result;
        }
        catch (StorageException e) when (e.Error == StorageError.Unavailable)
        {
            keep = true; // The record may have reached the drive.
            throw;
        }
        finally
        {
            if (!keep)
            {
                foreach (var drive in drives) drive.DeleteExternal(info.Project, id);
            }
        }
    }

    /// <summary>Removes an unfinished upload and its parts; false if there is none.</summary>
    public async Task<bool> CancelUploadAsync(Guid project, Guid id) =>
        FindUpload(project, id) is not null && _uploads.GetValueOrDefault(id) is { } upload && await RemoveUploadAsync(upload);

    private async Task<bool> RemoveUploadAsync(Upload upload)
    {
        await upload.Removing.CancelAsync();
        await upload.LockAllAsync();
        try
        {
            if (upload.Finished) return false;
            Finish(upload);
            return true;
        }
        finally
        {
            upload.ReleaseAll();
        }
    }

    private void Finish(Upload upload)
    {
        upload.Finished = true;
        _uploads.TryRemove(upload.Info.Id, out _);
        upload.Delete();
    }

    private static void CheckParts(IReadOnlyList<UploadPart> parts, long partSize)
    {
        if (parts.Count == 0) throw new StorageException(StorageError.UploadIncomplete, "No part has been sent.");
        for (var i = 0; i < parts.Count; i++)
        {
            if (parts[i].Number != i + 1) throw new StorageException(StorageError.UploadIncomplete, $"Part {i + 1} is missing.");
            if (i < parts.Count - 1 && parts[i].Length != partSize)
                throw new StorageException(StorageError.UploadIncomplete, $"Part {i + 1} has {parts[i].Length} bytes instead of {partSize}.");
        }
    }

    /// <summary>Reads and checks all parts, and copies them to the writer; it then has the hash.</summary>
    private static async Task CopyPartsAsync(Upload upload, IReadOnlyList<UploadPart> parts, LargeFileWriter writer, CleaningCopy? cleaning, CancellationToken cancellationToken)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(Math.Max(CopyBufferSize, ChunkedFile.ChunkSize));
        try
        {
            foreach (var part in parts)
            {
                var start = (part.Number - 1) * upload.Info.PartSize;
                uint crc = 0;
                for (long done = 0; done < part.Length;)
                {
                    int read;
                    if (part.Chunks is { } chunks)
                    {
                        read = (int)Math.Min(ChunkedFile.ChunkSize, part.Length - done);
                        if (!await ReadChunkAsync(upload, chunks[(int)(done / ChunkedFile.ChunkSize)], buffer.AsMemory(0, read), cancellationToken)) break;
                    }
                    else
                    {
                        var count = (int)Math.Min(CopyBufferSize, part.Length - done);
                        read = await RandomAccess.ReadAsync(upload.Data, buffer.AsMemory(0, count), start + done, cancellationToken);
                    }

                    if (read == 0) break;
                    crc = Crc32C.Continue(crc, buffer.AsSpan(0, read));
                    cleaning?.Pass(buffer.AsSpan(0, read), start + done);
                    await writer.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                    done += read;
                }

                if (crc == part.Crc) continue;

                // For example, a crash while the part was being replaced.
                upload.ForgetPart(part.Number);
                throw new StorageException(StorageError.UploadIncomplete, $"Part {part.Number} is damaged. Send it again.");
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    // Off the thread pool's hot path: a large flush can take long.
    private static Task FlushAsync(Upload upload)
    {
        var data = upload.Data;
        return Task.Factory.StartNew(() => RandomAccess.FlushToDisk(data), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
    }

    private Upload Upload(Guid project, Guid id) =>
        _uploads.GetValueOrDefault(id) is { } upload && upload.Project == project ? upload : throw UploadNotFound();

    private static StorageException UploadNotFound() =>
        new(StorageError.UploadNotFound, "There is no such upload. It may be completed, canceled or expired.");

    /* ---- Recovery ---- */

    /// <summary>What a crash left in the folders for unfinished files.</summary>
    private sealed class Incoming
    {
        public Dictionary<(Drive Drive, Guid Id), (bool HasData, bool HasState)> Files { get; } = [];

        /// <summary>Called for each large file in the log.</summary>
        public void OnLive(Guid project, FileEntry entry)
        {
            foreach (var drive in entry.Locations.Select(l => l.Drive))
            {
                if (!Files.Remove((drive, entry.ExternalId), out var found)) continue;

                // The log has it, so it was complete; only the move into place got lost in a power cut.
                if (found.HasData) drive.MoveIntoPlace(project, entry.ExternalId);
                if (found.HasState) Drive.TryDelete(Storage.Upload.StatePath(drive, entry.ExternalId));
            }
        }
    }

    private Incoming FindIncoming()
    {
        var incoming = new Incoming();
        foreach (var drive in _drives)
        {
            foreach (var file in Directory.EnumerateFiles(drive.IncomingFolder))
            {
                if (!Guid.TryParseExact(Path.GetFileNameWithoutExtension(file), "N", out var id)) continue;
                var known = incoming.Files.GetValueOrDefault((drive, id));
                var state = Path.GetExtension(file) == ".upload";
                incoming.Files[(drive, id)] = (known.HasData || !state, known.HasState || state);
            }
        }

        return incoming;
    }

    private void RecoverUploads(Incoming incoming)
    {
        foreach (var ((drive, id), (foundData, hasState)) in incoming.Files)
        {
            var hasData = foundData;
            var upload = hasState ? Storage.Upload.Load(drive, Storage.Upload.StatePath(drive, id)) : null;
            if (upload is not null && !hasData && File.Exists(drive.ExternalPath(upload.Project, id)))
            {
                // Stopped between the move into place and the log.
                File.Move(drive.ExternalPath(upload.Project, id), drive.IncomingPath(id));
                hasData = true;
            }

            if (upload is not null && hasData && _projects.GetValueOrDefault(upload.Project) is not { Dropped: true })
            {
                upload.OpenData();
                upload.Attach(_projects.GetOrAdd(upload.Project, _ => new ProjectIndex()));
                _uploads[id] = upload;
                continue;
            }

            upload?.Close();
            Drive.TryDelete(Storage.Upload.StatePath(drive, id));
            drive.DeleteIncoming(id);
        }
    }
}
