using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Windows.Media.Media3D;

namespace ModelConverter
{
    // A file of Unity 4: numbers of things are half as long as in later versions, and pictures and shapes lie in the file itself.
    class Unity4File
    {
        public string Name; public string[] Others;
        public int[] Ids, Kinds, Sizes; public long[] Starts;   // sorted by id
        readonly UnityDisk disk;

        static int Big(byte[] b, int p) { return b[p] << 24 | b[p + 1] << 16 | b[p + 2] << 8 | b[p + 3]; }

        public Unity4File(string name, UnityDisk from)
        {
            Name = name; disk = from;
            var h = disk.Read(0, 20); int size = Big(h, 0); long data = (uint)Big(h, 12);
            if (Big(h, 8) != 9 || h[16] != 0 || size < 20 || size > 1 << 28) throw new InvalidDataException();
            var r = new UnityReader(disk.Read(20, size));
            if (!Text(r).StartsWith("4.")) throw new InvalidDataException();
            r.I(); if (r.I() != 0) throw new InvalidDataException();   // finished games come without descriptions of the kinds
            r.I(); int n = r.Count(20);
            Ids = new int[n]; Kinds = new int[n]; Sizes = new int[n]; Starts = new long[n];
            for (int i = 0; i < n; i++) { Ids[i] = r.I(); Starts[i] = data + (uint)r.I(); Sizes[i] = r.I(); Kinds[i] = r.I(); r.P += 4; }
            for (int i = 1; i < n; i++)
                if (Ids[i] <= Ids[i - 1])
                {
                    var o = Enumerable.Range(0, n).OrderBy(x => Ids[x]).ToArray();
                    Ids = o.Select(x => Ids[x]).ToArray(); Kinds = o.Select(x => Kinds[x]).ToArray(); Sizes = o.Select(x => Sizes[x]).ToArray(); Starts = o.Select(x => Starts[x]).ToArray(); break;
                }
            Others = new string[r.Count(22)];
            for (int i = 0; i < Others.Length; i++) { Text(r); r.P += 20; Others[i] = Text(r); }
        }

        static string Text(UnityReader r) { int e = r.P; while (r.D[e] != 0) e++; string s = Encoding.UTF8.GetString(r.D, r.P, e - r.P); r.P = e + 1; return s; }
        public static UnityRef Ref(UnityReader r) { var x = new UnityRef(); x.File = r.I(); x.Id = r.I(); return x; }
        public int Kind(long id) { int i = Array.BinarySearch(Ids, (int)id); return i < 0 ? 0 : Kinds[i]; }

        public UnityReader Get(long id, int kind, int most = int.MaxValue)
        {
            int i = Array.BinarySearch(Ids, (int)id); if (i < 0 || Kinds[i] != kind) throw new InvalidDataException();
            return new UnityReader(disk.Read(Starts[i], Math.Min(most, Sizes[i])));
        }

        // Goes through everything of some kinds, reading large stretches at a time.
        public void Each(Func<int, bool> kinds, CancellationToken cancel, Action<int, int, UnityReader> each)
        {
            var order = Enumerable.Range(0, Ids.Length).Where(i => kinds(Kinds[i])).OrderBy(i => Starts[i]).ToArray(); byte[] b = null; long from = 0;
            for (int k = 0; k < order.Length; k++)
            {
                int i = order[k]; long s = Starts[i], e = s + Sizes[i];
                if (b == null || s < from || e > from + b.Length)
                {
                    cancel.ThrowIfCancellationRequested(); long stop = e;
                    for (int m = k + 1; m < order.Length && Starts[order[m]] - stop < 65536 && Starts[order[m]] + Sizes[order[m]] - s <= 1 << 20; m++) stop = Math.Max(stop, Starts[order[m]] + Sizes[order[m]]);
                    from = s; b = disk.Read(s, checked((int)(stop - s)));
                }
                each(Ids[i], Kinds[i], new UnityReader(b, (int)(s - from)));
            }
        }
    }

    class Unity4Mesh
    {
        public string Name; public UnityPiece[] Pieces; public Matrix3D[] Binds; public ushort[] Index; public int[] Long;
        public float[] Points, Normals, Uvs, Uvs2, Weights; public int[] Bones; public int Vertices; public byte[] Colours;   // red, green, blue, alpha for each corner

        public static UnityPiece[] Head(UnityReader r, out string name)
        {
            name = r.S(); var pieces = new UnityPiece[r.Count(44)];
            for (int i = 0; i < pieces.Length; i++) { pieces[i] = new UnityPiece { FirstByte = (uint)r.I(), Indices = (uint)r.I(), Shape = r.I(), FirstVertex = (uint)r.I(), Vertices = (uint)r.I(), Box = new double[6] }; for (int k = 0; k < 6; k++) pieces[i].Box[k] = r.F(); }
            return pieces;
        }

