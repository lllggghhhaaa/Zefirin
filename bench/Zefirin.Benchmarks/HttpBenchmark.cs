using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

/// <summary>The same uploads and downloads against several servers, one after another, all with the same plain HTTP client.</summary>
internal static partial class HttpBenchmark
{
    /// <param name="Url">For Zefirin; Key is its admin key.</param>
    private sealed record Target(string Type, string? Url = null, string? Key = null, string? Endpoint = null, string? Region = null, string? Bucket = null, string? AccessKeyId = null, string? SecretAccessKey = null);

    private static readonly (int Size, int Workers)[] Loads = [(1024, 32), (64 * 1024, 32), (1024 * 1024, 16), (16 * 1024 * 1024, 4)];
    private static readonly TimeSpan Phase = TimeSpan.FromSeconds(2.5);

    /// <param name="sizes">Only these, in KB. None: all.</param>
    public static async Task RunAsync(string file, params int[] sizes)
    {
        var targets = JsonSerializer.Deserialize<Dictionary<string, Target>>(await File.ReadAllBytesAsync(file), JsonSerializerOptions.Web)!.Where(t => t.Value.Type is "zefirin" or "s3").ToList();
        using var http = new HttpClient(new SocketsHttpHandler { UseCookies = false, UseProxy = false, AutomaticDecompression = DecompressionMethods.None }) { Timeout = TimeSpan.FromMinutes(2) };
        Console.WriteLine($"{Phase.TotalSeconds} s for each number. Random content, new connections kept open, everything on this computer.");
        Console.WriteLine($"{"Size",8} {"At once",8} {"Server",-12} {"Writes/s",10} {"MB/s",7} {"Median",9} {"99%",9} {"Reads/s",10} {"MB/s",7} {"Median",9} {"99%",9}");
        foreach (var (size, workers) in Loads.Where(l => sizes.Length == 0 || sizes.Contains(l.Size / 1024)))
            foreach (var (name, target) in targets)
                await MeasureAsync(http, name, target, size, workers);
    }

