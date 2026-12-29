using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;

namespace ModelConverter
{
    /// <summary>One package (.upk, .umap, .u) of an Unreal Engine 3 game, as the Batman Arkham games store them.</summary>
    public class ArkhamPackage : IDisposable
    {
        public class Import { public string Class, Name; public int Outer; }
        public class Export { public int Class, Outer, Size, Offset; public string Name; }

        class Chunk { public int At, Size, Packed, PackedSize; public byte[] Data; }

        public int Version, Licensee, HeaderSize;
        public string[] Names;
        public Import[] Imports;
        public Export[] Exports;
        readonly Stream _file;
        readonly List<Chunk> _chunks = new List<Chunk>();
        readonly LinkedList<Chunk> _recent = new LinkedList<Chunk>();
        int _kind;
        const uint Mark = 0x9E2A83C1;

        public ArkhamPackage(string path)
        {
            _file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1 << 16);
            try { ReadHeader(); }
            catch (ModelException) { _file.Dispose(); throw; }
            catch (IOException) { _file.Dispose(); throw; }
            catch (OverflowException) { _file.Dispose(); throw Damaged(); }
            catch (ArgumentException) { _file.Dispose(); throw Damaged(); }
            catch (IndexOutOfRangeException) { _file.Dispose(); throw Damaged(); }
            catch (OutOfMemoryException) { _file.Dispose(); throw Damaged(); }
        }

        public void Dispose() { _file.Dispose(); }

        static Exception Damaged() { return new ModelException("This file of the game is damaged or not complete."); }

        byte[] Raw(long at, int count)
        {
            if (at < 0 || count < 0 || at + count > _file.Length) throw Damaged();
            var d = new byte[count]; _file.Position = at;
            for (int n = 0; n < count; ) { int r = _file.Read(d, n, count - n); if (r <= 0) throw Damaged(); n += r; }
            return d;
        }

        void ReadHeader()
        {
            byte[] h = Raw(0, (int)Math.Min(_file.Length, 1 << 16));
            if (h.Length < 80 || BitConverter.ToUInt32(h, 0) != Mark) throw Damaged();
            Version = BitConverter.ToUInt16(h, 4); Licensee = BitConverter.ToUInt16(h, 6); HeaderSize = BitConverter.ToInt32(h, 8);
            int folder = BitConverter.ToInt32(h, 12);
            if (folder < 0 || folder > 1000) throw Damaged();
            int p = 16 + folder + 4;
            int names = BitConverter.ToInt32(h, p), nameAt = BitConverter.ToInt32(h, p + 4), exports = BitConverter.ToInt32(h, p + 8), exportAt = BitConverter.ToInt32(h, p + 12), imports = BitConverter.ToInt32(h, p + 16), importAt = BitConverter.ToInt32(h, p + 20);
            if (names < 0 || exports < 0 || imports < 0 || HeaderSize <= 0 || names > HeaderSize || exports > HeaderSize || imports > HeaderSize) throw Damaged();
            // The list of packed pieces: the first one always starts where the names do.
            for (int k = p + 28; k + 20 < h.Length && k < p + 400; k++)
            {
                int count = BitConverter.ToInt32(h, k), at = BitConverter.ToInt32(h, k + 12);
                if (count <= 0 || count > 100000 || BitConverter.ToInt32(h, k + 4) != nameAt || at < k + 4 + 16L * count || at + 16L > _file.Length) continue;
                if (BitConverter.ToUInt32(Raw(at, 4), 0) != Mark) continue;
                _kind = BitConverter.ToInt32(h, k - 4);
                byte[] t = Raw(k + 4, 16 * count);
                for (int i = 0; i < count; i++) _chunks.Add(new Chunk { At = BitConverter.ToInt32(t, 16 * i), Size = BitConverter.ToInt32(t, 16 * i + 4), Packed = BitConverter.ToInt32(t, 16 * i + 8), PackedSize = BitConverter.ToInt32(t, 16 * i + 12) });
                break;
            }
            byte[] d = Read(0, HeaderSize);
            Names = new string[names]; int q = nameAt;
            for (int i = 0; i < names; i++)
            {
                int n = Int(d, q); q += 4;
                if (n < 0) { n = checked(-n * 2); if (q + (long)n > d.Length) throw Damaged(); Names[i] = Encoding.Unicode.GetString(d, q, Math.Max(0, n - 2)); }
                else { if (q + (long)n > d.Length) throw Damaged(); Names[i] = Encoding.GetEncoding(28591).GetString(d, q, Math.Max(0, n - 1)); }
                q += n + 8;
            }
            Imports = new Import[imports]; q = importAt;
            for (int i = 0; i < imports; i++, q += 28) Imports[i] = new Import { Class = Name(d, q + 8), Outer = Int(d, q + 16), Name = Name(d, q + 20) };
            Exports = new Export[exports]; q = exportAt;
            for (int i = 0; i < exports; i++)
            {
                int late = Version >= 800 ? 4 : 0;   // Arkham City and newer keep one more number in each row
                Exports[i] = new Export { Class = Int(d, q), Outer = Int(d, q + 8), Name = Name(d, q + 12), Size = Int(d, q + 32 + late), Offset = Int(d, q + 36 + late) };
                int net = Int(d, q + 44 + late); if (net < 0 || net > 100000) throw Damaged();
                q += 68 + late + 4 * net;
            }
        }

