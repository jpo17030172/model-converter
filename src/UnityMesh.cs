using System;
using System.IO;
using System.Windows;
using System.Windows.Media.Media3D;

namespace ModelConverter
{
    class UnityPiece { public uint FirstByte, Indices, BaseVertex, FirstVertex, Vertices; public int Shape; public double[] Box; }   // Box: middle, then half the size

    // A shape, unpacked from either of the two ways Unity stores them.
    class UnityMesh
    {
        public string Name;
        public UnityPiece[] Pieces;
        public Matrix3D[] Binds;
        public int[] Index;
        public float[] Points, Normals, Uvs, Weights; public int[] Bones;   // three, three, two, four and four for each corner
        public int Vertices; bool wide;

        public static UnityPiece[] Head(UnityReader r, out string name)
        {
            name = r.S();
            var pieces = new UnityPiece[r.Count(48)];
            for (int i = 0; i < pieces.Length; i++)
            {
                var p = pieces[i] = new UnityPiece { FirstByte = (uint)r.I(), Indices = (uint)r.I(), Shape = r.I(), BaseVertex = (uint)r.I(), FirstVertex = (uint)r.I(), Vertices = (uint)r.I(), Box = new double[6] };
                for (int k = 0; k < 6; k++) p.Box[k] = r.F();
            }
            return pieces;
        }

        public static float Half(byte[] d, int p)
        {
            int h = d[p] | d[p + 1] << 8, e = (h >> 10) & 31, m = h & 1023;
            double v = e == 0 ? m * Math.Pow(2, -24) : e == 31 ? 0 : (1 + m / 1024.0) * Math.Pow(2, e - 15);
            return (float)((h & 0x8000) != 0 ? -v : v);
        }

        static readonly int[] Sizes = { 4, 2, 1, 1, 2, 2, 1, 1, 2, 2, 4, 4 };

        static double Value(byte[] d, int p, int format)
        {
            switch (format)
            {
                case 0: return BitConverter.ToSingle(d, p);
                case 1: return Half(d, p);
                case 2: return d[p] / 255.0;
                case 3: return Math.Max(-1, (sbyte)d[p] / 127.0);
                case 4: return BitConverter.ToUInt16(d, p) / 65535.0;
                case 5: return Math.Max(-1, BitConverter.ToInt16(d, p) / 32767.0);
                case 6: return d[p];
                case 7: return (sbyte)d[p];
                case 8: return BitConverter.ToUInt16(d, p);
                case 9: return BitConverter.ToInt16(d, p);
                case 10: return BitConverter.ToUInt32(d, p);
                default: return BitConverter.ToInt32(d, p);
            }
        }

        public static UnityMesh Read(UnityReader r, Func<string, long, int, byte[]> stream)
        {
            var m = new UnityMesh();
            m.Pieces = Head(r, out m.Name);
            r.Skip(40); r.Skip(12); r.Align();   // shapes to blend towards
            for (int n = r.Count(16); n > 0; n--) { r.S(); r.P += 12; }
            r.Skip(4);
            m.Binds = new Matrix3D[r.Count(64)];
            for (int i = 0; i < m.Binds.Length; i++)
            {
                var e = new double[16]; for (int k = 0; k < 16; k++) e[k] = r.F();
                m.Binds[i] = new Matrix3D(e[0], e[4], e[8], 0, e[1], e[5], e[9], 0, e[2], e[6], e[10], 0, e[3], e[7], e[11], 1);
            }
            r.Skip(4); r.I(); r.Skip(24); r.Skip(4);
            r.P += 4;
            bool wide = m.wide = r.I() == 1;
            int count = r.Count(1), at = r.P; r.P += count; r.Align();
            m.Index = new int[count / (wide ? 4 : 2)];
            for (int i = 0; i < m.Index.Length; i++) m.Index[i] = wide ? BitConverter.ToInt32(r.D, at + 4 * i) : BitConverter.ToUInt16(r.D, at + 2 * i);
            m.Vertices = r.I();
            var channels = new int[r.Count(4), 4];
            for (int i = 0; i < channels.GetLength(0); i++) for (int k = 0; k < 4; k++) channels[i, k] = k == 3 ? r.B() & 15 : r.B();
            int size = r.Count(1); at = r.P; r.P += size; r.Align();
            byte[] data = r.D;
            var packed = new Packed[10];   // points, uvs, normals, tangents, weights, signs of normals and tangents, colours, bones, triangles
            bool[] ranged = { true, true, true, true, false, false, false, true, false, false };
            for (int i = 0; i < 10; i++) packed[i] = new Packed(r, ranged[i]);
            uint uvs = (uint)r.I();
            r.P += 24 + 4; r.Skip(1); r.Skip(1); r.P += 8;
            long offset = r.L(); int length = r.I(); string path = r.S();
            if (length > 0 && path != "") { data = stream(path, offset, length); at = 0; size = length; }
            if (packed[0].Number > 0) { m.Unpack(packed, uvs); return m; }
            if (m.Vertices < 0 || m.Vertices > size) throw new InvalidDataException();
            var strides = new int[4]; var starts = new int[4];
            for (int i = 0; i < channels.GetLength(0); i++)
                if (channels[i, 3] > 0)
                {
                    if (channels[i, 0] > 3 || channels[i, 2] > 11) throw new InvalidDataException();
                    strides[channels[i, 0]] = Math.Max(strides[channels[i, 0]], (channels[i, 1] + Sizes[channels[i, 2]] * channels[i, 3] + 3) & ~3);
                }
            for (int s = 1, end = 0; s < 4; s++) { end += strides[s - 1] * m.Vertices; end = (end + 15) & ~15; starts[s] = end; }
            Func<int, int, float[]> take = (channel, want) =>
            {
                if (channel >= channels.GetLength(0) || channels[channel, 3] == 0) return null;
                int s = channels[channel, 0], f = channels[channel, 2], have = Math.Min(want, channels[channel, 3]), one = Sizes[f];
                long first = (long)at + starts[s] + channels[channel, 1];
                if (m.Vertices > 0 && first + (long)strides[s] * (m.Vertices - 1) + one * have > at + (long)size) throw new InvalidDataException();
                var to = new float[m.Vertices * want];
                for (int i = 0; i < m.Vertices; i++) for (int k = 0; k < have; k++) to[i * want + k] = (float)Value(data, (int)first + strides[s] * i + one * k, f);
                return to;
            };
            m.Points = take(0, 3); m.Normals = take(1, 3); m.Uvs = take(4, 2); m.Weights = take(12, 4);
            var bones = take(13, 4);
            if (bones != null)
            {
                m.Bones = Array.ConvertAll(bones, x => (int)x);
                if (m.Weights == null) { m.Weights = new float[bones.Length]; for (int i = 0; i < bones.Length; i += 4) m.Weights[i] = 1; }
            }
            return m;
        }

