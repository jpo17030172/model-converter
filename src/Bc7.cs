using System;
using System.Threading.Tasks;

namespace ModelConverter
{
    // Two more kinds of compressed texture, used by newer games: BC4 (one channel) and BC7 (full colour).
    // Both store blocks of 4 by 4 pixels.
    public static class Bc7
    {
        // Which pixels belong to the second group, when a block has two groups of colours (one bit per pixel).
        static readonly ushort[] Two =
        {
            0xCCCC, 0x8888, 0xEEEE, 0xECC8, 0xC880, 0xFEEC, 0xFEC8, 0xEC80, 0xC800, 0xFFEC, 0xFE80, 0xE800, 0xFFE8, 0xFF00, 0xFFF0, 0xF000,
            0xF710, 0x008E, 0x7100, 0x08CE, 0x008C, 0x7310, 0x3100, 0x8CCE, 0x088C, 0x3110, 0x6666, 0x366C, 0x17E8, 0x0FF0, 0x718E, 0x399C,
            0xAAAA, 0xF0F0, 0x5A5A, 0x33CC, 0x3C3C, 0x55AA, 0x9696, 0xA55A, 0x73CE, 0x13C8, 0x324C, 0x3BDC, 0x6996, 0xC33C, 0x9966, 0x0660,
            0x0272, 0x04E4, 0x4E40, 0x2720, 0xC936, 0x936C, 0x39C6, 0x639C, 0x9336, 0x9CC6, 0x817E, 0xE718, 0xCCF0, 0x0FCC, 0x7744, 0xEE22
        };

        // The same for three groups (two bits per pixel).
        static readonly uint[] Three =
        {
            0xAA685050, 0x6A5A5040, 0x5A5A4200, 0x5450A0A8, 0xA5A50000, 0xA0A05050, 0x5555A0A0, 0x5A5A5050, 0xAA550000, 0xAA555500, 0xAAAA5500, 0x90909090, 0x94949494, 0xA4A4A4A4, 0xA9A59450, 0x2A0A4250,
            0xA5945040, 0x0A425054, 0xA5A5A500, 0x55A0A0A0, 0xA8A85454, 0x6A6A4040, 0xA4A45000, 0x1A1A0500, 0x0050A4A4, 0xAAA59090, 0x14696914, 0x69691400, 0xA08585A0, 0xAA821414, 0x50A4A450, 0x6A5A0200,
            0xA9A58000, 0x5090A0A8, 0xA8A09050, 0x24242424, 0x00AA5500, 0x24924924, 0x24499224, 0x50A50A50, 0x500AA550, 0xAAAA4444, 0x66660000, 0xA5A0A5A0, 0x50A050A0, 0x69286928, 0x44AAAA44, 0x66666600,
            0xAA444444, 0x54A854A8, 0x95809580, 0x96969600, 0xA85454A8, 0x80959580, 0xAA141414, 0x96960000, 0xAAAA1414, 0xA05050A0, 0xA0A5A5A0, 0x96000000, 0x40804080, 0xA9A8A9A8, 0xAAAAAA44, 0x2A4A5254
        };

        // One pixel of each group stores its number with one bit less.
        static readonly byte[] AnchorTwo =
        {
            15, 15, 15, 15, 15, 15, 15, 15, 15, 15, 15, 15, 15, 15, 15, 15, 15, 2, 8, 2, 2, 8, 8, 15, 2, 8, 2, 2, 8, 8, 2, 2,
            15, 15, 6, 8, 2, 8, 15, 15, 2, 8, 2, 2, 2, 15, 15, 6, 6, 2, 6, 8, 15, 15, 2, 2, 15, 15, 15, 15, 15, 2, 2, 15
        };
        static readonly byte[] AnchorThreeA =
        {
            3, 3, 15, 15, 8, 3, 15, 15, 8, 8, 6, 6, 6, 5, 3, 3, 3, 3, 8, 15, 3, 3, 6, 10, 5, 8, 8, 6, 8, 5, 15, 15,
            8, 15, 3, 5, 6, 10, 8, 15, 15, 3, 15, 5, 15, 15, 15, 15, 3, 15, 5, 5, 5, 8, 5, 10, 5, 10, 8, 13, 15, 12, 3, 3
        };
        static readonly byte[] AnchorThreeB =
        {
            15, 8, 8, 3, 15, 15, 3, 8, 15, 15, 15, 15, 15, 15, 15, 8, 15, 8, 15, 3, 15, 8, 15, 8, 3, 15, 6, 10, 15, 15, 10, 8,
            15, 3, 15, 10, 10, 8, 9, 10, 6, 15, 8, 15, 3, 6, 6, 8, 15, 3, 15, 15, 15, 15, 15, 15, 15, 15, 15, 15, 3, 15, 15, 8
        };

