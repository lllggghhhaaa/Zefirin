using System.Buffers;
using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;

namespace Zefirin.Storage;

/// <summary>
/// Large compressed files: every chunk of 1 MB is a zstd frame of its own, so reading can begin anywhere. After the
/// frames comes a table with size and CRC-32C of each, then: number of chunks | CRC of the table | magic.
/// Uploads in parts have the chunks in any order, perhaps with unused bytes between them. Their table has the place of
/// each too, and another magic. A chunk that is as long there as its content is not compressed.
/// </summary>
internal static class ChunkedFile
{
    public const int ChunkSize = 1024 * 1024;
    public const int EntrySize = 8;
    public const int TrailerSize = 12;
    public const uint Magic = 0x315A4243; // "CBZ1"
    public const int PlacedEntrySize = 16;
    public const uint PlacedMagic = 0x325A4243; // "CBZ2"

    /// <summary>The end of a file whose chunks have places.</summary>
    public static byte[] Table(IReadOnlyList<UploadChunk> chunks)
    {
        var bytes = new byte[chunks.Count * PlacedEntrySize + TrailerSize];
        for (var i = 0; i < chunks.Count; i++)
        {
            var entry = bytes.AsSpan(i * PlacedEntrySize);
            BinaryPrimitives.WriteInt64LittleEndian(entry, chunks[i].Offset);
            BinaryPrimitives.WriteInt32LittleEndian(entry[8..], chunks[i].Size);
            BinaryPrimitives.WriteUInt32LittleEndian(entry[12..], chunks[i].Crc);
        }

        var trailer = bytes.AsSpan(chunks.Count * PlacedEntrySize);
        BinaryPrimitives.WriteInt32LittleEndian(trailer, chunks.Count);
        BinaryPrimitives.WriteUInt32LittleEndian(trailer[4..], Crc32C.Compute(bytes.AsSpan(0, chunks.Count * PlacedEntrySize)));
        BinaryPrimitives.WriteUInt32LittleEndian(trailer[8..], PlacedMagic);
        return bytes;
    }
}

/// <summary>
/// Writes the content of a large file, compressed or not, to several drives at once, and computes its hash. A drive
/// that fails is left out. If the file is not used in the end, the caller deletes it from all of them.
/// </summary>
/// <param name="optional">Goes on when no drive is left, for the hash.</param>
internal sealed class LargeFileWriter(IReadOnlyList<Drive> drives, Guid project, Guid id, bool compress, int level, bool optional = false) : IDisposable
{
    private readonly List<(Drive Drive, SafeFileHandle File)> _files = [];
    private bool _opened;

    /// <summary>Whether the last data came slowly.</summary>
    public bool SlowClient { get; set; }

    /// <summary>Nothing is written any more, or never was.</summary>
    public bool Failed => _opened ? _files.Count == 0 : drives.Count == 0;

    /// <summary>The drives that have all that was written so far.</summary>
    public IReadOnlyList<Drive> Drives => [.. _files.Select(f => f.Drive)];

    private readonly IncrementalHash _sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
    // Only for what is compressed here.
    private byte[]? _chunk;
    private byte[]? _frame;
    private readonly ArrayBufferWriter<byte> _table = new();
    private int _filled;

    /// <summary>Bytes of content so far.</summary>
    public long Length { get; private set; }

    /// <summary>Bytes in the file so far.</summary>
    public long StoredLength { get; private set; }

