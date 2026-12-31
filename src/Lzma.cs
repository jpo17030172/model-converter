using System.IO;

namespace ModelConverter
{
    // Unpacks LZMA: five bytes of settings, then the packed bytes.
    static class Lzma
    {
        class Coder
        {
            readonly byte[] d; int p; uint range = 0xFFFFFFFF, code;
            public Coder(byte[] from, int at) { d = from; p = at + 1; for (int i = 0; i < 4; i++) code = code << 8 | Next(); }
            byte Next() { if (p >= d.Length + 8) throw new InvalidDataException(); return p < d.Length ? d[p++] : (byte)(p++ & 0); }
            public int Bit(ushort[] m, int i)
            {
                uint bound = (range >> 11) * m[i]; int bit;
                if (code < bound) { range = bound; m[i] += (ushort)((2048 - m[i]) >> 5); bit = 0; }
                else { range -= bound; code -= bound; m[i] -= (ushort)(m[i] >> 5); bit = 1; }
                if (range < 1 << 24) { range <<= 8; code = code << 8 | Next(); }
                return bit;
            }
            public int Direct(int n)
            {
                int v = 0;
                for (; n > 0; n--)
                {
                    range >>= 1; int bit = code >= range ? 1 : 0; if (bit == 1) code -= range; v = v << 1 | bit;
                    if (range < 1 << 24) { range <<= 8; code = code << 8 | Next(); }
                }
                return v;
            }
            public int Tree(ushort[] m, int at, int bits) { int i = 1; for (int n = 0; n < bits; n++) i = i << 1 | Bit(m, at + i); return i - (1 << bits); }
            public int Back(ushort[] m, int at, int bits) { int i = 1, v = 0; for (int n = 0; n < bits; n++) { int b = Bit(m, at + i); i = i << 1 | b; v |= b << n; } return v; }
        }

        static ushort[] Even(int n) { var m = new ushort[n]; for (int i = 0; i < n; i++) m[i] = 1024; return m; }

        class Lengths
        {
            readonly ushort[] choice = Even(2), low = Even(16 << 3), mid = Even(16 << 3), high = Even(256);
            public int Read(Coder c, int pos) { return c.Bit(choice, 0) == 0 ? c.Tree(low, pos << 3, 3) : c.Bit(choice, 1) == 0 ? 8 + c.Tree(mid, pos << 3, 3) : 16 + c.Tree(high, 0, 8); }
        }

        public static byte[] Unpack(byte[] from, int size)
        {
            if (from.Length < 10 || from[0] >= 225) throw new InvalidDataException();
            int lc = from[0] % 9, lp = from[0] / 9 % 5, pb = from[0] / 45;
            var o = new byte[size]; var c = new Coder(from, 5);
            ushort[] match = Even(192), rep = Even(12), rep0 = Even(12), rep1 = Even(12), rep2 = Even(12), longer = Even(192), slots = Even(256), far = Even(128), align = Even(16), letters = Even(0x300 << (lc + lp));
            Lengths len = new Lengths(), again = new Lengths();
            int state = 0, a = 0, b = 0, e = 0, f = 0;   // the last four distances
            for (int at = 0; at < size;)
            {
                int pos = at & ((1 << pb) - 1), n;
                if (c.Bit(match, (state << 4) + pos) == 0)
                {
                    int last = at > 0 ? o[at - 1] : 0, t = 0x300 * (((at & ((1 << lp) - 1)) << lc) + (last >> (8 - lc))), sym = 1;
                    if (state >= 7)
                    {
                        if (a >= at) throw new InvalidDataException();
                        int other = o[at - a - 1];
                        while (sym < 0x100) { int mb = other >> 7 & 1; other <<= 1; int bit = c.Bit(letters, t + ((1 + mb) << 8) + sym); sym = sym << 1 | bit; if (mb != bit) break; }
                    }
                    while (sym < 0x100) sym = sym << 1 | c.Bit(letters, t + sym);
                    o[at++] = (byte)sym; state = state < 4 ? 0 : state < 10 ? state - 3 : state - 6;
                    continue;
                }
                if (c.Bit(rep, state) != 0)
                {
                    if (c.Bit(rep0, state) == 0)
                    {
                        if (c.Bit(longer, (state << 4) + pos) == 0) { if (a >= at) throw new InvalidDataException(); state = state < 7 ? 9 : 11; o[at] = o[at - a - 1]; at++; continue; }
                    }
                    else
                    {
                        int d;
                        if (c.Bit(rep1, state) == 0) d = b; else { if (c.Bit(rep2, state) == 0) d = e; else { d = f; f = e; } e = b; }
                        b = a; a = d;
                    }
                    n = again.Read(c, pos); state = state < 7 ? 8 : 11;
                }
                else
                {
                    f = e; e = b; b = a; n = len.Read(c, pos); state = state < 7 ? 7 : 10;
                    int slot = c.Tree(slots, System.Math.Min(n, 3) << 6, 6);
                    if (slot < 4) a = slot;
                    else
                    {
                        int bits = (slot >> 1) - 1; a = (2 | slot & 1) << bits;
                        if (slot < 14) a += c.Back(far, a - slot, bits); else { a += c.Direct(bits - 4) << 4; a += c.Back(align, 0, 4); }
                    }
                    if (a == -1) break;
                }
                n += 2; if (a < 0 || a >= at) throw new InvalidDataException();
                for (; n > 0 && at < size; n--, at++) o[at] = o[at - a - 1];
            }
            return o;
        }
    }
}
