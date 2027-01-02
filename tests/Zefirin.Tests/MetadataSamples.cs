using System.Buffers.Binary;
using System.Text;

namespace Zefirin.Tests;

/// <summary>Small photos and videos made by hand. What must go contains "SECRET", and what must stay contains "KEEP".</summary>
internal static class MetadataSamples
{
    public static byte[] Join(params ReadOnlySpan<byte[]> parts) => parts.ToArray().SelectMany(p => p).ToArray();

    public static byte[] Ascii(string text) => Encoding.Latin1.GetBytes(text);

    internal static byte[] U16(int value, bool little = false) => little ? [(byte)value, (byte)(value >> 8)] : [(byte)(value >> 8), (byte)value];

    internal static byte[] U32(long value, bool little = false)
    {
        var bytes = new byte[4];
        if (little) BinaryPrimitives.WriteUInt32LittleEndian(bytes, (uint)value);
        else BinaryPrimitives.WriteUInt32BigEndian(bytes, (uint)value);
        return bytes;
    }

    /// <summary>With an artist, the rotation, a GPS folder, a serial number, maker notes and a preview.</summary>
    public static byte[] Tiff(bool little, string maker = "SECRETnotes")
    {
        var data = new List<byte>(Ascii(little ? "II*\0" : "MM\0*"));
        data.AddRange(U32(8, little));
        const int first = 8, exif = 200, gps = 400, next = 600, values = 700;
        var extra = new List<byte>();
        Folder(first, next, [(0x0112, 3, U16(6, little)), (0x013B, 2, Ascii("KEEPartist\0")), (0x8769, 4, U32(exif, little)), (0x8825, 4, U32(gps, little))]);
        Folder(exif, 0, [(0x9003, 2, Ascii("KEEP:01:01 10:00:00\0")), (0x927C, 7, Ascii(maker)), (0xA430, 2, Ascii("SECRETowner\0")), (0xA431, 2, Ascii("SECRETserial\0"))]);
        Folder(gps, 0, [(1, 2, Ascii("N\0")), (2, 5, Ascii("SECRETlatitudelatitude!!")), (3, 2, Ascii("E\0")), (0x1D, 2, Ascii("SECRETdate\0"))]);
        Folder(next, 0, [(0x010E, 2, Ascii("KEEPpreview\0"))]);
        Pad(values);
        data.AddRange(extra);
        return [.. data];

        void Pad(int to) => data.AddRange(new byte[to - data.Count]);

        void Folder(int at, int after, (int Tag, int Type, byte[] Value)[] entries)
        {
            Pad(at);
            data.AddRange(U16(entries.Length, little));
            foreach (var (tag, type, value) in entries)
            {
                data.AddRange(U16(tag, little));
                data.AddRange(U16(type, little));
                data.AddRange(U32(value.Length / (type switch { 3 => 2, 4 => 4, 5 => 8, _ => 1 }), little));
                if (value.Length <= 4)
                {
                    data.AddRange(value);
                    data.AddRange(new byte[4 - value.Length]);
                    continue;
                }

                data.AddRange(U32(values + extra.Count, little));
                extra.AddRange(value);
                if (extra.Count % 2 == 1) extra.Add(0);
            }

            data.AddRange(U32(after, little));
        }
    }

