using Zefirin.Storage;

namespace Zefirin.Tests;

/// <summary>Older versions that are stored as how they differ from a newer one.</summary>
public sealed class DifferenceTests : StorageTestBase
{
    private readonly List<string> _problems = [];
    private KeepPolicy? _policy = new(TimeSpan.FromDays(1000));
    private readonly List<Guid> _abandoned = [];

    private async Task<StorageEngine> Open(int drives = 1, int copies = 1, long segmentSize = 40_000, Action<StorageOptions>? change = null)
    {
        var options = Options(drives, segmentSize);
        options.Copies = copies;
        options.MaintenanceInterval = TimeSpan.Zero;
        options.MaxDeletedAge = TimeSpan.FromMilliseconds(1);
        options.CopyAgainAfter = TimeSpan.Zero;
        foreach (var id in _abandoned) options.AbandonDrives.Add(id);
        change?.Invoke(options);
        var engine = await StorageEngine.OpenAsync(options, null, (message, error) => { lock (_problems) _problems.Add($"{message} {error}"); });
        engine.KeepPolicy = _ => _policy;
        UseCold(engine);
        return engine;
    }

    /// <summary>Each differs from the one before in a part of its bytes, which can't be compressed.</summary>
    private static List<byte[]> Make(int count, int size, double changed = 0.02)
    {
        var random = new Random(size + 1);
        List<byte[]> all = [Data(size, size)];
        while (all.Count < count)
        {
            var next = all[^1].ToArray();
            random.NextBytes(next.AsSpan(random.Next(size / 2), (int)(size * changed)));
            all.Add(next);
        }

        return all;
    }

    private static async Task<byte[]> Read(StorageEngine engine, FileEntry file)
    {
        var content = (await engine.OpenAsync(Project, file.Path, version: file.Version))!;
        if (content.Stream is null) return content.Bytes.ToArray();
        await using var stream = content.Stream;
        var data = new byte[file.Length];
        await stream.ReadExactlyAsync(data);
        return data;
    }

    /// <summary>Oldest first, with the current one.</summary>
    private static List<FileEntry> All(StorageEngine engine, string path) => [.. engine.Versions(Project, path).Select(v => v.File).Reverse()];

    private static async Task Check(StorageEngine engine, string path, IReadOnlyList<byte[]> oldestFirst)
    {
        var versions = All(engine, path);
        Assert.Equal(oldestFirst.Count, versions.Count);
        for (var i = 0; i < versions.Count; i++) Assert.Equal(oldestFirst[i], await Read(engine, versions[i]));
        if (engine.Find(Project, path) is { } current) Assert.False(current.IsDifference);
    }

    // In segments; as files with a small difference; and with one that is a file too.
    [Theory]
    [InlineData(3000, 0.02, 1)]
    [InlineData(3000, 0.02, 2)]
    [InlineData(200_000, 0.02, 1)]
    [InlineData(400_000, 0.25, 2)]
    public async Task Every_version_is_read_as_it_was(int size, double changed, int copies)
    {
        var data = Make(6, size, changed);
        await using (var engine = await Open(copies, copies))
        {
            foreach (var one in data) await Put(engine, "a", one);
            var before = All(engine, "a");
            var freed = await engine.StoreDifferencesAsync();
            var after = All(engine, "a");
            Assert.All(after.SkipLast(1), v => Assert.True(v.IsDifference && v.StoredLength < size / 2));
            Assert.Equal(before.Sum(v => v.StoredLength * copies) - after.Sum(v => v.StoredLength * copies), freed);
            Assert.Equal(before.Select(v => (v.Version, v.Modified, v.Hash, v.Length)), after.Select(v => (v.Version, v.Modified, v.Hash, v.Length)));
            await Check(engine, "a", data);
            Assert.Equal(0, await engine.StoreDifferencesAsync());
            await DeleteRemaining(engine, size <= 64 * 1024 ? 0 : copies * (changed > 0.2 ? 6 : 1));
            await Check(engine, "a", data);
        }

        await using (var engine = await Open(copies, copies))
        {
            await Check(engine, "a", data);
            await engine.CheckAsync();
            Assert.Equal(5, All(engine, "a").Count(v => v.IsDifference));
        }

        Assert.Empty(_problems);
    }