        static readonly int[][] Weights = { null, null, new[] { 0, 21, 43, 64 }, new[] { 0, 9, 18, 27, 37, 46, 55, 64 }, new[] { 0, 4, 9, 13, 17, 21, 26, 30, 34, 38, 43, 47, 51, 55, 60, 64 } };

        // For each mode: groups, partition bits, rotation bits, selector bits, colour bits, alpha bits, extra bit per end, extra bit per group, index bits, second index bits.
        static readonly int[,] Modes =
        {
            { 3, 4, 0, 0, 4, 0, 1, 0, 3, 0 }, { 2, 6, 0, 0, 6, 0, 0, 1, 3, 0 }, { 3, 6, 0, 0, 5, 0, 0, 0, 2, 0 }, { 2, 6, 0, 0, 7, 0, 1, 0, 2, 0 },
            { 1, 0, 2, 1, 5, 6, 0, 0, 2, 3 }, { 1, 0, 2, 0, 7, 8, 0, 0, 2, 2 }, { 1, 0, 0, 0, 7, 7, 1, 0, 4, 0 }, { 2, 6, 0, 0, 5, 5, 1, 0, 2, 0 }
        };

        struct Bits
        {
            ulong low, high;
            public Bits(byte[] data, int at) { low = BitConverter.ToUInt64(data, at); high = BitConverter.ToUInt64(data, at + 8); }

            public int Take(int count)
            {
                if (count == 0) return 0;
                int value = (int)(low & ((1UL << count) - 1));
                low = low >> count | high << (64 - count);
                high >>= count;
                return value;
            }
        }

        // Pixels come out as blue, green, red, alpha.
        public static void Decode(byte[] data, int start, int width, int height, byte[] pixels)
        {
            int across = (width + 3) / 4;
            Parallel.For(0, (height + 3) / 4, by =>
            {
                var ends = new int[6, 4];
                var block = new byte[64];
                for (int bx = 0; bx < across; bx++)
                {
                    Block(data, start + (by * across + bx) * 16, ends, block);
                    for (int i = 0; i < 16; i++)
                    {
                        int x = bx * 4 + (i & 3), y = by * 4 + (i >> 2);
                        if (x < width && y < height) Buffer.BlockCopy(block, i * 4, pixels, (y * width + x) * 4, 4);
                    }
                }
            });
        }

        static void Block(byte[] data, int at, int[,] ends, byte[] block)
        {
            int mode = 0;
            while (mode < 8 && (data[at] >> mode & 1) == 0) mode++;
            if (mode == 8) { Array.Clear(block, 0, 64); return; }
            var bits = new Bits(data, at);
            bits.Take(mode + 1);
            int groups = Modes[mode, 0], partition = bits.Take(Modes[mode, 1]), rotation = bits.Take(Modes[mode, 2]), selector = bits.Take(Modes[mode, 3]);
            int colourBits = Modes[mode, 4], alphaBits = Modes[mode, 5], perEnd = Modes[mode, 6], perGroup = Modes[mode, 7], first = Modes[mode, 8], second = Modes[mode, 9];

            for (int c = 0; c < 3; c++) for (int e = 0; e < groups * 2; e++) ends[e, c] = bits.Take(colourBits);
            for (int e = 0; e < groups * 2; e++) ends[e, 3] = alphaBits > 0 ? bits.Take(alphaBits) : 255;
            if (perEnd + perGroup > 0)
            {
                for (int e = 0, extra = 0; e < groups * 2; e++)
                {
                    if (perEnd > 0 || e % 2 == 0) extra = bits.Take(1);
                    for (int c = 0; c < (alphaBits > 0 ? 4 : 3); c++) ends[e, c] = ends[e, c] << 1 | extra;
                }
                colourBits++;
                if (alphaBits > 0) alphaBits++;
            }
            for (int e = 0; e < groups * 2; e++)
                for (int c = 0; c < (alphaBits > 0 ? 4 : 3); c++)
                {
                    int size = c < 3 ? colourBits : alphaBits, v = ends[e, c] << (8 - size);
                    ends[e, c] = v | v >> size;
                }

            // The numbers that say how far each pixel is between its group's two colours.
            long firstSet = 0, secondSet = 0;
            for (int i = 0; i < 16; i++)
            {
                bool anchor = i == 0 || (groups == 2 && i == AnchorTwo[partition]) || (groups == 3 && (i == AnchorThreeA[partition] || i == AnchorThreeB[partition]));
                firstSet |= (long)bits.Take(first - (anchor ? 1 : 0)) << (4 * i);
            }
            if (second > 0) for (int i = 0; i < 16; i++) secondSet |= (long)bits.Take(second - (i == 0 ? 1 : 0)) << (4 * i);

            for (int i = 0; i < 16; i++)
            {
                int group = groups == 1 ? 0 : groups == 2 ? Two[partition] >> i & 1 : (int)(Three[partition] >> (2 * i) & 3), low = group * 2;
                int a = (int)(firstSet >> (4 * i)) & 15, b = second > 0 ? (int)(secondSet >> (4 * i)) & 15 : a;
                int colour = Weights[first][a], alpha = second > 0 ? Weights[second][b] : colour;
                if (selector == 1) { int swap = colour; colour = alpha; alpha = swap; }
                int to = i * 4;
                for (int c = 0; c < 4; c++)
                {
                    int w = c < 3 ? colour : alpha;
                    block[to + (c == 3 ? 3 : 2 - c)] = (byte)(((64 - w) * ends[low, c] + w * ends[low + 1, c] + 32) >> 6);
                }
                if (rotation > 0) { int other = to + 3 - rotation; byte swap = block[to + 3]; block[to + 3] = block[other]; block[other] = swap; }
            }
        }

