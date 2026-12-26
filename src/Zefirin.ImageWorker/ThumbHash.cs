namespace Zefirin.ImageWorker;

/// <summary>
/// ThumbHash (https://evanw.github.io/thumbhash/): about 25 bytes that a page can turn into a blurred version of the
/// image, to show until the image has arrived.
/// </summary>
internal static class ThumbHash
{
    public const int MaxSide = 100;

    public static byte[] Encode(int w, int h, ReadOnlySpan<byte> rgba)
    {
        double avgR = 0, avgG = 0, avgB = 0, avgA = 0;
        for (var i = 0; i < rgba.Length; i += 4)
        {
            var alpha = rgba[i + 3] / 255.0;
            avgR += alpha / 255 * rgba[i];
            avgG += alpha / 255 * rgba[i + 1];
            avgB += alpha / 255 * rgba[i + 2];
            avgA += alpha;
        }

        if (avgA > 0) (avgR, avgG, avgB) = (avgR / avgA, avgG / avgA, avgB / avgA);

        var hasAlpha = avgA < w * h - 1e-6;
        var limit = hasAlpha ? 5 : 7; // Less detail in the brightness makes room for the transparency.
        var lx = Math.Max(1, Round((double)limit * w / Math.Max(w, h)));
        var ly = Math.Max(1, Round((double)limit * h / Math.Max(w, h)));
        double[] l = new double[w * h], p = new double[w * h], q = new double[w * h], a = new double[w * h];
        for (var i = 0; i < w * h; i++)
        {
            var alpha = rgba[i * 4 + 3] / 255.0;
            var r = avgR * (1 - alpha) + alpha / 255 * rgba[i * 4];
            var g = avgG * (1 - alpha) + alpha / 255 * rgba[i * 4 + 1];
            var b = avgB * (1 - alpha) + alpha / 255 * rgba[i * 4 + 2];
            (l[i], p[i], q[i], a[i]) = ((r + g + b) / 3, (r + g) / 2 - b, r - g, alpha);
        }

        var lc = Channel(l, w, h, Math.Max(3, lx), Math.Max(3, ly));
        var pc = Channel(p, w, h, 3, 3);
        var qc = Channel(q, w, h, 3, 3);
        var ac = hasAlpha ? Channel(a, w, h, 5, 5) : default;

        var landscape = w > h;
        var header24 = Round(63 * lc.Dc) | Round(31.5 + 31.5 * pc.Dc) << 6 | Round(31.5 + 31.5 * qc.Dc) << 12 | Round(31 * lc.Scale) << 18 | (hasAlpha ? 1 << 23 : 0);
        var header16 = (landscape ? ly : lx) | Round(63 * pc.Scale) << 3 | Round(63 * qc.Scale) << 9 | (landscape ? 1 << 15 : 0);
        List<byte> hash = [(byte)header24, (byte)(header24 >> 8), (byte)(header24 >> 16), (byte)header16, (byte)(header16 >> 8)];
        if (hasAlpha) hash.Add((byte)(Round(15 * ac.Dc) | Round(15 * ac.Scale) << 4));

        List<double> values = [.. lc.Ac, .. pc.Ac, .. qc.Ac, .. ac.Ac ?? []];
        for (var i = 0; i < values.Count; i += 2)
            hash.Add((byte)(Round(15 * values[i]) | (i + 1 < values.Count ? Round(15 * values[i + 1]) << 4 : 0)));
        return [.. hash];
    }

    private static (double Dc, List<double> Ac, double Scale) Channel(double[] channel, int w, int h, int nx, int ny)
    {
        double dc = 0, scale = 0;
        var ac = new List<double>();
        var fx = new double[w];
        for (var cy = 0; cy < ny; cy++)
        {
            for (var cx = 0; cx * ny < nx * (ny - cy); cx++)
            {
                for (var x = 0; x < w; x++) fx[x] = Math.Cos(Math.PI / w * cx * (x + 0.5));
                double f = 0;
                for (var y = 0; y < h; y++)
                {
                    var fy = Math.Cos(Math.PI / h * cy * (y + 0.5));
                    for (var x = 0; x < w; x++) f += channel[x + y * w] * fx[x] * fy;
                }

                f /= w * h;
                if (cx == 0 && cy == 0)
                {
                    dc = f;
                    continue;
                }

                ac.Add(f);
                scale = Math.Max(scale, Math.Abs(f));
            }
        }

        if (scale > 0)
            for (var i = 0; i < ac.Count; i++) ac[i] = 0.5 + 0.5 / scale * ac[i];
        return (dc, ac, scale);
    }

    private static int Round(double value) => (int)Math.Floor(value + 0.5);
}
