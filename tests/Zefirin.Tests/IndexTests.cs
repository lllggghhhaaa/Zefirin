using Zefirin.Storage;

namespace Zefirin.Tests;

public sealed class IndexTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("zefirin-index-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private static FileEntry File(string path, ulong sequence = 1) => new()
    {
        Path = path, ContentType = "", Length = 1, StoredLength = 1, IsCompressed = false, Hash = default, Modified = default, Sequence = sequence,
    };

    [Theory]
    [InlineData(20, 1)] // Mostly replacing and removing.
    [InlineData(3000, 2)]
    [InlineData(50_000, 3)] // Mostly adding.
    public void Table_and_order_hold_the_same_as_a_dictionary(int paths, int seed)
    {
        var random = new Random(seed);
        var (table, sorted) = (new FileTable(), new SortedFiles());
        var expected = new SortedDictionary<string, FileEntry>(StringComparer.Ordinal);
        for (var step = 1; step <= 60_000; step++)
        {
            // Phases that mostly remove empty the blocks again.
            var path = $"{(char)('a' + random.Next(3))}/{random.Next(paths)}";
            if (random.Next(10) < (step / 10_000 % 2 == 0 ? 3 : 8))
            {
                table.Remove(path);
                sorted.Remove(path);
                expected.Remove(path);
            }
            else
            {
                var file = File(path, (ulong)step);
                table.Set(file);
                sorted.Set(file);
                expected[path] = file;
            }

            if (step % 5000 != 0) continue;
            Assert.Equal(expected.Count, table.Count);
            Assert.All(expected, e => Assert.Same(e.Value, table.Find(e.Key)));
            Assert.Equal(expected.Values, sorted.From(""));
            Assert.Equal(expected.Values.Where(f => string.CompareOrdinal(f.Path, path) >= 0), sorted.From(path));
            Assert.Equal(expected.Values, table.ToArray().OrderBy(f => f.Path, StringComparer.Ordinal));
            Assert.Null(table.Find("a/none"));
        }
    }

    [Fact]
    public void Letters_that_a_search_takes_for_the_same_have_the_same_group()
    {
        foreach (var same in Enumerable.Range(1, 0xFFFE).Select(c => (char)c).Where(c => !char.IsSurrogate(c)).GroupBy(c => string.GetHashCode([c], StringComparison.OrdinalIgnoreCase)))
        {
            var letters = same.ToArray();
            for (var i = 1; i < letters.Length; i++)
                if (letters.AsSpan(0, 1).Equals(letters.AsSpan(i, 1), StringComparison.OrdinalIgnoreCase)) Assert.Equal(TextFilter.Fold(letters[0]), TextFilter.Fold(letters[i]));
        }
    }

    [Fact]
    public async Task Search_finds_the_same_as_looking_at_every_path()
    {
        var random = new Random(5);
        var project = Guid.NewGuid();
        await using var engine = await StorageEngine.OpenAsync(new StorageOptions { Drives = [_root], MinFreeBytes = 0, MaintenanceInterval = TimeSpan.Zero });
        var paths = new SortedSet<string>(StringComparer.Ordinal);
        string[] words = ["Photo", "straße", "ÉTÉ", "写真", "invoice", "\U00010400x", "2026"];
        for (var round = 0; round < 4; round++)
        {
            for (var i = 0; i < 4000; i++)
            {
                var path = $"{(char)('a' + random.Next(3))}/{words[random.Next(words.Length)]}-{random.Next(100_000):x}.jpg";
                paths.Add(path);
            }

            // Changes after a search: its filters must notice.
            foreach (var path in paths.Where(_ => random.Next(5) == 0).ToList())
            {
                await engine.DeleteAsync(project, path);
                paths.Remove(path);
            }

            await Parallel.ForEachAsync(paths.Where(p => engine.Find(project, p) is null).ToList(), async (p, _) => await engine.PutAsync(project, p, "", new MemoryStream([1]), new PutOptions()));
            foreach (var text in new[] { "photo", "ete", "été", "真", "写真", "PHOTO-1a", "nowhere", "x", "\U00010428X", "ab", "-1f2", ".JPG", "a/", paths.ElementAt(random.Next(paths.Count))[2..] })
            foreach (var prefix in new[] { "", "b/", "c/i", "z" })
            foreach (var limit in new[] { 7, 100_000 })
            {
                var expected = paths.Where(p => p.StartsWith(prefix, StringComparison.Ordinal) && p.AsSpan(prefix.Length).Contains(text, StringComparison.OrdinalIgnoreCase)).ToList();
                var found = new List<string>();
                string? cursor = null;
                for (var page = 0; page < 5; page++)
                {
                    var files = engine.Search(project, prefix, text, cursor, limit);
                    found.AddRange(files.Files.Select(f => f.Path));
                    if ((cursor = files.Next) is null) break;
                }

                Assert.Equal(cursor is null ? expected : expected.Take(5 * limit), found);
            }
        }
    }

    [Fact]
    public void Sorting_many_with_several_threads()
    {
        var files = Enumerable.Range(0, 100_000).Select(i => File($"dir/{i}")).ToArray();
        new Random(1).Shuffle(files);
        var sorted = new SortedFiles();
        sorted.Fill([.. files]);
        Assert.Equal(files.Select(f => f.Path).Order(StringComparer.Ordinal), sorted.From("").Select(f => f.Path));
    }

    [Fact]
    public async Task Lookups_without_a_lock_always_find_what_is_there()
    {
        var table = new FileTable();
        for (var i = 0; i < 100; i++) table.Set(File($"kept/{i}"));
        using var done = new CancellationTokenSource();
        var readers = Enumerable.Range(0, 3).Select(_ => Task.Run(() =>
        {
            for (var i = 0; !done.IsCancellationRequested; i = (i + 1) % 100)
                if (table.Find($"kept/{i}")?.Path != $"kept/{i}") return false;
            return true;
        })).ToList();

        // Grows, shrinks and is cleaned up again and again.
        for (var round = 0; round < 30; round++)
        {
            for (var i = 0; i < 5000; i++) table.Set(File($"{round}/{i}"));
            for (var i = 0; i < 100; i++) table.Set(File($"kept/{i}", (ulong)round));
            for (var i = 0; i < 5000; i++) table.Remove($"{round}/{i}");
        }

        done.Cancel();
        Assert.All(await Task.WhenAll(readers), Assert.True);
        Assert.Equal(100, table.Count);
    }

    [Fact]
    public void Entries_keep_large_sizes_and_several_locations()
    {
        var entry = File("a") with { StoredLength = 5_000_000_000, ExternalId = Guid.NewGuid(), Rewrites = 2, Generation = 3 };
        Assert.Equal((5_000_000_000, 2UL, (ushort)3), (entry.StoredLength, entry.Rewrites, entry.Generation));
        Assert.Empty(entry.Locations);

        var (first, second) = (new Location(new Segment(null!, 1, "", null!), 10), new Location(new Segment(null!, 2, "", null!), 20));
        var copied = entry with { Locations = [first, second] };
        Assert.Equal([first, second], copied.Locations);
        Assert.True(copied.Locations.Contains(second));
        Assert.Equal((entry.StoredLength, entry.ExternalId), (copied.StoredLength, copied.ExternalId));
        var small = copied with { Locations = [second], StoredLength = 7, ExternalId = Guid.Empty, Rewrites = 0, Generation = 0 };
        Assert.Equal([second], small.Locations);
        Assert.Equal((7, Guid.Empty, 0UL), (small.StoredLength, small.ExternalId, small.Rewrites));
        Assert.Equal(5_000_000_000, copied.StoredLength);
    }
}
