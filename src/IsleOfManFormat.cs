using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Media.Media3D;

namespace ModelConverter
{
    // TT Isle of Man: Ride on the Edge 2. Everything is in .PKG packages: shapes (.P3D), a list for each model that gives its shapes their materials (.PSI),
    // materials (.PMA), pictures (.PTX), trees (.PST), roads (.PRO, .PRM), and settings that say which parts make up a rider's bike (.PPF).
    class IsleOfMan
    {
        class Place { public string Package; public long At, Packed, Size; public int Kind; }

        readonly Dictionary<string, Place> files = new Dictionary<string, Place>(StringComparer.OrdinalIgnoreCase);
        readonly Dictionary<string, List<string>> roads = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        Source home;

        const string Bikes = @"COMMON\ARCHETYPES\GAMEPLAY\VEHICLES\", Garage = @"WIN32\GRAPH\TT_VEHICLES\BIKES\";
        // What the makers tried things out with, effects, and stand-ins.
        static readonly Regex Skip = new Regex(@"^WIN32\\(ENGINE|FX|GUI)\\|\\LD_PLACEHOLDERS\\|_VIEW_TEST\.|\\[^\\]*TEST[^\\]*\\", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        static readonly Regex Coarse = new Regex(@"^(.*)_LOD(\d+)$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        static ModelException Bad() { return new ModelException("This model's file is damaged, or is a kind that Model Converter doesn't know."); }

        static bool Damaged(Exception e)
        {
            return e is ModelException || e is IOException || e is InvalidDataException || e is ArgumentException || e is IndexOutOfRangeException || e is OverflowException
                || e is FormatException || e is NullReferenceException || e is InvalidOperationException || e is KeyNotFoundException || e is NotSupportedException;
        }

        // ---- Packages ----

        static string Packages(string root)
        {
            var look = new List<string> { root.TrimEnd('\\') };
            for (int depth = 0; depth < 2; depth++)
            {
                foreach (var f in look) if (Directory.Exists(f + @"\WIN32\PKG")) return f + @"\WIN32\PKG";
                var next = new List<string>();
                foreach (var f in look) try { next.AddRange(Directory.GetDirectories(f)); } catch (UnauthorizedAccessException) { } catch (IOException) { }
                look = next;
            }
            return null;
        }

        public static bool Is(string root) { return Packages(root) != null; }

        static FileStream Share(string file) { return new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16); }

        static byte[] Take(Stream s, long at, long size)
        {
            if (at < 0 || size < 0 || size > 1 << 30 || at + size > s.Length) throw new InvalidDataException();
            s.Position = at; var d = new byte[size]; int n = 0;
            while (n < size) { int k = s.Read(d, n, (int)size - n); if (k <= 0) throw new InvalidDataException(); n += k; }
            return d;
        }

        void List(string package)
        {
            using (var s = Share(package))
            {
                var h = Take(s, 0, 48); if (BitConverter.ToUInt32(h, 0) != 0x474B5050) return;
                int count = BitConverter.ToInt32(h, 8), p = 0; var d = Take(s, 48, BitConverter.ToUInt32(h, 12));
                for (int i = 0; i < count && p + 4 <= d.Length; i++)
                {
                    int n = BitConverter.ToInt32(d, p); if (n < 1 || n > 1000 || p + 4 + n + 80 > d.Length) return;
                    string name = Encoding.GetEncoding(1252).GetString(d, p + 4, n); p += 4 + n;
                    var x = new Place { Package = package, At = BitConverter.ToInt64(d, p + 4), Packed = BitConverter.ToInt64(d, p + 20), Size = BitConverter.ToInt64(d, p + 28), Kind = BitConverter.ToInt32(d, p + 36) };
                    p += 80; if (x.At >= 0 && x.Packed > 0 && x.Size > 0 && x.Size < 1 << 30) files[name] = x;
                }
            }
        }

        byte[] Read(string path)
        {
            Place x; if (!files.TryGetValue(path, out x)) return null;
            byte[] d; using (var s = Share(x.Package)) d = Take(s, x.At, x.Packed);
            if (d.Length < 4 || BitConverter.ToUInt32(d, 0) != 0x42474B50) return d;   // "PKGB"
            return x.Kind == 2 ? Unpack(d, 4, x.Size) : d.Skip(4).ToArray();
        }

        // An LZ4 frame, without the mark for its end. Each block can repeat what came in the ones before.
        static byte[] Unpack(byte[] d, int p, long size)
        {
            if (BitConverter.ToUInt32(d, p) != 0x184D2204) throw new InvalidDataException();
            int flags = d[p + 4], o = 0; p += 7 + ((flags & 8) != 0 ? 8 : 0) + ((flags & 1) != 0 ? 4 : 0); var to = new byte[size];
            while (p + 4 <= d.Length)
            {
                uint n = BitConverter.ToUInt32(d, p); p += 4; if (n == 0) break;
                int take = (int)(n & 0x7FFFFFFF), end = checked(p + take); if (end > d.Length) throw new InvalidDataException();
                if (n >> 31 != 0) { if (take > to.Length - o) throw new InvalidDataException(); Buffer.BlockCopy(d, p, to, o, take); o += take; }
                else
                    while (p < end)
                    {
                        int token = d[p++], c = token >> 4, more; if (c == 15) do { more = d[p++]; c = checked(c + more); } while (more == 255);
                        if (c > end - p || c > to.Length - o) throw new InvalidDataException();
                        Buffer.BlockCopy(d, p, to, o, c); p += c; o += c; if (p >= end) break;
                        int back = d[p] | d[p + 1] << 8; p += 2; c = token & 15; if (c == 15) do { more = d[p++]; c = checked(c + more); } while (more == 255); c += 4;
                        if (back == 0 || back > o || c > to.Length - o) throw new InvalidDataException();
                        if (back >= c) { Buffer.BlockCopy(to, o - back, to, o, c); o += c; } else for (; c > 0; c--, o++) to[o] = to[o - back];
                    }
                p = end + ((flags & 16) != 0 ? 4 : 0);
            }
            if (o != to.Length) throw new InvalidDataException();
            return to;
        }

        // ---- The list ----

        // File names are all capitals: "HONDA_CBR600RR" becomes "Honda CBR600RR".
        static string Words(string s)
        {
            return string.Join(" ", s.Split(new[] { '_', ' ' }, StringSplitOptions.RemoveEmptyEntries).Select(w =>
                w.Any(char.IsDigit) || w.Length < 3 || Regex.IsMatch(w, "^(BMW|EBR|IOM|NRM|LOD|FX)$") ? w : w[0] + w.Substring(1).ToLowerInvariant()));
        }

        // "DATA:/GRAPH/..." and "COMMON:/..." to a name in the packages.
        static string Local(string s)
        {
            s = s.Replace('/', '\\'); int c = s.IndexOf(":\\", StringComparison.Ordinal);
            return c < 0 ? s : (s.StartsWith("COMMON", StringComparison.OrdinalIgnoreCase) ? "COMMON\\" : "WIN32\\") + s.Substring(c + 2);
        }

        static string Up(string path) { int c = path.LastIndexOf('\\'); return c < 0 ? "" : path.Substring(0, c); }
        static string Last(string path) { path = path.Substring(path.LastIndexOf('\\') + 1); int dot = path.LastIndexOf('.'); return dot < 0 ? path : path.Substring(0, dot); }

        static string Shelf(string path)
        {
            var bits = Up(path).Split('\\').Skip(1).Where(b => !b.Equals("GRAPH", StringComparison.OrdinalIgnoreCase) && !b.Equals("MESH", StringComparison.OrdinalIgnoreCase)).ToList();
            if (bits.Count > 1 && bits[0] == "TT_VEHICLES") { bits.RemoveAt(0); bits[0] = "Bike parts"; }
            else if (bits.Count > 1 && bits[0] == "PROPS") bits.RemoveAt(0);
            else if (bits.Count > 0 && bits[0] == "IMPOSTERS") bits = new List<string> { "Far scenery" };
            return bits.Count == 0 ? "Other" : string.Join("/", bits.Select((b, i) => b == "RAILCLONES" ? "Walls and fences" : b == "VEGETATIONS" ? "Trees and plants" : b == "PILOTS" ? "Riders" : b == "PUBLIC" ? "Spectators" : b == "STAFFS" ? "Staff" : b == "Bike parts" || b == "Far scenery" ? b : Words(b)));
        }

        public List<ModelEntry> Scan(string root, List<Source> sources, CancellationToken cancel)
        {
            var entries = new List<ModelEntry>(); string at = Packages(root); if (at == null) return entries;
            home = Source.Folder(root); sources.Add(home);
            foreach (var package in Directory.GetFiles(at, "*.pkg", SearchOption.AllDirectories).OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
            {
                cancel.ThrowIfCancellationRequested();
                try { List(package); } catch (Exception e) { if (!Damaged(e) && !(e is UnauthorizedAccessException)) throw; }
            }
            var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            Action<string, string, string, string> add = (folder, name, kind, path) =>
            {
                string final = name; for (int i = 2; !used.Add(folder + "/" + final); i++) final = name + " (" + i + ")";
                entries.Add(new ModelEntry { File = new VFile { Source = home, Path = path }, Item = kind + "|" + path, Name = final, Folder = folder });
            };
            var paths = files.Keys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase).ToList(); var shown = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var path in paths.Where(p => p.StartsWith(Bikes, StringComparison.OrdinalIgnoreCase) && p.EndsWith(".PPF", StringComparison.OrdinalIgnoreCase)))
            {
                var bits = path.Substring(Bikes.Length).Split('\\'); if (bits.Length != 3 || bits[0] == "TEMPLATE" || path.EndsWith("_MENU.PPF", StringComparison.OrdinalIgnoreCase)) continue;
                add("Whole bikes", Words(bits[0]) + " - " + Words(bits[1]), "B", path);
            }
            foreach (var path in paths.Where(p => p.EndsWith(".PSI", StringComparison.OrdinalIgnoreCase)))
            {
                cancel.ThrowIfCancellationRequested();
                try { shown.Add(Sheet(path).Shape); } catch (Exception e) { if (!Damaged(e)) throw; continue; }
                if (!Skip.IsMatch(path)) add(Shelf(path), Words(Last(path)), "M", path);
            }
            foreach (var path in paths.Where(p => p.EndsWith(".P3D", StringComparison.OrdinalIgnoreCase) && !shown.Contains(p) && !Skip.IsMatch(p))) add(Shelf(path), Words(Last(path)), "P", path);
            foreach (var path in paths.Where(p => p.EndsWith(".PST", StringComparison.OrdinalIgnoreCase) && !Skip.IsMatch(p))) add(Shelf(path), Words(Last(path)), "T", path);
            foreach (var group in paths.Where(p => p.EndsWith(".PRO", StringComparison.OrdinalIgnoreCase) || p.EndsWith(".PRM", StringComparison.OrdinalIgnoreCase)).GroupBy(Up))
            {
                var bits = group.Key.Split('\\'); int level = Array.IndexOf(bits, "LEVELS"); if (level < 0 || level + 1 >= bits.Length || bits[level + 1].StartsWith("TEST", StringComparison.OrdinalIgnoreCase)) continue;
                var plan = Plan(group.Key); var placed = group.Where(k => Where(plan, k) != null).ToList(); if (placed.Count == 0) continue; roads[group.Key] = placed;
                string tile = bits.LastOrDefault(b => Regex.IsMatch(b, "^TILE_.+_")), what = bits[bits.Length - 1] == "SPLINEMESHSKINNERS" ? "lines and edges" : Words(bits[bits.Length - 1]).ToLowerInvariant();
                add("Roads/" + (bits[level + 1] == "IOM_SNAEFELL" ? "Snaefell Mountain Course" : Words(bits[level + 1])), (tile == null ? Words(bits[level + 1]) : Words(tile)) + " " + what, "R", group.Key);
            }
            return entries;
        }

