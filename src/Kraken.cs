using System;
using System.Collections.Generic;
using System.IO;

namespace ModelConverter
{
    // Unpacks "Kraken", the usual one of Oodle's ways of packing data, for when no installed game has a copy of Oodle to borrow.
    // The data is a row of commands, each "take this many new bytes, then repeat that many from so far back". Commands, new bytes, distances and
    // lengths are kept apart, and each of them is packed again in the way that suits it best.
    static class Kraken
    {
        static Exception Bad() { return new InvalidDataException("The compressed data is damaged."); }

        public static bool Is(byte[] d, int count) { return count > 2 && (d[0] & 0x3F) == 0x0C && d[1] == 6; }

        public static void Unpack(byte[] from, int count, byte[] to, int size)
        {
            try
            {
                int at = 0, made = 0; bool plain = false;
                while (made < size)
                {
                    if ((made & 0x3FFFF) == 0)
                    {
                        if (count - at < 2 || (from[at] & 0x3F) != 0x0C || from[at + 1] != 6) throw Bad();
                        plain = (from[at] & 0x40) != 0; at += 2;
                    }
                    int left = Math.Min(0x40000, size - made);
                    if (plain) { if (count - at < left) throw Bad(); Buffer.BlockCopy(from, at, to, made, left); at += left; made += left; continue; }
                    if (count - at < 4) throw Bad();
                    int v = from[at] << 16 | from[at + 1] << 8 | from[at + 2], packed = (v & 0x3FFFF) + 1;
                    at += 3;
                    if (packed == 0x40000)
                    {
                        if (v >> 18 != 1) throw Bad();
                        for (int i = 0; i < left; i++) to[made + i] = from[at];
                        at++; made += left; continue;
                    }
                    if (packed > count - at || packed > left) throw Bad();
                    if (packed == left) Buffer.BlockCopy(from, at, to, made, left); else Quantum(from, at, at + packed, to, made, made + left);
                    at += packed; made += left;
                }
                if (at != count) throw Bad();
            }
            catch (IndexOutOfRangeException) { throw Bad(); }
            catch (ArgumentException) { throw Bad(); }
            catch (OverflowException) { throw Bad(); }
        }

        static void Quantum(byte[] from, int at, int end, byte[] to, int made, int last)
        {
            while (made < last)
            {
                int size = Math.Min(last - made, 0x20000);
                if (end - at < 4) throw Bad();
                int head = from[at] << 16 | from[at + 1] << 8 | from[at + 2];
                if ((head & 0x800000) == 0)
                {
                    var d = Bytes(from, ref at, end, size);
                    if (d.Length != size) throw Bad();
                    Buffer.BlockCopy(d, 0, to, made, size);
                }
                else
                {
                    at += 3;
                    int used = head & 0x7FFFF, mode = head >> 19 & 15;
                    if (used > end - at) throw Bad();
                    if (used < size) Copies(from, at, at + used, to, made, size, mode);
                    else if (used > size || mode != 0) throw Bad();
                    else Buffer.BlockCopy(from, at, to, made, size);
                    at += used;
                }
                made += size;
            }
            if (at != end) throw Bad();
        }

        // Reads bits, the highest of each byte first, onwards or from the end backwards.
        class Bits
        {
            readonly byte[] d; readonly int step, stop; int at, have; ulong held;
            public Bits(byte[] data, int from, int to, bool back = false) { d = data; at = back ? to - 1 : from; stop = back ? from - 1 : to; step = back ? -1 : 1; }
            void Fill() { while (have <= 48) { held |= (ulong)(at != stop && (step > 0 ? at < stop : at > stop) ? d[at] : 0) << 56 - have; at += step; have += 8; } }
            public int Take(int n) { if (n == 0) return 0; if (have < n) Fill(); int v = (int)(held >> 64 - n); held <<= n; have -= n; Used += n; return v; }
            public int Look(int n) { if (have < n) Fill(); return (int)(held >> 64 - n); }
            public int Zeros(int most) { int n = 0; while (Take(1) == 0) if (++n > most) throw Bad(); return n; }   // and the one that ends them
            public long Used;
            public int Whole { get { return (int)(Used + 7 >> 3); } }
        }

