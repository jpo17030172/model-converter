using System;
using System.IO;

namespace ModelConverter
{
    // Unpacks Zstandard data (RFC 8878), which .NET Framework can't do itself. Dictionaries aren't supported.
    public class Zstd
    {
        static readonly short[] LiteralDefaults = { 4, 3, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 1, 1, 1, 2, 2, 2, 2, 2, 2, 2, 2, 2, 3, 2, 1, 1, 1, 1, 1, -1, -1, -1, -1 };
        static readonly short[] MatchDefaults = { 1, 4, 3, 2, 2, 2, 2, 2, 2, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, -1, -1, -1, -1, -1, -1, -1 };
        static readonly short[] OffsetDefaults = { 1, 1, 1, 1, 1, 1, 2, 2, 2, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, -1, -1, -1, -1, -1 };
        // Lengths above the codes that stand for themselves: first value, extra bits.
        static readonly int[] LiteralBase = { 16, 18, 20, 22, 24, 28, 32, 40, 48, 64, 128, 256, 512, 1024, 2048, 4096, 8192, 16384, 32768, 65536 };
        static readonly int[] LiteralBits = { 1, 1, 1, 1, 2, 2, 3, 3, 4, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16 };
        static readonly int[] MatchBase = { 35, 37, 39, 41, 43, 47, 51, 59, 67, 83, 99, 131, 259, 515, 1027, 2051, 4099, 8195, 16387, 32771, 65539 };
        static readonly int[] MatchBits = { 1, 1, 1, 1, 2, 2, 3, 3, 4, 4, 5, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16 };

        const int Limit = 1 << 30;

        readonly byte[] data;
        readonly int end;
        int at;
        byte[] result = new byte[1 << 16];
        int length;
        bool onlyStart;

        byte[] huffmanSymbol, huffmanLength;
        int huffmanBits;
        Table literalTable, offsetTable, matchTable;
        readonly int[] recent = new int[3];

        Zstd(byte[] data, int start, int count) { this.data = data; at = start; end = start + count; }

        public static byte[] Unpack(byte[] data, int start, int count)
        {
            var z = new Zstd(data, start, count);
            while (z.end - z.at >= 4) z.Frame();
            Array.Resize(ref z.result, z.length);
            return z.result;
        }

        // Only the first part: "data" may stop before the packed file does.
        public static byte[] Start(byte[] data)
        {
            var z = new Zstd(data, 0, data.Length) { onlyStart = true };
            z.Frame();
            Array.Resize(ref z.result, z.length);
            return z.result;
        }

        static Exception Bad() { return new InvalidDataException("The compressed data is damaged."); }

        int Little(int bytes)
        {
            if (at + bytes > end) throw Bad();
            int value = 0;
            for (int i = 0; i < bytes; i++) value |= data[at + i] << (8 * i);
            at += bytes;
            return value;
        }

        void Room(int extra)
        {
            if (extra < 0 || (long)length + extra > Limit) throw Bad();
            if (length + extra > result.Length) Array.Resize(ref result, (int)Math.Min(Limit, Math.Max(result.Length * 2L, length + extra)));
        }

        void Frame()
        {
            uint magic = (uint)Little(4);
            if ((magic & 0xFFFFFFF0) == 0x184D2A50) { int skip = Little(4); if (skip < 0 || skip > end - at) throw Bad(); at += skip; return; }
            if (magic != 0xFD2FB528) throw Bad();
            int flags = Little(1), sizeFlag = flags >> 6;
            bool single = (flags & 32) != 0;
            if ((flags & 3) != 0) throw Bad();   // needs a dictionary
            if (!single) Little(1);
            at += sizeFlag == 0 ? (single ? 1 : 0) : 1 << sizeFlag;

            huffmanSymbol = null;
            literalTable = offsetTable = matchTable = null;
            recent[0] = 1; recent[1] = 4; recent[2] = 8;
            int first = length;
            bool last;
            do
            {
                int header = Little(3), size = header >> 3, type = (header >> 1) & 3;
                last = (header & 1) != 0;
                if (onlyStart && length > first && (length - first >= 4096 || (type != 1 && size > end - at))) return;
                if (type == 3 || (type != 1 && size > end - at)) throw Bad();
                if (type == 2) Block(at + size, first);
                else
                {
                    Room(size);
                    if (type == 0) { Buffer.BlockCopy(data, at, result, length, size); at += size; }
                    else { byte value = data[at++]; for (int i = 0; i < size; i++) result[length + i] = value; }
                    length += size;
                }
            } while (!last);
            if ((flags & 4) != 0) at += 4;
        }