        // ---- Lists of shapes with their materials ----

        class Setup { public string Shape; public readonly Dictionary<string, string> Materials = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase); }

        static string Text(byte[] d, ref int p)
        {
            int n = BitConverter.ToInt32(d, p); if (n < 0 || n > 1000 || p + 4 + n > d.Length) throw new InvalidDataException();
            p += 4 + n; return Encoding.GetEncoding(1252).GetString(d, p - n, n);
        }

        static int Find(byte[] d, string mark, int from = 0)
        {
            for (int p = from; p + 8 <= d.Length; p++) if (d[p] == mark[0] && d[p + 1] == mark[1] && d[p + 2] == mark[2] && d[p + 3] == mark[3]) return p;
            throw new InvalidDataException();
        }

        Setup Sheet(string path)
        {
            var d = Read(path); if (d == null) throw Bad();
            int p = Find(d, "SIHe") + 10; var setup = new Setup { Shape = Local(Text(d, ref p)) };
            int count = BitConverter.ToInt32(d, p); p += 4;
            for (int i = 0; i < count; i++)
            {
                p += 2; string node = Text(d, ref p), material = Text(d, ref p);
                setup.Materials[node + "|" + BitConverter.ToInt32(d, p)] = Local(material); p += 7;
            }
            return setup;
        }

