using System.Buffers;
using System.Diagnostics;

namespace Zefirin.Server;

/// <summary>
/// Sends a large file in larger pieces than ASP.NET Core's 64 KB, which is faster. ASP.NET Core still does the rest:
/// ranges, conditions and headers. When it begins to read, this sends everything itself and then says that it is over.
/// </summary>
/// <param name="content">Is disposed with this.</param>
internal sealed class DownloadStream(Stream content, HttpResponse response) : Stream
{
    // A piece is in memory twice, here and in the connection, until the client took it. So only clients that are fast get
    // large ones: those that took the last 512 KB within this time.
    private const int SmallPiece = 128 * 1024;
    private const int LargePiece = 512 * 1024;
    private static readonly TimeSpan Fast = TimeSpan.FromMilliseconds(100);

    private bool _sent;

    /// <summary>Fewer than the length if the client left; then with all of the piece that was on its way.</summary>
    public long BytesSent { get; private set; }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (_sent) return 0;
        _sent = true;
        FileTraffic.SetSender(response.HttpContext, this);

        // By now the content is at the start of the range, and this is the length of the range.
        var left = response.ContentLength ?? content.Length - content.Position;
        var piece = ArrayPool<byte>.Shared.Rent((int)Math.Min(SmallPiece, left));
        var sent = 0;
        var started = Stopwatch.GetTimestamp();
        while (left > 0)
        {
            var read = await content.ReadAsync(piece.AsMemory(0, (int)Math.Min(piece.Length, left)), cancellationToken);
            if (read == 0) break; // Kestrel then cuts the connection, so the client notices.
            BytesSent += read; // Before, or leaving in the middle of a piece would be free.
            await response.Body.WriteAsync(piece.AsMemory(0, read), cancellationToken);
            left -= read;
            if ((sent += read) < LargePiece || left == 0) continue;

            var size = Stopwatch.GetElapsedTime(started) < Fast ? LargePiece : SmallPiece;
            (sent, started) = (0, Stopwatch.GetTimestamp());
            if (piece.Length == size) continue;
            ArrayPool<byte>.Shared.Return(piece);
            piece = ArrayPool<byte>.Shared.Rent(size);
        }

        // Not after an error: then it is not certain that nothing uses it.
        ArrayPool<byte>.Shared.Return(piece);
        return 0;
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    public override bool CanRead => true;

    public override bool CanSeek => true;

    public override bool CanWrite => false;

    public override long Length => content.Length;

    public override long Position
    {
        get => content.Position;
        set => content.Position = value;
    }

    public override long Seek(long offset, SeekOrigin origin) => content.Seek(offset, origin);

    public override void Flush()
    {
    }

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing) content.Dispose();
        base.Dispose(disposing);
    }
}