    public const string Xmp = """
        <?xpacket begin='' id='W5M0MpCehiHzreSzNTczkc9d'?><x:xmpmeta xmlns:x="adobe:ns:meta/"><rdf:RDF xmlns:rdf="http://www.w3.org/1999/02/22-rdf-syntax-ns#">
        <rdf:Description rdf:about="" xmlns:exif="http://ns.adobe.com/exif/1.0/" xmlns:dc="http://purl.org/dc/elements/1.1/" exif:GPSLatitude="SECRET1" dc:format='KEEP > this'
         aux:SerialNumber = "SECRET2" drone-dji:GpsLatitude="SECRET7" drone-dji:GpsLongtitude="SECRET8" drone-dji:DroneSerialNumber="SECRET9" Camera:Longitude="SECRET0" hdrgm:Version="KEEP1.0">
        <exif:GPSLongitude>SECRET3</exif:GPSLongitude><dc:creator><rdf:Seq><rdf:li>KEEPcreator</rdf:li></rdf:Seq></dc:creator>
        <Iptc4xmpExt:LocationCreated><rdf:Bag><rdf:li Iptc4xmpExt:City="SECRET4"><Iptc4xmpExt:Sublocation>SECRET5</Iptc4xmpExt:Sublocation></rdf:li></rdf:Bag></Iptc4xmpExt:LocationCreated>
        <photoshop:City>SECRET6</photoshop:City><photoshop:Headline>KEEPheadline</photoshop:Headline></rdf:Description></rdf:RDF></x:xmpmeta><?xpacket end='w'?>
        """;

    internal static byte[] Segment(byte kind, params ReadOnlySpan<byte[]> content)
    {
        var all = Join(content);
        return Join([0xFF, kind], U16(all.Length + 2), all);
    }

    public static byte[] Jpeg(bool little = true, string maker = "SECRETnotes")
    {
        byte[] iptc = Join([0x1C, 2, 90], U16(10), Ascii("SECRETcity"), [0x1C, 2, 120], U16(11), Ascii("KEEPcaption"));
        var one = Join([0xFF, 0xD8], Segment(0xE0, Ascii("JFIF\0KEEP123")), Segment(0xE1, Ascii("Exif\0\0"), Tiff(little, maker)),
            Segment(0xE1, Ascii("http://ns.adobe.com/xap/1.0/\0"), Ascii(Xmp)), Segment(0xE2, Ascii("ICC_PROFILE\0KEEPcolors")),
            Segment(0xED, Ascii("Photoshop 3.0\0"), Ascii("8BIM"), U16(0x0404), [0, 0], U32(iptc.Length), iptc, new byte[iptc.Length % 2]), Segment(0xFE, Ascii("KEEPcomment")),
            Segment(0xDB, Ascii("KEEPtable")), Segment(0xDA, Ascii("KEEPscan")), Ascii("KEEPpicture"), [0xFF, 0, 1, 0xFF, 0xD0, 2], Ascii("KEEPmore"));
        // A second scan, the end, some space, another picture, and the video of a motion photo.
        return Join(one, Segment(0xDA, Ascii("KEEPscan2")), [1, 2, 3, 0xFF, 0xD9], new byte[37], one, [0xFF, 0xD9], Ascii("MotionPhoto_Data"), Mp4());
    }

    public static uint Crc32(ReadOnlySpan<byte> data)
    {
        var crc = uint.MaxValue;
        foreach (var value in data)
        {
            crc ^= value;
            for (var i = 0; i < 8; i++) crc = (crc >> 1) ^ ((crc & 1) * 0xEDB88320);
        }

        return ~crc;
    }

    public static byte[] Png(bool icc = true)
    {
        static byte[] Chunk(string type, params ReadOnlySpan<byte[]> content)
        {
            var typed = Join([Ascii(type), .. content]);
            return Join(U32(typed.Length - 4), typed, U32(Crc32(typed)));
        }

        return Join([0x89, .. "PNG\r\n\x1a\n"u8], Chunk("IHDR", Ascii("KEEPheader123")), icc ? Chunk("iCCP", Ascii("KEEPcolors")) : [], Chunk("eXIf", Tiff(false)),
            Chunk("iTXt", Ascii("XML:com.adobe.xmp\0\0\0\0\0"), Ascii(Xmp)), Chunk("tEXt", Ascii("Title\0KEEPtitle")), Chunk("tEXt", Ascii("GPSPosition\0SECRETplace")),
            Chunk("zTXt", Ascii("Raw profile type exif\0\0SECRETexif")), Chunk("IDAT", Ascii("KEEPpicture")), Chunk("IEND"));
    }