        static int Top(int v) { int n = 0; while ((v >>= 1) != 0) n++; return n; }

        // ---- One row of bytes ----

        static int Length(byte[] d, int at, int end)
        {
            if (end - at < 5 && (d[at] < 0x80 || end - at < 2)) throw Bad();
            int kind = d[at] >> 4 & 7;
            if (kind == 0) return d[at] >= 0x80 ? (d[at] << 8 | d[at + 1]) & 0xFFF : d[at] << 16 | d[at + 1] << 8 | d[at + 2];
            if (d[at] >= 0x80) { int v = d[at] << 16 | d[at + 1] << 8 | d[at + 2]; return (v & 0x3FF) + (v >> 10 & 0x3FF) + 1; }
            return (((int)(((uint)d[at + 1] << 24 | (uint)d[at + 2] << 16 | (uint)d[at + 3] << 8 | d[at + 4]) >> 18) | d[at] << 14) & 0x3FFFF) + 1;
        }

        static byte[] Bytes(byte[] d, ref int at, int end, int most)
        {
            if (end - at < 2) throw Bad();
            int kind = d[at] >> 4 & 7, size, packed; bool small = d[at] >= 0x80;
            if (kind == 0)
            {
                if (small) { size = (d[at] << 8 | d[at + 1]) & 0xFFF; at += 2; }
                else { if (end - at < 3) throw Bad(); size = d[at] << 16 | d[at + 1] << 8 | d[at + 2]; at += 3; }
                if (size > most || size > end - at) throw Bad();
                var same = new byte[size]; Buffer.BlockCopy(d, at, same, 0, size); at += size;
                return same;
            }
            if (end - at < (small ? 3 : 5)) throw Bad();
            size = Length(d, at, end);
            packed = small ? (d[at + 1] << 8 | d[at + 2]) & 0x3FF : (d[at + 2] << 16 | d[at + 3] << 8 | d[at + 4]) & 0x3FFFF;
            at += small ? 3 : 5;
            if (packed >= size && !small || packed > end - at || size > most) throw Bad();
            var to = new byte[size]; int stop = at + packed;
            if (kind == 2) Huffman(d, at, stop, to, false);
            else if (kind == 4) Huffman(d, at, stop, to, true);
            else if (kind == 3) Runs(d, at, stop, to);
            else if (kind == 1) Tans(d, at, stop, to);
            else if (kind == 5) Joined(d, at, stop, to);
            else throw Bad();
            at = stop;
            return to;
        }

        // Repeated bytes. The commands are read from the end, and the other bytes from the start.
        static void Runs(byte[] d, int at, int end, byte[] to)
        {
            if (end - at == 1) { for (int i = 0; i < to.Length; i++) to[i] = d[at]; return; }
            if (end <= at) throw Bad();
            if (d[at] != 0)
            {
                var first = Bytes(d, ref at, end, 1 << 20); var all = new byte[first.Length + end - at];
                Buffer.BlockCopy(first, 0, all, 0, first.Length); Buffer.BlockCopy(d, at, all, first.Length, end - at);
                d = all; at = 0; end = all.Length;
            }
            else at++;
            int made = 0; byte again = 0;
            while (at < end)
            {
                int v = d[end - 1], copy = 0, run = 0;
                if (v == 0 || v >= 0x30) { end--; copy = ~v & 15; run = v >> 4; }
                else if (v == 1) { again = d[at++]; end--; continue; }
                else
                {
                    if (end - at < 2) throw Bad();
                    int two = d[end - 2] | v << 8; end -= 2;
                    if (v >= 0x10) { copy = two - 4096 & 63; run = two - 4096 >> 6; }
                    else if (v >= 9) run = (two - 0x8FF) * 128;
                    else copy = (two - 511) * 64;
                }
                if (copy > end - at || copy + run > to.Length - made) throw Bad();
                Buffer.BlockCopy(d, at, to, made, copy); at += copy; made += copy;
                if (again != 0) for (int i = 0; i < run; i++) to[made + i] = again;
                made += run;
            }
            if (at != end || made != to.Length) throw Bad();
        }

