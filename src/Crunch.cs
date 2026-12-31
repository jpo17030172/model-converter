using System;
using System.IO;

namespace ModelConverter
{
    // Unpacks "Crunch" pictures (.crn) into ordinary DXT1 and DXT5 blocks. The tables and palettes come first, and each piece of picture refers to them.
    class Crunch
    {
        // Reads bits, the highest first.
        class Bits
        {
            readonly byte[] d; readonly int end; int at, have; uint held;
            public Bits(byte[] data, int from, int size) { if (from < 0 || size < 0 || from + size > data.Length) throw new InvalidDataException(); d = data; at = from; end = from + size; }
            public int Take(int count)
            {
                int v = 0;
                while (count-- > 0)
                {
                    if (have == 0) { if (at > end + 8) throw new InvalidDataException(); held = at < end ? d[at] : 0u; at++; have = 8; }
                    v = v << 1 | (int)(held >> --have & 1);
                }
                return v;
            }
        }

        // Short codes for the numbers that come often.
        class Codes
        {
            static readonly int[] Order = { 17, 18, 19, 20, 0, 8, 7, 9, 6, 10, 5, 11, 4, 12, 3, 13, 2, 14, 1, 15, 16 };
            readonly int[] first = new int[18], start = new int[18], count = new int[18]; int[] symbols = new int[0];

            public Codes(Bits bits)
            {
                int total = bits.Take(14);
                if (total == 0) return;
                if (total > 8192) throw new InvalidDataException();
                var sizes = new int[21]; int sent = bits.Take(5);
                if (sent < 1 || sent > 21) throw new InvalidDataException();
                for (int i = 0; i < sent; i++) sizes[Order[i]] = bits.Take(3);
                var lengths = new Codes(sizes); sizes = new int[total];
                for (int i = 0; i < total;)
                {
                    int code = lengths.Next(bits);
                    if (code <= 16) { sizes[i++] = code; continue; }
                    int run = code == 17 ? bits.Take(3) + 3 : code == 18 ? bits.Take(7) + 11 : code == 19 ? bits.Take(2) + 3 : bits.Take(6) + 7;
                    if (i + run > total || (code > 18 && i == 0)) throw new InvalidDataException();
                    int same = code > 18 ? sizes[i - 1] : 0;
                    while (run-- > 0) sizes[i++] = same;
                }
                Make(sizes);
            }

            Codes(int[] sizes) { Make(sizes); }

            void Make(int[] sizes)
            {
                foreach (int size in sizes) if (size > 0) count[size]++;
                int code = 0, all = 0;
                for (int n = 1; n < 18; n++) { code = code + count[n - 1] << 1; first[n] = code; start[n] = all; all += count[n]; }
                symbols = new int[all]; var next = (int[])start.Clone();
                for (int i = 0; i < sizes.Length; i++) if (sizes[i] > 0) symbols[next[sizes[i]]++] = i;
            }

            public int Next(Bits bits)
            {
                int code = 0;
                for (int n = 1; n < 18; n++)
                {
                    code = code << 1 | bits.Take(1);
                    if (code >= first[n] && code - first[n] < count[n]) return symbols[start[n] + code - first[n]];
                }
                throw new InvalidDataException();
            }
        }

        public readonly int Width, Height, Format;   // 0 is DXT1, 2 is DXT5
        readonly byte[] d; readonly int from;
        readonly Codes layout; readonly Codes[] endpointSteps = new Codes[2], selectorSteps = new Codes[2];
        readonly uint[] colours = new uint[0], picks = new uint[0]; readonly ushort[] alphas = new ushort[0]; readonly ulong[] alphaPicks = new ulong[0];

        int Big(int at, int bytes) { int v = 0; if (from + at + bytes > d.Length) throw new InvalidDataException(); for (int i = 0; i < bytes; i++) v = v << 8 | d[from + at + i]; return v; }