        // ---- Materials ----

        class Material
        {
            public string Name, Effect; public bool Blend, Solid = true;
            public readonly Dictionary<string, bool> Uses = new Dictionary<string, bool>(); public readonly Dictionary<string, string> Maps = new Dictionary<string, string>(); public readonly Dictionary<string, float[]> Numbers = new Dictionary<string, float[]>();
            public bool On(string name) { bool v; return Uses.TryGetValue(name, out v) && v; }
            public bool Off(string name) { bool v; return Uses.TryGetValue(name, out v) && !v; }
            public string Map(params string[] names) { string v; foreach (var n in names) if (Maps.TryGetValue(n, out v) && v.Length > 0) return v; return null; }
            public float[] Row(string name) { float[] v; return Numbers.TryGetValue(name, out v) ? v : null; }
        }

        Material Settings(string path)
        {
            var d = Read(path); var m = new Material { Name = Last(path), Effect = "" }; if (d == null) return m;
            int p = 0x20; Text(d, ref p); m.Blend = d[p] != 0; p += d[p] != 0 ? 10 : 5; m.Effect = Last(Local(Text(d, ref p))).ToUpperInvariant();
            for (int part = 0; part < 2; part++)
            {
                int count = BitConverter.ToInt32(d, p); p += 4;
                for (int i = 0; i < count; i++)
                {
                    string name = Text(d, ref p); int kind = BitConverter.ToInt32(d, p); p += 4;
                    switch (kind)
                    {
                        case 0: m.Uses[name] = d[p] != 0; p += 8; break;
                        case 2: m.Maps[name] = Local(Text(d, ref p)); break;
                        case 8: m.Numbers[name] = new[] { BitConverter.ToSingle(d, p), BitConverter.ToSingle(d, p + 4), BitConverter.ToSingle(d, p + 8), BitConverter.ToSingle(d, p + 12) }; p += 16; break;
                        case 1: case 3: case 5: m.Numbers[name] = new[] { BitConverter.ToSingle(d, p) }; p += 4; break;
                        default: return m;
                    }
                }
            }
            return m;
        }

        // The largest version no bigger than "limit" on either side.
        Picture Picture(string path, int limit)
        {
            var d = path == null ? null : Read(path); if (d == null || d.Length < 0x60) return null;
            string kind = Encoding.ASCII.GetString(d, 0x3C, 4); int w = BitConverter.ToInt32(d, 0x40), h = BitConverter.ToInt32(d, 0x44), sides = BitConverter.ToInt32(d, 0x48);
            if (w < 1 || h < 1 || w > 16384 || h > 16384 || sides != 1) return null;
            int p = Find(d, "Levl", 0x50) - 8;
            for (; ; )
            {
                // A large one is in several slices.
                int size = BitConverter.ToInt32(d, p + 4), next = checked(p + 8 + size); if (size < 4 || next > d.Length) throw new InvalidDataException();
                if (Math.Max(w, h) <= limit || next + 12 > d.Length || BitConverter.ToUInt32(d, next + 8) != 0x6C76654C)
                {
                    int blocks = ((w + 3) / 4) * ((h + 3) / 4), at = 0; bool small = kind == "DXT1" || kind == "BC4 "; var all = new byte[size];
                    for (int q = p + 12; q + 8 <= next; ) { int n = BitConverter.ToInt32(d, q + 4); if (n < 0 || n > next - q - 8) throw new InvalidDataException(); Buffer.BlockCopy(d, q + 8, all, at, n); at += n; q += 8 + n; }
                    if (at < (kind == "RGBA" ? (long)w * h * 4 : blocks * (small ? 8L : 16))) throw new InvalidDataException();
                    var to = new Picture { Width = w, Height = h, Pixels = new byte[w * h * 4] };
                    if (kind == "DXT1" || kind == "DXT3" || kind == "DXT5") Dds.Blocks(all, 0, w, h, kind, to.Pixels);
                    else if (kind == "BC7 ") Bc7.Decode(all, 0, w, h, to.Pixels);
                    else if (kind == "BC4 ") Bc7.Grey(all, 0, w, h, 8, false, to.Pixels);
                    else if (kind == "RGBA") for (int i = 0; i < to.Pixels.Length; i += 4) { to.Pixels[i] = all[i + 2]; to.Pixels[i + 1] = all[i + 1]; to.Pixels[i + 2] = all[i]; to.Pixels[i + 3] = all[i + 3]; }
                    else return null;
                    while (Math.Max(to.Width, to.Height) > limit) to = to.Halve();
                    return to;
                }
                p = next; w = Math.Max(1, w / 2); h = Math.Max(1, h / 2);
            }
        }
        static byte Shade(float v) { return (byte)Math.Round(255 * Math.Pow(Math.Max(0, Math.Min(1, float.IsNaN(v) ? 0 : v)), 1 / 2.2)); }

        class Work { public readonly ModelData Model = new ModelData(); public readonly Dictionary<string, Part> Parts = new Dictionary<string, Part>(StringComparer.OrdinalIgnoreCase); public readonly Dictionary<string, float[]> Tiles = new Dictionary<string, float[]>(StringComparer.OrdinalIgnoreCase); public readonly HashSet<Part> Unseen = new HashSet<Part>(); public string Livery; public int Broken; }