        // Several rows, one after the other or cut into pieces and mixed.
        static void Joined(byte[] d, int at, int end, byte[] to)
        {
            if (end - at < 6) throw Bad();
            int count = d[at] & 0x7F, made = 0;
            if ((d[at] & 0x80) == 0)
            {
                if (count < 2) throw Bad();
                for (at++; count > 0; count--) { var one = Bytes(d, ref at, end, to.Length - made); Buffer.BlockCopy(one, 0, to, made, one.Length); made += one.Length; }
                if (made != to.Length || at != end) throw Bad();
                return;
            }
            count &= 63; at++;
            if (count == 0)
            {
                var one = Bytes(d, ref at, end, to.Length); if (one.Length != to.Length || at != end) throw Bad();
                Buffer.BlockCopy(one, 0, to, 0, one.Length); return;
            }
            var rows = new byte[count][]; var used = new int[count];
            for (int i = 0; i < count; i++) rows[i] = Bytes(d, ref at, end, to.Length);
            if (end - at < 3) throw Bad();
            int q = d[at] | d[at + 1] << 8; at += 2;
            int pieces = Length(d, at, end), lengths = pieces - 1; bool both = (q & 0x8000) != 0;
            var which = Bytes(d, ref at, end, pieces); byte[] sizes;
            if (which.Length != pieces || lengths < 1) throw Bad();
            if (both) { sizes = new byte[pieces]; for (int i = 0; i < pieces; i++) { sizes[i] = (byte)(which[i] >> 4); which[i] &= 15; } lengths = pieces; }
            else { sizes = Bytes(d, ref at, end, lengths); if (sizes.Length != lengths) throw Bad(); }
            int stop = at + (q & 0x3FFF); if (stop != end) throw Bad();
            Bits on = new Bits(d, at, stop), back = new Bits(d, at, stop, true); int next = 0;
            foreach (byte from in which)
            {
                int size = 0;
                if (from != 0 || both) { int n = sizes[next]; if (n > 16) throw Bad(); size = 1 << n | ((next & 1) == 0 ? on : back).Take(n); next++; }
                if (from == 0) break;
                if (from > count || size > rows[from - 1].Length - used[from - 1] || size > to.Length - made) throw Bad();
                Buffer.BlockCopy(rows[from - 1], used[from - 1], to, made, size); used[from - 1] += size; made += size;
            }
            if (made != to.Length || next != lengths) throw Bad();
        }

        // ---- Huffman: short codes for the bytes that come often ----

        // Which bytes there are: runs of them, with gaps between.
        static List<int[]> Ranges(Bits b, int symbols, int extra, int[] rice)
        {
            var list = new List<int[]>(); int at = symbols, sym = 0, used = 0;
            if ((extra & 1) != 0) { int v = rice[at++]; if (v >= 8) throw Bad(); sym = b.Take(v + 1) + (1 << v + 1) - 1; }
            for (int i = extra >> 1; i > 0; i--)
            {
                int v = rice[at++], u = rice[at++]; if (v >= 9 || u >= 8) throw Bad();
                int count = b.Take(v) + (1 << v), gap = b.Take(u + 1) + (1 << u + 1) - 1;
                list.Add(new[] { sym, count }); used += count; sym += count + gap;
            }
            if (sym >= 256 || used >= symbols || sym + symbols - used > 256) throw Bad();
            list.Add(new[] { sym, symbols - used });
            return list;
        }