        static int Int(byte[] d, int p) { if (p < 0 || p + 4 > d.Length) throw Damaged(); return BitConverter.ToInt32(d, p); }

        public string Name(byte[] d, int p)
        {
            int i = Int(d, p), n = Int(d, p + 4);
            if (i < 0 || i >= Names.Length) return "?";
            return n > 0 ? Names[i] + "_" + (n - 1) : Names[i];
        }

        public string NameOf(int index) { return index > 0 && index <= Exports.Length ? Exports[index - 1].Name : index < 0 && -(long)index <= Imports.Length ? Imports[-index - 1].Name : null; }
        public string ClassOf(int index) { return index > 0 && index <= Exports.Length ? NameOf(Exports[index - 1].Class) : index < 0 && -(long)index <= Imports.Length ? Imports[-index - 1].Class : null; }
        int OuterOf(int index) { return index > 0 && index <= Exports.Length ? Exports[index - 1].Outer : index < 0 && -(long)index <= Imports.Length ? Imports[-index - 1].Outer : 0; }

        public string PathOf(int index)
        {
            string s = NameOf(index); int o = OuterOf(index);
            for (int i = 0; i < 12 && o != 0; i++, o = OuterOf(o)) s = NameOf(o) + "." + s;
            return s;
        }

        /// <summary>Bytes at a place in the unpacked file.</summary>
        public byte[] Read(int at, int count)
        {
            if (count < 0 || at < 0 || count > 1 << 30) throw Damaged();
            if (_chunks.Count == 0) return Raw(at, count);
            var d = new byte[count]; long end = (long)at + count; long done = at;
            if (at < _chunks[0].At) { int n = (int)Math.Min(end, _chunks[0].At) - at; Buffer.BlockCopy(Raw(at, n), 0, d, 0, n); done += n; }
            foreach (Chunk c in _chunks)
            {
                if (c.At >= end || c.At + (long)c.Size <= done) continue;
                if (c.At > done) throw Damaged();
                byte[] u = Unpacked(c); int from = (int)(done - c.At), n = (int)Math.Min(end - done, c.Size - from);
                Buffer.BlockCopy(u, from, d, (int)(done - at), n); done += n;
            }
            if (done < end) throw Damaged();
            return d;
        }

        public byte[] Read(Export e) { return Read(e.Offset, e.Size); }

