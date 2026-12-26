using System.Diagnostics;
using Zefirin.Storage;

// Compares the segment engine with the obvious alternative, one fsynced file per blob, on the same disk.
// Usage: dotnet run -c Release --project bench/Zefirin.Benchmarks [folder]
// With "start" as second argument, it measures how long a start takes, and what a dictionary saves. A number of files may follow.
// With "http" and a JSON file as second and third, it compares running servers over HTTP; see docs/development.md. Sizes in KB may follow.
// With "burst", the same JSON file and a folder with photos, it measures downloads while images are processed; see docs/development.md.
// With "jpeg", a folder with photos and the folder of libjxl, it measures storing JPEGs as JPEG XL; see docs/development.md.

const int writers = 64;
if (args.ElementAtOrDefault(1) == "http")
{
    await HttpBenchmark.RunAsync(args[2], [.. args[3..].Select(int.Parse)]);
    return;
}

if (args.ElementAtOrDefault(1) == "burst")
{
    await HttpBenchmark.RunBurstAsync(args[2], args[3]);
    return;
}

if (args.ElementAtOrDefault(1) == "jpeg")
{
    JpegBenchmark.Run(args[2], args.ElementAtOrDefault(3), [.. args.Skip(4).Select(int.Parse)]);
    return;
}

var root = Directory.CreateDirectory(Path.Combine(args.FirstOrDefault() ?? Path.GetTempPath(), $"zefirin-bench-{Guid.NewGuid():N}")).FullName;
var project = Guid.CreateVersion7();
if (args.ElementAtOrDefault(1) == "start")
{
    try
    {
        await StartAsync(root, project, args.Length > 2 ? int.Parse(args[2]) : 300_000);
    }
    finally
    {
        Directory.Delete(root, recursive: true);
    }

    return;
}

Console.WriteLine($"{writers} at a time, every write on disk before it counts. Reads come mostly from the system's cache.");
Console.WriteLine($"{"Size",8} {"Store",-10} {"Writes/s",10} {"Reads/s",10}");

try
{
    foreach (var (size, count) in new[] { (1024, 10_000), (16 * 1024, 5_000), (64 * 1024, 2_000) })
    {
        var data = new byte[size];
        Random.Shared.NextBytes(data);
        var text = Text(size);

        var files = Directory.CreateDirectory(Path.Combine(root, $"files-{size}")).FullName;
        string FilePath(int i) => Path.Combine(files, (i % 256).ToString("x2"), i.ToString());
        for (var i = 0; i < 256; i++) Directory.CreateDirectory(Path.Combine(files, i.ToString("x2")));
        await MeasureAsync("Files", size, count, async i =>
        {
            await using var file = new FileStream(FilePath(i), FileMode.Create, FileAccess.Write, FileShare.None, 0, FileOptions.Asynchronous);
            await file.WriteAsync(data);
            file.Flush(flushToDisk: true);
        }, async i => (await File.ReadAllBytesAsync(FilePath(i))).Length);

        await using var engine = await StorageEngine.OpenAsync(
            new StorageOptions { Drives = [Path.Combine(root, $"engine-{size}")], MinFreeBytes = 0 }, []);
        await MeasureAsync("Zefirin", size, count,
            i => engine.PutAsync(project, $"dir/{i}", "application/octet-stream", new MemoryStream(data), new PutOptions()),
            async i => (await engine.OpenAsync(project, $"dir/{i}"))!.Bytes.Length);
        await MeasureAsync("  text", size, count,
            i => engine.PutAsync(project, $"text/{i}", "text/plain", new MemoryStream(text), new PutOptions()),
            async i => (await engine.OpenAsync(project, $"text/{i}"))!.Bytes.Length);
        await MeasureAsync("  as zstd", size, count, null, async i => (await engine.OpenAsync(project, $"text/{i}", acceptZstd: true))!.Bytes.Length > 0 ? size : 0);

        // Both on the same disk here, so on two disks it is faster.
        await using var copied = await StorageEngine.OpenAsync(
            new StorageOptions { Drives = [Path.Combine(root, $"copy1-{size}"), Path.Combine(root, $"copy2-{size}")], Copies = 2, MinFreeBytes = 0 }, []);
        await MeasureAsync("  2 copies", size, count,
            i => copied.PutAsync(project, $"dir/{i}", "application/octet-stream", new MemoryStream(data), new PutOptions()),
            async i => (await copied.OpenAsync(project, $"dir/{i}"))!.Bytes.Length);
    }
}
finally
{
    Directory.Delete(root, recursive: true);
}

