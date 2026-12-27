using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Threading.Channels;
using Zefirin.Contracts;
using Zefirin.Imaging;
using Zefirin.Storage;

namespace Zefirin.Server;

/// <summary>
/// Stores PNGs as JPEG XL without loss, in projects that want it. Unlike with JPEGs, the same bytes can't be made
/// again, only the same picture. So the file really changes: it gets another hash, length and type. Who can't show
/// JPEG XL gets a PNG made from it.
/// </summary>
internal sealed class LosslessImages(Catalog catalog, StorageEngine storage, ImageWorkers workers, EarlyImages early, ServerOptions options, ILogger<LosslessImages> logger) : BackgroundService
{
    /// <summary>Tells these files from others in JPEG XL. As a part of the type it also survives backups.</summary>
    public const string ContentType = "image/jxl; original=png";

    private const int MaxKept = 100_000;
    private static readonly TimeSpan LookEvery = TimeSpan.FromMinutes(10);

    private readonly Channel<(Guid Project, string Path)> _new = Channel.CreateBounded<(Guid, string)>(10_000);
    private readonly SemaphoreSlim _look = new(0, 1);
    private readonly ConcurrentDictionary<BlobHash, bool> _kept = new(); // Not worth it or not possible.

    public static bool IsOne(FileEntry file) => file.ContentType == ContentType;

    /// <summary>True if the file will be converted soon, which is a change of its own.</summary>
    public bool Add(Project project, FileEntry file) => IsDue(project, file) && _new.Writer.TryWrite((project.Id, file.Path));

    /// <summary>For files that are there already, after the setting was turned on.</summary>
    public void RunSoon()
    {
        try
        {
            _look.Release();
        }
        catch (SemaphoreFullException)
        {
        }
    }

    private bool IsDue(Project project, FileEntry file) =>
        project.StorePngAsJxl && file is { IsCold: false, Length: > 0 } && file.Length <= options.Images.MaxFileBytes
        && file.ContentType.Split(';')[0].Trim().Equals("image/png", StringComparison.OrdinalIgnoreCase) && !_kept.ContainsKey(file.Hash);

    protected override Task ExecuteAsync(CancellationToken stoppingToken) => Task.WhenAll(ConvertNewAsync(stoppingToken), ConvertOldAsync(stoppingToken));

    private async Task ConvertNewAsync(CancellationToken stopping)
    {
        await foreach (var (project, path) in _new.Reader.ReadAllAsync(stopping)) await TryAsync(project, path, stopping);
    }

    // What was there before, or was missed because the server stopped or too much came at once.
    private async Task ConvertOldAsync(CancellationToken stopping)
    {
        while (true)
        {
            foreach (var project in catalog.Projects.Where(p => p.StorePngAsJxl))
            {
                string? cursor = null;
                do
                {
                    var page = storage.List(project.Id, "", cursor, 1000);
                    foreach (var file in page.Files.Where(f => IsDue(project, f))) await TryAsync(project.Id, file.Path, stopping);
                    cursor = page.Next;
                }
                while (cursor is not null);
            }

            await _look.WaitAsync(LookEvery, stopping);
        }
    }

    private async Task TryAsync(Guid id, string path, CancellationToken stopping)
    {
        // Looked up again: much may have happened while it waited.
        if (catalog.Find(id) is not { } project || storage.Find(id, path) is not { } file || !IsDue(project, file)) return;
        try
        {
            if (await ConvertAsync(project, file, stopping)) return;
        }
        catch (StorageException e) when (e.Error == StorageError.PreconditionFailed)
        {
            return; // Replaced or deleted meanwhile. The new file has its own turn.
        }
        catch (Exception e) when (!stopping.IsCancellationRequested) // Whatever it is: an error here would stop the server.
        {
            logger.LogWarning(e, "A PNG could not be stored as JPEG XL. It is tried again later");
        }

        early.Add(project, file); // This was left out for the conversion.
    }

    private async Task<bool> ConvertAsync(Project project, FileEntry file, CancellationToken stopping)
    {
        if (await storage.OpenAsync(project.Id, file.Path, cancellationToken: stopping) is not { } content) return true;
        await using var stream = content.Stream;
        if (content.Entry.Hash != file.Hash) return true;
        var png = content.Bytes;
        if (stream is not null)
        {
            var buffer = new byte[(int)file.Length];
            await stream.ReadExactlyAsync(buffer, stopping);
            png = buffer;
        }

        (ImageJobResult Result, byte[] Data) made;
        while (true)
        {
            try
            {
                made = await workers.RunAsync(new ImageJob(ImageJob.PngPack, null, null, false, "", null, options.Images.MaxPixels), png, new ImageTurn(background: true));
                break;
            }
            catch (ImageWorkerException e) when (e.Busy)
            {
                await Task.Delay(TimeSpan.FromSeconds(1), stopping);
            }
            catch (ImageWorkerException)
            {
                Keep(file); // It crashed or took too long.
                return false;
            }
        }

        if (made.Result.Error is not null)
        {
            Keep(file);
            return false;
        }

        // The focus point is for one content, and this is the same picture.
        var hash = new BlobHash();
        if (project.FocusOf(file) is not null) hash = BlobHash.Read(System.Security.Cryptography.SHA256.HashData(made.Data));
        if (hash != default) MoveFocus(project.Id, file.Path, file.Hash, hash);
        try
        {
            await storage.PutAsync(project.Id, file.Path, ContentType, new MemoryStream(made.Data), new PutOptions { Precondition = new Precondition(false, [file.Hash]) }, stopping);
        }
        catch when (hash != default)
        {
            MoveFocus(project.Id, file.Path, hash, file.Hash); // The PNG is still there.
            throw;
        }

        // Keeping the PNG as an older version would take more space than before.
        if (project.KeepPolicy is not null) await storage.PurgeAsync(project.Id, file.Path, file.Version);
        return true;
    }

    private void Keep(FileEntry file)
    {
        if (_kept.Count >= MaxKept) _kept.Clear();
        _kept[file.Hash] = true;
    }

    private void MoveFocus(Guid project, string path, BlobHash from, BlobHash to) => catalog.Update(project, p =>
        p.Focus?.GetValueOrDefault(path) is { } focus && focus.Sha256 == from.ToString()
            ? p with { Focus = p.Focus.SetItem(path, focus with { Sha256 = to.ToString() }) } : null);
}