    public static byte[] WebP()
    {
        static byte[] Chunk(string type, byte[] content) => Join(Ascii(type), U32(content.Length, true), content, new byte[content.Length % 2]);
        var chunks = Join(Chunk("VP8X", new byte[10]), Chunk("ICCP", Ascii("KEEPcolors")), Chunk("VP8L", Ascii("KEEPpicture")), Chunk("EXIF", Tiff(true)), Chunk("XMP ", Ascii(Xmp)));
        return Join(Ascii("RIFF"), U32(chunks.Length + 4, true), Ascii("WEBP"), chunks);
    }

    public static byte[] Box(string type, params ReadOnlySpan<byte[]> content)
    {
        var all = Join(content);
        return Join(U32(all.Length + 8), Ascii(type), all);
    }

    /// <summary>The metadata lies in the middle of the pictures.</summary>
    public static byte[] Heic()
    {
        var (exif, xmp) = (Join(U32(6), Ascii("Exif\0\0"), Tiff(false)), Ascii(Xmp));
        var type = Box("ftyp", Ascii("heic\0\0\0\0mif1heic"));
        byte[] Info(int number, string kind, string more = "") => Box("infe", [2, 0, 0, 0], U16(number), U16(0), Ascii(kind + "\0" + more));
        byte[] Meta(int start) => Box("meta", new byte[4], Box("hdlr", new byte[8], Ascii("pict"), new byte[13]),
            Box("iinf", new byte[4], U16(3), Info(1, "hvc1"), Info(2, "Exif"), Info(3, "mime", "application/rdf+xml\0")),
            Box("iloc", [1, 0, 0, 0, 0x44, 0], U16(3),
                U16(1), U16(0), U16(0), U16(1), U32(start), U32(11),
                U16(3), U16(0), U16(0), U16(1), U32(start + 11 + exif.Length + 5), U32(xmp.Length),
                U16(2), U16(0), U16(0), U16(1), U32(start + 11), U32(exif.Length)));
        return Join(type, Meta(type.Length + Meta(0).Length + 8), Box("mdat", Ascii("KEEPpicture"), exif, Ascii("KEEP5"), xmp, Ascii("KEEPend")));
    }

    public static byte[] Jxl() => Join(U32(12), Ascii("JXL "), [0x0D, 0x0A, 0x87, 0x0A], Box("ftyp", Ascii("jxl \0\0\0\0jxl ")),
        Box("Exif", new byte[4], Tiff(true)), Box("xml ", Ascii(Xmp)), Box("brob", Ascii("Exif"), Ascii("SECRETbytes")), Box("jxlc", Ascii("KEEPpicture")));

    /// <summary>As Android and GoPro write it, with the index at the end.</summary>
    public static byte[] Mp4(int size = 100) => Join(Box("ftyp", Ascii("isom\0\0\0\0isom")), Box("mdat", Ascii("KEEPpicture"), new byte[size]), Moov());

    private static byte[] Moov() => Box("moov", Box("mvhd", new byte[4], Ascii("DATEDATE"), Ascii("KEEPmovie")),
        Box("trak", Box("tkhd", new byte[4], Ascii("DATEDATE"), Ascii("KEEProtation")), Box("mdia", Box("minf", Box("stbl", Box("stsd", new byte[4], U32(1), Box("avc1", Ascii("KEEPcodec"))))))),
        Box("udta", Box("\u00A9xyz", U16(22), U16(0x15C7), Ascii("SECRET+52.5+013.4/")), Box("loci", Ascii("SECRETplace")), Box("GPMF", Ascii("SECRETgopro")), Box("cprt", Ascii("KEEPrights")),
            Box("meta", new byte[4], Box("hdlr", new byte[8], Ascii("mdir"), new byte[13]), Box("ilst", Box("\u00A9nam", Box("data", U32(1), U32(0), Ascii("KEEPtitle"))),
                Box("\u00A9xyz", Box("data", U32(1), U32(0), Ascii("SECRETcoordinates"))),
                Box("----", Box("mean", new byte[4], Ascii("com.camera")), Box("name", new byte[4], Ascii("SerialNumber")), Box("data", U32(1), U32(0), Ascii("SECRETserial")))))));

