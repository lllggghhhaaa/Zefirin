using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Zefirin.Storage;

namespace Zefirin.Tests;

public sealed class Crc32CTests
{
    [Fact]
    public void Matches_the_definition_for_every_length_and_position()
    {
        Assert.Equal(0xE3069283, Crc32C.Compute("123456789"u8));
        Assert.Equal(0u, Crc32C.Compute([]));
        var data = new byte[70_000];
        new Random(7).NextBytes(data);
        // The limits between one part, three short and three long ones.
        int[] lengths = [.. Enumerable.Range(0, 1700), 12_287, 12_288, 12_289, 13_056, 24_576, 25_343, 25_344, 65_536, 69_990];
        foreach (var length in lengths)
        {
            var part = data.AsSpan(length % 9, length);
            Assert.Equal(BitByBit(part), Crc32C.Compute(part));
            var cut = length / 3;
            Assert.Equal(BitByBit(part), Crc32C.Compute(part[..cut], part[cut..]));
            Assert.Equal(BitByBit(part), Crc32C.Continue(Crc32C.Continue(0, part[..cut]), part[cut..]));
        }
    }

    private static uint BitByBit(ReadOnlySpan<byte> data)
    {
        var crc = ~0u;
        foreach (var b in data)
        {
            crc ^= b;
            for (var i = 0; i < 8; i++) crc = (crc & 1) != 0 ? crc >> 1 ^ 0x82F63B78 : crc >> 1;
        }

        return ~crc;
    }
}

/// <summary>Memory is used again and again: nobody may ever get what belongs to someone else.</summary>
public sealed class PooledStorageTests : StorageTestBase
{
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task Files_never_get_mixed_up(int copies)
    {
        const int files = 200;
        var options = Options(copies);
        options.Copies = copies;
        var latest = new int[files];
        await using (var engine = await StorageEngine.OpenAsync(options, []))
        {
            await Parallel.ForAsync(0, files, async (i, _) => await Put(engine, $"{i}", Content(i, 0)));
            await Parallel.ForAsync(0, 32, async (worker, _) =>
            {
                var random = new Random(worker);
                for (var round = 1; round <= 150; round++)
                {
                    // Each worker writes its own files and reads all.
                    var own = random.Next(files / 32) * 32 + worker;
                    if (own < files && round % 3 == 0)
                    {
                        await Put(engine, $"{own}", Content(own, round));
                        latest[own] = round;
                    }

                    var i = random.Next(files);
                    var content = (await engine.OpenAsync(Project, $"{i}", rent: true))!;
                    await Task.Yield();
                    Check(i, content.Bytes.Span);
                    content.Release();
                    content.Release(); // Must not give it to two others.
                }
            });
        }

        await using var again = await StorageEngine.OpenAsync(options, []);
        for (var i = 0; i < files; i++) Assert.Equal(Content(i, latest[i]), await Get(again, $"{i}"));
    }

    [Fact]
    public async Task What_is_not_rented_stays_as_it_is()
    {
        await using var engine = await StorageEngine.OpenAsync(Options(), []);
        await Put(engine, "a", Data(5000, 1));
        await Put(engine, "b", Data(5000, 2));
        var kept = (await engine.OpenAsync(Project, "a"))!;
        kept.Release();
        for (var i = 0; i < 100; i++) (await engine.OpenAsync(Project, "b", rent: true))!.Release();
        Assert.Equal(Data(5000, 1), kept.Bytes.ToArray());
    }

    /// <summary>Text for every other file, so that some are compressed. All of it depends on the file and the round.</summary>
    internal static byte[] Content(int file, int round)
    {
        var size = 100 + file * 7919 % 60_000;
        if (file % 2 == 0)
        {
            var line = Encoding.UTF8.GetBytes($"file {file} round {round};");
            return [.. Enumerable.Repeat(line, size / line.Length + 1).SelectMany(l => l)];
        }

        var data = new byte[size];
        new Random(file * 1000 + round).NextBytes(data);
        BitConverter.TryWriteBytes(data, file);
        BitConverter.TryWriteBytes(data.AsSpan(4), round);
        return data;
    }

    internal static void Check(int file, ReadOnlySpan<byte> bytes)
    {
        var round = file % 2 == 1 ? BitConverter.ToInt32(bytes[4..]) : int.Parse(Encoding.UTF8.GetString(bytes[..bytes.IndexOf((byte)';')]).Split(' ')[^1]);
        Assert.True(bytes.SequenceEqual(Content(file, round)), $"File {file} has the content of another.");
    }
}

public sealed class PooledDownloadTests : ApiTestBase
{
    [Fact]
    public async Task Downloads_never_get_mixed_up_even_if_some_break_off()
    {
        const int files = 60;
        const string address = "/v1/projects/shop/files";
        for (var i = 0; i < files; i++) (await _admin.PutAsync($"{address}/{i}", Body(i, 0))).EnsureSuccessStatusCode();
        await Parallel.ForAsync(0, 24, async (worker, _) =>
        {
            var random = new Random(worker);
            for (var round = 1; round <= 60; round++)
            {
                var i = random.Next(files);
                switch (random.Next(5))
                {
                    case 0 when i % 24 == worker:
                        (await _admin.PutAsync($"{address}/{i}", Body(i, round))).EnsureSuccessStatusCode();
                        break;
                    case 1:
                        using (var cancel = new CancellationTokenSource(TimeSpan.FromMicroseconds(random.Next(2000))))
                        {
                            try
                            {
                                PooledStorageTests.Check(i, await _admin.GetByteArrayAsync($"{address}/{i}", cancel.Token));
                            }
                            catch (Exception e) when (e is OperationCanceledException or HttpRequestException or IOException)
                            {
                            }
                        }

                        break;
                    case 2:
                        // The start of a range is still that file's.
                        var request = new HttpRequestMessage(HttpMethod.Get, $"{address}/{i}") { Headers = { Range = new RangeHeaderValue(0, 7) } };
                        using (var response = await _admin.SendAsync(request))
                        {
                            Assert.Equal(HttpStatusCode.PartialContent, response.StatusCode);
                            var start = await response.Content.ReadAsByteArrayAsync();
                            Assert.Equal(8, start.Length);
                            Assert.True(i % 2 == 1 ? BitConverter.ToInt32(start) == i : Encoding.UTF8.GetString(start).StartsWith($"file {i} "[..Math.Min(8, $"file {i} ".Length)], StringComparison.Ordinal));
                        }

                        break;
                    default:
                        PooledStorageTests.Check(i, await _admin.GetByteArrayAsync($"{address}/{i}"));
                        break;
                }
            }
        });
    }

    private static ByteArrayContent Body(int file, int round) => new(PooledStorageTests.Content(file, round)) { Headers = { ContentType = new(file % 2 == 0 ? "text/plain" : "application/octet-stream") } };
}
