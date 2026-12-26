using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using Zefirin.Contracts;
using Zefirin.Storage;

namespace Zefirin.Tests;

/// <summary>The numbers of what compression and the like save.</summary>
public sealed class SpaceSavedTests : StorageTestBase
{
    private async Task<StorageEngine> Open(int copies)
    {
        var options = Options(copies, segmentSize: 60_000);
        options.Copies = copies;
        options.MaintenanceInterval = TimeSpan.Zero;
        options.MaxDeletedAge = TimeSpan.FromMilliseconds(1);
        options.InlineLimit = 8 * 1024;
        var engine = await StorageEngine.OpenAsync(options);
        engine.KeepPolicy = _ => new KeepPolicy(TimeSpan.FromDays(1000), 6);
        // Not a real one, but smaller.
        engine.Jpegs = new JpegPacking((jpeg, _) => Task.FromResult<byte[]?>(jpeg[..(jpeg.Length / 2)]), (packed, _, _) => Task.FromResult<byte[]>([.. packed, .. packed]));
        engine.PackJpegs = true;
        UseCold(engine);
        return engine;
    }

    /// <summary>The same numbers, counted anew from all entries.</summary>
    private static void Check(StorageEngine engine)
    {
        var current = engine.List(Project, limit: 100_000).Files;
        var older = engine.OlderVersions(Project);
        List<FileEntry> all = [.. current, .. older];
        Saving Of(Func<FileEntry, bool> which) => new(all.Count(which), all.Where(which).Sum(f => f.Length), all.Where(which).Sum(f => f.StoredLength));
        long Stored(IEnumerable<FileEntry> files) => files.GroupBy(f => f.IsExternal ? f.ExternalId.ToString() : f.Path + "\n" + f.Version).Sum(g => g.First().StoredLength);
        var stats = engine.Stats(Project);
        Assert.Equal((Of(f => f.IsCompressed), Of(f => f.IsJxl), Of(f => f.IsDifference)), (stats.Saved.Compression, stats.Saved.Jpegs, stats.Saved.Differences));
        Assert.Equal(all.Sum(f => f.StoredLength) - Stored(all), stats.Saved.Repeated.Bytes - stats.Saved.Repeated.StoredBytes);
        Assert.Equal(all.Count(f => f.IsExternal) - all.Where(f => f.IsExternal).DistinctBy(f => f.ExternalId).Count(), stats.Saved.Repeated.Files);
        Assert.Equal((Stored(current), Stored(all) - Stored(current)), (stats.StoredBytes, stats.VersionStoredBytes));

        // What is saved and what is stored make up everything that was uploaded.
        var cold = all.Where(f => f.IsCold).Sum(f => f.Length - f.StoredLength);
        var saved = new[] { stats.Saved.Compression, stats.Saved.Jpegs, stats.Saved.Differences, stats.Saved.Repeated }.Sum(s => s.Bytes - s.StoredBytes);
        Assert.Equal(stats.Bytes + stats.VersionBytes, stats.StoredBytes + stats.VersionStoredBytes + saved + cold);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task The_numbers_are_right_whatever_happens(int copies)
    {
        var random = new Random(copies);
        var text = Encoding.UTF8.GetBytes(string.Concat(Enumerable.Range(0, 3000).Select(i => $"line {i % 50} of some text\n")));
        var seen = default(Savings);
        for (var round = 0; round < 4; round++)
        {
            await using var engine = await Open(copies);
            Check(engine);
            for (var i = 0; i < 250; i++)
            {
                var path = $"p{random.Next(25)}";
                var versions = engine.Versions(Project, path);
                switch (random.Next(9))
                {
                    case 0: await Put(engine, path, text[..random.Next(200, text.Length)]); break;
                    case 1: await Put(engine, path, Data(20_000, random.Next(3))); break; // The same content again and again.
                    case 2: await Put(engine, path, Data(random.Next(2, 5) * 1000, 7)); break; // One has the beginning of the other.
                    case 3:
                        var half = Data(10_000, i);
                        await engine.PutAsync(Project, path, "image/jpeg", new MemoryStream([.. half, .. half]));
                        break;
                    case 4: await engine.DeleteAsync(Project, path); break;
                    case 5 when versions.Count > 0: await engine.RestoreVersionAsync(Project, path, versions[random.Next(versions.Count)].File.Version); break;
                    case 6 when versions.Count > 0: await engine.PurgeAsync(Project, path, versions[random.Next(versions.Count)].File.Version); break;
                    case 7 when versions.Count > 0 && random.Next(3) == 0: await Freeze(engine, versions[random.Next(versions.Count)].File); break;
                }

                if (i % 60 == 59)
                {
                    await engine.StoreDifferencesAsync();
                    await engine.DeduplicateAsync();
                    await engine.PackJpegsAsync();
                    await engine.MaintainAsync();
                }

                if (i % 10 == 9) Check(engine);
            }

            Check(engine);
            seen += engine.Stats(Project).Saved;
        }

        Assert.All([seen.Compression, seen.Jpegs, seen.Differences, seen.Repeated], s => Assert.True(s.Files > 0 && s.Bytes > s.StoredBytes, $"{seen}"));
        await using var last = await Open(copies);
        await last.DropProjectAsync(Project);
        Assert.Equal(new ProjectStats(0, 0, 0), last.Stats(Project));
    }

    [Fact]
    public async Task Work_in_the_background_is_counted()
    {
        await using var engine = await Open(1);
        engine.KeepPolicy = null;
        for (var i = 0; i < 200; i++) await Put(engine, $"f{i}", Data(1000, i));
        await engine.DeleteAsync(Project, "f3");
        await Task.Delay(10);
        await engine.MaintainAsync();
        var erased = engine.Maintenance;
        Assert.Equal((0L, 0L, true), (erased.Compacted, erased.CopiedBytes, erased.ErasedBytes is > 1000 and < 2000));

        var before = engine.DriveStats()[0].SegmentBytes;
        for (var i = 0; i < 50; i++) await engine.DeleteAsync(Project, $"f{i}");
        await Put(engine, "last", Data(1000));
        var written = engine.DriveStats()[0].SegmentBytes - before;
        await Task.Delay(10);
        await engine.MaintainAsync();
        var done = engine.Maintenance;
        Assert.True(done is { Compacted: > 0, FreedBytes: > 30_000, CopiedBytes: > 0 }, $"{done}");
        Assert.Equal(before + written - done.FreedBytes, engine.DriveStats()[0].SegmentBytes);
    }
}

public sealed class SpaceSavedApiTests : ApiTestBase
{
    [Fact]
    public async Task Savings_are_in_the_statistics_and_metrics()
    {
        const string shop = "/v1/projects/shop";
        var text = string.Concat(Enumerable.Repeat("the same line again and again\n", 200));
        (await _admin.PatchAsync(shop, JsonContent.Create(new UpdateProject(Versions: new VersionSettings(30)), ZefirinJson.Default.UpdateProject))).EnsureSuccessStatusCode();
        await _admin.PutAsync($"{shop}/files/a", Text(text));
        await _admin.PutAsync($"{shop}/files/a", Text(text + "more"));

        // Counts only if the client takes it compressed.
        await _admin.GetByteArrayAsync($"{shop}/files/a");
        using var request = new HttpRequestMessage(HttpMethod.Get, $"{shop}/files/a") { Headers = { AcceptEncoding = { new StringWithQualityHeaderValue("zstd") } } };
        var sent = (await (await _admin.SendAsync(request)).Content.ReadAsByteArrayAsync()).Length;

        var project = (await _admin.GetFromJsonAsync(shop, ZefirinJson.Default.ProjectInfo))!;
        var length = 2 * text.Length + 4;
        Assert.Equal((2L, (long)length), (project.Saved!.Compression.Files, project.Saved.Compression.Bytes));
        Assert.Equal(length - project.StoredBytes - project.OldVersionStoredBytes, project.Saved.Bytes);
        Assert.InRange(project.OldVersionStoredBytes, 1, 500);

        var stats = (await _admin.GetFromJsonAsync("/v1/stats", ZefirinJson.Default.ServerStats))!;
        Assert.Equal((project.Saved, 1L, (long)text.Length, project.OldVersionStoredBytes), (stats.Saved, stats.OldVersions, stats.OldVersionBytes, stats.OldVersionStoredBytes));
        for (var i = 0; i < 100 && stats.Work!.TrafficSavedBytes == 0; i++)
        {
            await Task.Delay(20);
            stats = (await _admin.GetFromJsonAsync("/v1/stats", ZefirinJson.Default.ServerStats))!;
        }

        Assert.Equal(text.Length + 4 - sent, stats.Work!.TrafficSavedBytes);

        var metrics = await _admin.GetStringAsync("/metrics");
        Assert.Contains($"zefirin_project_saved_bytes{{project=\"shop\",by=\"compression\"}} {project.Saved.Bytes}\n", metrics);
        Assert.Contains("zefirin_project_saved_files{project=\"shop\",by=\"differences\"} 0\n", metrics);
        Assert.Contains($"zefirin_project_version_stored_bytes{{project=\"shop\"}} {project.OldVersionStoredBytes}\n", metrics);
        Assert.Contains($"zefirin_sent_saved_bytes_total {stats.Work.TrafficSavedBytes}\n", metrics);

        // Also without a request, what is stored is noted for each day.
        var days = (await _admin.GetFromJsonAsync($"{shop}/usage/days?days=2", ZefirinJson.Default.IReadOnlyListUsageDay))!;
        Assert.Equal([null, project.StoredBytes], days.Select(d => d.StoredBytes));
        await StopAsync();
        Start();
        Assert.Equal(project.StoredBytes, (await _admin.GetFromJsonAsync("/v1/usage?days=1", ZefirinJson.Default.ServerUsage))!.Days[^1].StoredBytes);
    }
}