        // How many numbers follow that say which bytes there are.
        static int Extra(Bits b, int symbols)
        {
            if (symbols == 256) return 0;
            int x = 2 * Math.Min(257 - symbols, symbols), n = Top(x - 1) + 1, v = b.Look(n), z = (1 << n) - x;
            if (v >> 1 >= z) { b.Take(n); return v - z; }
            b.Take(n - 1); return v >> 1;
        }

        static int[] Rice(Bits b, int count) { var v = new int[count]; for (int i = 0; i < count; i++) v[i] = b.Zeros(255); return v; }

        static int Signed(int v) { return -(v & 1) ^ v >> 1; }

        static void Huffman(byte[] d, int at, int end, byte[] to, bool halves)
        {
            var b = new Bits(d, at, end); var of = new List<byte>[12]; for (int i = 0; i < 12; i++) of[i] = new List<byte>();
            int symbols = 0; byte only = 0;
            if (b.Take(1) == 0)
            {
                if (b.Take(1) != 0)
                {
                    int sym = 0, average = 32, forced = b.Take(2); bool skip = b.Take(1) != 0;
                    while (true)
                    {
                        if (!skip) { int z = b.Zeros(7); sym += (1 << z + 1 | b.Take(z + 1)) - 1; }
                        skip = false;
                        if (sym >= 256) break;
                        int y = b.Zeros(7), n = (1 << y + 1 | b.Take(y + 1)) - 1;
                        if (sym + n > 256) throw Bad();
                        symbols += n;
                        for (; n > 0; n--)
                        {
                            int zeros = b.Zeros(20 >> forced), v = (1 << forced | b.Take(forced)) + (zeros - 1 << forced), length = Signed(v) + (average + 2 >> 2);
                            if (length < 1 || length > 11) throw Bad();
                            average = length + (3 * average + 2 >> 2);
                            of[length].Add((byte)sym++);
                        }
                        if (sym == 256) break;
                    }
                    if (sym != 256 || symbols < 2) throw Bad();
                }
                else
                {
                    symbols = b.Take(8);
                    if (symbols == 0) throw Bad();
                    if (symbols == 1) only = (byte)b.Take(8);
                    else
                    {
                        int wide = b.Take(3); if (wide > 4) throw Bad();
                        for (int i = 0; i < symbols; i++) { byte sym = (byte)b.Take(8); int length = b.Take(wide) + 1; if (length > 11) throw Bad(); of[length].Add(sym); }
                    }
                }
            }
            else
            {
                if (b.Take(1) != 0) throw Bad();
                int forced = b.Take(2), sum = 30; symbols = b.Take(8) + 1;
                int extra = Extra(b, symbols); var lengths = Rice(b, symbols + extra);
                if (forced > 0) for (int i = 0; i < symbols; i++) lengths[i] = lengths[i] << forced | b.Take(forced);
                for (int i = 0; i < symbols; i++) { int v = Signed(lengths[i]); lengths[i] = v + (sum >> 2) + 1; if (lengths[i] < 1 || lengths[i] > 11) throw Bad(); sum += v; }
                var ranges = Ranges(b, symbols, extra, lengths); int next = 0;
                foreach (var range in ranges) for (int i = 0; i < range[1]; i++) { if (symbols == 1) only = (byte)range[0]; of[lengths[next++]].Add((byte)(range[0] + i)); }
            }
            at += b.Whole;
            if (symbols == 1) { for (int i = 0; i < to.Length; i++) to[i] = only; return; }
            // For each 11 bits that can come next, the lowest first: the byte, and how many of the bits are its code.
            var table = new ushort[2048]; int slot = 0;
            for (int length = 1; length < 12; length++)
                foreach (byte sym in of[length])
                    for (int i = 1 << 11 - length; i > 0; i--)
                    {
                        if (slot == 2048) throw Bad();
                        int turned = 0; for (int k = 0; k < 11; k++) turned |= (slot >> k & 1) << 10 - k;
                        table[turned] = (ushort)(sym << 4 | length); slot++;
                    }
            if (slot != 2048) throw Bad();
            if (!halves) { if (end - at < 3) throw Bad(); int middle = d[at] | d[at + 1] << 8; Three(d, at + 2, at + 2 + middle, end, table, to, 0, to.Length); return; }
            if (end - at < 6) throw Bad();
            int half = to.Length + 1 >> 1, mid = at + 3 + (d[at] | d[at + 1] << 8 | d[at + 2] << 16);
            if (end - mid < 3) throw Bad();
            Three(d, at + 5, at + 5 + (d[at + 3] | d[at + 4] << 8), mid, table, to, 0, half);
            Three(d, mid + 2, mid + 2 + (d[mid] | d[mid + 1] << 8), end, table, to, half, to.Length);
        }