        void Block(int stop, int frameStart)
        {
            byte[] literals = Literals(stop);
            int used = 0, count = Little(1);
            if (count >= 128) count = count < 255 ? ((count - 128) << 8) + Little(1) : Little(2) + 0x7F00;
            if (count > 0)
            {
                int modes = Little(1);
                literalTable = Read((modes >> 6) & 3, LiteralDefaults, 6, literalTable, stop);
                offsetTable = Read((modes >> 4) & 3, OffsetDefaults, 5, offsetTable, stop);
                matchTable = Read((modes >> 2) & 3, MatchDefaults, 6, matchTable, stop);
                var bits = new Bits(data, at, stop);
                int l = bits.Read(literalTable.Log), o = bits.Read(offsetTable.Log), m = bits.Read(matchTable.Log);
                for (int i = 0; i < count; i++)
                {
                    int offsetCode = offsetTable.Symbol[o], matchCode = matchTable.Symbol[m], literalCode = literalTable.Symbol[l];
                    if (offsetCode > 30 || matchCode > 52 || literalCode > 35) throw Bad();
                    int offset = (1 << offsetCode) + bits.Read(offsetCode);
                    int match = matchCode < 32 ? matchCode + 3 : MatchBase[matchCode - 32] + bits.Read(MatchBits[matchCode - 32]);
                    int literal = literalCode < 16 ? literalCode : LiteralBase[literalCode - 16] + bits.Read(LiteralBits[literalCode - 16]);
                    if (i < count - 1)
                    {
                        l = literalTable.Next(l, bits);
                        m = matchTable.Next(m, bits);
                        o = offsetTable.Next(o, bits);
                    }
                    offset = Offset(offset, literal);
                    if (literal > literals.Length - used) throw Bad();
                    Room(literal + match);
                    Buffer.BlockCopy(literals, used, result, length, literal);
                    used += literal;
                    length += literal;
                    int from = length - offset;
                    if (offset <= 0 || from < frameStart) throw Bad();
                    if (offset >= match) Buffer.BlockCopy(result, from, result, length, match);
                    else for (int k = 0; k < match; k++) result[length + k] = result[from + k];
                    length += match;
                }
                if (bits.Left != 0) throw Bad();
            }
            int rest = literals.Length - used;
            Room(rest);
            Buffer.BlockCopy(literals, used, result, length, rest);
            length += rest;
            at = stop;
        }

        // Values 1 to 3 repeat a recent offset.
        int Offset(int value, int literal)
        {
            int which = value > 3 ? 3 : value - 1 + (literal == 0 ? 1 : 0);
            int offset = value > 3 ? value - 3 : which == 3 ? recent[0] - 1 : recent[which];
            if (which >= 2) recent[2] = recent[1];
            if (which >= 1) { recent[1] = recent[0]; recent[0] = offset; }
            return offset;
        }

