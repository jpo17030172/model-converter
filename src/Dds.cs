using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace ModelConverter
{
    // A picture as rows of blue, green, red, alpha.
    public class Picture
    {
        public int Width, Height;
        public byte[] Pixels;

        public Picture Halve()
        {
            int w = Math.Max(1, Width / 2), h = Math.Max(1, Height / 2), dx = Width > 1 ? 4 : 0, dy = Height > 1 ? Width * 4 : 0;
            var to = new byte[w * h * 4];
            for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++)
                {
                    int at = (Height > 1 ? y * 2 : 0) * Width * 4 + (Width > 1 ? x * 8 : 0), put = (y * w + x) * 4;
                    for (int c = 0; c < 4; c++) to[put + c] = (byte)((Pixels[at + c] + Pixels[at + dx + c] + Pixels[at + dy + c] + Pixels[at + dx + dy + c] + 2) / 4);
                }
            return new Picture { Width = w, Height = h, Pixels = to };
        }
    }

    // DirectX .dds textures.
    public static class Dds
    {
        public static bool Is(byte[] data, int start, int length) { return length >= 128 && BitConverter.ToUInt32(data, start) == 0x20534444; }

        public static void Size(byte[] data, int start, out int width, out int height)
        {
            height = BitConverter.ToInt32(data, start + 12);
            width = BitConverter.ToInt32(data, start + 16);
        }

        // The largest version no bigger than "limit" on either side. Null if it's a kind that isn't supported.
        public static Picture Read(byte[] data, int start, int length, int limit)
        {
            int width, height, end = start + length, at = start + 128;
            Size(data, start, out width, out height);
            if (width < 1 || height < 1 || width > 16384 || height > 16384) return null;
            int levels = Math.Max(1, BitConverter.ToInt32(data, start + 28)), bits = BitConverter.ToInt32(data, start + 88);
            uint flags = BitConverter.ToUInt32(data, start + 80);
            string format = (flags & 4) == 0 ? null : Encoding.ASCII.GetString(data, start + 84, 4);
            var masks = Enumerable.Range(0, 4).Select(i => BitConverter.ToUInt32(data, start + 92 + 4 * i)).ToArray();
            bool floats = format == "t\0\0\0";
            if (format == "DX10" && length > 148)   // a longer header, with the kind as a number
            {
                int kind = BitConverter.ToInt32(data, start + 128);
                format = kind == 71 || kind == 72 ? "DXT1" : kind == 74 || kind == 75 ? "DXT3" : kind == 77 || kind == 78 ? "DXT5" : kind == 80 ? "BC4U" : kind == 83 ? "BC5U" : kind == 98 || kind == 99 ? "BC7" : "";
                at += 20;
            }
            if (format == "ATI1") format = "BC4U";
            if (format == "ATI2") format = "BC5U";
            if (floats) bits = 128;
            else if (format != null && format != "DXT1" && format != "DXT3" && format != "DXT5" && format != "BC4U" && format != "BC5U" && format != "BC7") return null;
            else if (format == null && ((bits != 8 && bits != 16 && bits != 24 && bits != 32) || masks.All(m => m == 0))) return null;

            Func<long> size = () => format == null || floats ? (long)width * height * bits / 8 : (long)((width + 3) / 4) * ((height + 3) / 4) * (format == "DXT1" || format == "BC4U" ? 8 : 16);
            while (Math.Max(width, height) > limit && levels > 1 && at + size() < end)   // smaller copies follow the full-size one
            {
                at += (int)size();
                levels--;
                width = Math.Max(1, width / 2);
                height = Math.Max(1, height / 2);
            }
            if (at + size() > end) throw new InvalidDataException();
            var picture = new Picture { Width = width, Height = height, Pixels = new byte[width * height * 4] };
            if (floats)
                for (int i = 0; i < width * height * 4; i++)
                    picture.Pixels[i % 4 == 3 ? i : i - i % 4 + 2 - i % 4] = (byte)(255 * Math.Max(0, Math.Min(1, BitConverter.ToSingle(data, at + 4 * i))));
            else if (format == "BC7") Bc7.Decode(data, at, width, height, picture.Pixels);
            else if (format == "BC4U" || format == "BC5U") Bc7.Grey(data, at, width, height, format == "BC4U" ? 8 : 16, false, picture.Pixels);
            else if (format != null) Blocks(data, at, width, height, format, picture.Pixels);
            else Plain(data, at, bits / 8, masks, picture);
            while (Math.Max(picture.Width, picture.Height) > limit) picture = picture.Halve();
            return picture;
        }

        // Uncompressed: each mask says which bits of a pixel hold red, green, blue or alpha.
        static void Plain(byte[] data, int at, int bytes, uint[] masks, Picture picture)
        {
            if (masks[1] == 0 && masks[2] == 0) masks[1] = masks[2] = masks[0];   // greyscale
            var shifts = masks.Select(m => { int s = 0; while (m != 0 && (m >> s & 1) == 0) s++; return s; }).ToArray();
            Parallel.For(0, picture.Height, y =>
            {
                for (int x = 0; x < picture.Width; x++)
                {
                    int from = at + (y * picture.Width + x) * bytes, to = (y * picture.Width + x) * 4;
                    uint value = 0;
                    for (int i = 0; i < bytes; i++) value |= (uint)data[from + i] << (8 * i);
                    for (int c = 0; c < 4; c++)
                        picture.Pixels[to + (c == 3 ? 3 : 2 - c)] = masks[c] == 0 ? (byte)(c == 3 ? 255 : 0) : (byte)((ulong)((value & masks[c]) >> shifts[c]) * 255 / (masks[c] >> shifts[c]));
                }
            });
        }

        // DXT1, DXT3 and DXT5: 4 by 4 pixel blocks that blend between two colours (and, in DXT5, two alphas).
        public static void Blocks(byte[] data, int start, int width, int height, string format, byte[] pixels)
        {
            bool hasAlpha = format != "DXT1", listed = format == "DXT3";   // DXT3 lists every pixel's alpha
            int across = (width + 3) / 4, down = (height + 3) / 4, size = hasAlpha ? 16 : 8;
            Parallel.For(0, down, by =>
            {
                var colours = new int[4, 4];
                var alphas = new int[8];
                for (int bx = 0; bx < across; bx++)
                {
                    int at = start + (by * across + bx) * size;
                    ulong alphaBits = 0;
                    if (listed) { alphaBits = BitConverter.ToUInt64(data, at); at += 8; }
                    else if (hasAlpha)
                    {
                        int a0 = alphas[0] = data[at], a1 = alphas[1] = data[at + 1];
                        for (int i = 1; i < 7; i++) alphas[i + 1] = a0 > a1 ? ((7 - i) * a0 + i * a1) / 7 : i < 5 ? ((5 - i) * a0 + i * a1) / 5 : i == 5 ? 0 : 255;
                        for (int i = 0; i < 6; i++) alphaBits |= (ulong)data[at + 2 + i] << (8 * i);
                        at += 8;
                    }
                    int c0 = data[at] | data[at + 1] << 8, c1 = data[at + 2] | data[at + 3] << 8;
                    uint bits = BitConverter.ToUInt32(data, at + 4);
                    for (int k = 0; k < 2; k++)
                    {
                        int c = k == 0 ? c0 : c1, r = c >> 11, g = (c >> 5) & 63, b = c & 31;
                        colours[k, 0] = b << 3 | b >> 2; colours[k, 1] = g << 2 | g >> 4; colours[k, 2] = r << 3 | r >> 2; colours[k, 3] = 255;
                    }
                    bool four = hasAlpha || c0 > c1;
                    for (int c = 0; c < 4; c++)
                    {
                        colours[2, c] = four ? (2 * colours[0, c] + colours[1, c]) / 3 : (colours[0, c] + colours[1, c]) / 2;
                        colours[3, c] = four ? (colours[0, c] + 2 * colours[1, c]) / 3 : 0;
                    }
                    for (int i = 0; i < 16; i++)
                    {
                        int x = bx * 4 + (i & 3), y = by * 4 + (i >> 2);
                        if (x >= width || y >= height) continue;
                        int to = (y * width + x) * 4, pick = (int)(bits >> (2 * i)) & 3;
                        for (int c = 0; c < 4; c++) pixels[to + c] = (byte)colours[pick, c];
                        if (listed) pixels[to + 3] = (byte)(((int)(alphaBits >> (4 * i)) & 15) * 17);
                        else if (hasAlpha) pixels[to + 3] = (byte)alphas[(int)(alphaBits >> (3 * i)) & 7];
                    }
                }
            });
        }
    }
}
