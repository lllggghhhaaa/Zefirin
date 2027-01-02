namespace Zefirin.Storage;

/// <summary>
/// A project's files in memory: a hash table for lookups and sorted blocks for listings. Older versions are apart, so
/// they cost nothing where there are none.
/// </summary>
internal sealed class ProjectIndex
{
    private readonly FileTable _files = new();
    private readonly SortedFiles _sorted = new();
    private bool _loading;
    private readonly Lock _lock = new();

    // Oldest first, without the current file. If the path is deleted, the deletion is the last.
    private readonly Dictionary<string, List<FileEntry>> _versions = new(StringComparer.Ordinal);
    private readonly SortedSet<string> _trash = new(StringComparer.Ordinal);
    private int _versionCount;
    private long _versionBytes;
    private long _bytes;
    private long _storedBytes;
    private long _coldFiles;
    private long _coldBytes;
    private long _uploadBytes;
    private long _reservedBytes;
    private int _reservedFiles;

    // Of all files and versions.
    private readonly Counter _cold = new(), _compressed = new(), _jxl = new(), _differences = new(), _repeated = new();
    private long _allStored;

    private sealed class Counter
    {
        private long _files, _bytes, _stored;

        public Saving Value => new(Interlocked.Read(ref _files), Interlocked.Read(ref _bytes), Interlocked.Read(ref _stored));
        public long Files => Interlocked.Read(ref _files);

        public void Add(int sign, long bytes, long stored)
        {
            Interlocked.Add(ref _files, sign);
            Interlocked.Add(ref _bytes, sign * bytes);
            Interlocked.Add(ref _stored, sign * stored);
        }
    }

    public volatile bool Dropped;

    /// <summary>Whether any file or older version is in cold storage.</summary>
    public bool HasCold => _cold.Files > 0;

    /// <summary>Whether any file or older version is stored as JPEG XL.</summary>
    public bool HasJxl => _jxl.Files > 0;

    public ProjectStats Stats => new(_files.Count, Interlocked.Read(ref _bytes), Interlocked.Read(ref _storedBytes), Interlocked.Read(ref _uploadBytes),
        Volatile.Read(ref _versionCount), Interlocked.Read(ref _versionBytes), Interlocked.Read(ref _coldFiles), Interlocked.Read(ref _coldBytes),
        // The two change one after the other.
        Math.Max(0, Interlocked.Read(ref _allStored) - Interlocked.Read(ref _storedBytes)), new Savings(_compressed.Value, _jxl.Value, _differences.Value, _repeated.Value));

    /// <summary>As they are at this moment, in no order.</summary>
    public IReadOnlyList<FileEntry> Files
    {
        get
        {
            lock (_lock) return _files.ToArray();
        }
    }

    public FileEntry? Find(string path) => _files.Find(path);

    /// <summary>While a start adds all files, they are not put in order one by one.</summary>
    /// <param name="files">About how many it will be.</param>
    public void BeginLoading(int files)
    {
        _loading = true;
        _files.EnsureCapacity(files);
    }

    public void EndLoading()
    {
        lock (_lock)
        {
            _sorted.Fill(_files.ToArray());
            _loading = false;
        }
    }

    private void Set(FileEntry entry)
    {
        _files.Set(entry);
        if (!_loading) _sorted.Set(entry);
    }

    /// <summary>Any version, or the deletion with that sequence.</summary>
    public FileEntry? Find(string path, ulong sequence)
    {
        if (Find(path) is { } current && current.Sequence == sequence) return current;
        lock (_lock) return _versions.GetValueOrDefault(path)?.Find(v => v.Sequence == sequence);
    }

    /// <summary>Oldest first, including deletions and the current file.</summary>
    public IReadOnlyList<FileEntry> Versions(string path)
    {
        lock (_lock)
        {
            List<FileEntry> all = [.. _versions.GetValueOrDefault(path) ?? []];
            if (Find(path) is { } current) all.Add(current);
            return all;
        }
    }