    [Theory]
    [InlineData(3000)]
    [InlineData(200_000)]
    public async Task Any_version_can_be_restored(int size)
    {
        var data = Make(5, size);
        await using (var engine = await Open())
        {
            foreach (var one in data) await Put(engine, "a", one);
            await engine.StoreDifferencesAsync();

            // One in the middle that another one needs, then the oldest.
            foreach (var i in new[] { 2, 0 })
            {
                var restored = await engine.RestoreVersionAsync(Project, "a", All(engine, "a")[i].Version);
                Assert.False(restored!.IsDifference);
                var moved = data[i];
                data.RemoveAt(i);
                data.Add(moved);
                Assert.Equal(moved, await Get(engine, "a"));
                await Check(engine, "a", data);
                await engine.StoreDifferencesAsync();
                await Check(engine, "a", data);
            }

            await engine.DeleteAsync(Project, "a");
            await engine.StoreDifferencesAsync();
            await engine.RestoreVersionAsync(Project, "a", All(engine, "a")[1].Version);
            data = [data[0], .. data.Skip(2), data[1]];
            await Check(engine, "a", data);
        }

        await using var again = await Open();
        await Check(again, "a", data);
        Assert.Empty(_problems);
    }

    [Theory]
    [InlineData(3000, 0.02)]
    [InlineData(400_000, 0.25)]
    public async Task Removing_a_version_leaves_those_that_need_it(int size, double changed)
    {
        for (var seed = 0; seed < 3; seed++)
        {
            var data = Make(7, size, changed);
            var path = $"a{seed}";
            var random = new Random(seed);
            for (var round = 0; round < 6; round++)
            {
                await using var engine = await Open();
                if (round == 0)
                {
                    foreach (var one in data) await Put(engine, path, one);
                    await engine.StoreDifferencesAsync();
                }

                var i = random.Next(data.Count - 1);
                Assert.Equal(1, await engine.PurgeAsync(Project, path, All(engine, path)[i].Version));
                data.RemoveAt(i);
                await Check(engine, path, data);
                await engine.MaintainAsync();
                await Check(engine, path, data);
            }

            Assert.Single(data);
        }

        Assert.Empty(_problems);
    }

    [Fact]
    public async Task Versions_expire_from_the_oldest_on()
    {
        var data = Make(12, 3000);
        await using (var engine = await Open())
        {
            foreach (var one in data) await Put(engine, "a", one);
            await engine.StoreDifferencesAsync();
            _policy = _policy! with { MaxVersions = 4 };
            await engine.MaintainAsync();
            await Check(engine, "a", data[^5..]);
            data.Add(Data(3000, 77));
            await Put(engine, "a", data[^1]);
            await Check(engine, "a", data[^5..]);
        }

        await using var again = await Open();
        await Check(again, "a", data[^5..]);
        Assert.Equal(4, await again.PurgeAsync(Project, "a"));
        await Check(again, "a", data[^1..]);
        Assert.Empty(_problems);
    }

    [Fact]
    public async Task At_most_eight_others_are_read_for_a_version()
    {
        var data = Make(30, 3000);
        await using var engine = await Open();
        foreach (var one in data) await Put(engine, "at once", one);
        await engine.StoreDifferencesAsync();
        foreach (var one in data)
        {
            await Put(engine, "one by one", one);
            await engine.StoreDifferencesAsync();
        }

        foreach (var path in new[] { "at once", "one by one" })
        {
            var inARow = 0;
            foreach (var version in All(engine, path))
            {
                inARow = version.IsDifference ? inARow + 1 : 0;
                Assert.InRange(inARow, 0, 8);
            }

            Assert.InRange(All(engine, path).Count(v => v.IsDifference), 25, 27);
            await Check(engine, path, data);
        }
    }

    [Fact]
    public async Task The_same_content_may_come_back()
    {
        var two = Make(2, 3000);
        List<byte[]> data = [two[0], two[1], two[0], two[1], two[0]];
        await using var engine = await Open();
        foreach (var one in data) await Put(engine, "a", one);
        await engine.StoreDifferencesAsync();
        Assert.Equal(4, All(engine, "a").Count(v => v.IsDifference));
        await Check(engine, "a", data);
        while (data.Count > 1)
        {
            await engine.PurgeAsync(Project, "a", All(engine, "a")[data.Count - 2].Version);
            data.RemoveAt(data.Count - 2);
            await Check(engine, "a", data);
        }
    }

