using System.Buffers.Binary;
using System.Globalization;
using System.Text;

namespace Zefirin.Server.Videos;

/// <summary>The lists that players of HLS read. The parts of a video are ranges of one MP4 file, whose own index says where they are.</summary>
/// <param name="Start">Length of what comes before the first part.</param>
internal sealed record HlsList(long Start, IReadOnlyList<(long Length, double Seconds)> Parts)
{
    private const int MaxBoxes = 16, MaxIndex = 1024 * 1024;

    public double Seconds => Parts.Sum(p => p.Seconds);

    /// <summary>Bits per second, of the part with most and of all.</summary>
    public (long Most, long Average) Bandwidth => ((long)Parts.Max(p => p.Length * 8 / Math.Max(p.Seconds, 0.1)), (long)(Parts.Sum(p => p.Length) * 8 / Math.Max(Seconds, 0.1)));

    /// <summary>Null if the file has no index.</summary>
    public static HlsList? Read(string path)
    {
        // For each request, so only the few bytes that matter.
        using var file = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        var length = RandomAccess.GetLength(file);
        Span<byte> header = stackalloc byte[8];
        long at = 0;
        for (var i = 0; i < MaxBoxes && at + 8 <= length; i++)
        {
            if (RandomAccess.Read(file, header, at) < 8) return null;
            var size = BinaryPrimitives.ReadUInt32BigEndian(header);
            if (size < 8 || at + size > length) return null;
            if (header[4..].SequenceEqual("sidx"u8))
            {
                if (size is < 32 or > MaxIndex) return null;
                var index = new byte[size];
                return RandomAccess.Read(file, index, at) == size ? ReadIndex(index, at + size, length) : null;
            }

            at += size;
        }

        return null;
    }

    private static HlsList? ReadIndex(ReadOnlySpan<byte> box, long end, long length)
    {
        var wide = box[8] == 1;
        var at = wide ? 36 : 28;
        if (box.Length < at + 4) return null;
        var scale = BinaryPrimitives.ReadUInt32BigEndian(box[16..]);
        var first = wide ? (long)BinaryPrimitives.ReadUInt64BigEndian(box[28..]) : BinaryPrimitives.ReadUInt32BigEndian(box[24..]);
        var count = BinaryPrimitives.ReadUInt16BigEndian(box[(at + 2)..]);
        at += 4;
        if (scale == 0 || count == 0 || box.Length < at + count * 12) return null;
        var parts = new List<(long, double)>();
        for (var i = 0; i < count; i++, at += 12)
            parts.Add((BinaryPrimitives.ReadUInt32BigEndian(box[at..]) & 0x7FFFFFFF, BinaryPrimitives.ReadUInt32BigEndian(box[(at + 4)..]) / (double)scale));
        return end + first + parts.Sum(p => p.Item1) <= length ? new HlsList(end + first, parts) : null;
    }

    /// <param name="address">Of the file with the parts.</param>
    public string ToText(string address)
    {
        var text = new StringBuilder("#EXTM3U\n#EXT-X-VERSION:7\n#EXT-X-PLAYLIST-TYPE:VOD\n#EXT-X-INDEPENDENT-SEGMENTS\n");
        text.Append(CultureInfo.InvariantCulture, $"#EXT-X-TARGETDURATION:{(int)Math.Ceiling(Parts.Max(p => p.Seconds))}\n#EXT-X-MAP:URI=\"{address}\",BYTERANGE=\"{Start}@0\"\n");
        var at = Start;
        foreach (var (length, seconds) in Parts)
        {
            text.Append(CultureInfo.InvariantCulture, $"#EXTINF:{seconds:0.#####},\n#EXT-X-BYTERANGE:{length}@{at}\n{address}\n");
            at += length;
        }

        return text.Append("#EXT-X-ENDLIST\n").ToString();
    }
}