    /// <summary>Paths with older versions where something was written after this sequence number.</summary>
    public List<string> WithVersions(ulong after)
    {
        lock (_lock) return [.. _versions.Where(v => Math.Max(v.Value[^1].Sequence, Find(v.Key)?.Sequence ?? 0) > after).Select(v => v.Key)];
    }

    /// <summary>All files, versions and deletions.</summary>
    public IEnumerable<FileEntry> Everything()
    {
        List<FileEntry> older;
        lock (_lock) older = [.. _versions.Values.SelectMany(v => v)];
        return Files.Concat(older);
    }

    /// <summary>The next paths in order that have a file or older versions.</summary>
    public IReadOnlyList<string> NextPaths(string? after, int limit)
    {
        const string end = "\uffff";
        var from = after is null ? "" : after + "\0";
        lock (_lock)
            return [.. _sorted.From(from).Take(limit).Select(f => f.Path).Union(_trash.GetViewBetween(from, end).Take(limit)).Order(StringComparer.Ordinal).Take(limit)];
    }

    public VersionPage Trash(string prefix, string? cursor, int limit)
    {
        const string end = "\uffff";
        var from = cursor is not null && string.CompareOrdinal(cursor, prefix) >= 0 ? cursor + "\0" : prefix;
        if (string.CompareOrdinal(from, prefix + end) >= 0) return new VersionPage([], null);
        lock (_lock)
        {
            var files = _trash.GetViewBetween(from, prefix + end).Take(limit + 1)
                .Select(p => _versions[p]).Select(v => new FileVersion(v.FindLast(f => !f.IsDeletion)!, v[^1].Modified)).ToList();
            return files.Count <= limit ? new VersionPage(files, null) : new VersionPage(files[..limit], files[limit - 1].File.Path);
        }
    }

    public static bool IsOriginal(FileEntry older, FileEntry newer) => newer.IsConverted && !older.IsConverted && !older.IsDeletion && older.SentHash == newer.SentHash;

    /// <summary>Paths with versions that must go, each with the last of them.</summary>
    /// <param name="policy">Null if none is to be kept.</param>
    /// <param name="keepOriginals">For how long the files stay in any case from which the current ones were made.</param>
    public List<(string Path, ulong UpTo)> Expired(DateTimeOffset now, KeepPolicy? policy, TimeSpan keepOriginals = default)
    {
        lock (_lock)
        {
            var expired = new Dictionary<string, ulong>();
            foreach (var (path, versions) in _versions)
            {
                var kept = 0;
                for (var i = versions.Count - 1; i >= 0; i--)
                {
                    if (versions[i].IsDeletion) continue;
                    if (i == versions.Count - 1 && Find(path) is { } current && IsOriginal(versions[i], current) && now - current.Modified <= keepOriginals) continue;
                    if (policy is not null && now - ReplacedAt(path, versions, i) <= policy.Keep && ++kept <= policy.MaxVersions) continue;
                    expired[path] = versions[i].Sequence;
                    break;
                }
            }

            // Then the oldest, until the rest fits.
            var excess = policy?.TotalBytes is { } max ? _bytes + _uploadBytes + _versionBytes - max : 0;
            if (excess > 0) excess -= expired.Sum(e => _versions[e.Key].Where(v => v.Sequence <= e.Value && !v.IsDeletion).Sum(v => v.Length));
            if (excess > 0)
            {
                foreach (var (path, version, _) in _versions
                    .SelectMany(v => v.Value.Select((f, i) => (v.Key, File: f, At: ReplacedAt(v.Key, v.Value, i)))).Where(v => !v.File.IsDeletion && v.File.Sequence > expired.GetValueOrDefault(v.Key)).OrderBy(v => v.At).ToList())
                {
                    if (excess <= 0) break;
                    excess -= version.Length;
                    expired[path] = Math.Max(expired.GetValueOrDefault(path), version.Sequence);
                }
            }

            return [.. expired.Select(e => (e.Key, e.Value))];
        }
    }

    private DateTimeOffset ReplacedAt(string path, List<FileEntry> versions, int i) =>
        i + 1 < versions.Count ? versions[i + 1].Modified : Find(path)?.Modified ?? versions[i].Modified;