        // A bike's own materials have black stand-ins for the pictures that the rider's folder has.
        string Painted(Work work, Material m, string map)
        {
            if (work.Livery == null || map == null) return map;
            string own = work.Livery + "\\" + m.Name + "_DIFF.PTX", same = work.Livery + "\\" + Last(map) + ".PTX";
            if (Last(map).Equals("BLACK_ALPHA", StringComparison.OrdinalIgnoreCase)) return files.ContainsKey(own) ? own : map;
            return files.ContainsKey(same) ? same : map;
        }

        Part Start(Work work, string path)
        {
            Part part; if (work.Parts.TryGetValue(path, out part)) return part;
            part = new Part { Material = path == "" ? "material" : Last(path).ToLowerInvariant(), Color = Color.FromRgb(0xB4, 0xB8, 0xB6) }; work.Parts[path] = part;
            for (int i = 2; work.Model.Parts.Any(p => p.Material == part.Material); i++) part.Material = Last(path).ToLowerInvariant() + "_" + i;
            work.Model.Parts.Add(part); if (path == "") return part;
            try
            {
                var m = Settings(path); if (m.Effect == "INVISIBLE" || m.Name.StartsWith("INVISIBLE", StringComparison.OrdinalIgnoreCase)) { work.Unseen.Add(part); return part; }
                float[] tile = m.Row("TileUV"), tint = m.Row("DiffuseColor") ?? m.Row("GlassColor") ?? m.Row("WaterColor");
                if (tile != null && tile[0] != 0 && tile[1] != 0) work.Tiles[path] = tile;
                bool glass = m.Effect.Contains("GLASS") || m.Effect == "WINDSCREEN", cut = m.On("Use AlphaTest") || m.Maps.ContainsKey("AlphaMap");
                string own = m.Map("DiffuseMap", "MaterialMap1", "DiffuseMap1", "ColorMap"), map = Painted(work, m, own); if (map == own && m.Off("Use DiffuseMap") && !glass) map = null;
                if (map != null && map.EndsWith("\\BLACK_ALPHA.PTX", StringComparison.OrdinalIgnoreCase)) map = null;
                var picture = Picture(map, 2048);
                if (picture != null)
                {
                    var alpha = Picture(m.Map("AlphaMap"), 2048);
                    for (int i = 0; i < picture.Pixels.Length; i += 4)
                    {
                        if (alpha != null) { int x = i / 4 % picture.Width * alpha.Width / picture.Width, y = i / 4 / picture.Width * alpha.Height / picture.Height; picture.Pixels[i + 3] = alpha.Pixels[(y * alpha.Width + x) * 4]; }
                        else if (!cut && !m.Blend) picture.Pixels[i + 3] = 255;
                    }
                    part.Image = Images.Make(picture.Width, picture.Height, picture.Pixels); part.ImageName = Last(map).ToLowerInvariant(); part.Transparent = Images.HasTransparency(part.Image);
                }
                else if (tint != null) part.Color = Color.FromRgb(Shade(tint[0]), Shade(tint[1]), Shade(tint[2]));
                else if (m.Effect.StartsWith("WATER")) { part.Transparent = true; part.Color = Color.FromArgb(0xA0, 0x4A, 0x62, 0x66); }
                else if (m.Effect.StartsWith("PROCEDURALROAD")) part.Color = Color.FromRgb(0x50, 0x50, 0x52);
                if (glass && part.Image == null) { part.Transparent = true; part.Color = Color.FromArgb(0x60, part.Color.R, part.Color.G, part.Color.B); }
            }
            catch (Exception e) { if (!Damaged(e)) throw; }
            return part;
        }

        // ---- Shapes ----

        class Shape { public bool Loose, Inside; public Matrix3D[] Bones; public string Node; public int Which; public Matrix3D Place; public Dictionary<string, int[]> Rows; public int Points, Corners; }

        // The file is a tree of named pieces. A node has its name and its place in the node above, then its shapes, then the nodes below it.
        static void Nodes(byte[] d, int p, int end, Matrix3D above, List<Shape> shapes, Dictionary<string, Matrix3D> places, int depth)
        {
            if (depth > 100) throw new InvalidDataException();
            string name = ""; var here = above; int which = 0;
            while (p + 8 <= end)
            {
                uint mark = BitConverter.ToUInt32(d, p); int size = BitConverter.ToInt32(d, p + 4), next = checked(p + 8 + size); if (size < 0 || next > end) throw new InvalidDataException();
                if (mark == 0x65486F4E)   // NoHe
                {
                    int q = p + 10; name = Text(d, ref q); q += 2; var v = new double[16]; for (int i = 0; i < 16; i++) v[i] = Sane(BitConverter.ToSingle(d, q + 4 * i));
                    here = new Matrix3D(v[0], v[1], v[2], 0, v[4], v[5], v[6], 0, v[8], v[9], v[10], 0, v[12], v[13], v[14], 1) * above; places[name] = here;
                }
                else if (mark == 0x5453494C)   // LIST
                {
                    uint kind = BitConverter.ToUInt32(d, p + 8);
                    if (kind == 0x73646F4E) Nodes(d, p + 12, next, here, shapes, places, depth + 1);   // Nods
                    else if (kind == 0x694C654D || kind == 0x694C6547) Shapes(d, p + 12, next, name, here, ref which, shapes, 0);   // MeLi, GeLi
                }
                p = next;
            }
        }

        static double Sane(float v) { return float.IsNaN(v) || Math.Abs(v) > 1e6 ? 0 : v; }

