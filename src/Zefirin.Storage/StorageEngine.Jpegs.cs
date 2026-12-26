using System.Buffers;

namespace Zefirin.Storage;

/// <summary>Stores JPEGs in a smaller form from which the very same bytes can be made again.</summary>
/// <param name="Pack">Null if it can't be done with this file.</param>
/// <param name="Unpack">Gets the packed bytes, and the file with its length and hash.</param>
public sealed record JpegPacking(Func<byte[], CancellationToken, Task<byte[]?>> Pack, Func<byte[], FileEntry, CancellationToken, Task<byte[]>> Unpack);

/// <summary>
/// Packed JPEGs: the content is stored as JPEG XL, as data of the record or as a file of its own. Its checksum is in
/// the record. For everyone who reads the file it is still the JPEG.
/// </summary>
public sealed partial class StorageEngine
{
    // Smaller ones save too little, and larger ones take too long when someone wants to read them.
    private const int MinJpeg = 16 * 1024, MaxJpeg = 16 * 1024 * 1024;

    private readonly SemaphoreSlim _packing = new(1);
    private readonly HashSet<BlobHash> _unpackable = [];

    /// <summary>Without it, packed files can't be read.</summary>
    public JpegPacking? Jpegs { get; set; }

    /// <summary>If false, files that were packed before are unpacked again.</summary>
    public bool PackJpegs { get; set; }

    public bool HasPackedJpegs => _projects.Values.Any(p => p is { Dropped: false, HasJxl: true });

    /// <summary>Packs JPEGs that aren't yet, or unpacks them all. Runs by itself. Returns the bytes this freed, with all copies.</summary>
    public async Task<long> PackJpegsAsync()
    {
        if (Jpegs is not { } jpegs) return 0;
        await _packing.WaitAsync(_stopping.Token);
        try
        {
            long freed = 0;
            foreach (var (project, index) in _projects)
            {
                if (index.Dropped || (!PackJpegs && !index.HasJxl)) continue;
                var due = PackJpegs
                    ? index.Files.Where(f => f is { IsJxl: false, IsCold: false, Length: >= MinJpeg and <= MaxJpeg } && IsJpeg(f.ContentType) && !_unpackable.Contains(f.Hash)).ToList()
                    : index.EverythingNow().Where(f => f.IsJxl).ToList();
                foreach (var file in due)
                {
                    _stopping.Token.ThrowIfCancellationRequested();
                    try
                    {
                        if (await OpenAsync(project, file.Path, cancellationToken: _stopping.Token, version: file.Version) is not { } content || content.Entry.IsJxl != file.IsJxl || content.Entry.Hash != file.Hash) continue;
                        var data = await ReadAllAsync(content, _stopping.Token);
                        freed += PackJpegs ? await PackAsync(jpegs, index, project, content.Entry, data)
                            : await InPlaceAsync(() => PutAsync(project, file.Path, file.ContentType, new MemoryStream(data), new PutOptions { ExpectedHash = file.Hash, InPlaceOf = content.Entry }, _stopping.Token))
                                ? (file.StoredLength - file.Length) * file.Locations.Length : 0;
                    }
                    catch (Exception e) when (e is StorageException or IOException)
                    {
                        _onProblem?.Invoke($"'{file.Path}' in project {project} could not be {(PackJpegs ? "packed" : "unpacked")}.", e);
                        if (e is StorageException { Error: StorageError.Unavailable or StorageError.QuotaExceeded }) return freed;
                    }
                }
            }

            return freed;
        }
        finally
        {
            _packing.Release();
        }
    }

    private static bool IsJpeg(string contentType) =>
        contentType.AsSpan().TrimStart().StartsWith("image/jpeg", StringComparison.OrdinalIgnoreCase) || contentType.AsSpan().TrimStart().StartsWith("image/jpg", StringComparison.OrdinalIgnoreCase);