    /// <summary>
    /// Makes an entry, which may be a deletion, the newest of its path. Returns the previous current file, and the
    /// versions that are gone now. Writes to one path must not overlap.
    /// </summary>
    /// <param name="reservation">Turned into the entry, so its bytes are never counted twice.</param>
    public (FileEntry? Previous, IReadOnlyList<FileEntry> Removed) Apply(FileEntry entry, Reservation? reservation = null, ulong? keepFrom = null)
    {
        FileEntry? previous;
        IReadOnlyList<FileEntry> removed = [];
        var path = entry.Path;
        lock (_lock)
        {
            previous = Find(path);
            if (!entry.IsDeletion)
            {
                Set(entry);
            }
            else if (previous is not null)
            {
                _files.Remove(path);
                if (!_loading) _sorted.Remove(path);
            }

            var first = keepFrom ?? entry.KeepFrom;
            if (entry.IsDeletion || _versions.ContainsKey(path) || previous?.Sequence >= first) removed = AddVersions(entry, previous, first);
            else if (previous is not null) removed = [previous]; // As usual: there are no versions, and none is kept.

            if (previous is not null) RemoveHash(previous);
            if (!entry.IsDeletion) AddHash(entry);
            Interlocked.Add(ref _bytes, entry.Length - (previous?.Length ?? 0));
            CountStored(entry, 1);
            if (previous is not null) CountStored(previous, -1);
            Interlocked.Add(ref _coldFiles, (entry.IsCold ? 1 : 0) - (previous?.IsCold == true ? 1 : 0));
            Interlocked.Add(ref _coldBytes, (entry.IsCold ? entry.Length : 0) - (previous?.IsCold == true ? previous.Length : 0));
            if (reservation is not null) Release(reservation);
        }

        Track(null, entry);
        foreach (var gone in removed) Track(gone, null);
        return (previous, removed);
    }

    /// <summary>Returns those that are gone now.</summary>
    private List<FileEntry> AddVersions(FileEntry entry, FileEntry? previous, ulong keepFrom)
    {
        List<FileEntry> removed = [];
        var versions = _versions.GetValueOrDefault(entry.Path) ?? [];
        if (previous is not null) Add(versions, previous);
        if (entry.IsDeletion) Add(versions, entry);
        Trim(entry.Path, versions, s => s < keepFrom, removed);
        return removed;
    }

    /// <summary>Replaces an older version by the same one, stored in another way. Its path must be locked.</summary>
    public void Rewrite(FileEntry entry)
    {
        FileEntry previous;
        lock (_lock)
        {
            var versions = _versions[entry.Path];
            var i = versions.FindIndex(v => v.Sequence == entry.Sequence);
            previous = versions[i];
            versions[i] = entry;
        }

        Track(previous, entry);
    }

    /// <summary>Older versions, also of deleted files, under a prefix as they are at this moment.</summary>
    public List<FileEntry> Older(string prefix)
    {
        lock (_lock) return [.. _versions.Where(v => v.Key.StartsWith(prefix, StringComparison.Ordinal)).SelectMany(v => v.Value).Where(v => !v.IsDeletion)];
    }

    /// <summary>Removes older versions; the current file stays.</summary>
    public List<FileEntry> RemoveVersions(string path, Func<ulong, bool> matches)
    {
        List<FileEntry> removed = [];
        lock (_lock)
        {
            if (_versions.TryGetValue(path, out var versions)) Trim(path, versions, matches, removed);
        }

        foreach (var gone in removed) Track(gone, null);
        return removed;
    }

    /// <summary>All files and versions as they are at this moment.</summary>
    public List<FileEntry> EverythingNow()
    {
        lock (_lock) return [.. Everything()];
    }