        // Three rows of codes read in turn: from the start, from the end backwards, and from the middle.
        static void Three(byte[] d, int from, int middle, int end, ushort[] table, byte[] to, int made, int last)
        {
            if (middle < from || middle > end) throw Bad();
            int a = from, b = end - 1, c = middle, na = 0, nb = 0, nc = 0; ulong va = 0, vb = 0, vc = 0; long over = 0;
            while (made < last)
            {
                while (na <= 48) { if (a < middle) va |= (ulong)d[a] << na; a++; na += 8; }
                while (nb <= 48) { if (b >= middle) vb |= (ulong)d[b] << nb; b--; nb += 8; }
                while (nc <= 48) { if (c < end) vc |= (ulong)d[c] << nc; c++; nc += 8; }
                for (int i = 0; i < 4 && made < last; i++)
                {
                    int e = table[(int)va & 2047]; to[made++] = (byte)(e >> 4); va >>= e & 15; na -= e & 15;
                    if (made == last) break;
                    e = table[(int)vb & 2047]; to[made++] = (byte)(e >> 4); vb >>= e & 15; nb -= e & 15;
                    if (made == last) break;
                    e = table[(int)vc & 2047]; to[made++] = (byte)(e >> 4); vc >>= e & 15; nc -= e & 15;
                }
            }
            a -= na >> 3; b += nb >> 3; c -= nc >> 3; over = b + 1 - c;
            if (a != middle || over != 0) throw Bad();
        }

        // ---- Tans: like Huffman, but a code can also take a part of a bit ----

