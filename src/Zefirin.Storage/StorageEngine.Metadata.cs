using System.Buffers;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;

namespace Zefirin.Storage;

/// <summary>Photos and videos whose metadata was looked at since the start.</summary>
/// <param name="Cleaned">Something was removed.</param>
/// <param name="Incomplete">Something could not be read, or can't be removed without making the file anew.</param>
public readonly record struct MetadataStats(long Cleaned, long Incomplete);

/// <summary>
/// Private data is removed from photos and videos while they are stored. The hash of what was sent is kept, so that
/// sending the same file again is still noticed. What is in the storage already is cleaned only on its way to another path.
/// </summary>
public sealed partial class StorageEngine
{
    private const int ScanSize = 16 * 1024;
    private const int MaxPatches = 100_000;
    private const long MaxPatchBytes = 64L * 1024 * 1024;

    private long _cleaned, _incomplete;

    public MetadataStats Metadata => new(Interlocked.Read(ref _cleaned), Interlocked.Read(ref _incomplete));

    private void Count(bool changed, bool incomplete)
    {
        if (changed) Interlocked.Increment(ref _cleaned);
        if (incomplete) Interlocked.Increment(ref _incomplete);
    }

    /// <summary>What would change in a file, found without reading all of it.</summary>
    private sealed class Cleaning
    {
        public List<MetadataPatch> Patches { get; } = [];

        public bool Incomplete { get; set; }

        /// <summary>Makes the changes in a piece of the file.</summary>
        public void Apply(Span<byte> data, long offset)
        {
            var (low, high) = (0, Patches.Count);
            while (low < high)
            {
                var middle = (low + high) / 2;
                if (Patches[middle].Offset + Patches[middle].After.Length <= offset) low = middle + 1;
                else high = middle;
            }

            for (; low < Patches.Count && Patches[low].Offset < offset + data.Length; low++)
            {
                var patch = Patches[low];
                var from = Math.Max(patch.Offset, offset);
                var to = Math.Min(patch.Offset + patch.After.Length, offset + data.Length);
                patch.After.AsSpan((int)(from - patch.Offset), (int)(to - from)).CopyTo(data[(int)(from - offset)..]);
            }
        }

        public void Write(SafeFileHandle file, bool undo)
        {
            foreach (var patch in Patches) RandomAccess.Write(file, undo ? patch.Before : patch.After, patch.Offset);
        }
    }

