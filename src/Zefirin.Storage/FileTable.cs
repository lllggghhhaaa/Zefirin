namespace Zefirin.Storage;

/// <summary>
/// The current files of a project by path: a hash table that holds nothing but references, as the path is in the entry
/// already. Anyone may look something up at any time without a lock; changes need one.
/// </summary>
internal sealed class FileTable
{
    private const int MinSize = 16;

    // Takes the place of a removed entry, so that those behind it are still found.
    private static readonly FileEntry Removed = new()
    {
        Path = "", ContentType = "", Length = 0, StoredLength = 0, IsCompressed = false, Hash = default, Modified = default,
    };

    private FileEntry?[] _slots = new FileEntry?[MinSize]; // A power of two, and never full.
    private int _count;
    private int _used; // With the removed ones.

    public int Count => Volatile.Read(ref _count);

    public FileEntry? Find(string path)
    {
        var slots = Volatile.Read(ref _slots);
        for (var i = path.GetHashCode() & (slots.Length - 1); ; i = (i + 1) & (slots.Length - 1))
        {
            if (Volatile.Read(ref slots[i]) is not { } entry) return null;
            if (!ReferenceEquals(entry, Removed) && entry.Path == path) return entry;
        }
    }

    /// <summary>Adds an entry or replaces the one with its path.</summary>
    public void Set(FileEntry entry)
    {
        if (_used >= _slots.Length / 4 * 3) Rebuild(_count + _count / 2 + 1);
        var free = -1;
        var i = entry.Path.GetHashCode() & (_slots.Length - 1);
        for (; _slots[i] is { } other; i = (i + 1) & (_slots.Length - 1))
        {
            if (ReferenceEquals(other, Removed))
            {
                if (free < 0) free = i;
            }
            else if (other.Path == entry.Path)
            {
                Volatile.Write(ref _slots[i], entry);
                return;
            }
        }

        if (free < 0) _used++;
        Volatile.Write(ref _slots[free < 0 ? i : free], entry);
        Volatile.Write(ref _count, _count + 1);
    }

    public void Remove(string path)
    {
        for (var i = path.GetHashCode() & (_slots.Length - 1); _slots[i] is { } entry; i = (i + 1) & (_slots.Length - 1))
        {
            if (ReferenceEquals(entry, Removed) || entry.Path != path) continue;
            Volatile.Write(ref _slots[i], Removed);
            Volatile.Write(ref _count, _count - 1);
            return;
        }
    }

    public void Clear()
    {
        Volatile.Write(ref _slots, new FileEntry?[MinSize]);
        _used = 0;
        Volatile.Write(ref _count, 0);
    }

    /// <summary>All as they are at this moment, in no order.</summary>
    public FileEntry[] ToArray()
    {
        var all = new FileEntry[_count];
        var next = 0;
        foreach (var entry in _slots)
            if (entry is not null && !ReferenceEquals(entry, Removed)) all[next++] = entry;
        return all;
    }

    /// <summary>Makes room for this many, so that it doesn't grow step by step.</summary>
    public void EnsureCapacity(int count)
    {
        if (count > _slots.Length / 4 * 3) Rebuild(count);
    }

    // Into a new array: whoever is searching the old one still finds everything there.
    private void Rebuild(int expected)
    {
        var size = MinSize;
        while (expected > size / 4 * 3) size *= 2;
        var slots = new FileEntry?[size];
        foreach (var entry in _slots)
        {
            if (entry is null || ReferenceEquals(entry, Removed)) continue;
            var i = entry.Path.GetHashCode() & (size - 1);
            while (slots[i] is not null) i = (i + 1) & (size - 1);
            slots[i] = entry;
        }

        _used = _count;
        Volatile.Write(ref _slots, slots);
    }
}
