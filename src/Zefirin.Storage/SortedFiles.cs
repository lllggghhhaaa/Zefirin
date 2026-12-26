namespace Zefirin.Storage;

/// <summary>
/// The current files of a project in ordinal path order, for listings: sorted blocks of references, one after the other.
/// That takes about 12 bytes per file, where a tree takes 48. Everything needs a lock.
/// </summary>
internal sealed class SortedFiles
{
    private const int BlockSize = 256;

    private sealed class Block(FileEntry[] files, int count)
    {
        public FileEntry[] Files = files; // Grows up to BlockSize, so that small projects stay small.
        public int Count = count;
        public ulong[]? Filter; // Of all paths in it, perhaps with some that are gone. Made by a search.
    }

    private static readonly Comparer<FileEntry> ByPath = Comparer<FileEntry>.Create((a, b) => string.CompareOrdinal(a.Path, b.Path));

    private readonly List<Block> _blocks = []; // None is empty.

    /// <summary>Adds a file or replaces the one with its path.</summary>
    public void Set(FileEntry file)
    {
        if (_blocks.Count == 0)
        {
            _blocks.Add(new Block([file], 1));
            return;
        }

        var at = BlockOf(file.Path);
        var block = _blocks[at];
        var i = PlaceIn(block, file.Path, out var found);
        if (found)
        {
            block.Files[i] = file;
            return;
        }

        block.Filter = null;
        if (block.Count == BlockSize)
        {
            if (i == BlockSize && at == _blocks.Count - 1)
            {
                // Paths that only go up, such as those with dates, leave full blocks behind.
                _blocks.Add(new Block([file], 1));
                return;
            }

            const int half = BlockSize / 2;
            var upper = new FileEntry[BlockSize];
            Array.Copy(block.Files, half, upper, 0, BlockSize - half);
            Array.Clear(block.Files, half, BlockSize - half);
            block.Count = half;
            var next = new Block(upper, BlockSize - half);
            _blocks.Insert(at + 1, next);
            if (i > half) (block, i) = (next, i - half);
        }

        if (block.Count == block.Files.Length) Array.Resize(ref block.Files, Math.Min(BlockSize, block.Count * 2));
        Array.Copy(block.Files, i, block.Files, i + 1, block.Count - i);
        block.Files[i] = file;
        block.Count++;
    }

    public void Remove(string path)
    {
        if (_blocks.Count == 0) return;
        var at = BlockOf(path);
        var block = _blocks[at];
        var i = PlaceIn(block, path, out var found);
        if (!found) return;
        block.Count--;
        Array.Copy(block.Files, i + 1, block.Files, i, block.Count - i);
        block.Files[block.Count] = null!;
        if (block.Count == 0) _blocks.RemoveAt(at);
        else if (block.Count < BlockSize / 4) Merge(at + 1 < _blocks.Count ? at : at - 1);
    }

    /// <summary>Joins a block with the next, if both are nearly empty.</summary>
    private void Merge(int at)
    {
        if (at < 0) return;
        var (block, next) = (_blocks[at], _blocks[at + 1]);
        var count = block.Count + next.Count;
        if (count > BlockSize / 2) return;
        if (block.Files.Length < count) Array.Resize(ref block.Files, BlockSize);
        Array.Copy(next.Files, 0, block.Files, block.Count, next.Count);
        block.Count = count;
        block.Filter = null;
        _blocks.RemoveAt(at + 1);
    }

    public void Clear() => _blocks.Clear();

    /// <summary>Replaces everything by these files, whose order doesn't matter.</summary>
    public void Fill(FileEntry[] files)
    {
        Sort(files, new FileEntry[files.Length], 0, files.Length);
        _blocks.Clear();
        _blocks.EnsureCapacity(files.Length / BlockSize + 1);
        for (var i = 0; i < files.Length; i += BlockSize)
        {
            var part = files[i..Math.Min(files.Length, i + BlockSize)];
            _blocks.Add(new Block(part, part.Length));
        }
    }

