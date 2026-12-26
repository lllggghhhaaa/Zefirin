namespace Zefirin.Storage;

/// <summary>Reads a large file, and goes on with the next copy where one can't be read.</summary>
/// <param name="next">Opens the next copy, or throws if there is none.</param>
internal sealed class FailoverStream(Stream first, Func<Exception, Task<Stream>> next) : Stream
{
    private Stream _current = first;

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        while (true)
        {
            try
            {
                return await _current.ReadAsync(buffer, cancellationToken);
            }
            catch (Exception e) when (e is IOException or StorageException { Error: StorageError.Corrupt })
            {
                var other = await next(e);
                other.Position = _current.Position;
                await _current.DisposeAsync();
                _current = other;
            }
        }
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

    public override bool CanRead => true;

    public override bool CanSeek => true;

    public override bool CanWrite => false;

    public override long Length => _current.Length;

    public override long Position
    {
        get => _current.Position;
        set => _current.Position = value;
    }

    public override long Seek(long offset, SeekOrigin origin) => _current.Seek(offset, origin);

    public override void Flush()
    {
    }

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing) _current.Dispose();
        base.Dispose(disposing);
    }
}