    private async Task<long> PackAsync(JpegPacking jpegs, ProjectIndex index, Guid project, FileEntry file, byte[] jpeg)
    {
        // The same rule as for other files: less than a tenth is not worth it. The original goes away, so first see whether it comes back.
        if (await jpegs.Pack(jpeg, _stopping.Token) is not { } packed || packed.Length > jpeg.Length - jpeg.Length / 10
            || !(await jpegs.Unpack(packed, file, _stopping.Token)).AsSpan().SequenceEqual(jpeg))
        {
            if (_unpackable.Count > 100_000) _unpackable.Clear();
            _unpackable.Add(file.Hash);
            return 0;
        }

        return await StoreOtherwiseAsync(PickDrives(packed.Length), ToRecord(project, file) with { IsJxl = true }, packed,
            (drives, record, data) => CommitAsync(index, drives, new PutOptions { InPlaceOf = file }, record, data).AsTask()) ? (file.StoredLength - packed.Length) * file.Locations.Length : 0;
    }

    /// <summary>Stores a file that is there already in another form, in memory as a whole. False if it has changed.</summary>
    /// <param name="record">Says which form. Where and how long it is gets added here.</param>
    /// <param name="commit">Writes the record.</param>
    private async Task<bool> StoreOtherwiseAsync(
        IReadOnlyList<Drive> drives, LogRecord record, byte[] packed, Func<IReadOnlyList<Drive>, LogRecord, ReadOnlyMemory<byte>, Task<(FileEntry, bool)>> commit)
    {
        var inline = packed.Length <= _options.InlineLimit;
        var id = inline ? Guid.Empty : Guid.CreateVersion7();
        var project = record.Project;
        record = record with
        {
            Kind = inline ? RecordKind.PutInline : RecordKind.PutExternal, CompressedLength = packed.Length, DataCrc = Crc32C.Compute(packed), ExternalId = id, Generation = 0,
        };
        var stored = inline;
        try
        {
            if (!inline)
            {
                using var writer = new LargeFileWriter(drives, project, id, compress: false, 0);
                await writer.WriteAsync(packed, _stopping.Token);
                await writer.FinishAsync(_stopping.Token);
                drives = writer.Drives;
            }

            var done = await InPlaceAsync(() => commit(drives, record, inline ? packed : default));
            stored |= done;
            return done;
        }
        catch (StorageException e) when (e.Error == StorageError.Unavailable)
        {
            stored = true; // The record may have reached a drive, so keep the file it would point to.
            throw;
        }
        finally
        {
            if (!stored)
                foreach (var drive in drives) drive.DeleteExternal(project, id);
        }
    }

    /// <summary>The JPEG of a packed file. It is made when the first byte is read, so asking only for its length costs nothing.</summary>
    /// <param name="packed">Disposed with this.</param>
    private sealed class JpegStream(JpegPacking jpegs, Stream packed, FileEntry entry) : Stream
    {
        private byte[]? _jpeg;
        private long _position;

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            _jpeg ??= await UnpackAsync(cancellationToken);
            var count = (int)Math.Clamp(_jpeg.Length - _position, 0, buffer.Length);
            _jpeg.AsMemory((int)Math.Min(_position, _jpeg.Length), count).CopyTo(buffer);
            _position += count;
            return count;
        }

        private async Task<byte[]> UnpackAsync(CancellationToken cancellationToken)
        {
            var data = new byte[(int)entry.StoredLength];
            await packed.ReadExactlyAsync(data, cancellationToken);
            if (Crc32C.Compute(data) != entry.DataCrc) throw new StorageException(StorageError.Corrupt, $"'{entry.Path}' is damaged.");
            return await jpegs.Unpack(data, entry, cancellationToken);
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override long Seek(long offset, SeekOrigin origin) =>
            Position = offset + origin switch { SeekOrigin.Begin => 0, SeekOrigin.Current => _position, _ => Length };

        public override long Position
        {
            get => _position;
            set => _position = value >= 0 ? value : throw new IOException("That is before the start.");
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) packed.Dispose();
            base.Dispose(disposing);
        }

        public override async ValueTask DisposeAsync()
        {
            await packed.DisposeAsync();
            await base.DisposeAsync();
        }

        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => false;
        public override long Length => entry.Length;
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private FileContent OpenJpeg(FileEntry entry, Stream packed)
    {
        if (Jpegs is { } jpegs) return new FileContent(entry, default, new JpegStream(jpegs, packed, entry));
        packed.Dispose();
        throw new StorageException(StorageError.Unavailable, $"'{entry.Path}' is stored as JPEG XL. Reading it needs the library that the server was started with then.");
    }
}
