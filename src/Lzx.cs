using System;
using System.IO;

namespace ModelConverter
{
    // Unpacks LZX, Microsoft's compression, as Forza Motorsport's zips use it (zip method 21).
    // Data comes in pieces that each unpack to 32 KB, with their size in front.
    public class Lzx
    {
        const int Frame = 32768;
        readonly int slots;
        readonly byte[] mainLengths, lengthLengths = new byte[249];
        readonly Codes main = new Codes(), length = new Codes(), aligned = new Codes(), pre = new Codes();
        byte[] data, output;
        int at, end, filled, bitCount;
        uint bits;

        Lzx(int windowBits)
        {
            slots = windowBits == 21 ? 50 : windowBits == 20 ? 42 : windowBits * 2;
            mainLengths = new byte[256 + 8 * slots];
        }

        public static byte[] Unpack(byte[] data, int size, int windowBits)
        {
            return new Lzx(windowBits) { data = data, output = new byte[size] }.Run();
        }

        // Codes of up to 16 bits: short ones are looked up at once, long ones by length.
        class Codes
        {
            const int Fast = 10;
            readonly ushort[] quick = new ushort[1 << Fast];   // symbol * 16 + length
            readonly int[] limit = new int[18], offset = new int[18], count = new int[17];
            ushort[] symbols = new ushort[0];
            bool any;

            public void Build(byte[] lengths)
            {
                Array.Clear(count, 0, 17);
                foreach (byte l in lengths) count[l]++;
                any = count[0] < lengths.Length;
                count[0] = 0;
                if (symbols.Length < lengths.Length) symbols = new ushort[lengths.Length];
                var next = new int[17];
                int code = 0, placed = 0;
                for (int l = 1; l <= 16; l++)
                {
                    code <<= 1;
                    offset[l] = placed - code;
                    next[l] = placed;
                    placed += count[l];
                    code += count[l];
                    if (code > 1 << l) throw new InvalidDataException();
                    limit[l] = code << (16 - l);
                }
                for (int i = 0; i < lengths.Length; i++) if (lengths[i] != 0) symbols[next[lengths[i]]++] = (ushort)i;
                Array.Clear(quick, 0, quick.Length);
                for (int l = 1; l <= Fast; l++)
                    for (int k = next[l] - count[l]; k < next[l]; k++)
                    {
                        int first = (k - offset[l]) << (Fast - l);
                        for (int f = first; f < first + (1 << (Fast - l)); f++) quick[f] = (ushort)(symbols[k] << 4 | l);
                    }
            }

            public int Read(Lzx r)
            {
                if (r.bitCount < 16) r.Fill();
                int peek = (int)(r.bits >> 16), hit = quick[peek >> (16 - Fast)];
                if (hit != 0) { r.Drop(hit & 15); return hit >> 4; }
                if (!any) throw new InvalidDataException();
                for (int l = Fast + 1; l <= 16; l++)
                    if (peek < limit[l]) { r.Drop(l); return symbols[(peek >> (16 - l)) + offset[l]]; }
                throw new InvalidDataException();
            }
        }

        // The bits come in pairs of bytes, highest first. Past the end there are only zeros.
        void Fill()
        {
            while (bitCount <= 16)
            {
                uint pair = at + 1 < end ? (uint)(data[at] | data[at + 1] << 8) : 0;
                if (at > end + 8) throw new InvalidDataException();
                at += 2;
                bits |= pair << (16 - bitCount);
                bitCount += 16;
            }
        }

        void Drop(int n) { bits <<= n; bitCount -= n; }

        int Bits(int n)
        {
            if (n == 0) return 0;
            if (n > 16) { int high = Bits(n - 16); return high << 16 | Bits(16); }
            if (bitCount < n) Fill();
            int value = (int)(bits >> (32 - n));
            Drop(n);
            return value;
        }

        void Lengths(byte[] lengths, int from, int to)
        {
            var first = new byte[20];
            for (int i = 0; i < 20; i++) first[i] = (byte)Bits(4);
            pre.Build(first);
            while (from < to)
            {
                int code = pre.Read(this), run = 1, value = 0;
                if (code == 17) run = Bits(4) + 4;
                else if (code == 18) run = Bits(5) + 20;
                else if (code == 19) { run = Bits(1) + 4; code = pre.Read(this); if (code > 16) throw new InvalidDataException(); value = (lengths[from] - code + 17) % 17; }
                else value = (lengths[from] - code + 17) % 17;
                if (run > to - from) throw new InvalidDataException();
                while (run-- > 0) lengths[from++] = (byte)value;
            }
        }