    public async Task WriteAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken)
    {
        _sha.AppendData(data.Span);
        Length += data.Length;
        if (!compress)
        {
            await StoreAsync(data, cancellationToken);
            return;
        }

        _chunk ??= ArrayPool<byte>.Shared.Rent(ChunkedFile.ChunkSize);
        while (data.Length > 0)
        {
            var count = Math.Min(data.Length, ChunkedFile.ChunkSize - _filled);
            data[..count].CopyTo(_chunk.AsMemory(_filled));
            data = data[count..];
            if ((_filled += count) == ChunkedFile.ChunkSize) await StoreChunkAsync(cancellationToken);
        }
    }

    /// <summary>Writes all of a file that has at most one chunk, which the caller has compressed already.</summary>
    public async Task WriteOnlyChunkAsync(ReadOnlyMemory<byte> data, ReadOnlyMemory<byte> frame, CancellationToken cancellationToken)
    {
        _sha.AppendData(data.Span);
        Length = data.Length;
        await StoreFrameAsync(frame, cancellationToken);
    }

    /// <summary>Completes the file and flushes it to the drive.</summary>
    public async Task<BlobHash> FinishAsync(CancellationToken cancellationToken)
    {
        if (compress)
        {
            if (_filled > 0) await StoreChunkAsync(cancellationToken);

            var trailer = new byte[ChunkedFile.TrailerSize];
            BinaryPrimitives.WriteInt32LittleEndian(trailer, _table.WrittenCount / ChunkedFile.EntrySize);
            BinaryPrimitives.WriteUInt32LittleEndian(trailer.AsSpan(4), Crc32C.Compute(_table.WrittenSpan));
            BinaryPrimitives.WriteUInt32LittleEndian(trailer.AsSpan(8), ChunkedFile.Magic);
            _table.Write(trailer);
            await StoreAsync(_table.WrittenMemory, cancellationToken);
        }

        // Off the thread pool's hot path: a large flush can take long.
        await OnEachAsync((drive, file) => Task.Factory.StartNew(() => drive.FlushExternal(file, project, id), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default));
        CloseFiles();
        return BlobHash.Read(_sha.GetHashAndReset());
    }

    private async Task StoreChunkAsync(CancellationToken cancellationToken)
    {
        _frame ??= ArrayPool<byte>.Shared.Rent((int)ZstandardEncoder.GetMaxCompressedLength(ChunkedFile.ChunkSize));
        if (!Compression.TryCompressChunk(_chunk.AsSpan(0, _filled), _frame, out var size, level, SlowClient))
            throw new InvalidOperationException("Compressing a chunk failed.");

        await StoreFrameAsync(_frame.AsMemory(0, size), cancellationToken);
        _filled = 0;
    }

    private async ValueTask StoreFrameAsync(ReadOnlyMemory<byte> frame, CancellationToken cancellationToken)
    {
        var entry = _table.GetSpan(ChunkedFile.EntrySize);
        BinaryPrimitives.WriteInt32LittleEndian(entry, frame.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(entry[4..], Crc32C.Compute(frame.Span));
        _table.Advance(ChunkedFile.EntrySize);
        await StoreAsync(frame, cancellationToken);
    }

    private async ValueTask StoreAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken)
    {
        var offset = StoredLength;
        await OnEachAsync((_, file) => RandomAccess.WriteAsync(file, data, offset, cancellationToken).AsTask());
        StoredLength += data.Length;
    }

    private async Task OnEachAsync(Func<Drive, SafeFileHandle, Task> action)
    {
        if (!_opened)
        {
            _opened = true;
            foreach (var drive in drives)
            {
                try
                {
                    _files.Add((drive, drive.CreateExternal(project, id)));
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException && (optional || drives.Count > 1))
                {
                    // Another drive takes it.
                }
            }

            if (_files.Count == 0 && !optional) throw new StorageException(StorageError.Unavailable, "No drive accepts the file.");
        }

        if (_files.Count == 1 && !optional)
        {
            await action(_files[0].Drive, _files[0].File);
            return;
        }

        var tasks = _files.Select(f => action(f.Drive, f.File)).ToList();
        try
        {
            await Task.WhenAll(tasks);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            if (!optional && tasks.All(t => !t.IsCompletedSuccessfully)) throw;
            for (var i = tasks.Count - 1; i >= 0; i--)
            {
                if (tasks[i].IsCompletedSuccessfully) continue;
                _files[i].File.Dispose();
                _files[i].Drive.DeleteExternal(project, id);
                _files.RemoveAt(i);
            }
        }
    }

    // The list stays, as it says where the file is.
    private void CloseFiles()
    {
        foreach (var (_, file) in _files) file.Dispose();
    }

    public void Dispose()
    {
        _sha.Dispose();
        CloseFiles();
        if (_chunk is not null) ArrayPool<byte>.Shared.Return(_chunk);
        if (_frame is not null) ArrayPool<byte>.Shared.Return(_frame);
    }
}

/// <summary>Reads a compressed large file as if it were not, from any position.</summary>
internal sealed class ChunkedStream : Stream
{
    private readonly FileStream _file;
    private readonly UploadChunk[] _chunks;
    private readonly bool _placed;
    private readonly long _length;
    private byte[]? _chunk;
    private int _loaded = -1;
    private long _position;

    private ChunkedStream(FileStream file, long length, UploadChunk[] chunks, bool placed) => (_file, _length, _chunks, _placed) = (file, length, chunks, placed);

    /// <summary>Takes over the file, also when it fails.</summary>
    public static async Task<ChunkedStream> OpenAsync(FileStream file, long length, CancellationToken cancellationToken)
    {
        try
        {
            var count = (int)((length + ChunkedFile.ChunkSize - 1) / ChunkedFile.ChunkSize);
            var footer = await ReadEndAsync(ChunkedFile.EntrySize);
            var placed = BinaryPrimitives.ReadUInt32LittleEndian(footer.AsSpan(footer.Length - 4)) == ChunkedFile.PlacedMagic;
            if (placed) footer = await ReadEndAsync(ChunkedFile.PlacedEntrySize);
            var tableStart = file.Length - footer.Length;

            var table = footer.AsSpan(0, footer.Length - ChunkedFile.TrailerSize);
            var trailer = footer.AsSpan(table.Length);
            if (BinaryPrimitives.ReadInt32LittleEndian(trailer) != count
                || BinaryPrimitives.ReadUInt32LittleEndian(trailer[4..]) != Crc32C.Compute(table)
                || BinaryPrimitives.ReadUInt32LittleEndian(trailer[8..]) != (placed ? ChunkedFile.PlacedMagic : ChunkedFile.Magic)) throw Damaged();

            var chunks = new UploadChunk[count];
            long end = 0;
            for (var i = 0; i < count; i++)
            {
                var entry = table[(i * (placed ? ChunkedFile.PlacedEntrySize : ChunkedFile.EntrySize))..];
                var offset = placed ? BinaryPrimitives.ReadInt64LittleEndian(entry) : end;
                if (placed) entry = entry[8..];
                chunks[i] = new UploadChunk(offset, BinaryPrimitives.ReadInt32LittleEndian(entry), BinaryPrimitives.ReadUInt32LittleEndian(entry[4..]));
                end = offset + chunks[i].Size;
                if (offset < 0 || chunks[i].Size <= 0 || end > tableStart) throw Damaged();
            }

            return placed || end == tableStart ? new ChunkedStream(file, length, chunks, placed) : throw Damaged();

            async Task<byte[]> ReadEndAsync(int entrySize)
            {
                var bytes = new byte[count * entrySize + ChunkedFile.TrailerSize];
                if (file.Length < bytes.Length) throw Damaged();
                await ReadExactlyAsync(file, bytes, file.Length - bytes.Length, cancellationToken);
                return bytes;
            }
        }
        catch
        {
            await file.DisposeAsync();
            throw;
        }
    }