        public Crunch(byte[] data, int at)
        {
            d = data; from = at;
            if (Big(0, 2) != 0x4878) throw new InvalidDataException();
            Width = Big(12, 2); Height = Big(14, 2);
            int more = Big(2, 2) == 71 + 4 * Big(16, 2) ? 1 : 0;   // the engine counts its many pieces in two bytes instead of one
            Format = Big(18 + more, 1);
            if (Width < 1 || Height < 1 || Width > 4096 || Height > 4096 || (Format != 0 && Format != 2)) throw new InvalidDataException();
            var tables = new Bits(d, from + Big(67 + more, 3), Big(65 + more, 2));
            layout = new Codes(tables);
            for (int i = 0; i < 2; i++) if (Big(39 + more + 16 * i, 2) > 0) { endpointSteps[i] = new Codes(tables); selectorSteps[i] = new Codes(tables); }
            Bits b; int count = Big(39 + more, 2);
            if (count > 0)
            {
                b = new Bits(d, from + Big(33 + more, 3), Big(36 + more, 3)); var five = new Codes(b); var six = new Codes(b); var v = new int[6];
                colours = new uint[count];
                for (int i = 0; i < count; i++)
                {
                    for (int j = 0; j < 6; j++) v[j] = v[j] + (j % 3 == 1 ? six : five).Next(b) & (j % 3 == 1 ? 63 : 31);
                    colours[i] = (uint)(v[2] | v[1] << 5 | v[0] << 11) | (uint)(v[5] | v[4] << 5 | v[3] << 11) << 16;
                }
                picks = new uint[Big(47 + more, 2)]; b = new Bits(d, from + Big(41 + more, 3), Big(44 + more, 3)); var steps = new Codes(b); var now = new int[16]; var place = new uint[] { 0, 2, 3, 1 };
                for (int i = 0; i < picks.Length; i++)
                {
                    Step(steps, b, now, 2);
                    for (int j = 0; j < 16; j++) picks[i] |= place[now[j]] << 2 * j;
                }
            }
            count = Big(55 + more, 2);
            if (count > 0)
            {
                b = new Bits(d, from + Big(49 + more, 3), Big(52 + more, 3)); var eight = new Codes(b); int low = 0, high = 0; alphas = new ushort[count];
                for (int i = 0; i < count; i++) { low = low + eight.Next(b) & 255; high = high + eight.Next(b) & 255; alphas[i] = (ushort)(low | high << 8); }
                alphaPicks = new ulong[Big(63 + more, 2)]; b = new Bits(d, from + Big(57 + more, 3), Big(60 + more, 3)); var steps = new Codes(b); var now = new int[16]; var place = new ulong[] { 0, 2, 3, 4, 5, 6, 7, 1 };
                for (int i = 0; i < alphaPicks.Length; i++)
                {
                    Step(steps, b, now, 3);
                    for (int j = 0; j < 16; j++) alphaPicks[i] |= place[now[j]] << 3 * j;
                }
            }
        }

        // Which of the colours each point has, two points at a time, as the bits that differ from the entry before.
        static void Step(Codes steps, Bits b, int[] now, int wide)
        {
            for (int j = 0; j < 8; j++)
            {
                int v = steps.Next(b);
                if (v >= 1 << 2 * wide) throw new InvalidDataException();
                now[2 * j] ^= v & (1 << wide) - 1; now[2 * j + 1] ^= v >> wide;
            }
        }
        static int Move(int at, Codes steps, Bits b, int count) { at += steps.Next(b); if (at >= count) at -= count; if (at >= count) throw new InvalidDataException(); return at; }

        static int Pick(Codes codes, Bits b, int count) { int v = codes.Next(b); if (v >= count) throw new InvalidDataException(); return v; }

        // One piece of picture as DXT blocks. Each block has its own colours, or those of the block before it or above it.
        public byte[] Blocks(byte[] data, int at, int size)
        {
            var b = new Bits(data, at, size); bool deep = Format == 2;
            int across = (Width + 3) / 4, down = (Height + 3) / 4, each = deep ? 16 : 8, colour = 0, alpha = 0, group = 0;
            if (colours.Length == 0 || picks.Length == 0 || (deep && (alphas.Length == 0 || alphaPicks.Length == 0))) throw new InvalidDataException();
            var to = new byte[across * down * each]; int wide = across + 1 & ~1, high = down + 1 & ~1;
            var from = new int[wide]; var above = new int[wide]; var alphaAbove = new int[wide];
            for (int y = 0; y < high; y++)
                for (int x = 0; x < wide; x++)
                {
                    if ((x & 1) == 0 && (y & 1) == 0) group = layout.Next(b);   // for four blocks at once
                    int source = from[x];
                    if ((y & 1) == 0) { source = group & 3; from[x] = group >> 2 & 3; group >>= 4; }
                    if (source == 0)
                    {
                        colour = Move(colour, endpointSteps[0], b, colours.Length);
                        if (deep) alpha = Move(alpha, endpointSteps[1], b, alphas.Length);
                    }
                    if (source < 2) { above[x] = colour; alphaAbove[x] = alpha; }
                    else { colour = above[x]; alpha = alphaAbove[x]; }
                    int pick = Pick(selectorSteps[0], b, picks.Length), alphaPick = deep ? Pick(selectorSteps[1], b, alphaPicks.Length) : 0;
                    if (x >= across || y >= down) continue;
                    int o = (y * across + x) * each;
                    if (deep)
                    {
                        BitConverter.GetBytes(alphas[alpha]).CopyTo(to, o);
                        Buffer.BlockCopy(BitConverter.GetBytes(alphaPicks[alphaPick]), 0, to, o + 2, 6);
                        o += 8;
                    }
                    BitConverter.GetBytes(colours[colour]).CopyTo(to, o);
                    BitConverter.GetBytes(picks[pick]).CopyTo(to, o + 4);
                }
            return to;
        }
    }
}