        byte[] Unpacked(Chunk c)
        {
            if (c.Data != null) return c.Data;
            byte[] u = Unpack(Raw(c.Packed, c.PackedSize), _kind);
            if (u.Length != c.Size) throw Damaged();
            c.Data = u; _recent.AddLast(c);
            if (_recent.Count > 24) { _recent.First.Value.Data = null; _recent.RemoveFirst(); }
            return u;
        }

        /// <summary>Unpacks one piece: a short list of blocks, each packed by itself. Kind 1 is zlib, 2 is LZO.</summary>
        public static byte[] Unpack(byte[] b, int kind)
        {
            if (b.Length < 24 || BitConverter.ToUInt32(b, 0) != Mark) throw Damaged();
            int block = BitConverter.ToInt32(b, 4), size = BitConverter.ToInt32(b, 12);
            if (block == unchecked((int)Mark)) block = 0x20000;
            if (block <= 0 || size < 0 || size > 1 << 29) throw Damaged();
            int count = (int)(((long)size + block - 1) / block), q = 16 + 8 * count, done = 0;
            if (q < 0 || q > b.Length) throw Damaged();
            var o = new byte[size];
            for (int i = 0; i < count; i++)
            {
                int packed = BitConverter.ToInt32(b, 16 + 8 * i), full = BitConverter.ToInt32(b, 20 + 8 * i);
                if (packed < 0 || full < 0 || q + (long)packed > b.Length || done + (long)full > size) throw Damaged();
                try
                {
                    if (kind == 1)
                    {
                        using (var z = new DeflateStream(new MemoryStream(b, q + 2, Math.Max(0, packed - 2)), CompressionMode.Decompress))
                            for (int n = 0; n < full; ) { int r = z.Read(o, done + n, full - n); if (r <= 0) throw Damaged(); n += r; }
                    }
                    else if (kind == 0 || packed == full && kind != 2) Buffer.BlockCopy(b, q, o, done, Math.Min(packed, full));
                    else Lzo(b, q, q + packed, o, done, done + full);
                }
                catch (IndexOutOfRangeException) { throw Damaged(); }
                catch (InvalidDataException) { throw Damaged(); }
                q += packed; done += full;
            }
            return o;
        }

        static int Long(byte[] s, ref int i, int start) { int n = start; while (s[i] == 0) { n += 255; i++; } return n + s[i++]; }

        static void Lzo(byte[] s, int i, int end, byte[] o, int w, int stop)
        {
            int begin = w, state = 0;
            if (s[i] > 17) { int n = s[i++] - 17; for (int k = 0; k < n; k++) o[w++] = s[i++]; state = Math.Min(n, 4); }
            while (i < end)
            {
                int t = s[i++], back, length, tail;
                if (t < 16)
                {
                    if (state == 0) { int n = (t == 0 ? Long(s, ref i, 15) : t) + 3; if (i + n > end || w + n > stop) throw Damaged(); Buffer.BlockCopy(s, i, o, w, n); i += n; w += n; state = 4; continue; }
                    tail = t & 3; back = (state == 4 ? 2049 : 1) + (t >> 2) + (s[i++] << 2); length = state == 4 ? 3 : 2;
                }
                else if (t >= 64) { tail = t & 3; back = 1 + (t >> 2 & 7) + (s[i++] << 3); length = (t >> 5) + 1; }
                else
                {
                    bool far = t < 32; length = (far ? t & 7 : t & 31); if (length == 0) length = Long(s, ref i, far ? 7 : 31); length += 2;
                    int v = s[i] | s[i + 1] << 8; i += 2; tail = v & 3; back = (v >> 2) + (far ? (t & 8) << 11 : 1);
                    if (far) { if (back == 0) { if (w != stop) throw Damaged(); return; } back += 16384; }
                }
                if (w - back < begin || w + length + tail > stop) throw Damaged();
                for (int k = 0; k < length; k++, w++) o[w] = o[w - back];
                for (int k = 0; k < tail; k++) o[w++] = s[i++];
                state = tail;
            }
            if (w != stop) throw Damaged();
        }
    }
}