    public int Chunks => _chunks.Length;

    private int SizeOf(int index) => (int)Math.Min(ChunkedFile.ChunkSize, _length - (long)index * ChunkedFile.ChunkSize);

    /// <summary>False if it is stored as it is.</summary>
    public bool IsCompressed(int index) => !_placed || _chunks[index].Size != SizeOf(index);

    /// <summary>A chunk as it is stored: a complete zstd frame if it is compressed.</summary>
    public async Task<byte[]> ReadFrameAsync(int index, CancellationToken cancellationToken)
    {
        var frame = GC.AllocateUninitializedArray<byte>(_chunks[index].Size);
        await ReadFrameAsync(index, frame, cancellationToken);
        return frame;
    }

    private async ValueTask ReadFrameAsync(int index, Memory<byte> frame, CancellationToken cancellationToken)
    {
        await ReadExactlyAsync(_file, frame, _chunks[index].Offset, cancellationToken);
        if (Crc32C.Compute(frame.Span) != _chunks[index].Crc) throw Damaged();
    }

    /// <summary>Reads a chunk only to see whether it is intact. Returns its size, or throws.</summary>
    public async Task<int> CheckFrameAsync(int index, CancellationToken cancellationToken)
    {
        var size = _chunks[index].Size;
        var frame = ArrayPool<byte>.Shared.Rent(size);
        await ReadFrameAsync(index, frame.AsMemory(0, size), cancellationToken);
        ArrayPool<byte>.Shared.Return(frame); // Not if reading fails: something might still write to it.
        return size;
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (_position >= _length || buffer.Length == 0) return 0;

        var index = (int)(_position / ChunkedFile.ChunkSize);
        var size = SizeOf(index);
        _chunk ??= ArrayPool<byte>.Shared.Rent(ChunkedFile.ChunkSize);
        if (_loaded != index)
        {
            _loaded = -1;
            if (!IsCompressed(index))
            {
                await ReadFrameAsync(index, _chunk.AsMemory(0, size), cancellationToken);
            }
            else
            {
                var frame = ArrayPool<byte>.Shared.Rent(_chunks[index].Size);
                await ReadFrameAsync(index, frame.AsMemory(0, _chunks[index].Size), cancellationToken);
                var intact = Compression.TryDecompress(frame.AsSpan(0, _chunks[index].Size), _chunk.AsSpan(0, size));
                ArrayPool<byte>.Shared.Return(frame); // Not if reading fails: something might still write to it.
                if (!intact) throw Damaged();
            }

            _loaded = index;
        }

        var from = (int)(_position % ChunkedFile.ChunkSize);
        var count = Math.Min(buffer.Length, size - from);
        _chunk.AsMemory(from, count).CopyTo(buffer);
        _position += count;
        return count;
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

    private static async ValueTask ReadExactlyAsync(FileStream file, Memory<byte> buffer, long offset, CancellationToken cancellationToken)
    {
        while (buffer.Length > 0)
        {
            var read = await RandomAccess.ReadAsync(file.SafeFileHandle, buffer, offset, cancellationToken);
            if (read == 0) throw Damaged();
            buffer = buffer[read..];
            offset += read;
        }
    }

    private static StorageException Damaged() => new(StorageError.Corrupt, "A compressed file is damaged.");

    public override bool CanRead => true;

    public override bool CanSeek => true;

    public override bool CanWrite => false;

    public override long Length => _length;

    public override long Position
    {
        get => _position;
        set
        {
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            _position = value;
        }
    }

    public override long Seek(long offset, SeekOrigin origin) => Position = offset + origin switch
    {
        SeekOrigin.Begin => 0,
        SeekOrigin.Current => _position,
        _ => _length,
    };

    public override void Flush()
    {
    }

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _file.Dispose();
            if (_chunk is not null) ArrayPool<byte>.Shared.Return(_chunk);
            _chunk = null;
        }

        base.Dispose(disposing);
    }
}