        static void Shapes(byte[] d, int p, int end, string node, Matrix3D place, ref int which, List<Shape> shapes, int depth)
        {
            if (depth > 100) throw new InvalidDataException(); int number = -1;
            while (p + 8 <= end)
            {
                uint mark = BitConverter.ToUInt32(d, p); int size = BitConverter.ToInt32(d, p + 4), next = checked(p + 8 + size); if (size < 0 || next > end) throw new InvalidDataException();
                if (mark == 0x6D6F6547 && size == 16) number = BitConverter.ToInt32(d, p + 8);   // Geom, in roads: with the number of its material
                else if (mark == 0x5453494C)
                {
                    if (BitConverter.ToUInt32(d, p + 8) == 0x694C4753) { Rows(d, p + 12, next, node, place, number >= 0 ? number : which, shapes); which++; }   // SGLi
                    else Shapes(d, p + 12, next, node, place, ref which, shapes, depth + 1);
                    if (BitConverter.ToUInt32(d, p + 8) == 0x5F444F4C) return;   // LOD_: the ones after it are coarser
                }
                p = next;
            }
        }

        static void Rows(byte[] d, int p, int end, string node, Matrix3D place, int which, List<Shape> shapes)
        {
            Shape shape = null; int more = 0;
            while (p + 8 <= end)
            {
                string mark = Encoding.ASCII.GetString(d, p, 4); int size = BitConverter.ToInt32(d, p + 4), next = checked(p + 8 + size); if (size < 0 || next > end) throw new InvalidDataException();
                if (mark == "SuGe")
                {
                    int q = p + (size == 12 ? 10 : 8); shape = new Shape { Node = node, Which = which, Place = place, Points = BitConverter.ToInt32(d, q), Corners = checked(BitConverter.ToInt32(d, q + 4) * (size == 12 ? 3 : 1)), Rows = new Dictionary<string, int[]>() };
                    shapes.Add(shape);
                }
                else if (shape != null) { mark = mark.ToLowerInvariant(); shape.Rows[mark == "indx" && shape.Rows.ContainsKey("indx") ? "indx" + ++more : mark] = new[] { p + 8, size }; }   // long lists of corners are in several pieces
                p = next;
            }
        }

        static float Half(ushort h)
        {
            int e = h >> 10 & 31, m = h & 1023; double v = e == 0 ? m * Math.Pow(2, -24) : e == 31 ? 0 : (1 + m / 1024.0) * Math.Pow(2, e - 15); return (float)((h & 0x8000) != 0 ? -v : v);
        }

        void Put(Work work, byte[] d, Shape shape, string material)
        {
            int[] at, normal, uv, first; int n = shape.Points; if (n < 3 || shape.Corners < 3 || !shape.Rows.TryGetValue("vpos", out at) || !shape.Rows.TryGetValue("indx", out first)) return;
            if (n > at[1] / 12 || shape.Corners > d.Length) throw new InvalidDataException();
            if (shape.Loose)
            {
                // A piece that no map mentions is left out if it was never put in its place: it lies around the middle, or outside its part of the map.
                double close = double.MaxValue; bool outside = false;
                for (int i = 0; i < n; i++) { double x = BitConverter.ToSingle(d, at[0] + 12 * i), y = BitConverter.ToSingle(d, at[0] + 12 * i + 4); close = Math.Min(close, x * x + y * y); x += shape.Place.OffsetX; y += shape.Place.OffsetY; if (shape.Inside && (x < -100 || y < -100 || x > 1124 || y > 1124)) outside = true; }
                if (outside || !shape.Inside && close < 25) return;
            }
            shape.Rows.TryGetValue("vnor", out normal); shape.Rows.TryGetValue("vuvs", out uv); if (normal != null && normal[1] < n * 8L) normal = null; if (uv != null && uv[1] < n * 4L) uv = null;
            var pieces = shape.Rows.Where(r => r.Key.StartsWith("indx")).OrderBy(r => r.Value[0]).Select(r => r.Value).ToList(); long total = pieces.Sum(r => (long)r[1]);
            int wide = total >= shape.Corners * 4L ? 4 : 2; if (total < shape.Corners * (long)wide) throw new InvalidDataException();
            var part = Start(work, material); float[] tile; if (!work.Tiles.TryGetValue(material, out tile)) tile = new[] { 1f, 1, 0, 0 };
            int[] hold; if (shape.Bones == null || !shape.Rows.TryGetValue("vski", out hold) || hold[1] < n * 8L) hold = null;
            int step = uv == null ? 0 : uv[1] / n, start = part.Points.Count;
            for (int i = 0; i < n; i++)
            {
                var place = shape.Place;
                if (hold != null)
                {
                    place = new Matrix3D(0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0); double sum = 0;
                    for (int j = 0; j < 4; j++) { double w = d[hold[0] + 8 * i + j]; int b = d[hold[0] + 8 * i + 4 + j]; if (w == 0) continue; if (b >= shape.Bones.Length) throw new InvalidDataException(); sum += w; Mix(ref place, shape.Bones[b], w); }
                    if (sum == 0) place = shape.Place; else { var none = new Matrix3D(0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0); Mix(ref none, place, 1 / sum); none.M44 = 1; place = none; }
                }
                int p = at[0] + 12 * i; var v = place.Transform(new Point3D(Sane(BitConverter.ToSingle(d, p)), Sane(BitConverter.ToSingle(d, p + 4)), Sane(BitConverter.ToSingle(d, p + 8)))); part.Points.Add(new Point3D(v.X, v.Z, -v.Y));
                var m = new Vector3D(0, 0, 1); if (normal != null) { p = normal[0] + 8 * i; m = place.Transform(new Vector3D(Half(BitConverter.ToUInt16(d, p)), Half(BitConverter.ToUInt16(d, p + 2)), Half(BitConverter.ToUInt16(d, p + 4)))); }
                if (m.LengthSquared > 1e-12) m.Normalize(); part.Normals.Add(new Vector3D(m.X, m.Z, -m.Y));
                p = uv == null ? 0 : uv[0] + step * i; part.Uvs.Add(uv == null ? new Point() : new Point(BitConverter.ToInt16(d, p) / 4096.0 * tile[0] + tile[2], BitConverter.ToInt16(d, p + 2) / 4096.0 * tile[1] + tile[3]));
            }
            var list = new int[shape.Corners]; int k = 0; foreach (var r in pieces) for (int p = r[0]; p + wide <= r[0] + r[1] && k < list.Length; p += wide, k++) { list[k] = wide == 4 ? BitConverter.ToInt32(d, p) : BitConverter.ToUInt16(d, p); if (list[k] < 0 || list[k] >= n) throw new InvalidDataException(); }
            for (int i = 0; i + 2 < list.Length; i += 3) if (list[i] != list[i + 1] && list[i] != list[i + 2] && list[i + 1] != list[i + 2]) part.Faces.Add(new[] { start + list[i], start + list[i + 1], start + list[i + 2] });
        }