        byte[] Literals(int stop)
        {
            int first = data[at], type = first & 3, format = (first >> 2) & 3;
            if (type < 2)
            {
                int size = format == 1 ? Little(2) >> 4 : format == 3 ? Little(3) >> 4 : Little(1) >> 3;
                var plain = new byte[size];
                if (type == 0) { if (size > stop - at) throw Bad(); Buffer.BlockCopy(data, at, plain, 0, size); at += size; }
                else { byte value = data[at++]; for (int i = 0; i < size; i++) plain[i] = value; }
                return plain;
            }
            int bits = format < 2 ? 10 : format == 2 ? 14 : 18;
            long header = (uint)Little(format < 2 ? 3 : 4);
            if (format == 3) header |= (long)Little(1) << 32;
            int total = (int)(header >> 4) & ((1 << bits) - 1), packed = (int)(header >> (4 + bits)) & ((1 << bits) - 1);
            int streamsEnd = at + packed;
            if (streamsEnd > stop) throw Bad();
            if (type == 2) HuffmanTable(streamsEnd);
            else if (huffmanSymbol == null) throw Bad();
            var output = new byte[total];
            if (format == 0) HuffmanStream(at, streamsEnd, output, 0, total);
            else
            {
                int a = Little(2) & 0xFFFF, b = Little(2) & 0xFFFF, c = Little(2) & 0xFFFF, each = (total + 3) / 4;
                int s1 = at, s2 = s1 + a, s3 = s2 + b, s4 = s3 + c;
                if (s4 > streamsEnd || each * 3 > total) throw Bad();
                HuffmanStream(s1, s2, output, 0, each);
                HuffmanStream(s2, s3, output, each, each);
                HuffmanStream(s3, s4, output, each * 2, each);
                HuffmanStream(s4, streamsEnd, output, each * 3, total - each * 3);
            }
            at = streamsEnd;
            return output;
        }

        void HuffmanStream(int start, int stop, byte[] output, int to, int count)
        {
            var bits = new Bits(data, start, stop);
            for (int i = 0; i < count; i++)
            {
                int code = bits.Peek(huffmanBits);
                output[to + i] = huffmanSymbol[code];
                bits.Left -= huffmanLength[code];
            }
            if (bits.Left != 0) throw Bad();
        }

        void HuffmanTable(int stop)
        {
            var weights = new int[256];
            int count = 0, header = Little(1);
            if (header >= 128)
            {
                count = header - 127;
                for (int i = 0; i < count; i += 2) { int pair = Little(1); weights[i] = pair >> 4; weights[i + 1] = pair & 15; }
            }
            else
            {
                int weightsEnd = at + header;
                if (weightsEnd > stop) throw Bad();
                var table = Read(2, null, 0, null, weightsEnd);
                var bits = new Bits(data, at, weightsEnd);
                int a = bits.Read(table.Log), b = bits.Read(table.Log);
                while (true)   // two states take turns until the bits run out
                {
                    if (count > 253) throw Bad();
                    weights[count++] = table.Symbol[a];
                    a = table.Next(a, bits);
                    if (bits.Left < 0) { weights[count++] = table.Symbol[b]; break; }
                    int swap = a; a = b; b = swap;
                }
                at = weightsEnd;
            }
            int sum = 0;
            for (int i = 0; i < count; i++) if (weights[i] > 0) sum += 1 << (weights[i] - 1);
            if (sum == 0) throw Bad();
            huffmanBits = Log2(sum) + 1;
            int missing = (1 << huffmanBits) - sum;
            if (huffmanBits > 11 || (missing & (missing - 1)) != 0) throw Bad();
            weights[count++] = Log2(missing) + 1;   // the last weight isn't stored

            huffmanSymbol = new byte[1 << huffmanBits];
            huffmanLength = new byte[1 << huffmanBits];
            int slot = 0;
            for (int w = 1; w <= huffmanBits; w++)
                for (int symbol = 0; symbol < count; symbol++)
                    if (weights[symbol] == w)
                        for (int i = 0; i < 1 << (w - 1); i++) { huffmanSymbol[slot] = (byte)symbol; huffmanLength[slot++] = (byte)(huffmanBits + 1 - w); }
        }

        static int Log2(int value) { int log = 0; while ((value >>= 1) != 0) log++; return log; }