static async Task StartAsync(string root, Guid project, int count)
{
    var options = new StorageOptions { Drives = [Path.Combine(root, "start")], MinFreeBytes = 0, MaintenanceInterval = TimeSpan.Zero, SegmentSize = 64 * 1024 * 1024 };
    static byte[] Json(int i) => System.Text.Encoding.UTF8.GetBytes(
        $$"""{"id":{{i * 7919L}},"type":"order","customer":{"name":"Customer {{i % 9973}}","country":"{{(i % 3 == 0 ? "Germany" : "Brazil")}}"},"items":[{"sku":"{{i * 31L % 100_003}}","count":{{i % 7 + 1}}}],"currency":"EUR","status":"{{(i % 4 == 0 ? "shipped" : "waiting for payment")}}","total":{{i % 1000}}.50}""");
    var clock = Stopwatch.StartNew();
    async Task Time(string what)
    {
        var before = GC.GetTotalMemory(forceFullCollection: true);
        clock.Restart();
        await using var opened = await StorageEngine.OpenAsync(options, []);
        var time = clock.Elapsed.TotalSeconds;
        Console.WriteLine($"{what,-40} {time,6:N2} s, {(GC.GetTotalMemory(forceFullCollection: true) - before) / opened.Stats(project).Files} bytes of memory per file");
    }

    long Stored(StorageEngine engine) => engine.Stats(project).StoredBytes;
    var parallel = new ParallelOptions { MaxDegreeOfParallelism = writers };
    await using (var engine = await StorageEngine.OpenAsync(options, []))
    {
        await Parallel.ForAsync(0, count / 2, parallel, async (i, _) => await engine.PutAsync(project, $"orders/{i}", "application/json", new MemoryStream(Json(i)), new PutOptions()));
        var before = Stored(engine);
        clock.Restart();
        var trained = await engine.TrainAsync();
        Console.WriteLine($"Dictionaries made: {trained}, in {clock.Elapsed.TotalSeconds:N2} s");
        await Parallel.ForAsync(count / 2, count, parallel, async (i, _) => await engine.PutAsync(project, $"orders/{i}", "application/json", new MemoryStream(Json(i)), new PutOptions()));
        Console.WriteLine($"Bytes per file of {Json(1000).Length}: {before / (count / 2)} without, {(Stored(engine) - before) / (count / 2)} with a dictionary");
        await Parallel.ForAsync(0, 40_000, parallel, async (i, _) =>
        {
            var data = new byte[8000];
            Random.Shared.NextBytes(data);
            await engine.PutAsync(project, $"data/{i}", "application/octet-stream", new MemoryStream(data), new PutOptions());
        });
    }

    await Time("Start, reading the segments");
    await using (var engine = await StorageEngine.OpenAsync(options, []))
    {
        clock.Restart();
        await engine.MaintainAsync();
        Console.WriteLine($"{"Writing the indexes",-40} {clock.Elapsed.TotalSeconds,6:N2} s");
    }

    await Time("Start with indexes");
    await Time("Start with indexes");
}

// Random words: about as compressible as real text.
static byte[] Text(int size)
{
    var random = new Random(1);
    var words = Enumerable.Range(0, 500).Select(_ => string.Concat(Enumerable.Range(0, random.Next(2, 10)).Select(_ => (char)random.Next('a', 'z' + 1)))).ToArray();
    var text = new System.Text.StringBuilder();
    while (text.Length < size) text.Append(words[random.Next(words.Length)]).Append(' ');
    return System.Text.Encoding.ASCII.GetBytes(text.ToString(0, size));
}

static async Task MeasureAsync(string name, int size, int count, Func<int, Task>? write, Func<int, Task<int>> read)
{
    var options = new ParallelOptions { MaxDegreeOfParallelism = writers };
    var clock = Stopwatch.StartNew();
    if (write is not null) await Parallel.ForAsync(0, count, options, async (i, _) => await write(i));
    var writes = write is null ? 0 : count / clock.Elapsed.TotalSeconds;

    clock.Restart();
    await Parallel.ForAsync(0, count, options, async (i, _) =>
    {
        if (await read(i) != size) throw new InvalidOperationException("Wrong length.");
    });
    Console.WriteLine($"{size / 1024 + " KB",8} {name,-10} {(write is null ? "-" : writes.ToString("N0")),10} {count / clock.Elapsed.TotalSeconds,10:N0}");
}