        static string Node(string key) { return key.Substring(0, key.LastIndexOf('|')); }

        static void Mix(ref Matrix3D to, Matrix3D m, double w)
        {
            to.M11 += m.M11 * w; to.M12 += m.M12 * w; to.M13 += m.M13 * w; to.M21 += m.M21 * w; to.M22 += m.M22 * w; to.M23 += m.M23 * w;
            to.M31 += m.M31 * w; to.M32 += m.M32 * w; to.M33 += m.M33 * w; to.OffsetX += m.OffsetX * w; to.OffsetY += m.OffsetY * w; to.OffsetZ += m.OffsetZ * w;
        }

        // Things that a person wears or holds, such as a helmet, hang on bones of their body. The body stands as it was made; the rest goes where its bones are then.
        static void Bones(byte[] d, List<Shape> shapes, Dictionary<string, Matrix3D> places)
        {
            var skins = new Dictionary<string, List<KeyValuePair<string, Matrix3D>>>(StringComparer.OrdinalIgnoreCase);
            for (int p = 12; p + 8 <= d.Length; p = checked(p + 8 + BitConverter.ToInt32(d, p + 4)))
            {
                if (BitConverter.ToInt32(d, p + 4) < 0) throw new InvalidDataException(); if (BitConverter.ToUInt32(d, p) != 0x6E696B53) continue;   // Skin
                int q = p + 14; for (int i = BitConverter.ToInt32(d, p + 10); i > 0; i--)
                {
                    q += 2; string node = Text(d, ref q) + "|" + BitConverter.ToInt32(d, q); int count = BitConverter.ToInt32(d, q + 8); q += 12; var bones = new List<KeyValuePair<string, Matrix3D>>();
                    for (; count > 0; count--)
                    {
                        q += 2; string bone = Text(d, ref q); var v = new double[16]; for (int k = 0; k < 16; k++) v[k] = Sane(BitConverter.ToSingle(d, q + 4 * k)); q += 66;
                        bones.Add(new KeyValuePair<string, Matrix3D>(bone, new Matrix3D(v[0], v[1], v[2], 0, v[4], v[5], v[6], 0, v[8], v[9], v[10], 0, v[12], v[13], v[14], 1)));
                    }
                    q += 2; skins[node] = bones;
                }
            }
            if (skins.Count == 0) return;
            var body = skins.Where(s => places.ContainsKey(Node(s.Key))).OrderByDescending(s => s.Value.Count).FirstOrDefault(); if (body.Value == null) return;
            var at = new Dictionary<string, Matrix3D>(StringComparer.OrdinalIgnoreCase); foreach (var b in body.Value) if (b.Value.HasInverse) { var back = b.Value; back.Invert(); at[b.Key] = back * places[Node(body.Key)]; }
            // A few bodies were made in another size, and only their bones make them life-size.
            Matrix3D stand; bool resize = body.Value.Count > 0 && places.TryGetValue(body.Value[0].Key, out stand) && Math.Abs((body.Value[0].Value * stand).Transform(new Vector3D(0, 0, 1)).Length - places[Node(body.Key)].Transform(new Vector3D(0, 0, 1)).Length) > 0.05;
            if (resize) at.Clear();
            foreach (var s in shapes)
            {
                List<KeyValuePair<string, Matrix3D>> own; if (!resize && s.Node.Equals(Node(body.Key), StringComparison.OrdinalIgnoreCase) || !skins.TryGetValue(s.Node + "|" + s.Which, out own)) continue;
                var bones = own.Select(b => at.ContainsKey(b.Key) ? b.Value * at[b.Key] : (resize || own.Count == 1) && places.ContainsKey(b.Key) ? b.Value * places[b.Key] : new Matrix3D(0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0)).ToArray();
                if (bones.All(b => b.M44 != 0)) s.Bones = bones;
            }
        }

