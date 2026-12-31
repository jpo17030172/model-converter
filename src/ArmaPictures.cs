using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace ModelConverter
{
    // Arma 3's pictures: .paa files, and several of them blended into one the way its materials do.
    static class ArmaPictures
    {
        public class Paa { public Picture Picture; public bool Clear; }

        // The largest version no bigger than "limit". Null if it's damaged or of a kind that isn't used.
        public static Paa Read(byte[] d, int limit)
        {
            if (d.Length < 12) return null;
            int kind = BitConverter.ToUInt16(d, 0), p = 2; bool clear = false;
            string format = kind == 0xFF01 ? "DXT1" : kind == 0xFF03 ? "DXT3" : kind == 0xFF05 ? "DXT5" : null; int each = kind == 0x8888 ? 4 : kind == 0x4444 || kind == 0x1555 || kind == 0x8080 ? 2 : 0;
            if (format == null && each == 0) return null;
            while (p + 12 <= d.Length && d[p] == 'G' && d[p + 1] == 'G' && d[p + 2] == 'A' && d[p + 3] == 'T')
            {
                int n = BitConverter.ToInt32(d, p + 8); if (n < 0 || p + 12L + n > d.Length) return null;
                if (Encoding.ASCII.GetString(d, p + 4, 4) == "GALF" && n >= 4) clear = (BitConverter.ToInt32(d, p + 12) & 3) != 0;
                p += 12 + n;
            }
            if (p + 2 > d.Length) return null; p += 2 + 3 * BitConverter.ToUInt16(d, p);
            while (p + 7 <= d.Length)
            {
                int w = BitConverter.ToUInt16(d, p), h = BitConverter.ToUInt16(d, p + 2), size = d[p + 4] | d[p + 5] << 8 | d[p + 6] << 16; p += 7; bool packed = (w & 0x8000) != 0; w &= 0x7FFF;
                if (w == 0 || h == 0 || p + size > d.Length || w > 8192 || h > 8192) return null;
                if (Math.Max(w, h) > limit) { p += size; continue; }
                var picture = new Picture { Width = w, Height = h, Pixels = new byte[4 * w * h] };
                try
                {
                    if (format != null)
                    {
                        int whole = (w + 3) / 4 * ((h + 3) / 4) * (format == "DXT1" ? 8 : 16); var raw = new byte[whole]; var from = new byte[size]; Buffer.BlockCopy(d, p, from, 0, size);
                        if (packed) ArmaReader.Lzo(from, 0, raw); else if (size < whole) return null; else Buffer.BlockCopy(from, 0, raw, 0, whole);
                        Dds.Blocks(raw, 0, w, h, format, picture.Pixels);
                    }
                    else Plain(Loose(d, p, size, w * h * each), kind, picture.Pixels);
                }
                catch (ModelException) { return null; }
                return new Paa { Picture = picture, Clear = clear };
            }
            return null;
        }

        // The simpler packing of plain pictures: single bytes, and copies of up to 18 bytes from the last 4096.
        static byte[] Loose(byte[] s, int i, int size, int whole)
        {
            var o = new byte[whole]; int q = 0, end = i + size, flags = 0;
            if (size == whole) { Buffer.BlockCopy(s, i, o, 0, whole); return o; }
            while (q < whole)
            {
                if ((flags >>= 1) < 256) { if (i >= end) throw ArmaReader.Bad(); flags = s[i++] | 0xFF00; }
                if ((flags & 1) != 0) { if (i >= end) throw ArmaReader.Bad(); o[q++] = s[i++]; continue; }
                if (i + 2 > end) throw ArmaReader.Bad();
                int back = s[i] | (s[i + 1] & 0xF0) << 4, n = (s[i + 1] & 15) + 3; i += 2;
                for (; n > 0 && q < whole; n--, q++) o[q] = back > q || back == 0 ? (byte)32 : o[q - back];
            }
            return o;
        }

        static void Plain(byte[] b, int kind, byte[] o)
        {
            for (int i = 0; i < o.Length / 4; i++)
            {
                int q = 4 * i;
                if (kind == 0x8888) { o[q] = b[q]; o[q + 1] = b[q + 1]; o[q + 2] = b[q + 2]; o[q + 3] = b[q + 3]; continue; }
                int v = b[2 * i] | b[2 * i + 1] << 8;
                if (kind == 0x4444) { o[q] = (byte)((v & 15) * 17); o[q + 1] = (byte)((v >> 4 & 15) * 17); o[q + 2] = (byte)((v >> 8 & 15) * 17); o[q + 3] = (byte)((v >> 12) * 17); }
                else if (kind == 0x1555) { o[q] = (byte)((v & 31) * 255 / 31); o[q + 1] = (byte)((v >> 5 & 31) * 255 / 31); o[q + 2] = (byte)((v >> 10 & 31) * 255 / 31); o[q + 3] = (byte)(v > 32767 ? 255 : 0); }
                else { o[q] = o[q + 1] = o[q + 2] = b[2 * i]; o[q + 3] = b[2 * i + 1]; }
            }
        }

        // Up to four repeating pictures. The mask says where each shows; the cover lies over them all.
        public class Mix { public Picture[] Tiles; public float[][] Colours; public Picture Mask, Cover; }

        static void Sample(Picture p, double u, double v, float[] to)
        {
            double x = (u - Math.Floor(u)) * p.Width - .5, y = (v - Math.Floor(v)) * p.Height - .5; int x0 = (int)Math.Floor(x), y0 = (int)Math.Floor(y); float fx = (float)(x - x0), fy = (float)(y - y0);
            int xa = (x0 + p.Width) % p.Width, xb = (x0 + 1) % p.Width, ya = (y0 + p.Height) % p.Height, yb = (y0 + 1) % p.Height;
            int a = 4 * (ya * p.Width + xa), b = 4 * (ya * p.Width + xb), c = 4 * (yb * p.Width + xa), d = 4 * (yb * p.Width + xb); var q = p.Pixels;
            for (int k = 0; k < 4; k++) to[k] = (q[a + k] * (1 - fx) + q[b + k] * fx) * (1 - fy) + (q[c + k] * (1 - fx) + q[d + k] * fx) * fy;
        }

        // Whether the layout lies over itself so often that it can't be painted once. If so, the number of the repeating picture that shows most.
        public static int Repeats(Mix mix, List<double[]> at)
        {
            double area = 0; foreach (var t in at) area += Area(t); if (area < 6 && at.All(t => Math.Max(Math.Abs(t[2] - t[0]) + Math.Abs(t[4] - t[0]), Math.Abs(t[3] - t[1]) + Math.Abs(t[5] - t[1])) < 12)) return -1;
            if (mix.Mask == null) return 0; long r = 0, g = 0, b = 0, n = 0; var p = mix.Mask.Pixels; for (int i = 0; i + 3 < p.Length; i += 36) { b += p[i]; g += p[i + 1]; r += p[i + 2]; n += 255; }
            double three = b / (double)n, two = g / (double)n * (1 - three), one = r / (double)n * (1 - three) * (1 - g / (double)n), none = 1 - three - two - one; double[] share = { none, one, two, three }; int best = 0; for (int i = 1; i < 4; i++) if (share[i] > share[best]) best = i; return best;
        }

        // Paints the blend for each triangle. "at" are its corners on the finished picture; "tiles" the corners on each repeating picture.
        public static Picture Bake(Mix mix, List<double[]> at, List<double[]>[] tiles)
        {
            double wide = 0, tall = 0; int step = at.Count / 3000 + 1;
            for (int i = 0; i < at.Count; i += step) { wide += Area(at[i]); double most = 0; for (int k = 0; k < tiles.Length; k++) if (mix.Tiles[k] != null) most = Math.Max(most, Area(tiles[k][i]) * mix.Tiles[k].Width * mix.Tiles[k].Height); tall += most; }
            double want = wide > 0 ? Math.Sqrt(tall / wide) : 256; int size = want > 1500 ? 2048 : want > 700 ? 1024 : 512; if (mix.Cover != null) size = Math.Max(size, Math.Min(2048, mix.Cover.Width)); if (mix.Mask != null) size = Math.Max(size, Math.Min(2048, mix.Mask.Width));
            var o = new byte[4 * size * size]; var done = new bool[size * size];
            // How far each tile picture must shrink so that it doesn't flicker when it repeats often.
            double texel = 1.0 / size; var use = new Picture[tiles.Length];
            for (int k = 0; k < tiles.Length; k++) if (mix.Tiles[k] != null)
            {
                double mine = 0; for (int i = 0; i < at.Count; i += step) mine += Area(tiles[k][i]); double ratio = wide > 0 ? Math.Sqrt(mine / wide) * mix.Tiles[k].Width * texel : 1;
                use[k] = mix.Tiles[k]; while (ratio > 1.5 && use[k].Width > 4 && use[k].Height > 4) { use[k] = use[k].Halve(); ratio /= 2; }
            }
            int bands = 32;
            Parallel.For(0, bands, new ParallelOptions { MaxDegreeOfParallelism = 6 }, band =>
            {
                int from = size * band / bands, to = size * (band + 1) / bands; var one = new float[4]; var sum = new float[4]; var m = new float[4];
                for (int i = 0; i < at.Count; i++)
                {
                    var t = at[i]; double ox = Math.Floor((t[0] + t[2] + t[4]) / 3), oy = Math.Floor((t[1] + t[3] + t[5]) / 3);
                    double ax = (t[0] - ox) * size, ay = (t[1] - oy) * size, bx = (t[2] - ox) * size, by = (t[3] - oy) * size, cx = (t[4] - ox) * size, cy = (t[5] - oy) * size, area = (bx - ax) * (cy - ay) - (cx - ax) * (by - ay);
                    if (Math.Abs(area) < 1e-9 || double.IsNaN(area)) continue;
                    int x0 = (int)Math.Floor(Math.Min(ax, Math.Min(bx, cx)) - 1), x1 = (int)Math.Ceiling(Math.Max(ax, Math.Max(bx, cx)) + 1), y0 = (int)Math.Floor(Math.Min(ay, Math.Min(by, cy)) - 1), y1 = (int)Math.Ceiling(Math.Max(ay, Math.Max(by, cy)) + 1);
                    if (x1 - x0 > 3 * size) x1 = x0 + 3 * size; if (y1 - y0 > 3 * size) y1 = y0 + 3 * size;
                    double slack = 1.0 * (Math.Abs(bx - ax) + Math.Abs(by - ay) + Math.Abs(cx - ax) + Math.Abs(cy - ay)) / 2 / Math.Abs(area);   // about a pixel past the edge, for seams
                    for (int y = y0; y < y1; y++)
                    {
                        int row = ((y % size) + size) % size; if (row < from || row >= to) continue;
                        for (int x = x0; x < x1; x++)
                        {
                            double px = x + .5, py = y + .5, w1 = ((px - ax) * (cy - ay) - (cx - ax) * (py - ay)) / area, w2 = ((bx - ax) * (py - ay) - (px - ax) * (by - ay)) / area, w0 = 1 - w1 - w2, low = Math.Min(w0, Math.Min(w1, w2));
                            if (low < -slack) continue; int put = row * size + ((x % size) + size) % size; if (done[put]) continue;
                            for (int k = 0; k < tiles.Length; k++)
                            {
                                float share = 1; if (k > 0) { if (mix.Mask == null) break; if (k == 1) Sample(mix.Mask, px / size, py / size, m); share = m[3 - k] / 255f; if (share < .004f) continue; }
                                if (use[k] != null) { var q = tiles[k][i]; Sample(use[k], q[0] * w0 + q[2] * w1 + q[4] * w2, q[1] * w0 + q[3] * w1 + q[5] * w2, one); }
                                else if (mix.Colours[k] != null) for (int c = 0; c < 4; c++) one[c] = mix.Colours[k][c]; else continue;
                                for (int c = 0; c < 3; c++) sum[c] = k == 0 ? one[c] : sum[c] + (one[c] - sum[c]) * share;
                            }
                            if (mix.Cover != null) { Sample(mix.Cover, px / size, py / size, one); for (int c = 0; c < 3; c++) sum[c] += (one[c] - sum[c]) * one[3] / 255f; }
                            for (int c = 0; c < 3; c++) o[4 * put + c] = (byte)Math.Max(0, Math.Min(255, sum[c] + .5f)); o[4 * put + 3] = 255; if (low >= 0) done[put] = true;
                        }
                    }
                }
            });
            // What no triangle uses gets the average colour.
            long r = 0, g = 0, b = 0, n = 0; for (int i = 0; i < done.Length; i += 7) if (done[i]) { b += o[4 * i]; g += o[4 * i + 1]; r += o[4 * i + 2]; n++; }
            if (n > 0) for (int i = 0; i < done.Length; i++) if (o[4 * i + 3] == 0) { o[4 * i] = (byte)(b / n); o[4 * i + 1] = (byte)(g / n); o[4 * i + 2] = (byte)(r / n); o[4 * i + 3] = 255; }
            return new Picture { Width = size, Height = size, Pixels = o };
        }
        static double Area(double[] t) { double a = Math.Abs((t[2] - t[0]) * (t[5] - t[1]) - (t[4] - t[0]) * (t[3] - t[1])) / 2; return double.IsNaN(a) || a > 1e6 ? 0 : a; }
    }
}
