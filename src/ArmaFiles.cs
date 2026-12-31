using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace ModelConverter
{
    // The files of Arma 3: .pbo packs, .p3d shapes (ODOL, version 73) and .paa pictures.
    static class ArmaPack
    {
        public class Entry { public string Path; public long Start; public int Length; public int Pack; }

        // What a pack holds. Null when it isn't one, or is damaged.
        public static List<Entry> Read(string file, int number)
        {
            using (var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16))
            {
                var list = new List<Entry>(); var text = new List<byte>(); string prefix = "", name;
                Func<string> word = () =>
                {
                    text.Clear(); int c;
                    while ((c = stream.ReadByte()) > 0) { text.Add((byte)c); if (text.Count > 1024) return null; }
                    return c < 0 ? null : Encoding.UTF8.GetString(text.ToArray());
                };
                var five = new byte[20];
                while (true)
                {
                    if ((name = word()) == null || stream.Read(five, 0, 20) != 20) return null;
                    uint method = BitConverter.ToUInt32(five, 0); int length = BitConverter.ToInt32(five, 16);
                    if (method == 0x56657273)   // what the pack says about itself
                    {
                        while (true)
                        {
                            string key = word(), value; if (key == null) return null; if (key == "") break;
                            if ((value = word()) == null) return null;
                            if (key == "prefix") prefix = value.Trim('\\') + "\\";
                        }
                        continue;
                    }
                    if (name == "") break;
                    if (length < 0) return null;
                    list.Add(new Entry { Path = method == 0 ? (prefix + name).ToLowerInvariant().Replace('/', '\\') : null, Length = length, Pack = number });
                }
                long at = stream.Position, size = stream.Length;
                foreach (var e in list) { e.Start = at; at += e.Length; if (at > size) e.Path = null; }   // cut short, or packed in a way the game doesn't use
                return list.Where(e => e.Path != null).ToList();
            }
        }
    }

    // Reads little numbers one after another.
    class ArmaReader
    {
        public byte[] D; public int P;
        public ArmaReader(byte[] d) { D = d; }
        public static Exception Bad() { return new ModelException("The game stores this one in a way Model Converter can't read."); }
        public void Need(long n) { if (n < 0 || P < 0 || P + n > D.Length) throw Bad(); }
        public int I() { Need(4); P += 4; return BitConverter.ToInt32(D, P - 4); }
        public float F() { Need(4); P += 4; return BitConverter.ToSingle(D, P - 4); }
        public int H() { Need(2); P += 2; return BitConverter.ToInt16(D, P - 2); }
        public byte B() { Need(1); return D[P++]; }
        public void Skip(long n) { Need(n); P += (int)n; }
        public string S() { int e = P; while (true) { if (e >= D.Length) throw Bad(); if (D[e] == 0) break; e++; } string s = Encoding.UTF8.GetString(D, P, e - P); P = e + 1; return s; }
        public int Count(int least) { int n = I(); if (n < 0 || (long)n * least > D.Length - P) throw Bad(); return n; }
        public float[] Floats(int n) { Need(4L * n); var r = new float[n]; Buffer.BlockCopy(D, P, r, 0, 4 * n); P += 4 * n; return r; }

        public byte[] Packed(long size)
        {
            if (size == 0) return new byte[0]; if (size < 0 || size > 1 << 28) throw Bad();
            byte kind = B(); if (kind > 2) throw Bad();
            var to = new byte[size];
            if (kind == 0) { Need(size); Buffer.BlockCopy(D, P, to, 0, (int)size); P += (int)size; }
            else P = Lzo(D, P, to);
            return to;
        }

        // A list whose length comes first.
        public byte[] List(int each, out int count) { count = I(); if (count < 0) throw Bad(); return Packed((long)count * each); }
        public void SkipList(int each) { int n; List(each, out n); }

        // A list that is one value over and over, or packed.
        public byte[] Same(int each, out int count)
        {
            count = I(); if (count < 0 || count > 1 << 24) throw Bad();
            if (B() == 0) return Packed((long)count * each);
            Need(each); var to = new byte[count * each]; for (int i = 0; i < to.Length; i++) to[i] = D[P + i % each]; P += each; return to;
        }

        // LZO1X. Returns where the packed data ends.
        public static int Lzo(byte[] s, int i, byte[] o)
        {
            int q = 0, t, m, n; int state = 0;   // how many loose bytes came just before: 4 means a long run
            try
            {
                if (s[i] > 17) { t = s[i++] - 17; for (n = t; n > 0; n--) o[q++] = s[i++]; state = t < 4 ? t : 4; }
                while (true)
                {
                    t = s[i++];
                    if (t < 16)
                    {
                        if (state == 0)
                        {
                            if (t == 0) { while (s[i] == 0) { t += 255; i++; } t += 15 + s[i++]; }
                            for (n = t + 3; n > 0; n--) o[q++] = s[i++];
                            state = 4; continue;
                        }
                        m = q - 1 - (t >> 2) - (s[i++] << 2); n = 2;
                        if (state == 4) { m -= 0x800; n = 3; }
                    }
                    else if (t >= 64) { m = q - 1 - ((t >> 2) & 7) - (s[i++] << 3); n = (t >> 5) + 1; }
                    else
                    {
                        int mask = t >= 32 ? 31 : 7; n = t & mask; m = t >= 32 ? q - 1 : q - ((t & 8) << 11);
                        if (n == 0) { while (s[i] == 0) { n += 255; i++; } n += mask + s[i++]; }
                        m -= (s[i] >> 2) + (s[i + 1] << 6); i += 2; n += 2;
                        if (t < 32) { if (m == q) { if (q != o.Length) throw Bad(); return i; } m -= 0x4000; }
                    }
                    if (m < 0) throw Bad();
                    state = s[i - 2] & 3;
                    for (; n > 0; n--) o[q++] = o[m++];
                    for (n = state; n > 0; n--) o[q++] = s[i++];
                }
            }
            catch (IndexOutOfRangeException) { throw Bad(); }
        }
    }

    // One .p3d file.
    class ArmaShape
    {
        public class Proxy { public string Model; public float[] Place; public int Section, Selection, Bone; }
        public class Material { public string Name, Surface; public int Pixel, Vertex; public float[] Diffuse, Emissive, Ambient, Forced; public string[] Textures; public int[] Stage; public float[][] Moves; public int[] Uv; }
        public class Section { public int From, To, Texture, Material; public uint Special; public string MaterialName; }
        public class Selection { public string Name; public int[] Faces, Points, Sections; public bool Sectional; public byte[] Weights; }
        public class Level
        {
            public List<Proxy> Proxies = new List<Proxy>(); public string[] Textures; public Material[] Materials; public int[][] Faces; public int[] Offsets;
            public List<Section> Sections = new List<Section>(); public List<Selection> Selections = new List<Selection>(); public Dictionary<string, string> Properties = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            public float[] Points; public int[] Normals; public float[][] Uvs; public int End;
        }

        public float[] Sizes, Centre; public int[] Starts, Ends; public List<string[]> Bones = new List<string[]>(); public string Class = "";
        ArmaReader r; int version;

        // Only the list of levels of detail, from the beginning of a file.
        public static float[] Levels(byte[] d)
        {
            if (d.Length < 16 || d[0] != 'O' || d[1] != 'D' || d[2] != 'O' || d[3] != 'L' || BitConverter.ToInt32(d, 4) != 73) return null;
            var r = new ArmaReader(d) { P = 12 }; try { r.S(); int n = r.Count(4); return n > 200 ? null : r.Floats(n); } catch (ModelException) { return null; }
        }

        public ArmaShape(byte[] d)
        {
            r = new ArmaReader(d); if (d.Length < 16 || d[0] != 'O' || d[1] != 'D' || d[2] != 'O' || d[3] != 'L') throw ArmaReader.Bad();
            r.P = 4; version = r.I(); if (version != 73) throw ArmaReader.Bad();
            r.I(); r.S(); int n = r.Count(4); Sizes = r.Floats(n);
            r.Skip(4 * 6 + 12 + 4 + 4 + 4 + 24 + 4 + 4 + 24); Centre = r.Floats(3); r.Skip(12 + 12 + 36 + 5 + 16 + 8 + 1 + 4 + 1 + 4 + 1);
            string skeleton = r.S(); if (skeleton != "") { r.B(); for (int k = r.Count(2); k > 0; k--) Bones.Add(new[] { r.S(), r.S() }); r.S(); }
            r.B(); r.SkipList(4); r.Skip(20); r.Skip(2 + 12); r.Skip(4 + 1); Class = r.S(); r.S(); r.B(); r.Skip(4); r.Skip(12L * n);
            if (r.B() != 0) Animations();
            Starts = new int[n]; Ends = new int[n]; for (int i = 0; i < n; i++) Starts[i] = r.I(); for (int i = 0; i < n; i++) Ends[i] = r.I();
            for (int i = 0; i < n; i++) if (Starts[i] < 0 || Ends[i] > d.Length || Starts[i] > Ends[i]) throw ArmaReader.Bad();
        }

        void Animations()
        {
            int n = r.Count(20); var kinds = new int[n];
            for (int i = 0; i < n; i++)
            {
                int k = kinds[i] = r.I(); r.S(); r.S(); r.Skip(28);
                if (k < 0 || k > 9) throw ArmaReader.Bad(); r.Skip(k == 8 ? 32 : 8);
            }
            int levels = r.Count(4);
            for (int i = 0; i < levels; i++) for (int b = r.Count(4); b > 0; b--) r.Skip(4L * r.Count(4));
            for (int i = 0; i < levels; i++) for (int a = 0; a < n; a++) if (r.I() != -1 && kinds[a] < 8) r.Skip(24);
        }

        int[] Numbers(byte[] b) { var x = new int[b.Length / 4]; Buffer.BlockCopy(b, 0, x, 0, b.Length); return x; }

        string[] Stage(int kind, out int number) { r.I(); string t = r.S(); number = r.I(); if (kind >= 11) r.B(); return new[] { t }; }

        Material ReadMaterial()
        {
            var m = new Material { Name = r.S() }; int kind = r.I(), dump; if (kind < 8 || kind > 11) throw ArmaReader.Bad();
            m.Emissive = r.Floats(4); m.Ambient = r.Floats(4); m.Diffuse = r.Floats(4); m.Forced = r.Floats(4); r.Skip(36);
            m.Pixel = r.I(); m.Vertex = r.I(); r.Skip(8); m.Surface = r.S(); r.Skip(8);
            int stages = r.Count(9), moves = kind > 8 ? r.Count(52) : stages;
            m.Textures = new string[stages]; m.Stage = new int[stages]; for (int i = 0; i < stages; i++) m.Textures[i] = Stage(kind, out m.Stage[i])[0];
            m.Moves = new float[moves][]; m.Uv = new int[moves]; for (int i = 0; i < moves; i++) { m.Uv[i] = r.I(); m.Moves[i] = r.Floats(12); }
            if (kind >= 10) Stage(kind, out dump);
            return m;
        }

        float[] ReadUv()
        {
            float u0 = r.F(), v0 = r.F(), u1 = r.F(), v1 = r.F(); int n; var b = r.Same(4, out n); var uv = new float[2 * n];
            for (int i = 0; i < 2 * n; i++) { float low = (i & 1) == 0 ? u0 : v0, high = (i & 1) == 0 ? u1 : v1; uv[i] = low + (BitConverter.ToInt16(b, 2 * i) + 32767) / 65534f * (high - low); }
            return uv;
        }

        public Level Read(int which)
        {
            var l = new Level(); r.P = Starts[which]; int n;
            for (int k = r.Count(64); k > 0; k--) l.Proxies.Add(new Proxy { Model = r.S(), Place = r.Floats(12), Selection = Next(r.I(), r.I()), Bone = r.I(), Section = r.I() });
            r.Skip(4L * r.Count(4)); for (int k = r.Count(4); k > 0; k--) r.Skip(4L * r.Count(4));
            r.Skip(4 + 4 + 8 + 36 + 4);
            l.Textures = new string[r.Count(1)]; for (int i = 0; i < l.Textures.Length; i++) l.Textures[i] = r.S();
            l.Materials = new Material[r.Count(100)]; for (int i = 0; i < l.Materials.Length; i++) l.Materials[i] = ReadMaterial();
            r.SkipList(4); r.SkipList(4);
            n = r.Count(13); r.Skip(6); l.Faces = new int[n][]; l.Offsets = new int[n + 1];
            for (int i = 0; i < n; i++) { int c = r.B(); if (c < 3 || c > 4) throw ArmaReader.Bad(); r.Need(4 * c); var f = new int[c]; Buffer.BlockCopy(r.D, r.P, f, 0, 4 * c); r.P += 4 * c; l.Faces[i] = f; l.Offsets[i + 1] = l.Offsets[i] + 4 * (c == 4 ? 5 : 4); }
            for (int k = r.Count(40); k > 0; k--)
            {
                var s = new Section { From = r.I(), To = r.I() }; r.Skip(12); s.Texture = r.H(); s.Special = (uint)r.I(); s.Material = r.I(); if (s.Material == -1) s.MaterialName = r.S();
                r.Skip(4L * r.Count(4)); if (r.I() != 0) r.Skip(44); l.Sections.Add(s);
            }
            for (int k = r.Count(20); k > 0; k--)
            {
                var s = new Selection { Name = r.S() }; s.Faces = Numbers(r.List(4, out n)); r.I(); s.Sectional = r.B() != 0; s.Sections = Numbers(r.List(4, out n)); s.Points = Numbers(r.List(4, out n)); s.Weights = r.List(1, out n); l.Selections.Add(s);
            }
            for (int k = r.Count(2); k > 0; k--) { string key = r.S(); l.Properties[key] = r.S(); }
            for (int k = r.Count(8); k > 0; k--) { r.F(); r.Skip(12L * r.Count(12)); }
            r.Skip(12); r.B(); r.I(); r.Same(4, out n);
            var first = ReadUv(); int sets = r.I(); if (sets < 1 || sets > 8) throw ArmaReader.Bad(); l.Uvs = new float[sets][]; l.Uvs[0] = first; for (int i = 1; i < sets; i++) l.Uvs[i] = ReadUv();
            var b = r.List(12, out n); l.Points = new float[3 * n]; Buffer.BlockCopy(b, 0, l.Points, 0, b.Length);
            l.Normals = Numbers(r.Same(4, out n)); r.SkipList(8); r.SkipList(12); r.SkipList(32); r.I(); r.B(); l.End = r.P;
            foreach (var f in l.Faces) foreach (int i in f) if ((uint)i >= (uint)(l.Points.Length / 3)) throw ArmaReader.Bad();
            return l;
        }
        static int Next(int first, int second) { return second; }
    }
}