    [Fact]
    public async Task What_is_in_cold_storage_can_be_needed_too()
    {
        var data = Make(4, 5000);
        await using (var engine = await Open())
        {
            foreach (var one in data) await Put(engine, "a", one);
            await engine.StoreDifferencesAsync();
            foreach (var i in new[] { 1, 3 }) Assert.True(await Freeze(engine, All(engine, "a")[i]));
            Assert.Equal([(true, false), (false, true), (true, false), (false, true)], All(engine, "a").Select(v => (v.IsDifference, v.IsCold)));
            await Check(engine, "a", data);
        }

        await using (var engine = await Open())
        {
            await Check(engine, "a", data);
            foreach (var i in new[] { 1, 3 }) Assert.True(await Freeze(engine, All(engine, "a")[i]));
            await Check(engine, "a", data);
            Assert.DoesNotContain(All(engine, "a"), v => v.IsCold);
        }

        Assert.Empty(_problems);
    }

    [Fact]
    public async Task A_damaged_version_takes_only_those_that_need_it_with_it()
    {
        var data = Make(4, 3000);
        await using (var engine = await Open())
        {
            foreach (var one in data) await Put(engine, "a", one);
            await engine.StoreDifferencesAsync();
            for (var i = 0; i < 60; i++) await Put(engine, $"b{i}", Data(1000, i)); // Only the newest segment is read whole at the start.
        }

        Location place;
        await using (var engine = await Open()) place = All(engine, "a")[1].Locations[0];
        var segment = place.Segment.Path;
        var bytes = await File.ReadAllBytesAsync(segment);
        bytes[place.Offset + 40] ^= 1;
        await File.WriteAllBytesAsync(segment, bytes);

        await using (var engine = await Open())
        {
            var versions = All(engine, "a");
            foreach (var i in new[] { 0, 1 }) Assert.Equal(StorageError.Corrupt, (await Assert.ThrowsAsync<StorageException>(() => Read(engine, versions[i]))).Error);
            foreach (var i in new[] { 2, 3 }) Assert.Equal(data[i], await Read(engine, versions[i]));
            Assert.Equal(StorageError.Corrupt, (await Assert.ThrowsAsync<StorageException>(() => engine.RestoreVersionAsync(Project, "a", versions[0].Version))).Error);

            // It can still be removed.
            Assert.Equal(1, await engine.PurgeAsync(Project, "a", versions[1].Version).WaitAsync(TimeSpan.FromSeconds(20)));
            Assert.Equal(1, await engine.PurgeAsync(Project, "a", versions[0].Version).WaitAsync(TimeSpan.FromSeconds(20)));
            await Check(engine, "a", data[2..]);
        }
    }

    [Fact]
    public async Task A_crash_while_versions_are_stored_as_differences_loses_none()
    {
        var data = Make(5, 1000);
        var segment = Path.Combine(_root, "d0", "segments", "00000001.seg");
        await using (var engine = await Open(segmentSize: 1024 * 1024))
            foreach (var one in data) await Put(engine, "a", one);
        var before = (await File.ReadAllBytesAsync(segment)).Length;
        await using (var engine = await Open(segmentSize: 1024 * 1024))
        {
            await engine.StoreDifferencesAsync();
            await engine.PurgeAsync(Project, "a", All(engine, "a")[1].Version); // Writes one as a whole again.
        }

        var bytes = await File.ReadAllBytesAsync(segment);
        for (var length = before; length <= bytes.Length; length += length < bytes.Length ? Math.Min(37, bytes.Length - length) : 1)
        {
            await File.WriteAllBytesAsync(segment, bytes[..length]);
            await using var engine = await Open(segmentSize: 1024 * 1024);
            await Check(engine, "a", length < bytes.Length ? data : [data[0], .. data[2..]]);
        }
    }

    [Fact]
    public async Task With_a_drive_lost_all_versions_are_there()
    {
        var data = Make(6, 3000);
        Guid lost;
        await using (var engine = await Open(3, 2))
        {
            foreach (var one in data) await Put(engine, "a", one);
            var before = All(engine, "a");
            await engine.StoreDifferencesAsync();
            // Where a version was whole, it must not seem to be still.
            Assert.All(before.Zip(All(engine, "a")), v => Assert.Empty(v.First.Locations.Select(l => l.Drive).Except(v.Second.Locations.Select(l => l.Drive))));
            await engine.RestoreCopiesAsync();
            await engine.PurgeAsync(Project, "a", All(engine, "a")[2].Version);
            data.RemoveAt(2);
            await engine.RestoreCopiesAsync();
            lost = engine.DriveStats()[1].Id;
        }

        Directory.Delete(Path.Combine(_root, "d1"), recursive: true);
        _abandoned.Add(lost);
        await using var again = await Open(3, 2);
        await Check(again, "a", data);
        await again.RestoreCopiesAsync();
        Assert.All(All(again, "a"), v => Assert.Equal(2, v.Locations.Length));
        await Check(again, "a", data);
    }