        public Unity4Mesh(UnityReader r)
        {
            Pieces = Head(r, out Name);
            r.Skip(40); r.Skip(12); r.Align(); for (int n = r.Count(16); n > 0; n--) { r.S(); r.P += 12; } r.Skip(4);   // shapes to blend towards
            Binds = new Matrix3D[r.Count(64)];
            for (int i = 0; i < Binds.Length; i++) { var e = new double[16]; for (int k = 0; k < 16; k++) e[k] = r.F(); Binds[i] = new Matrix3D(e[0], e[4], e[8], 0, e[1], e[5], e[9], 0, e[2], e[6], e[10], 0, e[3], e[7], e[11], 1); }
            r.Skip(4); r.I(); r.P += 5; r.Align();
            int count = r.Count(1); Index = new ushort[count / 2]; Buffer.BlockCopy(r.D, r.P, Index, 0, count / 2 * 2); r.P += count; r.Align();
            int skin = r.Count(32); if (skin > 0) { Weights = new float[4 * skin]; Bones = new int[4 * skin]; for (int i = 0; i < skin; i++) { for (int k = 0; k < 4; k++) Weights[4 * i + k] = r.F(); for (int k = 0; k < 4; k++) Bones[4 * i + k] = r.I(); } }
            r.I(); Vertices = r.I();
            var channels = new int[r.Count(4), 4]; for (int i = 0; i < channels.GetLength(0); i++) for (int k = 0; k < 4; k++) channels[i, k] = r.B();
            var starts = new int[r.Count(12)]; var strides = new int[starts.Length]; for (int i = 0; i < starts.Length; i++) { r.I(); starts[i] = r.I(); strides[i] = r.B(); r.P += 3; }
            int size = r.Count(1), at = r.P; r.P += size; r.Align(); var d = r.D;
            Func<int, int, float[]> take = (c, want) =>
            {
                if (c >= channels.GetLength(0) || channels[c, 3] == 0 || Vertices == 0) return null;
                int s = channels[c, 0], f = channels[c, 2], have = Math.Min(want, channels[c, 3]), one = f == 0 ? 4 : f == 1 ? 2 : 1; if (s >= starts.Length || f > 1) return null;
                long first = (long)at + starts[s] + channels[c, 1]; if (starts[s] < 0 || Vertices < 0 || Vertices > size || first + (long)strides[s] * (Vertices - 1) + one * have > at + (long)size) throw new InvalidDataException();
                var to = new float[Vertices * want];
                for (int i = 0; i < Vertices; i++) for (int k = 0; k < have; k++) { int p = (int)first + strides[s] * i + one * k; to[i * want + k] = f == 0 ? BitConverter.ToSingle(d, p) : UnityMesh.Half(d, p); }
                return to;
            };
            Points = take(0, 3); Normals = take(1, 3); Uvs = take(3, 2); Uvs2 = take(4, 2);
            if (Points != null && channels.GetLength(0) > 2 && channels[2, 3] > 0 && channels[2, 2] == 2 && channels[2, 0] < starts.Length)
            {
                long first = (long)at + starts[channels[2, 0]] + channels[2, 1]; int step = strides[channels[2, 0]]; if (first < 0 || first + (long)step * (Vertices - 1) + 4 > at + (long)size) throw new InvalidDataException();
                Colours = new byte[4 * Vertices]; for (int i = 0; i < Vertices; i++) Buffer.BlockCopy(d, (int)first + step * i, Colours, 4 * i, 4);
            }
            if (Points != null) return;
            // The other way: numbers with only as many bits as they need.
            var packed = new UnityMesh.Packed[10]; int[] put = { 0, 1, -1, 2, 3, 4, 5, 6, 8, 9 }; bool[] ranged = { true, true, true, true, true, false, false, false, false, false };
            for (int i = 0; i < 10; i++) { var p = new UnityMesh.Packed(r, ranged[i]); if (put[i] >= 0) packed[put[i]] = p; }
            if (packed[0].Number == 0) return;
            var u = new UnityMesh(); u.Unpack(packed, 0); Vertices = u.Vertices; Points = u.Points; Normals = u.Normals; Uvs = u.Uvs; if (u.Weights != null) { Weights = u.Weights; Bones = u.Bones; } Long = u.Index;
        }

        public int[] Triangles(UnityPiece p)
        {
            long first = p.FirstByte / 2, n = p.Indices; int all = Long != null ? Long.Length : Index.Length; if (first + n > all) throw new InvalidDataException();
            Func<long, int> at = i => Long != null ? Long[first + i] : Index[first + i]; var to = new List<int>();
            if (p.Shape == 0) for (long i = 0; i + 2 < n; i += 3) { to.Add(at(i)); to.Add(at(i + 1)); to.Add(at(i + 2)); }
            else if (p.Shape == 1) for (long i = 0; i + 2 < n; i++) { int a = at(i), b = at(i + 1), c = at(i + 2); if (a == b || b == c || a == c) continue; to.Add((i & 1) == 0 ? a : b); to.Add((i & 1) == 0 ? b : a); to.Add(c); }
            else if (p.Shape == 2) for (long i = 0; i + 3 < n; i += 4) foreach (int k in new[] { 0, 1, 2, 0, 2, 3 }) to.Add(at(i + k));
            foreach (int v in to) if (v >= Vertices) throw new InvalidDataException();
            return to.ToArray();
        }
    }
}