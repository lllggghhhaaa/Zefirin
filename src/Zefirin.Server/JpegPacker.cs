using System.Security.Cryptography;
using Zefirin.Imaging;
using Zefirin.Storage;

namespace Zefirin.Server;

/// <summary>
/// Lets the storage keep JPEGs as JPEG XL. The work is done by processes like those for images, because this library
/// reads data from strangers too. They start with the first JPEG and end when there is nothing to do.
/// </summary>
internal sealed class JpegPacker : IAsyncDisposable
{
    private const long CacheBytes = 64 * 1024 * 1024;
    private static readonly TimeSpan CacheTime = TimeSpan.FromMinutes(1);

    private readonly ImageWorkers _workers;
    private readonly Timer _cleaning;
    private readonly Lock _lock = new();
    private readonly Dictionary<BlobHash, (Task<byte[]> Jpeg, long Length, long Used)> _cache = [];
    private bool _works;

    public JpegPacker(ServerOptions options, ILogger<ImageWorkers> logger)
    {
        // Downloads wait for these, so there may be more of them than of images, and they don't let others go first.
        _workers = new ImageWorkers(new ImageOptions { WorkerPath = options.Images.WorkerPath, MaxWaiting = 1024, Timeout = options.Images.Timeout }, logger, options.JxlLibrary);
        _cleaning = new Timer(_ => Clean(), null, CacheTime, CacheTime);
    }

    public JpegPacking Packing => new(PackAsync, UnpackAsync);

    private static ImageJob Job(string format, long length = 0) => new(format, (int)length, null, false, "", null, 0);

    private async Task<byte[]?> PackAsync(byte[] jpeg, CancellationToken cancellationToken)
    {
        try
        {
            if (!_works) await _workers.RunAsync(Job(ImageJob.JpegTest), default, new ImageTurn(background: true));
            _works = true;
        }
        catch (ImageWorkerException e)
        {
            throw new StorageException(StorageError.Unavailable, "The library for JPEG XL can't be used. Is JxlLibrary right, and are the files it needs beside it?", e);
        }

        try
        {
            var (result, data) = await _workers.RunAsync(Job(ImageJob.JpegPack), jpeg, new ImageTurn(background: true));
            return result.Error is null ? data : null;
        }
        catch (ImageWorkerException)
        {
            return null; // It crashed or took too long.
        }
    }

    // Several readers of one file, one after another or at the same time, need it to be made only once.
    private Task<byte[]> UnpackAsync(byte[] packed, FileEntry file, CancellationToken cancellationToken)
    {
        lock (_lock)
        {
            var jpeg = _cache.TryGetValue(file.Hash, out var known) && !known.Jpeg.IsFaulted && !known.Jpeg.IsCanceled ? known.Jpeg : Task.Run(() => MakeAsync(packed, file), CancellationToken.None);
            _cache[file.Hash] = (jpeg, file.Length, Environment.TickCount64);
            for (var total = _cache.Values.Sum(c => c.Length); total > CacheBytes && _cache.Count > 1;)
            {
                var (oldest, entry) = _cache.MinBy(c => c.Value.Used);
                _cache.Remove(oldest);
                total -= entry.Length;
            }

            return jpeg.WaitAsync(cancellationToken);
        }
    }

    private async Task<byte[]> MakeAsync(byte[] packed, FileEntry file)
    {
        try
        {
            var (result, jpeg) = await _workers.RunAsync(Job(ImageJob.JpegUnpack, file.Length), packed);
            if (result.Error is not null || BlobHash.Read(SHA256.HashData(jpeg)) != file.Hash) throw new StorageException(StorageError.Corrupt, $"'{file.Path}' can't be made from its JPEG XL.");
            return jpeg;
        }
        catch (ImageWorkerException e)
        {
            throw new StorageException(StorageError.Unavailable, "The file can't be read at the moment. Try again.", e);
        }
    }

    private void Clean()
    {
        lock (_lock)
            foreach (var (hash, entry) in _cache.ToList())
                if (Environment.TickCount64 - entry.Used > CacheTime.TotalMilliseconds) _cache.Remove(hash);
        _workers.StopIdle();
    }

    public async ValueTask DisposeAsync()
    {
        await _cleaning.DisposeAsync();
        await _workers.DisposeAsync();
    }
}