    /// <summary>Forgets everything.</summary>
    public void Clear()
    {
        List<FileEntry> all;
        lock (_lock)
        {
            all = [.. Everything()];
            foreach (var entry in _files.ToArray()) CountStored(entry, -1);
            _files.Clear();
            _sorted.Clear();
            _versions.Clear();
            _trash.Clear();
            _byHash = null;
            (_bytes, _versionBytes, _versionCount, _coldFiles, _coldBytes) = (0, 0, 0, 0, 0);
        }

        foreach (var entry in all) Track(entry, null);
    }

    private readonly Dictionary<Guid, (int Current, int All)> _shared = []; // How many current files, and how many with older versions, use each large file.

    private void CountStored(FileEntry entry, int sign)
    {
        if (entry.IsExternal)
        {
            if (Use(entry.ExternalId, sign, 0).Current != (sign > 0 ? 1 : 0)) return;
        }

        Interlocked.Add(ref _storedBytes, sign * entry.StoredLength);
    }

    /// <summary>Needs the lock.</summary>
    private (int Current, int All) Use(Guid id, int current, int all)
    {
        var uses = _shared.GetValueOrDefault(id);
        uses = (uses.Current + current, uses.All + all);
        if (uses == (0, 0)) _shared.Remove(id);
        else _shared[id] = uses;
        return uses;
    }

    /// <summary>Counts a file or version for what is saved.</summary>
    private void CountSaved(FileEntry entry, int sign)
    {
        if (entry.IsDeletion) return;
        var form = entry.IsCompressed ? _compressed : entry.IsDifference ? _differences : entry.IsJxl ? _jxl : entry.IsCold ? _cold : null;
        form?.Add(sign, entry.Length, entry.StoredLength);
        if (entry.IsExternal)
        {
            int uses;
            lock (_lock) uses = Use(entry.ExternalId, 0, sign).All;
            if (uses != (sign > 0 ? 1 : 0))
            {
                _repeated.Add(sign, entry.StoredLength, 0);
                return;
            }
        }

        Interlocked.Add(ref _allStored, sign * entry.StoredLength);
    }

    private void Add(List<FileEntry> versions, FileEntry entry)
    {
        versions.Add(entry);
        if (entry.IsDeletion) return;
        _versionCount++;
        _versionBytes += entry.Length;
    }

    private void Trim(string path, List<FileEntry> versions, Func<ulong, bool> matches, List<FileEntry> removed)
    {
        for (var i = 0; i < versions.Count;)
        {
            // A deletion with nothing older before it hides nothing that is kept.
            if (!(matches(versions[i].Sequence) && !(versions[i].IsDeletion && i > 0)) && !(i == 0 && versions[i].IsDeletion))
            {
                i++;
                continue;
            }

            if (!versions[i].IsDeletion)
            {
                _versionCount--;
                _versionBytes -= versions[i].Length;
            }

            removed.Add(versions[i]);
            versions.RemoveAt(i);
        }

        if (versions.Count == 0) _versions.Remove(path);
        else _versions[path] = versions;
        if (versions.Count > 0 && Find(path) is null) _trash.Add(path);
        else _trash.Remove(path);
    }

    public void Reserve(Reservation reservation, Quota? quota, long bytes, FileEntry? replaced, bool whole)
    {
        var files = whole && replaced is null ? 1 : 0;
        var freed = replaced?.Length ?? 0;
        lock (_lock)
        {
            var others = _bytes + _uploadBytes + _reservedBytes - reservation.Bytes;
            if (quota?.Bytes is { } maxBytes && bytes > reservation.Bytes && !(whole && bytes <= freed) && others + bytes - freed > maxBytes)
                throw new StorageException(StorageError.QuotaExceeded, $"The project's storage limit of {maxBytes} bytes is reached.");
            if (quota?.Files is { } maxFiles && files > reservation.Files && _files.Count + _reservedFiles - reservation.Files + files > maxFiles)
                throw new StorageException(StorageError.QuotaExceeded, $"The project's limit of {maxFiles} files is reached.");

            _reservedBytes += bytes - reservation.Bytes;
            _reservedFiles += files - reservation.Files;
            (reservation.Bytes, reservation.Files) = (bytes, files);
        }
    }