    [Fact]
    public async Task Nothing_is_stored_that_way_where_it_does_not_pay_or_is_not_wanted()
    {
        await using (var engine = await Open(change: o => o.VersionDifferences = false))
        {
            foreach (var one in Make(3, 3000)) await Put(engine, "a", one);
            Assert.Equal(0, await engine.StoreDifferencesAsync());
        }

        await using (var engine = await Open(change: o => o.CompressionLevel = 0)) Assert.Equal(0, await engine.StoreDifferencesAsync());
        await using (var engine = await Open())
        {
            await engine.PurgeAsync(Project, "a");
            for (var i = 0; i < 3; i++) await Put(engine, "nothing in common", Data(3000, i));
            foreach (var one in Make(3, 200)) await Put(engine, "tiny", one);
            foreach (var one in Make(3, 3000)) await engine.PutAsync(Project, "image", "image/png", new MemoryStream(one));
            Assert.Equal(0, await engine.StoreDifferencesAsync());
        }
    }

    [Fact]
    public async Task A_version_may_go_while_another_is_compared_with_it()
    {
        var data = Make(3, 20_000);
        await using var engine = await Open(segmentSize: 1024 * 1024);
        var random = new Random(5);
        for (var i = 0; i < 400; i++)
        {
            var path = $"a{i}";
            foreach (var one in data) await Put(engine, path, one);
            var middle = All(engine, path)[1].Version;
            var storing = Task.Run(engine.StoreDifferencesAsync);
            SpinWait.SpinUntil(() => false, TimeSpan.FromMicroseconds(random.Next(3000)));
            Assert.Equal(1, await engine.PurgeAsync(Project, path, middle));
            await storing;
            await Check(engine, path, [data[0], data[2]]);
        }
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(3, 2)]
    public async Task It_goes_on_beside_everything_else(int drives, int copies)
    {
        var data = Make(40, 2500);
        var known = data.ToDictionary(d => BlobHash.Read(System.Security.Cryptography.SHA256.HashData(d)));
        await using (var engine = await Open(drives, copies))
        {
            using var done = new CancellationTokenSource();
            Func<Task>[] work = [engine.StoreDifferencesAsync, engine.MaintainAsync, engine.RestoreCopiesAsync];
            var background = work.Select(w => Task.Run(async () =>
            {
                while (!done.IsCancellationRequested) await w();
            })).ToList();
            await Parallel.ForEachAsync(Enumerable.Range(0, 4000), new ParallelOptions { MaxDegreeOfParallelism = 12 }, async (i, _) =>
            {
                var random = new Random(i);
                var path = $"p{random.Next(12)}";
                var versions = All(engine, path);
                var one = versions.Count > 0 ? versions[random.Next(versions.Count)] : null;
                switch (random.Next(10))
                {
                    case < 4: await Put(engine, path, data[i / 100]); break;
                    case 4 when one is not null: await engine.PurgeAsync(Project, path, one.Version); break;
                    case 5 when one is not null: await engine.RestoreVersionAsync(Project, path, one.Version); break;
                    case 6 when random.Next(4) == 0: await engine.DeleteAsync(Project, path); break;
                    case 7 when one is not null && random.Next(3) == 0: await Freeze(engine, one); break;
                    default:
                        if (one is not null && await engine.OpenAsync(Project, path, version: one.Version) is { Stream: null } read) Assert.Equal(known[one.Hash], read.Bytes.ToArray());
                        break;
                }
            });
            await done.CancelAsync();
            await Task.WhenAll(background);
        }

        await using var again = await Open(drives, copies);
        var differences = 0;
        for (var i = 0; i < 12; i++)
        {
            foreach (var version in All(again, $"p{i}"))
            {
                Assert.Equal(known[version.Hash], await Read(again, version));
                differences += version.IsDifference ? 1 : 0;
            }
        }

        Assert.True(differences > 5, $"{differences}");
        Assert.True(_problems.Count == 0, string.Join('\n', _problems));
    }
}