        byte[] Run()
        {
            int next = 0, kind = 0, left = 0, r0 = 1, r1 = 1, r2 = 1, translate = 0;
            bool started = false, odd = false;
            while (filled < output.Length)
            {
                // The size of the next piece.
                if (next + 2 > data.Length) throw new InvalidDataException();
                int frame = Frame, packed;
                if (data[next] == 0xFF)
                {
                    if (next + 5 > data.Length) throw new InvalidDataException();
                    frame = data[next + 1] << 8 | data[next + 2];
                    packed = data[next + 3] << 8 | data[next + 4];
                    next += 5;
                }
                else { packed = data[next] << 8 | data[next + 1]; next += 2; }
                if (packed == 0 || packed > data.Length - next || frame == 0 || frame > Frame) throw new InvalidDataException();
                at = next;
                next = end = at + packed;
                bits = 0;
                bitCount = 0;
                int stop = Math.Min(output.Length, filled + frame), frameStart = filled;

                if (!started) { started = true; if (Bits(1) != 0) translate = Bits(32); }
                while (filled < stop)
                {
                    if (left == 0)
                    {
                        if (odd) { odd = false; at++; }
                        kind = Bits(3);
                        left = Bits(24);
                        if (kind == 2)
                        {
                            var eight = new byte[8];
                            for (int i = 0; i < 8; i++) eight[i] = (byte)Bits(3);
                            aligned.Build(eight);
                        }
                        if (kind == 1 || kind == 2)
                        {
                            Lengths(mainLengths, 0, 256);
                            Lengths(mainLengths, 256, mainLengths.Length);
                            main.Build(mainLengths);
                            Lengths(lengthLengths, 0, 249);
                            length.Build(lengthLengths);
                        }
                        else if (kind == 3)
                        {
                            // Stored as it is, from the next pair of bytes.
                            if (bitCount == 0) Fill();
                            int whole = (bitCount & 15) == 0 ? 16 : bitCount & 15;
                            Drop(whole);
                            at -= bitCount / 8;
                            bits = 0;
                            bitCount = 0;
                            if (at + 12 > end) throw new InvalidDataException();
                            r0 = BitConverter.ToInt32(data, at);
                            r1 = BitConverter.ToInt32(data, at + 4);
                            r2 = BitConverter.ToInt32(data, at + 8);
                            at += 12;
                            odd = (left & 1) != 0;
                        }
                        else throw new InvalidDataException();
                        if (left == 0) continue;
                    }
                    int until = filled + Math.Min(left, stop - filled), before = filled;
                    if (kind == 3)
                    {
                        int size = until - filled;
                        if (size > end - at) throw new InvalidDataException();
                        Buffer.BlockCopy(data, at, output, filled, size);
                        at += size;
                        filled += size;
                    }
                    else
                        while (filled < until)
                        {
                            int symbol = main.Read(this);
                            if (symbol < 256) { output[filled++] = (byte)symbol; continue; }
                            symbol -= 256;
                            int size = symbol & 7, slot = symbol >> 3, back;
                            if (size == 7) size += length.Read(this);
                            size += 2;
                            if (slot == 0) back = r0;
                            else if (slot == 1) { back = r1; r1 = r0; r0 = back; }
                            else if (slot == 2) { back = r2; r2 = r0; r0 = back; }
                            else
                            {
                                int extra = slot < 4 ? 0 : slot >= 36 ? 17 : slot / 2 - 1;
                                int start = slot < 4 ? slot : slot >= 36 ? (slot - 34) << 17 : (2 + (slot & 1)) << extra;
                                if (kind == 2 && extra >= 3) { back = Bits(extra - 3) << 3; back += aligned.Read(this); }
                                else back = Bits(extra);
                                back += start - 2;
                                r2 = r1; r1 = r0; r0 = back;
                            }
                            if (back <= 0 || back > filled || size > stop - filled) throw new InvalidDataException();
                            for (int from = filled - back; size > 0; size--) output[filled++] = output[from++];
                        }
                    left -= filled - before;
                    if (left < 0) throw new InvalidDataException();
                }
                if (translate != 0) Translate(frameStart, filled, translate);
            }
            return output;
        }

        // Programs have their jumps rewritten to pack better. Game files hardly ever do.
        void Translate(int from, int to, int size)
        {
            if (from / Frame >= 32768 || to - from <= 10) return;
            for (int i = from; i < to - 10; i++)
            {
                if (output[i] != 0xE8) continue;
                int value = BitConverter.ToInt32(output, i + 1);
                if (value >= -i && value < size) BitConverter.GetBytes(value >= 0 ? value - i : value + size).CopyTo(output, i + 1);
                i += 4;
            }
        }
    }
}