    public void Release(Reservation reservation)
    {
        lock (_lock)
        {
            _reservedBytes -= reservation.Bytes;
            _reservedFiles -= reservation.Files;
            (reservation.Bytes, reservation.Files) = (0, 0);
        }
    }

    /// <summary>Counts parts that were stored, or with a negative number removed.</summary>
    /// <param name="reservation">Given up in the same moment.</param>
    public void AddUploadBytes(long bytes, Reservation? reservation = null)
    {
        lock (_lock)
        {
            Interlocked.Add(ref _uploadBytes, bytes);
            if (reservation is not null) Release(reservation);
        }
    }

    /// <summary>Counts the parts of an upload as reserved while it becomes a file.</summary>
    public Reservation ReserveUpload(long bytes)
    {
        lock (_lock)
        {
            Interlocked.Add(ref _uploadBytes, -bytes);
            _reservedBytes += bytes;
            return new Reservation(this) { Bytes = bytes };
        }
    }

    /// <summary>Replaces one copy of a file with another or, without an old one, adds it. False if the file has changed since.</summary>
    public bool TryRelocate(string path, ulong sequence, Location? from, Location to)
    {
        FileEntry previous, entry;
        lock (_lock)
        {
            if (Find(path, sequence) is not { } found) return false;
            if (from is { } old && !found.Locations.Contains(old)) return false;
            previous = found;
            entry = found with { Locations = from is { } gone ? [.. found.Locations.Select(l => l == gone ? to : l)] : [.. found.Locations, to] };
            if (ReferenceEquals(Find(path), found)) Set(entry);
            else _versions[path][_versions[path].IndexOf(found)] = entry;
        }

        Track(previous, entry);
        return true;
    }

    /// <summary>Takes a drive off the list of those that have a version.</summary>
    public void Leave(string path, ulong sequence, Drive drive)
    {
        FileEntry previous, entry;
        lock (_lock)
        {
            if (Find(path, sequence) is not { } found) return;
            previous = found;
            entry = found with { Locations = [.. found.Locations.Where(l => l.Drive != drive)], Generation = (ushort)(found.Generation + 1) };
            if (ReferenceEquals(Find(path), found)) Set(entry);
            else _versions[path][_versions[path].IndexOf(found)] = entry;
        }

        Track(previous, entry);
    }

    private void Track(FileEntry? from, FileEntry? to)
    {
        // If both have the same content in the same form, it was only moved.
        if (from is null || to is null || from.ExternalId != to.ExternalId || from.StoredLength != to.StoredLength || from.IsCold != to.IsCold || from.IsJxl != to.IsJxl
            || from.IsDifference != to.IsDifference || from.IsCompressed != to.IsCompressed)
        {
            if (to is not null) CountSaved(to, 1);
            if (from is not null) CountSaved(from, -1);
        }

        // First the new ones: a large file that is in both must not count as unused in between.
        foreach (var location in to?.Locations ?? [])
            if (from?.Locations.Contains(location) != true) location.Drive.Track(to!, location, 1, StaysOn(from, to!, location.Drive));
        foreach (var location in from?.Locations ?? [])
            if (to?.Locations.Contains(location) != true) location.Drive.Track(from!, location, -1, StaysOn(to, from!, location.Drive));
        from?.Locations[0].Drive.CountCopies(from, -1);
        to?.Locations[0].Drive.CountCopies(to, 1);

        static bool StaysOn(FileEntry? other, FileEntry entry, Drive drive)
        {
            if (other is null || other.ExternalId != entry.ExternalId) return false;
            foreach (var location in other.Locations)
                if (location.Drive == drive) return true;
            return false;
        }
    }

    /// <summary>Files in path order whose path has this text anywhere after the prefix, in upper or lower case.</summary>
    public FilePage Search(string prefix, string text, string? cursor, int limit)
    {
        const int atOnce = 10_000; // In between, others get to write.
        var files = new List<FileEntry>();
        var groups = TextFilter.GroupsOf(text);
        var from = cursor is not null && string.CompareOrdinal(cursor, prefix) >= 0 ? cursor + "\0" : prefix;
        while (true)
        {
            string? last;
            lock (_lock)
            {
                _lastSearch = Environment.TickCount64;
                _hasFilters = true;
                last = _sorted.Search(from, prefix, text, groups, atOnce, files, limit);
            }

            if (files.Count > limit)
            {
                files.RemoveAt(limit);
                return new FilePage(files, [], files[^1].Path);
            }

            if (last is null) return new FilePage(files, [], null);
            from = last + "\0";
        }
    }