    /// <summary>As an iPhone writes it.</summary>
    public static byte[] Mov()
    {
        byte[] Key(string name) => Box("mdta", Ascii(name));
        byte[] Value(int number, string text) => Join(U32(24 + text.Length), U32(number), Box("data", U32(1), U32(0), Ascii(text)));
        var values = Join(Value(1, "KEEPmake"), Value(2, "SECRET+52.5/"), Value(3, "KEEPdate"));
        return Join(Box("ftyp", Ascii("qt  \0\0\0\0qt  ")), Box("wide"), Join(U32(1), Ascii("mdat"), U32(0), U32(27), Ascii("KEEPpicture")),
            Box("moov", Box("mvhd", new byte[4], Ascii("DATEDATE"), Ascii("KEEPmovie")), Box("meta", Box("hdlr", new byte[8], Ascii("mdta"), new byte[12]),
                Box("keys", new byte[4], U32(3), Key("com.apple.quicktime.make"), Key("com.apple.quicktime.location.ISO6709"), Key("com.apple.quicktime.creationdate")), Box("ilst", values)),
                Box("udta", Box("XMP_", Ascii(Xmp)), new byte[4])),
            Box("uuid", [0xBE, 0x7A, 0xCF, 0xCB, 0x97, 0xA9, 0x42, 0xE8, 0x9C, 0x71, 0x99, 0x94, 0x91, 0xE3, 0xAF, 0xAC], Ascii(Xmp)));
    }

    /// <param name="live">As a browser records it: without the length of its parts.</param>
    public static byte[] WebM(bool live = false)
    {
        static byte[] Element(uint id, params ReadOnlySpan<byte[]> content)
        {
            var all = Join(content);
            byte[] name = [.. U32(id).SkipWhile(b => b == 0)];
            return Join(name, all.Length < 127 ? [(byte)(0x80 | all.Length)] : [0x10, .. U32(all.Length).Skip(1)], all);
        }

        static byte[] Tag(string name, string value) => Element(0x67C8, Element(0x45A3, Ascii(name)), Element(0x4487, Ascii(value)));
        var info = Element(0x1549A966, Element(0xBF, new byte[4]), Element(0x7BA9, Ascii("KEEPtitle")), Element(0x4D80, Ascii("KEEPprogram")));
        var tags = Element(0x1254C367, Element(0xBF, new byte[4]), Element(0x7373, Element(0x63C0), Tag("LOCATION", "SECRET+52.5"), Tag("ARTIST", "KEEPartist"), Tag("com.android.LATITUDE", "SECRET52")));
        var cluster = Join([0xE7, 0x81, 0], Element(0xA3, Ascii("KEEPpicture")));
        var clusters = live ? Join([0x1F, 0x43, 0xB6, 0x75, 0x01, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF], cluster) : Element(0x1F43B675, cluster);
        return Join(Element(0x1A45DFA3, Ascii("KEEPwebm")), live ? [0x18, 0x53, 0x80, 0x67, 0x01, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF] : [], Join(info, clusters, tags));
    }

    public static byte[] Of(string kind) => kind switch
    {
        "jpeg" => Jpeg(), "jpeg-big-endian" => Jpeg(little: false), "png" => Png(), "webp" => WebP(), "heic" => Heic(), "jxl" => Jxl(),
        "mp4" => Mp4(), "mov" => Mov(), "webm" => WebM(), "webm-live" => WebM(live: true), _ => throw new ArgumentException(kind),
    };

    public static int Count(byte[] data, string text)
    {
        var (count, at) = (0, 0);
        var bytes = Ascii(text);
        while (data.AsSpan(at).IndexOf(bytes) is >= 0 and var next) (count, at) = (count + 1, at + next + bytes.Length);
        return count;
    }
}