    /// <summary>With several threads if there are many, as a start waits for it.</summary>
    private static void Sort(FileEntry[] files, FileEntry[] spare, int from, int to)
    {
        if (to - from <= Math.Max(20_000, files.Length / Environment.ProcessorCount))
        {
            Array.Sort(files, from, to - from, ByPath);
            return;
        }

        var middle = from + (to - from) / 2;
        Parallel.Invoke(() => Sort(files, spare, from, middle), () => Sort(files, spare, middle, to));
        if (string.CompareOrdinal(files[middle - 1].Path, files[middle].Path) < 0) return;
        Array.Copy(files, from, spare, from, middle - from);
        var (left, right, next) = (from, middle, from);
        while (left < middle && right < to) files[next++] = string.CompareOrdinal(spare[left].Path, files[right].Path) < 0 ? spare[left++] : files[right++];
        Array.Copy(spare, left, files, next, middle - left);
    }

    /// <summary>Files from this path on, in order. Nothing may change meanwhile.</summary>
    public IEnumerable<FileEntry> From(string path)
    {
        if (_blocks.Count == 0) yield break;
        var at = BlockOf(path);
        var i = PlaceIn(_blocks[at], path, out _);
        for (; at < _blocks.Count; at++, i = 0)
        {
            var block = _blocks[at];
            for (; i < block.Count; i++) yield return block.Files[i];
        }
    }

    /// <summary>
    /// Goes on with a search for files under a prefix whose path has a text after it. The first search makes a filter
    /// for each block, 4 to 24 bytes per file; with them, later ones skip the blocks that can't have the text.
    /// </summary>
    /// <param name="from">Where to begin.</param>
    /// <param name="groups">Of the text, see TextFilter.</param>
    /// <param name="work">How much to do before the lock is given up for a moment.</param>
    /// <param name="found">Gets the files, at most one more than the limit.</param>
    /// <returns>The last path that was looked at, or null if there are no more.</returns>
    public string? Search(string from, string prefix, string text, uint[] groups, int work, List<FileEntry> found, int limit)
    {
        if (_blocks.Count == 0) return null;
        var at = BlockOf(from);
        var i = PlaceIn(_blocks[at], from, out _);
        HashSet<uint>? space = null;
        for (; at < _blocks.Count; at++, i = 0)
        {
            var block = _blocks[at];
            if (i == block.Count) continue;
            if (!block.Files[i].Path.StartsWith(prefix, StringComparison.Ordinal)) return null;
            if (groups.Length > 0)
            {
                if (block.Filter is null)
                {
                    block.Filter = TextFilter.Make(block.Files.AsSpan(0, block.Count), space ??= []);
                    work -= 4 * block.Count;
                }

                if (!TextFilter.MayContain(block.Filter, groups))
                {
                    if (--work <= 0) return block.Files[block.Count - 1].Path;
                    continue;
                }
            }

            for (; i < block.Count; i++)
            {
                var path = block.Files[i].Path;
                if (!path.StartsWith(prefix, StringComparison.Ordinal)) return null;
                if (!path.AsSpan(prefix.Length).Contains(text, StringComparison.OrdinalIgnoreCase)) continue;
                found.Add(block.Files[i]);
                if (found.Count > limit) return path;
            }

            work -= block.Count;
            if (work <= 0) return block.Files[block.Count - 1].Path;
        }

        return null;
    }

    /// <summary>Gives the memory of the filters back; the next search makes them again.</summary>
    public void ForgetFilters()
    {
        foreach (var block in _blocks) block.Filter = null;
    }

    /// <summary>The last block that begins at or before this path, or else the first.</summary>
    private int BlockOf(string path)
    {
        int low = 0, high = _blocks.Count - 1;
        while (low < high)
        {
            var middle = (low + high + 1) / 2;
            if (string.CompareOrdinal(_blocks[middle].Files[0].Path, path) <= 0) low = middle;
            else high = middle - 1;
        }

        return low;
    }

    private static int PlaceIn(Block block, string path, out bool found)
    {
        int low = 0, high = block.Count;
        while (low < high)
        {
            var middle = (low + high) / 2;
            var order = string.CompareOrdinal(block.Files[middle].Path, path);
            if (order == 0)
            {
                found = true;
                return middle;
            }

            if (order < 0) low = middle + 1;
            else high = middle;
        }

        found = false;
        return low;
    }
}
