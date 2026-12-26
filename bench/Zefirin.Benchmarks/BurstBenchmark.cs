using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;

/// <summary>How much downloads suffer while many images are processed, and visitors while images are processed early.</summary>
internal static partial class HttpBenchmark
{
    private const int Rounds = 3, Downloads = 500, DownloadSize = 64 * 1024, Downloaders = 32, Visitors = 64, MaxPhotos = 100, Presets = 40;
    private static readonly string[] Formats = ["jxl", "avif", "webp", "basic"];

    /// <param name="photos">Folder with JPEGs, which are only read.</param>
    public static async Task RunBurstAsync(string file, string photos)
    {
        var targets = JsonSerializer.Deserialize<Dictionary<string, Target>>(await File.ReadAllBytesAsync(file), JsonSerializerOptions.Web)!.Where(t => t.Value.Type == "zefirin");
        var paths = Directory.EnumerateFiles(photos, "*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true })
            .Where(f => Path.GetExtension(f).ToLowerInvariant() is ".jpg" or ".jpeg").Order(StringComparer.Ordinal).ToArray();
        new Random(1).Shuffle(paths); // The same choice every time.
        var images = paths.Take(MaxPhotos).Select(File.ReadAllBytes).ToArray();
        if (images.Length == 0) throw new ArgumentException("There are no JPEGs in this folder.");
        using var http = new HttpClient(new SocketsHttpHandler { UseCookies = false, UseProxy = false, AutomaticDecompression = DecompressionMethods.None }) { Timeout = TimeSpan.FromMinutes(2) };
        foreach (var (name, target) in targets) await BurstAsync(http, name, target, images);
    }

    private static async Task BurstAsync(HttpClient http, string name, Target target, byte[][] images)
    {
        var place = $"burst-{Guid.NewGuid():N}"[..20];
        var project = $"/v1/projects/{place}";
        ByteArrayContent Content(byte[] data, string type) => new(data) { Headers = { ContentType = new MediaTypeHeaderValue(type) } };
        await SendAsync(http, target, HttpMethod.Post, "/v1/projects", JsonContent.Create(new { slug = place }));
        try
        {
            for (var i = 0; i < Presets; i++) await SendAsync(http, target, HttpMethod.Put, $"{project}/presets/w{i}", JsonContent.Create(new { width = 600 + i }));
            await Parallel.ForAsync(0, Downloads, async (i, _) => await SendAsync(http, target, HttpMethod.Put, $"{project}/files/data/{i}", Content(RandomNumberGenerator.GetBytes(DownloadSize), "application/octet-stream")));
            await Parallel.ForAsync(0, images.Length, async (i, _) => await SendAsync(http, target, HttpMethod.Put, $"{project}/files/photos/{i}.jpg", Content(images[i], "image/jpeg")));

            async Task DownloadAsync(State state)
            {
                state.Buffer ??= new byte[DownloadSize];
                using var response = await http.SendAsync(Request(target, HttpMethod.Get, $"{project}/files/data/{Random.Shared.Next(Downloads)}", null), HttpCompletionOption.ResponseHeadersRead);
                response.EnsureSuccessStatusCode();
                await using var body = await response.Content.ReadAsStreamAsync();
                await body.ReadExactlyAsync(state.Buffer);
            }

            // Every request is for a photo, size and format that nobody asked for before. The formats take turns, as they differ most.
            var next = -1L;
            async Task ImageAsync()
            {
                var i = Interlocked.Increment(ref next);
                var preset = i / images.Length / Formats.Length;
                if (preset >= Presets) throw new InvalidOperationException("All images are used up; use a folder with more photos.");
                using var response = await http.SendAsync(Request(target, HttpMethod.Get, $"{project}/files/photos/{i / Formats.Length % images.Length}.jpg?preset=w{preset}&format={Formats[i % Formats.Length]}", null));
                response.EnsureSuccessStatusCode();
            }

            var (alone, during) = (new List<(double PerSecond, double Median, double P99)>(), new List<(double PerSecond, double Median, double P99)>());
            var (processed, counted, processing) = (0L, 0L, 0.0);
            for (var round = 0; round < Rounds; round++)
            {
                alone.Add(await LoadAsync(Downloaders, DownloadAsync));
                var stop = false;
                var burst = Enumerable.Range(0, Visitors).Select(_ => Task.Run(async () =>
                {
                    while (!Volatile.Read(ref stop))
                    {
                        await ImageAsync();
                        Interlocked.Increment(ref processed);
                    }
                })).ToArray();
                await Task.Delay(1000); // Until all workers run.
                var (before, clock) = (Interlocked.Read(ref processed), Stopwatch.StartNew());
                during.Add(await LoadAsync(Downloaders, DownloadAsync));
                processing += clock.Elapsed.TotalSeconds;
                counted += Interlocked.Read(ref processed) - before;
                Volatile.Write(ref stop, true);
                await Task.WhenAll(burst);
            }

            var only = await LoadAsync(Visitors, _ => ImageAsync());
            var quiet = await LoadAsync(1, _ => ImageAsync());
            await SendAsync(http, target, HttpMethod.Put, $"{project}/presets/early", JsonContent.Create(new { width = 1200, early = true }));
            await Parallel.ForAsync(0, images.Length, async (i, _) => await SendAsync(http, target, HttpMethod.Put, $"{project}/files/new/{i}.jpg", Content(images[i], "image/jpeg")));
            var busy = await LoadAsync(1, _ => ImageAsync());

            Console.WriteLine($"{name}: median of {Rounds} rounds");
            Print($"  {DownloadSize / 1024} KB downloads alone", Middle(alone));
            Print("  ... during an image burst", Middle(during));
            Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"  {"images processed meanwhile",-34} {counted / processing,8:N0}/s"));
            Print("  Image burst without downloads", only);
            Print("  One visitor's new image, alone", quiet);
            Print("  ... during early processing", busy);
        }
        finally
        {
            await SendAsync(http, target, HttpMethod.Delete, project, null);
        }
    }

    private static (double PerSecond, double Median, double P99) Middle(List<(double PerSecond, double Median, double P99)> rounds)
    {
        double Of(Func<(double PerSecond, double Median, double P99), double> value) => rounds.Select(value).Order().ElementAt(rounds.Count / 2);
        return (Of(r => r.PerSecond), Of(r => r.Median), Of(r => r.P99));
    }

    private static void Print(string what, (double PerSecond, double Median, double P99) result) => Console.WriteLine(string.Create(
        CultureInfo.InvariantCulture, $"{what,-36} {result.PerSecond,8:N0}/s   median {result.Median,7:N2} ms   99% {result.P99,7:N1} ms"));
}