        public class Packed
        {
            public readonly int Number; readonly float range, start; readonly byte[] d; readonly int at, size, bits;
            public Packed(UnityReader r, bool ranged)
            {
                Number = r.I(); if (ranged) { range = r.F(); start = r.F(); }
                size = r.Count(1); d = r.D; at = r.P; r.P += size; r.Align(); bits = r.B(); r.Align();
                if (Number < 0 || bits > 32 || (bits > 0 && (long)Number * bits > size * 8L)) throw new InvalidDataException();
            }
            public uint Whole(int i)
            {
                if (i < 0 || i >= Number) throw new InvalidDataException();
                uint v = 0; long p = (long)i * bits;
                for (int got = 0; got < bits;)
                {
                    int bit = (int)(p & 7), n = Math.Min(8 - bit, bits - got);
                    v |= (uint)((d[at + (int)(p >> 3)] >> bit) & ((1 << n) - 1)) << got;
                    got += n; p += n;
                }
                return v;
            }
            public float Real(int i) { return bits == 0 ? start : (float)(start + (double)Whole(i) * range / (Math.Pow(2, bits) - 1)); }
        }

        public void Unpack(Packed[] p, uint uvs)
        {
            Vertices = p[0].Number / 3;
            Points = new float[Vertices * 3]; for (int i = 0; i < Points.Length; i++) Points[i] = p[0].Real(i);
            if (p[1].Number > 0)
            {
                int at = 0, wide = 2; bool first = uvs == 0 || (uvs & 4) != 0;
                if (uvs != 0) wide = 1 + (int)(uvs & 3);
                if (first)
                {
                    Uvs = new float[Vertices * 2];
                    for (int i = 0; i < Vertices; i++) for (int k = 0; k < Math.Min(2, wide); k++) Uvs[2 * i + k] = p[1].Real(at + i * wide + k);
                }
            }
            if (p[2].Number >= 2 * Vertices)
            {
                Normals = new float[Vertices * 3];
                for (int i = 0; i < Vertices; i++)
                {
                    double x = p[2].Real(2 * i), y = p[2].Real(2 * i + 1), z = Math.Sqrt(Math.Max(0, 1 - x * x - y * y));
                    if (p[5].Number > i && p[5].Whole(i) == 0) z = -z;
                    Normals[3 * i] = (float)x; Normals[3 * i + 1] = (float)y; Normals[3 * i + 2] = (float)z;
                }
            }
            if (p[4].Number > 0)
            {
                Weights = new float[Vertices * 4]; Bones = new int[Vertices * 4];
                for (int v = 0, w = 0, b = 0; v < Vertices; v++)   // the weights of a corner add up to 31; the last one isn't written when there are four
                {
                    int sum = 0, n = 0;
                    while (sum < 31)
                    {
                        int one = n < 3 ? (int)p[4].Whole(w++) : 31 - sum;
                        Weights[4 * v + n] = one / 31f; Bones[4 * v + n] = (int)p[8].Whole(b++); sum += one; n++;
                    }
                }
            }
            if (p[9].Number > 0) { Index = new int[p[9].Number]; for (int i = 0; i < Index.Length; i++) Index[i] = (int)p[9].Whole(i); wide = false; }
        }

        // The corners of a piece's triangles.
        public int[] Triangles(int piece)
        {
            var p = Pieces[piece];
            long first = p.FirstByte / (wide ? 4 : 2), n = p.Indices;
            if (first + n > Index.Length) throw new InvalidDataException();
            int[] to;
            if (p.Shape == 0) { to = new int[n / 3 * 3]; for (int i = 0; i < to.Length; i++) to[i] = Index[first + i]; }
            else if (p.Shape == 2) { to = new int[n / 4 * 6]; for (int q = 0; q < n / 4; q++) for (int k = 0; k < 6; k++) to[6 * q + k] = Index[first + 4 * q + (k < 3 ? k : k == 3 ? 0 : k - 2)]; }
            else return new int[0];   // lines and dots
            for (int i = 0; i < to.Length; i++) { to[i] = checked(to[i] + (int)p.BaseVertex); if (to[i] < 0 || to[i] >= Vertices) throw new InvalidDataException(); }
            return to;
        }
    }
}