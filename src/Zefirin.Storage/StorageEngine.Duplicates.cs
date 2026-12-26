namespace Zefirin.Storage;

public sealed partial class StorageEngine
{
    private readonly SemaphoreSlim _deduplicating = new(1);

    /// <summary>
    /// Lets large files of a project that have the same content use the same file on the drives. Runs by itself, so
    /// uploads don't have to wait for it. Returns the bytes this freed, with all copies.
    /// </summary>
    public async Task<long> DeduplicateAsync()
    {
        await _deduplicating.WaitAsync(_stopping.Token);
        try
        {
            long freed = 0;
            var throttle = new Throttle(_options.CheckBytesPerSecond);
            foreach (var (project, index) in _projects)
            {
                if (index.Dropped) continue;
                var groups = index.Files.Where(f => f.IsExternal).GroupBy(f => (f.Hash, f.Length, f.StoredLength, f.IsCompressed, f.IsJxl, f.DataCrc))
                    .Select(g => g.OrderBy(f => f.Sequence).ToList()).Where(g => g.Any(f => f.ExternalId != g[0].ExternalId)).ToList();
                foreach (var group in groups) freed += await ShareAsync(index, project, group, throttle);
            }

            return freed;
        }
        finally
        {
            _deduplicating.Release();
        }
    }

    private async Task<long> ShareAsync(ProjectIndex index, Guid project, List<FileEntry> files, Throttle throttle)
    {
        // The others are deleted, so this one must be good. A damaged one is left to the check.
        FileEntry? kept = null;
        foreach (var id in files.GroupBy(f => f.ExternalId).OrderByDescending(g => g.Count()).Select(g => g.First()))
        {
            var good = id.Locations.All(l => l.Drive is { Healthy: true, Emptying: false });
            foreach (var location in id.Locations) good = good && await IsIntactAsync(project, id, location, throttle) == true;
            if (!good) continue;
            kept = id;
            break;
        }

        if (kept is null) return 0;
        var drives = kept.Locations.Select(l => l.Drive).ToList();
        long freed = 0;
        foreach (var file in files)
        {
            if (file.ExternalId == kept.ExternalId || drives.Count < file.Locations.Length) continue;
            _stopping.Token.ThrowIfCancellationRequested();
            var held = drives.Where(d => d.TryHold(kept.ExternalId)).ToList();
            try
            {
                if (held.Count < drives.Count) return freed; // It has just been deleted or moved.
                var record = ToRecord(project, file) with { ExternalId = kept.ExternalId, Generation = 0 };
                if (await InPlaceAsync(() => CommitAsync(index, drives, new PutOptions { InPlaceOf = file }, record, default).AsTask())) freed += file.StoredLength * file.Locations.Length;
            }
            catch (StorageException e)
            {
                _onProblem?.Invoke($"'{file.Path}' in project {project} could not share the file of '{kept.Path}'.", e);
                return freed;
            }
            finally
            {
                foreach (var drive in held) drive.Release(project, kept.ExternalId);
            }
        }

        return freed;
    }
}