        // Shapes with these marks in their names are for bumping into; the coarser copies of a shape are for far away.
        static List<Shape> Best(List<Shape> shapes)
        {
            var finest = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase); Func<string, int> level = n => { var m = Coarse.Match(n); return m.Success ? int.Parse(m.Groups[2].Value) : 0; }; Func<string, string> stem = n => { var m = Coarse.Match(n); return m.Success ? m.Groups[1].Value : n; };
            shapes = shapes.Where(s => !Regex.IsMatch(s.Node, @"\$(PHYS|CCAM|CBLOCK)") && s.Node.IndexOf("MotionBlur", StringComparison.OrdinalIgnoreCase) < 0).ToList();
            foreach (var s in shapes) { int f; string n = stem(s.Node); if (!finest.TryGetValue(n, out f) || level(s.Node) < f) finest[n] = level(s.Node); }
            return shapes.Where(s => finest[stem(s.Node)] == level(s.Node)).ToList();
        }

        // Returns where the nodes are.
        Dictionary<string, Matrix3D> Add(Work work, string shape, Setup setup, Matrix3D place)
        {
            var d = Read(shape); if (d == null || d.Length < 12) throw Bad();
            var shapes = new List<Shape>(); var places = new Dictionary<string, Matrix3D>(StringComparer.OrdinalIgnoreCase); Nodes(d, 12, d.Length, place, shapes, places, 0);
            shapes = Best(shapes); Bones(d, shapes, places);
            foreach (var s in shapes)
            {
                string material = ""; if (setup != null && !setup.Materials.TryGetValue(s.Node + "|" + s.Which, out material)) material = "";
                if (material.EndsWith(".PMC", StringComparison.OrdinalIgnoreCase)) continue;
                Put(work, d, s, material);
            }
            return places;
        }

        // Trees and plants: one shape for each material. The finest copy comes first.
        void Plant(Work work, string path)
        {
            var d = Read(path); if (d == null) throw Bad(); int p = 12, looks = 0, form = 0, end = 0;
            while (p + 8 <= d.Length) { uint mark = BitConverter.ToUInt32(d, p); int size = BitConverter.ToInt32(d, p + 4), next = checked(p + 8 + size); if (size < 0 || next > d.Length) throw new InvalidDataException(); if (mark == 0x54414D54) looks = p + 8; else if (mark == 0x4F454754) { form = p + 8; end = next; } p = next; }
            if (looks == 0 || form == 0) throw Bad();
            var materials = new List<string>(); p = looks + 6; for (int i = BitConverter.ToInt32(d, looks + 2); i > 0; i--) materials.Add(Local(Text(d, ref p)));
            int parts = BitConverter.ToInt32(d, form + 6); p = form + 10;
            for (; parts > 0; parts--)
            {
                int corners = BitConverter.ToInt32(d, p), list = p + 4; if (corners < 0 || corners > d.Length) throw new InvalidDataException(); p = list + 2 * corners;
                int look = BitConverter.ToUInt16(d, p), sets = d[p + 4], n = BitConverter.ToInt32(d, p + 8), at = p + 12, uv = checked(at + 28 * n), normal = checked(uv + 4 * sets * n); if (n < 0 || (p = checked(normal + (d[p + 6] == 0 ? 20 : 28) * n)) > end) throw new InvalidDataException();
                string material = look < materials.Count ? materials[look] : ""; var part = Start(work, material); float[] tile; if (!work.Tiles.TryGetValue(material, out tile)) tile = new[] { 1f, 1, 0, 0 }; int start = part.Points.Count;
                for (int i = 0; i < n; i++)
                {
                    int q = at + 28 * i; part.Points.Add(new Point3D(Sane(BitConverter.ToSingle(d, q)), Sane(BitConverter.ToSingle(d, q + 8)), -Sane(BitConverter.ToSingle(d, q + 4))));
                    q = normal + 12 * i; var m = new Vector3D(Half(BitConverter.ToUInt16(d, q)), Half(BitConverter.ToUInt16(d, q + 4)), -Half(BitConverter.ToUInt16(d, q + 2))); if (m.LengthSquared > 1e-12) m.Normalize(); part.Normals.Add(m);
                    q = uv + 4 * sets * i; part.Uvs.Add(new Point(Half(BitConverter.ToUInt16(d, q)) * tile[0] + tile[2], Half(BitConverter.ToUInt16(d, q + 2)) * tile[1] + tile[3]));
                }
                for (int i = 0; i + 2 < corners; i += 3)
                {
                    int a = BitConverter.ToUInt16(d, list + 2 * i), b = BitConverter.ToUInt16(d, list + 2 * i + 2), c = BitConverter.ToUInt16(d, list + 2 * i + 4); if (a >= n || b >= n || c >= n) throw new InvalidDataException();
                    if (a != b && a != c && b != c) part.Faces.Add(new[] { start + a, start + b, start + c });
                }
            }
        }

        // ---- Whole bikes and roads ----

        void Bike(Work work, string path)
        {
            var parts = Meshes(path); string body; if (!parts.TryGetValue("", out body)) throw Bad();
            var bits = path.Substring(Bikes.Length).Split('\\'); work.Livery = Up(body) + "\\" + bits[1];
            var places = Add(work, Sheet(body).Shape, Sheet(body), Matrix3D.Identity);
            foreach (var wheel in new[] { "front_right_wheel|D_WheelSuspension_F", "front_left_wheel|D_WheelSuspension_F", "rear_right_wheel|D_WheelSuspension_R", "rear_left_wheel|D_WheelSuspension_R" })
            {
                string mesh; Matrix3D hub; var w = wheel.Split('|'); if (!parts.TryGetValue(w[0], out mesh) || !places.TryGetValue(w[1], out hub)) continue;
                var at = Matrix3D.Identity; at.OffsetX = hub.OffsetX; at.OffsetY = hub.OffsetY; at.OffsetZ = hub.OffsetZ;
                try { var sheet = Sheet(mesh); Add(work, sheet.Shape, sheet, at); } catch (Exception e) { if (!Damaged(e)) throw; work.Broken++; }
            }
        }

        // The settings are XML: "actors" inside each other, each with a model.
        Dictionary<string, string> Meshes(string path)
        {
            var d = Read(path); if (d == null) throw Bad();
            var found = new Dictionary<string, string>(); string actor = null; bool top = true;
            foreach (Match m in Regex.Matches(Encoding.UTF8.GetString(d), "<actor name=\"([^\"]*)\"|name=\"ResourceID\" value=\"([^\"]*\\.PSI)\"", RegexOptions.IgnoreCase))
            {
                if (m.Groups[1].Success) { actor = top ? "" : m.Groups[1].Value; top = false; }
                else if (actor != null) found[actor] = Local(m.Groups[2].Value);
            }
            return found;
        }

        class Spot { public uint Above; public Vector3D At; }

        // A level map has a row for each thing in it: its number, the number of the thing it belongs to, and where it is from there.
        Dictionary<uint, Spot> Spots(string folder)
        {
            var spots = new Dictionary<uint, Spot>(); if (folder.StartsWith("COMMON\\", StringComparison.OrdinalIgnoreCase)) folder = "WIN32\\" + folder.Substring(7);
                foreach (var path in files.Keys.Where(k => k.EndsWith(".PLM", StringComparison.OrdinalIgnoreCase) && Up(k).Equals(folder, StringComparison.OrdinalIgnoreCase)).OrderBy(k => k, StringComparer.OrdinalIgnoreCase).ToList())
                {
                    byte[] d; try { d = Read(path); } catch (Exception e) { if (!Damaged(e)) throw; continue; }
                    for (int p = 16; p + 40 <= d.Length; p++)
                    {
                        if (d[p] != 255 || d[p + 1] != 255 || d[p + 2] != 255 || d[p + 3] != 255 || BitConverter.ToUInt32(d, p - 12) != 5) continue;
                        uint number = BitConverter.ToUInt32(d, p - 16); float x = BitConverter.ToSingle(d, p + 4), y = BitConverter.ToSingle(d, p + 8), z = BitConverter.ToSingle(d, p + 12);
                        if (Math.Abs(x) < 1e5 && Math.Abs(y) < 1e5 && Math.Abs(z) < 1e5 && !spots.ContainsKey(number)) spots[number] = new Spot { Above = BitConverter.ToUInt32(d, p - 8), At = new Vector3D(x, y, z) };
                    }
                }
            return spots;
        }

        // Where a piece of road goes. Its own part of the map says so, counted from that part's corner; or the map of the whole level does, counted from the level's
        // middle. Some roads were made in place. Null for pieces that were left over: the game doesn't use them, and nothing says where they were.
        class Layout { public Dictionary<uint, Spot> Near, Far; public Vector3D Corner; public bool Tile, Open; }

        Layout Plan(string folder)
        {
            string at = Up(folder); var tile = Regex.Match(at, @"\\TILE_X(-?\d+)_Y(-?\d+)$", RegexOptions.IgnoreCase); var plan = new Layout { Near = Spots(at), Tile = tile.Success };
            if (!tile.Success) return plan;
            plan.Open = at.IndexOf(@"\FREEROAMING\", StringComparison.OrdinalIgnoreCase) >= 0; if (!plan.Open) return plan;
            plan.Far = Spots(Up(Up(at))); plan.Corner = new Vector3D(512 * (int.Parse(tile.Groups[1].Value) - 8), 512 * (int.Parse(tile.Groups[2].Value) - 8), 0); return plan;
        }

        static uint Number(string path) { var bits = path.Split('.'); uint n; return bits.Length > 2 && uint.TryParse(bits[bits.Length - 2], out n) ? n : 0; }

        static Vector3D? Where(Layout plan, string path)
        {
            var bits = path.Split('.'); uint number; if (bits.Length < 3 || !uint.TryParse(bits[bits.Length - 2], out number)) return null;
            foreach (var spots in new[] { plan.Near, plan.Far })
            {
                Spot spot; if (spots == null || !spots.ContainsKey(number)) continue;
                var sum = new Vector3D(); for (int i = 0; i < 30 && spots.TryGetValue(number, out spot); i++, number = spot.Above) sum += spot.At; return spots == plan.Far ? sum - plan.Corner : sum;
            }
            if (!plan.Tile) return new Vector3D();
            return plan.Open && Last(path).IndexOf("PROCEDURAL_ROAD", StringComparison.OrdinalIgnoreCase) >= 0 && Up(path).EndsWith(@"\ROADS", StringComparison.OrdinalIgnoreCase) ? -plan.Corner : (Vector3D?)null;
        }

        void Road(Work work, string folder)
        {
            var plan = Plan(folder);
            foreach (var path in roads[folder])
                try
                {
                    var where = Where(plan, path); if (where == null) continue;
                    var d = Read(path); if (d == null) { work.Broken++; continue; }
                    var materials = new List<string>(); var shapes = new List<Shape>(); int p = 12, which = 0;
                    while (p + 8 <= d.Length)
                    {
                        string mark = Encoding.ASCII.GetString(d, p, 4); int size = BitConverter.ToInt32(d, p + 4), next = checked(p + 8 + size); if (size < 0 || next > d.Length) throw new InvalidDataException();
                        if (mark == "Matl") { int q = p + 12; for (int i = BitConverter.ToInt32(d, p + 8); i > 0 && q < next; i--) materials.Add(Local(Text(d, ref q))); }
                        else if (mark == "RMat") { int q = p + 16; materials.Add(Local(Text(d, ref q))); }
                        else if (mark == "LIST") { int q = p + 12; Shapes(d, q, next, "", Matrix3D.Identity, ref which, shapes, 0); }
                        p = next;
                    }
                    var place = Matrix3D.Identity; place.Translate(where.Value);
                    foreach (var s in shapes) { s.Place = place; s.Loose = !plan.Near.ContainsKey(Number(path)); s.Inside = plan.Open; }
                    foreach (var s in shapes) Put(work, d, s, materials.Count == 0 ? "" : materials[s.Which < materials.Count ? s.Which : 0]);
                }
                catch (Exception e) { if (!Damaged(e)) throw; work.Broken++; }
            // Each part of the map has its own middle, except where a level was made many kilometres from it.
            var all = work.Model.Parts.SelectMany(x => x.Points).ToList(); if (all.Count == 0) return;
            var middle = new Vector3D(Math.Round((all.Min(v => v.X) + all.Max(v => v.X)) / 2), Math.Round(all.Min(v => v.Y)), Math.Round((all.Min(v => v.Z) + all.Max(v => v.Z)) / 2));
            if (Math.Abs(middle.X) + Math.Abs(middle.Z) > 4096) foreach (var part in work.Model.Parts) for (int i = 0; i < part.Points.Count; i++) part.Points[i] -= middle;
        }

        public ModelData Load(ModelEntry entry)
        {
            var work = new Work(); string kind = entry.Item.Substring(0, 1), path = entry.Item.Substring(2);
            try
            {
                if (kind == "B") Bike(work, path);
                else if (kind == "R") Road(work, path);
                else if (kind == "T") Plant(work, path);
                else if (kind == "P") Add(work, path, null, Matrix3D.Identity);
                else
                {
                    var setup = Sheet(path);
                    if (path.StartsWith(Garage, StringComparison.OrdinalIgnoreCase)) work.Livery = files.Keys.Where(k => k.StartsWith(Up(path) + "\\", StringComparison.OrdinalIgnoreCase) && k.EndsWith("\\BODY_DIFF.PTX", StringComparison.OrdinalIgnoreCase)).Select(Up).OrderBy(k => k, StringComparer.OrdinalIgnoreCase).FirstOrDefault();
                    Add(work, setup.Shape, setup, Matrix3D.Identity);
                }
            }
            catch (ModelException) { throw; }
            catch (Exception e) { if (!Damaged(e)) throw; throw Bad(); }
            var model = work.Model; model.Missing = work.Broken; model.Parts.RemoveAll(p => p.Faces.Count == 0 || work.Unseen.Contains(p));
            if (model.FaceCount == 0) throw new ModelException(work.Broken > 0 ? "This model's file is damaged, or is a kind that Model Converter doesn't know." : "There is nothing to show in this one: the game only uses it for effects, shadows or bumping into.");
            return model;
        }
    }
}
