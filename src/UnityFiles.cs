using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;

namespace ModelConverter
{
    // Reads the files the Unity engine (versions 2020.3 and 2021.3) keeps its things in: loose ones (level3, sharedassets2.assets) and
    // .bundle archives, which hold several such files in packed blocks.
    abstract class UnityStore
    {
        public abstract byte[] Read(long at, int size);
    }

    class UnityDisk : UnityStore, IDisposable
    {
        readonly FileStream s;
        public UnityDisk(string path) { s = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 4096); }
        public override byte[] Read(long at, int size)
        {
            if (at < 0 || size < 0 || at + size > s.Length) throw new InvalidDataException();
            var b = new byte[size];
            lock (s)
            {
                s.Position = at;
                for (int n = 0, k; n < size; n += k) if ((k = s.Read(b, n, size - n)) <= 0) throw new InvalidDataException();
            }
            return b;
        }
        public void Dispose() { s.Dispose(); }
    }

    // A .bundle: blocks are unpacked when they are needed, and the last ones are kept.
    class UnityBundle : IDisposable
    {
        const int Kept = 600;
        public readonly Dictionary<string, UnityStore> Files = new Dictionary<string, UnityStore>(StringComparer.OrdinalIgnoreCase);
        readonly UnityDisk disk;
        long[] place, start; int[] packed, unpacked, kind;
        readonly Dictionary<int, byte[]> blocks = new Dictionary<int, byte[]>();
        readonly Queue<int> order = new Queue<int>();

        class Inner : UnityStore
        {
            public UnityBundle Bundle; public long Offset, Size;
            public override byte[] Read(long at, int size)
            {
                if (at < 0 || size < 0 || at + size > Size) throw new InvalidDataException();
                return Bundle.Take(Offset + at, size);
            }
        }

        static int Big(byte[] b, int p) { return b[p] << 24 | b[p + 1] << 16 | b[p + 2] << 8 | b[p + 3]; }
        static long BigLong(byte[] b, int p) { return (long)Big(b, p) << 32 | (uint)Big(b, p + 4); }

        public UnityBundle(string path)
        {
            disk = new UnityDisk(path);
            try
            {
                long length = new FileInfo(path).Length;
                var h = disk.Read(0, (int)Math.Min(256, length));
                if (Encoding.ASCII.GetString(h, 0, 7) != "UnityFS") throw new InvalidDataException();
                int p = 8, version = Big(h, p); p += 4;
                for (int i = 0; i < 2; i++) { while (h[p] != 0) p++; p++; }
                p += 8;
                int small = Big(h, p), large = Big(h, p + 4), flags = Big(h, p + 8); p += 12;
                if (version >= 7) p = (p + 15) & ~15;
                if (large < 0 || large > 1 << 28) throw new InvalidDataException();
                bool last = (flags & 0x80) != 0;
                var info = Unpack(disk.Read(last ? length - small : p, small), large, flags & 63);
                long at = last ? p : p + small;
                if ((flags & 0x200) != 0) at = (at + 15) & ~15L;
                p = 16; int n = Big(info, p); p += 4;
                if (n < 0 || n > info.Length / 10) throw new InvalidDataException();
                place = new long[n]; start = new long[n + 1]; packed = new int[n]; unpacked = new int[n]; kind = new int[n];
                for (int i = 0; i < n; i++, p += 10)
                {
                    unpacked[i] = Big(info, p); packed[i] = Big(info, p + 4); kind[i] = info[p + 9] & 63; place[i] = at; at += packed[i];
                    if (unpacked[i] <= 0 || packed[i] < 0) throw new InvalidDataException();
                    start[i + 1] = start[i] + unpacked[i];
                }
                n = Big(info, p); p += 4;
                for (int i = 0; i < n; i++)
                {
                    var f = new Inner { Bundle = this, Offset = BigLong(info, p), Size = BigLong(info, p + 8) }; p += 20;
                    int e = p; while (info[e] != 0) e++;
                    Files[Encoding.UTF8.GetString(info, p, e - p)] = f; p = e + 1;
                }
            }
            catch { disk.Dispose(); throw; }
        }

        static byte[] Unpack(byte[] from, int size, int kind)
        {
            if (kind == 0) { if (from.Length != size) throw new InvalidDataException(); return from; }
            if (kind == 1) return Lzma.Unpack(from, size);
            if (kind != 2 && kind != 3) throw new InvalidDataException();
            var to = new byte[size]; CallOfDutyWw2.Lz4.Unpack(from, 0, from.Length, to, 0, size); return to;
        }

        byte[] Block(int i)
        {
            byte[] b;
            lock (blocks) if (blocks.TryGetValue(i, out b)) return b;
            b = Unpack(disk.Read(place[i], packed[i]), unpacked[i], kind[i]);
            lock (blocks)
                if (!blocks.ContainsKey(i))
                {
                    blocks[i] = b; order.Enqueue(i);
                    if (order.Count > Kept) blocks.Remove(order.Dequeue());
                }
            return b;
        }

        byte[] Take(long at, int size)
        {
            var to = new byte[size];
            int i = Array.BinarySearch(start, at); if (i < 0) i = ~i - 1;
            for (int n = 0; n < size; i++)
            {
                if (i >= place.Length) throw new InvalidDataException();
                var b = Block(i); int skip = (int)(at + n - start[i]), k = Math.Min(size - n, b.Length - skip);
                if (k <= 0) continue;
                Buffer.BlockCopy(b, skip, to, n, k); n += k;
            }
            return to;
        }

        public void Forget() { lock (blocks) { blocks.Clear(); order.Clear(); } }
        public void Dispose() { disk.Dispose(); }
    }

    // Steps through one thing in a file. Texts and lists of small things are filled up to a multiple of four.
    class UnityReader
    {
        public byte[] D; public int P, Base;
        public UnityReader(byte[] d, int p = 0) { D = d; P = Base = p; }
        public int I() { int v = BitConverter.ToInt32(D, P); P += 4; return v; }
        public float F() { float v = BitConverter.ToSingle(D, P); P += 4; return v; }
        public long L() { long v = BitConverter.ToInt64(D, P); P += 8; return v; }
        public int B() { return D[P++]; }
        public void Align() { P = Base + ((P - Base + 3) & ~3); }
        public int Count(int size)   // how many follow, each this large
        {
            int n = I();
            if (n < 0 || (long)n * size > D.Length - P) throw new InvalidDataException();
            return n;
        }
        public string S() { int n = Count(1); string s = Encoding.UTF8.GetString(D, P, n); P += n; Align(); return s; }
        public void Skip(int size) { int n = Count(size); P += n * size; Align(); }
        public UnityRef Ref() { var r = new UnityRef(); r.File = I(); r.Id = L(); return r; }
    }

    struct UnityRef { public int File; public long Id; }   // File: 0 is the same file, others count in its list of files

    class UnityFile
    {
        public string Name;
        public bool Old;   // version 2020.3, not 2021.3
        public UnityStore Store;
        public string[] Others;
        public long[] Ids, Starts; public int[] Sizes; public byte[] Kinds;   // sorted by id; kinds above 254 are 255
        long data;

        static int Big(byte[] b, int p) { return b[p] << 24 | b[p + 1] << 16 | b[p + 2] << 8 | b[p + 3]; }

        public UnityFile(string name, UnityStore store)
        {
            Name = name; Store = store;
            var h = store.Read(0, 48);
            if (Big(h, 8) != 22 || h[16] != 0) throw new InvalidDataException();   // 22: Unity 2020 to 2022
            int size = Big(h, 20); data = (long)Big(h, 32) << 32 | (uint)Big(h, 36);
            if (size < 0 || size > 1 << 29) throw new InvalidDataException();
            var b = store.Read(48, size); int p = 0;
            while (b[p] != 0) p++;
            string made = Encoding.ASCII.GetString(b, 0, p); Old = !made.StartsWith("2021.3");   // where things are differs between versions
            if (Old && !made.StartsWith("2020.3") && made != "0.0.0") throw new InvalidDataException();   // Two Point Campus leaves the version out of its bundles
            var r = new UnityReader(b, 0); r.P = p + 5; bool trees = r.B() != 0;
            var types = new int[r.Count(23)];
            for (int i = 0; i < types.Length; i++)
            {
                types[i] = r.I(); r.P += 3 + 16 + (types[i] == 114 ? 16 : 0);
                if (!trees) continue;
                int nodes = r.I(), texts = r.I(); r.P += checked(nodes * 32 + texts); nodes = r.Count(4); r.P += 4 * nodes;
            }
            int n = r.Count(20);
            Ids = new long[n]; Starts = new long[n]; Sizes = new int[n]; Kinds = new byte[n];
            for (int i = 0; i < n; i++)
            {
                r.P = (r.P + 3) & ~3;   // counted from byte 48, itself a multiple of four
                Ids[i] = r.L(); Starts[i] = data + r.L(); Sizes[i] = r.I(); int t = types[r.I()]; Kinds[i] = (byte)(t > 254 ? 255 : t);
            }
            for (int i = 1; i < n; i++)
                if (Ids[i] <= Ids[i - 1])
                {
                    var o = Enumerable.Range(0, n).OrderBy(x => Ids[x]).ToArray();
                    Ids = o.Select(x => Ids[x]).ToArray(); Starts = o.Select(x => Starts[x]).ToArray(); Sizes = o.Select(x => Sizes[x]).ToArray(); Kinds = o.Select(x => Kinds[x]).ToArray();
                    break;
                }
            int k = r.Count(12);
            for (int i = 0; i < k; i++) { r.P += 4; r.P = (r.P + 3) & ~3; r.P += 8; }
            Others = new string[r.Count(22)];
            for (int i = 0; i < Others.Length; i++) { while (b[r.P] != 0) r.P++; r.P += 1 + 16 + 4; int e = r.P; while (b[e] != 0) e++; Others[i] = Encoding.UTF8.GetString(b, r.P, e - r.P); r.P = e + 1; }
        }

        public int Find(long id) { return Array.BinarySearch(Ids, id); }
        public int Kind(long id) { int i = Find(id); return i < 0 ? 0 : Kinds[i]; }

        public UnityReader Get(long id, int kind, int most = int.MaxValue)
        {
            int i = Find(id);
            if (i < 0 || Kinds[i] != kind) throw new InvalidDataException();
            return new UnityReader(Store.Read(Starts[i], Math.Min(most, Sizes[i])));
        }

        // Goes through everything of some kinds in the order it is in the file, reading large stretches at a time.
        public void Each(Func<int, bool> kinds, CancellationToken cancel, Action<long, int, UnityReader> each)
        {
            const int Window = 1 << 20;
            byte[] b = null; long from = 0;
            var order = Enumerable.Range(0, Ids.Length).Where(i => kinds(Kinds[i])).ToArray();
            Array.Sort(order.Select(i => Starts[i]).ToArray(), order);
            for (int k = 0; k < order.Length; k++)
            {
                int i = order[k]; long s = Starts[i], e = s + Sizes[i];
                if (b == null || s < from || e > from + b.Length)
                {
                    cancel.ThrowIfCancellationRequested();
                    long stop = e;   // as far as the things wanted lie close together
                    for (int m = k + 1; m < order.Length && Starts[order[m]] - stop < 65536 && Starts[order[m]] + Sizes[order[m]] - s <= Window; m++) stop = Math.Max(stop, Starts[order[m]] + Sizes[order[m]]);
                    from = s; b = Store.Read(s, checked((int)(stop - s)));
                }
                each(Ids[i], Kinds[i], new UnityReader(b, (int)(s - from)));
            }
        }
    }
}