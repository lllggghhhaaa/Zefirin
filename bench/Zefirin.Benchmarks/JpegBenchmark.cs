using System.Diagnostics;
using Zefirin.ImageWorker;

/// <summary>
/// What storing JPEGs as JPEG XL would save, and what getting the original bytes back would cost. Only reads the
/// photos; everything else happens in memory, on one thread.
/// </summary>
internal static class JpegBenchmark
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(60);
    private const int Rebuilds = 3;

    private sealed record Sample(int Effort, int Length, int Stored, double EncodeMs, double RebuildMs)
    {
        /// <summary>The same rule as for zstd: less than a tenth is not worth it.</summary>
        public bool Worthwhile => Stored <= Length - (Length / 10);
    }

    /// <param name="library">Folder with jxl.dll or libjxl.so. Null: wherever the system finds it.</param>
    /// <param name="efforts">From 1 to 9. None: 7. Up to 7 they hardly differ for JPEGs; from 8 on it takes many times longer.</param>
    public static void Run(string photos, string? library, params int[] efforts)
    {
        if (efforts.Length == 0) efforts = [7];
        if (library is not null) Jxl.Load(library);

        var version = Jxl.Version;
        var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true };
        var files = Directory.EnumerateFiles(photos, "*", options)
            .Where(f => Path.GetExtension(f).ToLowerInvariant() is ".jpg" or ".jpeg").Order(StringComparer.Ordinal).ToArray();
        // Mixed, so that stopping early still leaves a fair choice; always the same way, so that runs can be compared.
        new Random(1).Shuffle(files);

        var samples = new List<Sample>();
        var (measured, notJpeg, refused, different) = (0, 0, 0, 0);
        var clock = Stopwatch.StartNew();
        var warm = false;
        foreach (var file in files)
        {
            if (clock.Elapsed > Limit) break;
            var original = File.ReadAllBytes(file);
            if (!original.AsSpan().StartsWith((ReadOnlySpan<byte>)[0xFF, 0xD8, 0xFF]))
            {
                notJpeg++;
                continue;
            }

            if (!warm)
            {
                if (Jxl.Pack(original, efforts[0]) is { } first) Jxl.Unpack(first, original.Length);
                warm = true;
            }

            var results = new List<Sample>();
            foreach (var effort in efforts)
            {
                var start = Stopwatch.GetTimestamp();
                var stored = Jxl.Pack(original, effort);
                var encodeMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                if (stored is null)
                {
                    refused++;
                    break;
                }

                var times = new double[Rebuilds];
                var same = true;
                for (var i = 0; i < Rebuilds && same; i++)
                {
                    start = Stopwatch.GetTimestamp();
                    var rebuilt = Jxl.Unpack(stored, original.Length);
                    times[i] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                    same = rebuilt is not null && rebuilt.AsSpan().SequenceEqual(original);
                }

                if (!same)
                {
                    different++;
                    break;
                }

                results.Add(new Sample(effort, original.Length, stored.Length, encodeMs, Percentile(times, 0.5)));
            }

            // Only complete ones, so that every effort is measured with the same files.
            if (results.Count < efforts.Length) continue;
            samples.AddRange(results);
            measured++;
        }

        Console.WriteLine($"libjxl {version / 1_000_000}.{version / 1000 % 1000}.{version % 1000}, one thread, in memory. {measured + refused + different + notJpeg} of {files.Length} files in {clock.Elapsed.TotalSeconds:N0} s.");
        Console.WriteLine($"Rebuilt byte for byte: {measured}. Rebuilt wrongly: {different}. Refused by libjxl: {refused}. Not really JPEG: {notJpeg}.");
        if (measured == 0) return;

        Console.WriteLine();
        Console.WriteLine("Saved: if all files were converted. Rule: only files that get at least a tenth smaller are.");
        Header("Effort");
        foreach (var effort in samples.GroupBy(s => s.Effort)) Print(effort.Key.ToString(), [.. effort]);

        Console.WriteLine();
        Header($"Effort {efforts[0]}");
        foreach (var (name, from, to) in new[] { ("< 100 KB", 0, 100), ("< 500 KB", 100, 500), ("< 2 MB", 500, 2048), ("< 8 MB", 2048, 8192), (">= 8 MB", 8192, int.MaxValue) })
        {
            var some = samples.Where(s => s.Effort == efforts[0] && s.Length / 1024 >= from && s.Length / 1024 < to).ToArray();
            if (some.Length > 0) Print(name, some);
        }
    }

    private static void Header(string first) =>
        Console.WriteLine($"{first,-9} {"Files",6} {"Average",10} {"Saved",7} {"Rule",7} {"Encode",10} {"MB/s",6} {"Rebuild",10} {"95%",10} {"MB/s",6}");

    private static void Print(string name, Sample[] samples)
    {
        var total = samples.Sum(s => (double)s.Length);
        var saved = 1 - (samples.Sum(s => (double)s.Stored) / total);
        var ruled = samples.Where(s => s.Worthwhile).Sum(s => (double)s.Length - s.Stored) / total;
        double Speed(Func<Sample, double> ms) => total / 1_000_000 / (samples.Sum(ms) / 1000);
        double[] rebuild = [.. samples.Select(s => s.RebuildMs)];
        Console.WriteLine(
            $"{name,-9} {samples.Length,6} {total / samples.Length / 1024,7:N0} KB {saved * 100,6:N1}% {ruled * 100,6:N1}% " +
            $"{Percentile([.. samples.Select(s => s.EncodeMs)], 0.5),7:N1} ms {Speed(s => s.EncodeMs),6:N1} " +
            $"{Percentile(rebuild, 0.5),7:N1} ms {Percentile(rebuild, 0.95),7:N1} ms {Speed(s => s.RebuildMs),6:N1}");
    }

    private static double Percentile(double[] values, double part)
    {
        Array.Sort(values);
        return values[(int)Math.Ceiling(part * values.Length) - 1];
    }
}