    /// <param name="read">Gives what is at a place in the file; less only at its end.</param>
    /// <returns>Null if it isn't a kind of file that can be cleaned.</returns>
    private static async Task<Cleaning?> ScanAsync(Func<Memory<byte>, long, ValueTask<int>> read, long length, MetadataRemoval removal)
    {
        if (removal == MetadataRemoval.None) return null;
        var buffer = ArrayPool<byte>.Shared.Rent(ScanSize);
        var before = ArrayPool<byte>.Shared.Rent(ScanSize);
        try
        {
            // The window: what was read last, and where it is in the file. Many small steps fit into one.
            var filled = await read(buffer.AsMemory(0, (int)Math.Min(ScanSize, length)), 0);
            buffer.AsSpan(0, filled).CopyTo(before);
            if (MetadataCleaner.For(buffer.AsSpan(0, filled), removal) is not { } cleaner) return null;
            var found = new Cleaning();
            long at = 0, start = 0, bytes = 0;
            while (at < length)
            {
                var needed = (int)Math.Min(cleaner.Needed, length - at);
                if (at + needed > start + filled)
                {
                    var size = (int)Math.Min(Math.Max(ScanSize, needed), length - at);
                    if (buffer.Length < size)
                    {
                        ArrayPool<byte>.Shared.Return(buffer);
                        ArrayPool<byte>.Shared.Return(before);
                        (buffer, before) = (ArrayPool<byte>.Shared.Rent(size), ArrayPool<byte>.Shared.Rent(size));
                    }

                    (start, filled) = (at, await read(buffer.AsMemory(0, size), at));
                    buffer.AsSpan(0, filled).CopyTo(before);
                    if (filled < needed) break;
                }

                var from = (int)(at - start);
                var done = cleaner.Next(buffer.AsSpan(from, filled - from), at);
                if (done <= 0)
                {
                    if (cleaner.Needed <= filled - from || start + filled == length) break;
                    continue;
                }

                var end = done > length - at ? length : at + done;
                if (!cleaner.Erase)
                {
                    Note(at, from, (int)Math.Min(filled - from, end - at));
                    at = end;
                    if (at > start + filled) (start, filled) = (at, 0);
                }

                while (at < end)
                {
                    (start, filled) = (at, await read(buffer.AsMemory(0, (int)Math.Min(ScanSize, end - at)), at));
                    if (filled == 0) return found;
                    buffer.AsSpan(0, filled).CopyTo(before);
                    buffer.AsSpan(0, filled).Clear();
                    Note(at, 0, filled);
                    at += filled;
                    (start, filled) = (at, 0);
                }

                if (found.Patches.Count <= MaxPatches && bytes <= MaxPatchBytes) continue;
                found.Incomplete = true;
                return found;
            }

            found.Incomplete = cleaner.Incomplete;
            return found;

            void Note(long offset, int from, int count)
            {
                if (MetadataPatch.Between(before.AsSpan(from, count), buffer.AsSpan(from, count), offset) is not { } patch) return;
                bytes += patch.After.Length;
                found.Patches.Add(patch);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
            ArrayPool<byte>.Shared.Return(before);
        }
    }

    private static Task<Cleaning?> ScanAsync(FileContent content, MetadataRemoval removal) => ScanAsync(async (target, offset) =>
    {
        if (content.Stream is { } stream)
        {
            stream.Position = offset;
            return await stream.ReadAtLeastAsync(target, target.Length, throwOnEndOfStream: false);
        }

        var rest = content.Bytes[(int)offset..];
        rest = rest[..Math.Min(rest.Length, target.Length)];
        rest.CopyTo(target);
        return rest.Length;
    }, content.Entry.Length, removal);

    /// <summary>Whether a stored file has nothing that would be removed.</summary>
    private async Task<bool> IsCleanAsync(Guid project, FileEntry file, MetadataRemoval removal)
    {
        if (removal == MetadataRemoval.None) return true;
        if (await OpenAsync(project, file.Path, version: file.Version) is not { } content) return false;
        await using var stream = content.Stream;
        return await ScanAsync(content, removal) is not { Patches.Count: > 0 };
    }

    /// <summary>Whether a stored file is what an upload would become.</summary>
    /// <param name="sent">Hash of the upload.</param>
    private async Task<bool> IsResultAsync(Guid project, FileEntry file, BlobHash sent, MetadataRemoval removal) =>
        file.Hash == sent ? await IsCleanAsync(project, file, removal)
        : (removal != MetadataRemoval.None || file.IsConverted) && file.SentHash == sent && await IsCleanAsync(project, file, removal);

    /// <summary>For a file in memory. Returns the options to store it with.</summary>
    private PutOptions Clean(Span<byte> data, PutOptions options)
    {
        if (MetadataCleaner.For(data, options.Metadata) is not { } cleaner) return options;
        var sent = Hash(data);
        CheckHash(sent, options);
        cleaner.Clean(data);
        Count(cleaner.Changed, cleaner.Incomplete);
        return options with { ExpectedHash = null, SentHash = options.SentHash ?? sent };
    }

    /// <summary>The hash of what was sent if that was something else than what is stored, otherwise none.</summary>
    private static BlobHash OtherThan(BlobHash hash, BlobHash? sent) => sent is { } other && other != hash ? other : default;

    /* ---- Uploads in parts ---- */

    /// <summary>What to change in an upload, or null if nothing.</summary>
    private async Task<Cleaning?> ScanUploadAsync(Upload upload, IReadOnlyList<UploadPart> parts, long length, MetadataRemoval removal, CancellationToken cancellationToken)
    {
        byte[]? chunk = null;
        long chunkAt = -1;
        var found = await ScanAsync(upload.Packed != true
            ? (target, offset) => ReadAsync(upload, target, offset, cancellationToken)
            : async (target, offset) =>
            {
                var filled = 0;
                while (filled < target.Length && offset + filled < length)
                {
                    var at = offset + filled;
                    var start = at - at % ChunkedFile.ChunkSize;
                    if (start != chunkAt)
                    {
                        var part = parts[(int)(at / upload.Info.PartSize)];
                        var inPart = start - (part.Number - 1) * upload.Info.PartSize;
                        chunk ??= new byte[ChunkedFile.ChunkSize];
                        var size = (int)Math.Min(ChunkedFile.ChunkSize, part.Length - inPart);
                        if (!await ReadChunkAsync(upload, part.Chunks![(int)(inPart / ChunkedFile.ChunkSize)], chunk.AsMemory(0, size), cancellationToken)) return filled; // It is noticed later.
                        chunkAt = start;
                    }

                    var count = (int)Math.Min(Math.Min(target.Length - filled, ChunkedFile.ChunkSize - (at - start)), length - at);
                    chunk.AsMemory((int)(at - start), count).CopyTo(target[filled..]);
                    filled += count;
                }

                return filled;
            }, length, removal);
        if (found is null) return null;
        Count(found.Patches.Count > 0, found.Incomplete);
        return found.Patches.Count > 0 ? found : null;
    }

    /// <summary>False if it is damaged.</summary>
    private static async ValueTask<bool> ReadChunkAsync(Upload upload, UploadChunk stored, Memory<byte> target, CancellationToken cancellationToken)
    {
        if (stored.Size > target.Length) return false;
        if (stored.Size == target.Length) return await ReadAsync(upload, target, stored.Offset, cancellationToken) == stored.Size && Crc32C.Compute(target.Span) == stored.Crc;
        var frame = ArrayPool<byte>.Shared.Rent(stored.Size);
        try
        {
            var data = frame.AsMemory(0, stored.Size);
            return await ReadAsync(upload, data, stored.Offset, cancellationToken) == stored.Size && Crc32C.Compute(data.Span) == stored.Crc && Compression.TryDecompress(data.Span, target.Span);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(frame);
        }
    }

    /// <summary>Changes data on its way from the upload to its copies, and has the hash from before.</summary>
    private sealed class CleaningCopy(Cleaning cleaning) : IDisposable
    {
        private readonly IncrementalHash _sent = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

        public void Pass(Span<byte> data, long offset)
        {
            _sent.AppendData(data);
            cleaning.Apply(data, offset);
        }

        public BlobHash SentHash() => BlobHash.Read(_sent.GetHashAndReset());

        public void Dispose() => _sent.Dispose();
    }
}
