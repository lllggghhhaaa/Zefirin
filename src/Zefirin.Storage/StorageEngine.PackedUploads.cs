using System.Buffers;
using System.Diagnostics;
using System.Security.Cryptography;

namespace Zefirin.Storage;

/// <summary>
/// Uploads in parts whose content compresses well are compressed as they arrive. The chunks go into the file one after
/// the other in whatever order they come; a table at its end says where each is. So all is written only once.
/// </summary>
public sealed partial class StorageEngine
{
    /// <param name="start">What was read of the part to decide this.</param>
    private bool ShouldPack(Upload upload, ReadOnlySpan<byte> start) => upload.DecidePacking(
        _options.CompressionLevel > 0 && upload.Info.PartSize % ChunkedFile.ChunkSize == 0 && Compression.IsWorthwhile(upload.Info.ContentType, start, _options.CompressionLevel));

    /// <summary>Stores the chunks of a part. On failure, their room is free again.</summary>
    /// <param name="received">Called with the length so far, before it is stored.</param>
    private async Task<UploadPart> StorePackedAsync(Upload upload, int number, ReadOnlyMemory<byte> start, Stream content, Action<long> received, CancellationToken cancellationToken)
    {
        var chunk = ArrayPool<byte>.Shared.Rent(ChunkedFile.ChunkSize);
        var chunks = new List<UploadChunk>();
        try
        {
            start.CopyTo(chunk);
            var filled = start.Length;
            long length = 0;
            uint crc = 0;
            while (true)
            {
                var started = Stopwatch.GetTimestamp();
                var read = await content.ReadAtLeastAsync(chunk.AsMemory(filled, ChunkedFile.ChunkSize - filled), ChunkedFile.ChunkSize - filled, throwOnEndOfStream: false, cancellationToken);
                var fast = read > FastBytesPerSecond * Stopwatch.GetElapsedTime(started).TotalSeconds;
                if ((filled += read) == 0) break;
                received(length + filled);
                crc = Crc32C.Continue(crc, chunk.AsSpan(0, filled));
                await StoreAsync(filled, fast);
                length += filled;
                if (filled < ChunkedFile.ChunkSize) break;
                filled = 0;
            }

            return new UploadPart(number, length, crc) { Chunks = chunks };
        }
        catch
        {
            upload.Free(chunks);
            throw;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(chunk);
        }

        async ValueTask StoreAsync(int size, bool fast)
        {
            var limit = size - size / 10;
            var frame = ArrayPool<byte>.Shared.Rent(limit);
            try
            {
                var data = Compression.TryCompressChunk(chunk.AsSpan(0, size), frame.AsSpan(0, limit), out var stored, _options.CompressionLevel, slowClient: !fast)
                    ? frame.AsMemory(0, stored) : chunk.AsMemory(0, size);
                var place = new UploadChunk(upload.Allocate(data.Length), data.Length, Crc32C.Compute(data.Span));
                chunks.Add(place);
                await RandomAccess.WriteAsync(upload.Data, data, place.Offset, cancellationToken);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(frame);
            }
        }
    }

    /// <summary>Checks all parts, adds the table and makes the other copies. Returns the hash and the length of the file on the drive.</summary>
    private static async Task<(BlobHash Hash, long StoredLength)> FinishPackedAsync(
        Upload upload, IReadOnlyList<UploadPart> parts, PutOptions options, LargeFileWriter others, CancellationToken cancellationToken)
    {
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var frame = ArrayPool<byte>.Shared.Rent(ChunkedFile.ChunkSize);
        var chunk = ArrayPool<byte>.Shared.Rent(ChunkedFile.ChunkSize);
        try
        {
            foreach (var part in parts)
            {
                uint crc = 0;
                long done = 0;
                foreach (var stored in part.Chunks!)
                {
                    var size = (int)Math.Min(ChunkedFile.ChunkSize, part.Length - done);
                    var data = frame.AsMemory(0, stored.Size);
                    if (await ReadAsync(upload, data, stored.Offset, cancellationToken) != stored.Size || Crc32C.Compute(data.Span) != stored.Crc) break;
                    if (stored.Size < size)
                    {
                        if (!Compression.TryDecompress(data.Span, chunk.AsSpan(0, size))) break;
                        data = chunk.AsMemory(0, size);
                    }

                    sha.AppendData(data.Span);
                    crc = Crc32C.Continue(crc, data.Span);
                    done += size;
                }

                if (done == part.Length && crc == part.Crc) continue;

                // For example, a crash while the part was being replaced.
                upload.ForgetPart(part.Number);
                throw new StorageException(StorageError.UploadIncomplete, $"Part {part.Number} is damaged. Send it again.");
            }

            var hash = BlobHash.Read(sha.GetHashAndReset());
            CheckHash(hash, options);

            var table = ChunkedFile.Table([.. parts.SelectMany(p => p.Chunks!)]);
            var end = upload.End;
            await RandomAccess.WriteAsync(upload.Data, table, end, cancellationToken);
            var length = end + table.Length;
            RandomAccess.SetLength(upload.Data, length);
            for (long at = 0; at < length;)
            {
                if (others.Failed) break; // There are none, or they can't be written to.
                var data = chunk.AsMemory(0, (int)Math.Min(ChunkedFile.ChunkSize, length - at));
                if (await ReadAsync(upload, data, at, cancellationToken) != data.Length) throw new IOException("The upload can't be read.");
                await others.WriteAsync(data, cancellationToken);
                at += data.Length;
            }

            return (hash, length);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(frame);
            ArrayPool<byte>.Shared.Return(chunk);
        }
    }

    private static async ValueTask<int> ReadAsync(Upload upload, Memory<byte> data, long offset, CancellationToken cancellationToken)
    {
        var done = 0;
        while (done < data.Length && await RandomAccess.ReadAsync(upload.Data, data[done..], offset + done, cancellationToken) is > 0 and var read) done += read;
        return done;
    }
}