    private static async Task MeasureAsync(HttpClient http, string name, Target target, int size, int workers)
    {
        var place = $"bench-{Guid.NewGuid():N}"[..20];
        if (target.Type == "zefirin") await SendAsync(http, target, HttpMethod.Post, "/v1/projects", JsonContent.Create(new { slug = place }));
        string Path(long i) => target.Type == "zefirin" ? $"/v1/projects/{place}/files/{i % 100}/{i}" : $"/{target.Bucket}/{place}/{i % 100}/{i}";
        var written = 0L;
        try
        {
            var content = RandomNumberGenerator.GetBytes(size);
            var next = -1L;
            var writes = await LoadAsync(workers, async state =>
            {
                state.Buffer ??= [.. content];
                var i = Interlocked.Increment(ref next);
                BinaryPrimitives.WriteInt64LittleEndian(state.Buffer, i); // So that no two are the same.
                await SendAsync(http, target, HttpMethod.Put, Path(i), new ByteArrayContent(state.Buffer) { Headers = { ContentType = new("application/octet-stream") } });
            });
            written = next + 1;
            // The newest 1 GB: a server that wrote faster would otherwise have to read from more files, and less of them from memory.
            var recent = Math.Min(written, 1024L * 1024 * 1024 / size);
            var reads = await LoadAsync(workers, async state =>
            {
                state.Buffer ??= new byte[size];
                var i = written - 1 - Random.Shared.NextInt64(recent);
                using var response = await http.SendAsync(Request(target, HttpMethod.Get, Path(i), null), HttpCompletionOption.ResponseHeadersRead);
                response.EnsureSuccessStatusCode();
                await using var body = await response.Content.ReadAsStreamAsync();
                await body.ReadExactlyAsync(state.Buffer);
                if (BinaryPrimitives.ReadInt64LittleEndian(state.Buffer) != i || await body.ReadAsync(new byte[1]) != 0) throw new InvalidDataException($"{name} answered with another file.");
            });
            Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"{(size < 1024 * 1024 ? $"{size / 1024} KB" : $"{size / 1024 / 1024} MB"),8} {workers,8} {name,-12} {Text(writes, size)} {Text(reads, size)}"));
        }
        finally
        {
            if (target.Type == "zefirin") await SendAsync(http, target, HttpMethod.Delete, $"/v1/projects/{place}", null);
            else await Parallel.ForAsync(0, written, new ParallelOptions { MaxDegreeOfParallelism = 32 }, async (i, _) =>
            {
                // Only tidies up, so a server that refuses now and then doesn't end the comparison.
                using var response = await http.SendAsync(Request(target, HttpMethod.Delete, Path(i), null));
            });
        }
    }

    private static string Text((double PerSecond, double Median, double P99) result, int size) => string.Create(CultureInfo.InvariantCulture,
        $"{result.PerSecond,10:N0} {result.PerSecond * size / 1024 / 1024,7:N0} {result.Median,6:N2} ms {result.P99,6:N1} ms");

    private sealed class State
    {
        public byte[]? Buffer;
    }

    private static async Task<(double PerSecond, double Median, double P99)> LoadAsync(int workers, Func<State, Task> work)
    {
        // Connections and code are warm before it counts.
        var all = await RoundAsync(workers, work, TimeSpan.FromSeconds(0.5));
        var clock = Stopwatch.StartNew();
        all = await RoundAsync(workers, work, Phase);
        var seconds = clock.Elapsed.TotalSeconds;
        all.Sort();
        return (all.Count / seconds, all[all.Count / 2], all[(int)(all.Count * 0.99)]);
    }

    private static async Task<List<double>> RoundAsync(int workers, Func<State, Task> work, TimeSpan time)
    {
        var end = Stopwatch.GetTimestamp() + (long)(time.TotalSeconds * Stopwatch.Frequency);
        var results = await Task.WhenAll(Enumerable.Range(0, workers).Select(_ => Task.Run(async () =>
        {
            var state = new State();
            var times = new List<double>();
            do
            {
                var started = Stopwatch.GetTimestamp();
                await work(state);
                times.Add(Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            } while (Stopwatch.GetTimestamp() < end);
            return times;
        })));
        return [.. results.SelectMany(r => r)];
    }

    private static async Task SendAsync(HttpClient http, Target target, HttpMethod method, string path, HttpContent? content)
    {
        using var response = await http.SendAsync(Request(target, method, path, content));
        if (!response.IsSuccessStatusCode) throw new HttpRequestException($"{method} {path}: {(int)response.StatusCode} {await response.Content.ReadAsStringAsync()}");
    }

    private static HttpRequestMessage Request(Target target, HttpMethod method, string path, HttpContent? content)
    {
        var request = new HttpRequestMessage(method, (target.Url ?? target.Endpoint)!.TrimEnd('/') + path) { Content = content };
        if (target.Type == "zefirin") request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", target.Key);
        else Sign(request, target);
        return request;
    }

    /// <summary>AWS Signature Version 4, without a hash of the content: Zefirin doesn't get one either.</summary>
    private static void Sign(HttpRequestMessage request, Target target)
    {
        const string hash = "UNSIGNED-PAYLOAD";
        var time = DateTime.UtcNow.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);
        var scope = $"{time[..8]}/{target.Region}/s3/aws4_request";
        var canonical = $"{request.Method}\n{request.RequestUri!.AbsolutePath}\n\nhost:{request.RequestUri.Authority}\nx-amz-content-sha256:{hash}\nx-amz-date:{time}\n\nhost;x-amz-content-sha256;x-amz-date\n{hash}";
        var text = $"AWS4-HMAC-SHA256\n{time}\n{scope}\n{Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)))}";
        var key = Encoding.UTF8.GetBytes("AWS4" + target.SecretAccessKey);
        foreach (var part in scope.Split('/')) key = HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(part));
        request.Headers.TryAddWithoutValidation("x-amz-date", time);
        request.Headers.TryAddWithoutValidation("x-amz-content-sha256", hash);
        request.Headers.TryAddWithoutValidation("Authorization",
            $"AWS4-HMAC-SHA256 Credential={target.AccessKeyId}/{scope}, SignedHeaders=host;x-amz-content-sha256;x-amz-date, Signature={Convert.ToHexStringLower(HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(text)))}");
    }
}