        Table Read(int mode, short[] defaults, int defaultLog, Table previous, int stop)
        {
            if (mode == 0) return new Table(defaults, defaults.Length, defaultLog);
            if (mode == 1) return new Table((byte)Little(1));
            if (mode == 3) { if (previous == null) throw Bad(); return previous; }

            int bit = 0, start = at;
            Func<int, int> read = n =>
            {
                int value = 0;
                for (int i = 0; i < n; i++, bit++)
                {
                    if (start + (bit >> 3) >= stop) throw Bad();
                    value |= ((data[start + (bit >> 3)] >> (bit & 7)) & 1) << i;
                }
                return value;
            };
            int log = read(4) + 5, left = 1 << log, symbol = 0;
            if (log > 9) throw Bad();
            var share = new short[256];
            while (left > 0)
            {
                int width = Log2(left + 1) + 1, value = read(width), low = (1 << (width - 1)) - 1, threshold = (1 << width) - 1 - (left + 1);
                if ((value & low) < threshold) { bit--; value &= low; }
                else if (value > low) value -= threshold;
                if (symbol > 255) throw Bad();
                share[symbol++] = (short)(value - 1);
                left -= Math.Abs(value - 1);
                if (value != 1) continue;
                int zeros;
                do { zeros = read(2); symbol += zeros; } while (zeros == 3);
            }
            if (left < 0 || symbol > 256) throw Bad();
            at = start + (bit + 7) / 8;
            return new Table(share, symbol, log);
        }

        // A finite state entropy decoding table.
        class Table
        {
            public readonly int Log;
            public readonly byte[] Symbol, Width;
            readonly int[] first;

            public Table(byte only) { Symbol = new[] { only }; Width = new byte[1]; first = new int[1]; }

            public Table(short[] share, int count, int log)
            {
                Log = log;
                int size = 1 << log, high = size, slot = 0;
                Symbol = new byte[size];
                Width = new byte[size];
                first = new int[size];
                var next = new int[256];
                for (int s = 0; s < count; s++) if (share[s] == -1) { Symbol[--high] = (byte)s; next[s] = 1; }
                for (int s = 0; s < count; s++)
                {
                    if (share[s] <= 0) continue;
                    next[s] = share[s];
                    for (int i = 0; i < share[s]; i++)
                    {
                        Symbol[slot] = (byte)s;
                        do slot = (slot + (size >> 1) + (size >> 3) + 3) & (size - 1); while (slot >= high);
                    }
                }
                for (int i = 0; i < size; i++)
                {
                    int n = next[Symbol[i]]++;
                    Width[i] = (byte)(log - Log2(n));
                    first[i] = (n << Width[i]) - size;
                }
            }

            public int Next(int state, Bits bits) { return first[state] + bits.Read(Width[state]); }
        }

        // Reads bits from the end of a stretch of data to its start.
        class Bits
        {
            readonly byte[] data;
            readonly int start;
            public int Left;

            public Bits(byte[] data, int start, int stop)
            {
                if (stop <= start || data[stop - 1] == 0) throw Bad();
                this.data = data;
                this.start = start;
                Left = (stop - start - 1) * 8 + Log2(data[stop - 1]);
            }

            public int Read(int count) { int value = Peek(count); Left -= count; return value; }

            // Bits before the start count as zero.
            public int Peek(int count)
            {
                if (count == 0) return 0;
                int from = Left - count;
                if (from < 0) return Left <= 0 ? 0 : Gather(0, Left) << -from;
                return Gather(from, count);
            }

            int Gather(int from, int count)
            {
                int i = start + (from >> 3);
                ulong value = 0;
                if (i + 8 <= data.Length) value = BitConverter.ToUInt64(data, i);
                else for (int k = 0; i + k < data.Length; k++) value |= (ulong)data[i + k] << (8 * k);
                return (int)((value >> (from & 7)) & ((1UL << count) - 1));
            }
        }
    }
}