        static void Tans(byte[] d, int at, int end, byte[] to)
        {
            if (end - at < 8 || to.Length < 5) throw Bad();
            var b = new Bits(d, at, end); if (b.Take(1) != 0) throw Bad();
            int wide = b.Take(2) + 8, whole = 1 << wide; var once = new List<int>(); var more = new List<int>();   // the bytes with a weight of 1, and the others with theirs
            if (b.Take(1) != 0)
            {
                int q = b.Take(3), symbols = b.Take(8) + 1; if (symbols < 2) throw Bad();
                int extra = Extra(b, symbols); var rice = Rice(b, symbols + extra); int next = 0, average = 6, sum = 0;
                foreach (var range in Ranges(b, symbols, extra, rice))
                    for (int i = 0; i < range[1]; i++)
                    {
                        int n = q + rice[next++]; if (n > 15) throw Bad();
                        int v = b.Take(n) + (1 << n) - (1 << q), quarter = average >> 2, limit = 2 * quarter;
                        if (v <= limit) v = quarter + Signed(v);
                        if (limit > v) limit = v;
                        v++; average += limit - quarter; sum += v;
                        if (v < 1 || sum > whole) throw Bad();
                        if (v == 1) once.Add(range[0] + i); else more.Add(range[0] + i << 16 | v);
                    }
                if (sum != whole) throw Bad();
            }
            else
            {
                var seen = new bool[256]; int count = b.Take(3) + 1, step = b.Take(Top(wide) + 1), weight = 0, sum = 0;
                if (step == 0 || step > wide) throw Bad();
                for (; count > 0; count--)
                {
                    int one = b.Take(8); weight += b.Take(step);
                    if (seen[one] || weight == 0) throw Bad();
                    seen[one] = true; sum += weight; if (weight == 1) once.Add(one); else more.Add(one << 16 | weight);
                }
                int last = b.Take(8); if (seen[last] || whole - sum < weight || whole - sum <= 1) throw Bad();
                more.Add(last << 16 | whole - sum); once.Sort(); more.Sort();
            }
            at += b.Whole;

            byte[] symbol = new byte[whole], bits = new byte[whole]; var add = new int[whole];
            int slots = whole - once.Count, fourth = slots >> 2, before = 0; var place = new int[4];
            for (int i = 1; i < 4; i++) place[i] = place[i - 1] + fourth + ((slots & 3) >= i ? 1 : 0);
            for (int i = 0; i < once.Count; i++) { symbol[slots + i] = (byte)once[i]; bits[slots + i] = (byte)wide; }
            foreach (int one in more)
            {
                int weight = one & 0xFFFF; byte sym = (byte)(one >> 16);
                // Its places are dealt out to the four quarters in turn. Those that come first take one bit more.
                if (weight > 4)
                {
                    int high = Top(weight), z = wide - high, x = (1 << high + 1) - weight, sum = whole - 1 & weight << z;
                    for (int j = 0; j < 4; j++)
                    {
                        int y = weight + (before - j - 1 & 3) >> 2;
                        for (; y > 0; y--)
                        {
                            if (x == 0) { z--; sum = 0; x = int.MaxValue; }
                            int p = place[j]++; symbol[p] = sym; bits[p] = (byte)z; add[p] = sum; sum += 1 << z; x--;
                        }
                    }
                }
                else
                {
                    int marks = (1 << weight) - 1 << (before & 3), w = weight; marks |= marks >> 4;
                    for (int j = 0, n = weight; n > 0; j++)
                    {
                        if ((marks >> j & 1) == 0) continue;
                        int p = place[j]++, z = wide - Top(w); symbol[p] = sym; bits[p] = (byte)z; add[p] = whole - 1 & w << z; w++; n--;
                    }
                }
                before += weight;
            }

            int f = at, g = end - 1, nf = 0, ng = 0, made = 0, stop = to.Length - 5; ulong vf = 0, vg = 0; var state = new int[5];
            Action fill = () =>
            {
                while (nf <= 48) { if (f < end) vf |= (ulong)d[f] << nf; f++; nf += 8; }
                while (ng <= 48) { if (g >= at) vg |= (ulong)d[g] << ng; g--; ng += 8; }
            };
            fill();
            for (int i = 0; i < 5; i++)
                if ((i & 1) == 0) { state[i] = (int)vf & whole - 1; vf >>= wide; nf -= wide; } else { state[i] = (int)vg & whole - 1; vg >>= wide; ng -= wide; }
            while (made < stop)
            {
                while (nf <= 55) { if (f < end) vf |= (ulong)d[f] << nf; f++; nf += 8; }
                for (int i = 0; i < 5 && made < stop; i++) { int k = state[i], n = bits[k]; to[made++] = symbol[k]; state[i] = ((int)vf & (1 << n) - 1) + add[k]; vf >>= n; nf -= n; }
                if (made == stop) break;
                while (ng <= 55) { if (g >= at) vg |= (ulong)d[g] << ng; g--; ng += 8; }
                for (int i = 0; i < 5 && made < stop; i++) { int k = state[i], n = bits[k]; to[made++] = symbol[k]; state[i] = ((int)vg & (1 << n) - 1) + add[k]; vg >>= n; ng -= n; }
            }
            f -= nf >> 3; g += ng >> 3;
            if (f != g + 1) throw Bad();
            for (int i = 0; i < 5; i++) { if (state[i] > 255) throw Bad(); to[stop + i] = (byte)state[i]; }
        }

