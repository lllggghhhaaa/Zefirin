using System.Text;

namespace Zefirin.Storage;

/// <summary>
/// Cold files: their content is somewhere else, and only a small record with the place stays here. Everything else
/// about them is as for other files, and the record is copied and moved like those of small files.
/// </summary>
public sealed partial class StorageEngine
{
    /// <summary>Fetches the content of a cold file from its place. The stream must be seekable and have the file's hash.</summary>
    public Func<Guid, FileEntry, string, CancellationToken, Task<Stream>>? OpenCold { get; set; }

    /// <summary>All cold files with their places, including older versions and deleted files.</summary>
    /// <param name="onDamaged">Told about files whose place can't be read, which are then left out. Without it, that is an error.</param>
    public async IAsyncEnumerable<(FileEntry File, bool IsCurrent, string Place)> ColdFilesAsync(Guid project, Action<FileEntry>? onDamaged = null)
    {
        if (_projects.GetValueOrDefault(project) is not { Dropped: false, HasCold: true } index) yield break;
        foreach (var file in index.EverythingNow())
        {
            if (!file.IsCold) continue;
            // It may have left meanwhile; then it is not cold any more either.
            string place;
            try
            {
                place = await PlaceAsync(index, file);
            }
            catch (StorageException) when (index.Find(file.Path, file.Sequence)?.Rewrites != file.Rewrites)
            {
                continue;
            }
            catch (StorageException) when (onDamaged is not null)
            {
                onDamaged(file);
                continue;
            }

            yield return (file, ReferenceEquals(index.Find(file.Path), file), place);
        }
    }

    public bool HasColdFiles(Guid project) => _projects.GetValueOrDefault(project) is { Dropped: false, HasCold: true };

    /// <summary>
    /// Replaces the content of a file or an older version by its place. Call it only once the content is safe there.
    /// False if the file has changed.
    /// </summary>
    public Task<bool> FreezeAsync(Guid project, FileEntry file, string place)
    {
        var data = Encoding.UTF8.GetBytes(place);
        ArgumentOutOfRangeException.ThrowIfZero(data.Length);
        var index = Index(project);
        IReadOnlyList<Drive> drives;
        if (index.Find(file.Path)?.Sequence == file.Sequence)
        {
            drives = PickDrives(data.Length);
        }
        else
        {
            // Where the content is now, so that no drive without the others takes it for still there.
            drives = DrivesForDeletion([file]);
            if (drives.Any(d => !d.Healthy)) return Task.FromResult(false);
        }

        return InPlaceAsync(() => CommitAsync(index, drives, new PutOptions { InPlaceOf = file }, ToRecord(project, file) with
        {
            Kind = RecordKind.PutInline,
            IsCold = true,
            IsJxl = false,
            IsDifference = false,
            CompressedLength = data.Length,
            DataCrc = Crc32C.Compute(data),
            ExternalId = Guid.Empty,
            Generation = 0,
        }, data).AsTask());
    }

    /// <summary>Stores the content of a cold file here again. False if the file has changed.</summary>
    public Task<bool> ThawAsync(Guid project, FileEntry file, Stream content, CancellationToken cancellationToken = default) =>
        InPlaceAsync(() => PutAsync(project, file.Path, file.ContentType, content, new PutOptions { ExpectedHash = file.Hash, InPlaceOf = file }, cancellationToken));

    private static async Task<bool> InPlaceAsync(Func<Task<(FileEntry, bool)>> store)
    {
        try
        {
            await store();
            return true;
        }
        catch (StorageException e) when (e.Error == StorageError.PreconditionFailed)
        {
            return false;
        }
    }

    private async Task<string> PlaceAsync(ProjectIndex index, FileEntry entry) => Encoding.UTF8.GetString(await ReadStoredAsync(index, entry));

    private async Task<FileContent> OpenColdAsync(Guid project, FileEntry entry, CancellationToken cancellationToken)
    {
        var open = OpenCold ?? throw new StorageException(StorageError.Unavailable, $"'{entry.Path}' is in cold storage, which is not set up.");
        return new FileContent(entry, default, await open(project, entry, await PlaceAsync(_projects[project], entry), cancellationToken));
    }
}