    // Paths of the current files that are large enough, by content. Made when someone asks, and kept up to date from then on.
    private Dictionary<BlobHash, string[]>? _byHash;
    private long _lastHashSearch;

    /// <summary>Current files with this content, or that were sent with it, unless they are smaller than StorageEngine.MinKnownLength.</summary>
    public IReadOnlyList<FileEntry> WithContent(BlobHash hash)
    {
        lock (_lock)
        {
            _lastHashSearch = Environment.TickCount64;
            if (_byHash is null)
            {
                _byHash = [];
                foreach (var file in _files.ToArray()) AddHash(file);
            }

            return [.. (_byHash.GetValueOrDefault(hash) ?? []).Select(Find).OfType<FileEntry>()];
        }
    }

    /// <summary>Needs the lock.</summary>
    private void AddHash(FileEntry file)
    {
        if (_byHash is null || file.Length < StorageEngine.MinKnownLength) return;
        Add(file.Hash);
        if (file.WasChanged) Add(file.SentHash); // Who has the original should find it too.

        void Add(BlobHash hash) => _byHash[hash] = _byHash.TryGetValue(hash, out var paths) ? [.. paths, file.Path] : [file.Path];
    }

    /// <summary>Needs the lock.</summary>
    private void RemoveHash(FileEntry file)
    {
        if (_byHash is null) return;
        Remove(file.Hash);
        if (file.WasChanged) Remove(file.SentHash);

        void Remove(BlobHash hash)
        {
            if (!_byHash.TryGetValue(hash, out var paths)) return;
            string[] others = [.. paths.Where(p => p != file.Path)];
            if (others.Length == 0) _byHash.Remove(hash);
            else _byHash[hash] = others;
        }
    }

    private bool _hasFilters;
    private long _lastSearch;

    /// <summary>Gives memory back that only searches need, if there was none for a while.</summary>
    public void ForgetSearches(TimeSpan unusedFor)
    {
        lock (_lock)
        {
            if (_byHash is not null && Environment.TickCount64 - _lastHashSearch >= unusedFor.TotalMilliseconds) _byHash = null;
            if (!_hasFilters || Environment.TickCount64 - _lastSearch < unusedFor.TotalMilliseconds) return;
            _sorted.ForgetFilters();
            _hasFilters = false;
        }
    }

    public FilePage List(string prefix, string? cursor, int limit, bool folders)
    {
        // U+FFFF sorts after everything and is not allowed in paths.
        const string end = "\uffff";
        var files = new List<FileEntry>();
        var names = new List<string>();
        string? last = null;

        // A cursor is the last item of the previous page; after a folder, all of its files are skipped.
        var from = prefix;
        if (cursor is not null && string.CompareOrdinal(cursor, prefix) >= 0)
            from = cursor.EndsWith('/') ? cursor + end : cursor + "\0";

        lock (_lock)
        {
            while (string.CompareOrdinal(from, prefix + end) < 0)
            {
                string? folder = null;
                foreach (var file in _sorted.From(from))
                {
                    var path = file.Path;
                    if (!path.StartsWith(prefix, StringComparison.Ordinal)) break;
                    if (files.Count + names.Count == limit) return new FilePage(files, names, last);

                    var slash = folders ? path.IndexOf('/', prefix.Length) : -1;
                    if (slash >= 0)
                    {
                        folder = path[..(slash + 1)];
                        break;
                    }

                    files.Add(file);
                    last = path;
                }

                if (folder is null) break;
                names.Add(folder);
                last = folder;
                from = folder + end;
            }
        }

        return new FilePage(files, names, null);
    }
}