        // ---- Copying ----

        static int Distance(Bits b, int v)
        {
            if (v < 0xF0) { int n = (v >> 4) + 4; return ((1 << n | b.Take(n)) << 4) + (v & 15) - 248; }
            int m = v - 0xF0 + 4; int high = 1 << m | b.Take(m);
            return checked(8322816 + (high << 12)) + b.Take(12);
        }

        static int Long(Bits b) { int n = b.Zeros(12); return (1 << n + 6 | b.Take(n + 6)) - 64; }

        static void Copies(byte[] d, int at, int end, byte[] to, int start, int size, int mode)
        {
            if (mode > 1 || end - at < 13) throw Bad();
            int made = start, last = start + size;
            if (start == 0) { Buffer.BlockCopy(d, at, to, 0, 8); at += 8; made = 8; }
            var fresh = Bytes(d, ref at, end, size); var commands = Bytes(d, ref at, end, size);
            if (end - at < 3) throw Bad();
            int scale = 0; byte[] low = null;
            if ((d[at] & 0x80) != 0) scale = d[at++] - 127;
            var far = Bytes(d, ref at, end, commands.Length);
            if (scale > 1) { low = Bytes(d, ref at, end, far.Length); if (low.Length != far.Length) throw Bad(); }
            var sizes = Bytes(d, ref at, end, size >> 2);

            Bits on = new Bits(d, at, end), back = new Bits(d, at, end, true);
            int zeros = back.Zeros(18), longs = (1 << zeros | back.Take(zeros)) - 1;
            var offsets = new int[far.Length];
            for (int i = 0; i < far.Length; i++)
            {
                var b = (i & 1) == 0 ? on : back; int v = far[i];
                if (scale == 0) { offsets[i] = -Distance(b, v); continue; }
                int n = v >> 3; if (n > 26) throw Bad();
                offsets[i] = 8 - (8 + (v & 7) << n | b.Take(n));
                if (scale > 1) offsets[i] = checked(scale * offsets[i] - low[i]);
            }
            if (longs > 512) throw Bad();
            var extra = new int[longs]; for (int i = 0; i < longs; i++) extra[i] = Long((i & 1) == 0 ? on : back);
            if (on.Whole + back.Whole != end - at) throw Bad();
            var lengths = new int[sizes.Length]; int next = 0;
            for (int i = 0; i < sizes.Length; i++) lengths[i] = (sizes[i] == 255 ? extra[next++] + 255 : sizes[i]) + 3;
            if (next != longs) throw Bad();

            int lit = 0, off = 0, len = 0, one = -8, two = -8, three = -8, latest = -8;
            foreach (byte command in commands)
            {
                int take = command & 3, copy = command >> 2 & 15, which = command >> 6;
                if (take == 3) take = lengths[len++];
                if (take > last - made || take > fresh.Length - lit) throw Bad();
                // The new bytes are either themselves or the difference from what lies as far back as the last copy.
                if (mode == 0) for (int i = 0; i < take; i++, made++) to[made] = (byte)(fresh[lit++] + to[made + latest]);
                else for (int i = 0; i < take; i++) to[made++] = fresh[lit++];
                int back2 = which == 0 ? one : which == 1 ? two : which == 2 ? three : offsets[off++];
                if (which > 1) three = two;
                if (which > 0) { two = one; one = back2; }
                latest = back2;
                copy = copy == 15 ? 14 + lengths[len++] : copy + 2;
                if (back2 >= 0 || made + back2 < 0 || copy > last - made) throw Bad();
                for (int i = 0; i < copy; i++, made++) to[made] = to[made + back2];
            }
            if (off != offsets.Length || len != lengths.Length || last - made != fresh.Length - lit) throw Bad();
            if (mode == 0) for (; made < last; made++) to[made] = (byte)(fresh[lit++] + to[made + latest]);
            else Buffer.BlockCopy(fresh, lit, to, made, last - made);
        }
    }
}