        // BC4: grey, the same in every colour. "stride" is 16 to read just the first half of each BC5 block.
        // BC5 stores two independent BC4 channels. Reconstruct the positive normal Z
        // component; the caller converts Unreal's green channel to Blender's convention.
        public static void Normal(byte[] data, int start, int width, int height, byte[] pixels)
        {
            int across = (width + 3) / 4;
            Parallel.For(0, (height + 3) / 4, by =>
            {
                var red = new int[16]; var green = new int[16]; var steps = new int[8];
                for (int bx = 0; bx < across; bx++)
                {
                    int at = start + (by * across + bx) * 16;
                    Channel(data, at, red, steps); Channel(data, at + 8, green, steps);
                    for (int i = 0; i < 16; i++)
                    {
                        int x = bx * 4 + (i & 3), y = by * 4 + (i >> 2);
                        if (x >= width || y >= height) continue;
                        int to = (y * width + x) * 4;
                        double nx = red[i] / 127.5 - 1, ny = green[i] / 127.5 - 1;
                        pixels[to] = (byte)Math.Round(127.5 + 127.5 * Math.Sqrt(Math.Max(0, 1 - nx * nx - ny * ny)));
                        pixels[to + 1] = (byte)green[i]; pixels[to + 2] = (byte)red[i]; pixels[to + 3] = 255;
                    }
                }
            });
        }

        static void Channel(byte[] data, int at, int[] values, int[] steps)
        {
            int a = steps[0] = data[at], b = steps[1] = data[at + 1];
            for (int i = 1; i < 7; i++) steps[i + 1] = a > b ? ((7 - i) * a + i * b) / 7 : i < 5 ? ((5 - i) * a + i * b) / 5 : i == 5 ? 0 : 255;
            ulong picks = 0;
            for (int i = 0; i < 6; i++) picks |= (ulong)data[at + 2 + i] << (8 * i);
            for (int i = 0; i < 16; i++) values[i] = steps[(int)(picks >> (3 * i)) & 7];
        }

        public static void Grey(byte[] data, int start, int width, int height, int stride, bool signed, byte[] pixels)
        {
            int across = (width + 3) / 4;
            Parallel.For(0, (height + 3) / 4, by =>
            {
                var steps = new int[8];
                for (int bx = 0; bx < across; bx++)
                {
                    int at = start + (by * across + bx) * stride;
                    int a = signed ? (sbyte)data[at] + 128 : data[at], b = signed ? (sbyte)data[at + 1] + 128 : data[at + 1];
                    steps[0] = a;
                    steps[1] = b;
                    for (int i = 1; i < 7; i++) steps[i + 1] = a > b ? ((7 - i) * a + i * b) / 7 : i < 5 ? ((5 - i) * a + i * b) / 5 : i == 5 ? 0 : 255;
                    ulong picks = 0;
                    for (int i = 0; i < 6; i++) picks |= (ulong)data[at + 2 + i] << (8 * i);
                    for (int i = 0; i < 16; i++)
                    {
                        int x = bx * 4 + (i & 3), y = by * 4 + (i >> 2);
                        if (x >= width || y >= height) continue;
                        int to = (y * width + x) * 4;
                        pixels[to] = pixels[to + 1] = pixels[to + 2] = (byte)steps[(int)(picks >> (3 * i)) & 7];
                        pixels[to + 3] = 255;
                    }
                }
            });
        }
    }
}
