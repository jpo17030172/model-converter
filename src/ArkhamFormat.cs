using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Media.Media3D;

namespace ModelConverter
{
    // The Batman Arkham games: Unreal Engine 3 packages. Asylum stores the engine's own form,
    // Origins a shorter one, and City and Knight one that gives most settings only by their place.
    public class Arkham
    {
        static readonly Regex Hidden = new Regex(@"naked|nude\b|^Default__|(^|\.)__LOD_|collision|_col$|_proxy$|occlu|shadow_?(mesh|caster|proxy)|^(Engine|Editor)\w*\.|SkyDome|_Socket_Rig|(^|[._])LightBeam|VolumetricLight", RegexOptions.IgnoreCase);
        static readonly string[] Packages = { ".upk", ".umap", ".u" };

        static readonly int Largest = 2048;   // of a picture's sides

        struct Place { public int File, Export; }
        string root;
        string[] files;
        Dictionary<ulong, Place> places = new Dictionary<ulong, Place>();   // materials and pictures, by full name
        Dictionary<string, List<Place>> copies = new Dictionary<string, List<Place>>();   // Origins: the same shape in other files
        Dictionary<string, string> stores = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);   // .tfc files

        static ulong Hash(string s)
        {
            ulong h = 14695981039346656037UL;
            foreach (char c in s) h = (h ^ char.ToLowerInvariant(c)) * 1099511628211UL;
            return h;
        }

        const int Copies = 6;

        static bool IsPicture(string kind) { return kind == "Texture2D" || kind == "TextureFlipBook" || kind == "LightMapTexture2D"; }
        static bool IsMaterial(string kind) { return kind == "Material" || kind == "DecalMaterial" || kind != null && kind.StartsWith("MaterialInstance"); }

        class Found { public string Path; public bool Moves; public int Size, File, Export; }

        public List<ModelEntry> Scan(string folder, List<Source> sources, CancellationToken cancel)
        {
            root = folder;
            var all = new List<string>(); var folders = new Stack<string>(); folders.Push(folder);
            while (folders.Count > 0)
            {
                cancel.ThrowIfCancellationRequested();
                try
                {
                    string at = folders.Pop();
                    foreach (string d in Directory.GetDirectories(at)) if ((File.GetAttributes(d) & FileAttributes.ReparsePoint) == 0) folders.Push(d);
                    foreach (string f in Directory.GetFiles(at))
                    {
                        string kind = Path.GetExtension(f).ToLowerInvariant();
                        if (Packages.Contains(kind)) all.Add(f);
                        else if (kind == ".tfc") stores[f.Substring(folder.Length)] = f;
                    }
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
            all.Sort(StringComparer.OrdinalIgnoreCase);
            files = all.ToArray();
            var models = new Dictionary<string, Found>(StringComparer.OrdinalIgnoreCase);
            Parallel.For(0, files.Length, new ParallelOptions { MaxDegreeOfParallelism = Math.Min(6, Environment.ProcessorCount), CancellationToken = cancel }, i =>
            {
                var mine = new List<Found>(); var known = new List<KeyValuePair<ulong, Place>>(); bool placed = false;
                try
                {
                    using (var p = new ArkhamPackage(files[i]))
                    {
                        placed = Named(p);
                        for (int e = 1; e <= p.Exports.Length; e++)
                        {
                            string kind = p.ClassOf(e);
                            if (kind == "SkeletalMesh" || kind == "StaticMesh") mine.Add(new Found { Path = p.PathOf(e), Moves = kind[1] == 'k', Size = p.Exports[e - 1].Size, File = i, Export = e });
                            else if (IsPicture(kind) || IsMaterial(kind)) known.Add(new KeyValuePair<ulong, Place>(Hash(p.PathOf(e)), new Place { File = i, Export = e }));
                        }
                    }
                }
                catch (ModelException) { return; }   // empty or damaged: leave it out
                catch (IOException) { return; }
                catch (UnauthorizedAccessException) { return; }
                lock (models)
                {
                    foreach (var k in known) { Place old; if (!places.TryGetValue(k.Key, out old) || old.File > i) places[k.Key] = k.Value; }
                    foreach (var m in mine)
                    {
                        // The same model is in many files; one of them is enough, and the largest is the most detailed.
                        Found old; string key = (m.Moves ? "+" : "-") + m.Path;
                        if (placed && !m.Moves)
                        {
                            List<Place> more; if (!copies.TryGetValue(m.Path, out more)) copies[m.Path] = more = new List<Place>();
                            more.Add(new Place { File = m.File, Export = m.Export }); more.Sort((a, b) => a.File - b.File); if (more.Count > Copies) more.RemoveAt(Copies);
                        }
                        if (!models.TryGetValue(key, out old) || m.Size > old.Size || m.Size == old.Size && m.File < old.File) models[key] = m;
                    }
                }
            });
            var source = Source.Folder(folder); sources.Add(source);
            var list = new List<ModelEntry>();
            foreach (var m in models.Values)
            {
                if (Hidden.IsMatch(m.Path)) continue;
                string relative = files[m.File].Substring(folder.Length).Replace('\\', '/');
                VFile file; if (!source.Files.TryGetValue(relative, out file)) { source.Add(relative); file = source.Files[relative]; }
                string[] parts = m.Path.Split('.');
                string inside = string.Join("/", parts.Take(parts.Length - 1).Where((x, n) => n == 0 || !Regex.IsMatch(x, @"^mesh(es)?$", RegexOptions.IgnoreCase)));
                list.Add(new ModelEntry { File = file, Item = m.Export.ToString(), Name = parts[parts.Length - 1], Folder = ((m.Moves ? "Characters and vehicles" : "Scenery and objects") + "/" + inside).TrimEnd('/') });
            }
            // Two can differ only in a folder name that was left out.
            foreach (var same in list.GroupBy(m => m.Folder + "/" + m.Name, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1))
                foreach (var m in same.Skip(1).Select((x, n) => new { x, n })) m.x.Name += " (" + (m.n + 2) + ")";
            return list;
        }

        // ---- settings of an object ----

        class Prop
        {
            public string Name; public int Slot = -1, Kind; public byte[] Data; public string Text;
            public int Int { get { return Data.Length >= 4 ? BitConverter.ToInt32(Data, 0) : Data.Length > 0 ? Data[0] : 0; } }
            public float Float { get { return Data.Length >= 4 ? BitConverter.ToSingle(Data, 0) : 0; } }
        }
        const int Byte = 1, Whole = 2, Bool = 3, Real = 4, Ref = 5, Label = 6, List = 9, Group = 10, Fixed = 17;

        static bool Asylum(ArkhamPackage p) { return p.Version < 800; }
        static bool City(ArkhamPackage p) { return p.Version == 805 || p.Version < 860 && p.Version >= 800 && p.Licensee < 138; }   // and the online part of Origins
        static bool Named(ArkhamPackage p) { return !Asylum(p) && !City(p) && !Knight(p); }   // Origins
        static bool Knight(ArkhamPackage p) { return p.Version >= 860; }

        static Exception Bad() { return new ModelException("The game stores this one in a way Model Converter can't read."); }

        static byte[] Cut(byte[] d, int at, int count)
        {
            if (at < 0 || count < 0 || at + (long)count > d.Length) throw Bad();
            var r = new byte[count]; Buffer.BlockCopy(d, at, r, 0, count); return r;
        }

        static List<Prop> Settings(ArkhamPackage p, byte[] d, ref int q)
        {
            var all = new List<Prop>();
            while (true)
            {
                var s = new Prop(); int size;
                if (Asylum(p))
                {
                    s.Name = p.Name(d, q); q += 8;
                    if (s.Name == "None") return all;
                    string kind = p.Name(d, q); size = BitConverter.ToInt32(Cut(d, q + 8, 4), 0); q += 16;
                    s.Kind = kind == "ByteProperty" ? Byte : kind == "IntProperty" ? Whole : kind == "BoolProperty" ? Bool : kind == "FloatProperty" ? Real : kind == "ObjectProperty" || kind == "ComponentProperty" ? Ref : kind == "NameProperty" ? Label : kind == "ArrayProperty" ? List : kind == "StructProperty" ? Group : 0;
                    if (s.Kind == Group) { s.Text = p.Name(d, q); q += 8; }
                    if (s.Kind == Bool) size = 4;
                }
                else
                {
                    s.Kind = BitConverter.ToUInt16(Cut(d, q, 2), 0); q += 2;
                    if (s.Kind == 0) return all;
                    if (s.Kind > 32) throw Bad();
                    bool named = Named(p);
                    if (!named) { s.Slot = BitConverter.ToUInt16(Cut(d, q, 2), 0); q += 2; }
                    if (!named && (s.Kind == Whole || s.Kind == Real || s.Kind == 16 || s.Kind == Bool && Knight(p))) size = 4;
                    else if (!named && s.Kind == Label) size = 8;
                    else if (!named && s.Kind == 11) size = 12;
                    else { s.Name = p.Name(d, q); size = BitConverter.ToInt32(Cut(d, q + 8, 4), 0); q += 16; if (s.Kind == Bool) size = 1; }
                    if (s.Kind == 16) s.Kind = Ref;
                    if (s.Kind == Fixed) s.Kind = 0;
                }
                s.Data = Cut(d, q, size); q += size;
                if (s.Kind == Label || s.Kind == Byte && size == 8) s.Text = p.Name(s.Data, 0);
                all.Add(s);
                if (all.Count > 4000) throw Bad();
            }
        }

        static List<Prop> Inner(ArkhamPackage p, byte[] d) { int q = 0; try { return Settings(p, d, ref q); } catch (ModelException) { return new List<Prop>(); } }

        static List<List<Prop>> Rows(ArkhamPackage p, Prop list)
        {
            var rows = new List<List<Prop>>(); if (list == null || list.Data.Length < 4) return rows;
            int count = list.Int, q = 4;
            try { for (int i = 0; i < count && q < list.Data.Length; i++) rows.Add(Settings(p, list.Data, ref q)); }
            catch (ModelException) { }
            return rows;
        }

        static Prop Get(List<Prop> s, string name, int slot = -2) { return s.FirstOrDefault(x => x.Name == name || x.Slot == slot && slot >= 0 && x.Name == null); }

        // ---- one loading ----

        class Thing { public ArkhamPackage Package; public int Export; public string Kind { get { return Package.ClassOf(Export); } } public string Path { get { return Package.PathOf(Export); } } }

        class Job : IDisposable
        {
            readonly Arkham game; readonly Dictionary<int, ArkhamPackage> open = new Dictionary<int, ArkhamPackage>();
            readonly Dictionary<string, Look> looks = new Dictionary<string, Look>();
            public readonly Dictionary<string, Picture> Pictures = new Dictionary<string, Picture>();
            public Job(Arkham game) { this.game = game; }
            public void Dispose() { foreach (var p in open.Values) p.Dispose(); }

            public ArkhamPackage Open(int file)
            {
                ArkhamPackage p; if (!open.TryGetValue(file, out p)) open[file] = p = new ArkhamPackage(game.files[file]);
                return p;
            }

            public int FileOf(ArkhamPackage p) { return open.First(x => x.Value == p).Key; }

            // Where an object really is: in this package, or in another one.
            public Thing Find(ArkhamPackage p, int index)
            {
                if (index > 0) return index <= p.Exports.Length ? new Thing { Package = p, Export = index } : null;
                if (index == 0) return null;
                Place at; string path = p.PathOf(index);
                if (path == null || !game.places.TryGetValue(Hash(path), out at)) return null;
                try { return new Thing { Package = Open(at.File), Export = at.Export }; }
                catch (ModelException) { return null; }
                catch (IOException) { return null; }
            }

            public List<Prop> SettingsOf(Thing t, out byte[] d, out int q)
            {
                d = t.Package.Read(t.Package.Exports[t.Export - 1]); q = Knight(t.Package) ? 0 : 4;
                return Settings(t.Package, d, ref q);
            }

            // Origins keeps the materials of an object where it is placed in the world: the ones used most are taken.
            public List<Thing> Worn(ArkhamPackage p, int export)
            {
                var tries = new List<Place> { new Place { File = FileOf(p), Export = export } }; List<Place> more;
                if (game.copies.TryGetValue(p.PathOf(export), out more)) tries.AddRange(more.Where(m => m.File != tries[0].File));
                foreach (Place at in tries)
                {
                    ArkhamPackage q; try { q = Open(at.File); } catch (ModelException) { continue; } catch (IOException) { continue; }
                    var sets = new Dictionary<string, int>();
                    for (int e = 1; e <= q.Exports.Length; e++)
                    {
                        if (q.ClassOf(e) != "StaticMeshComponent" || q.Exports[e - 1].Size < 40) continue;
                        try
                        {
                            byte[] d = q.Read(q.Exports[e - 1]); int from = 8; var s = Settings(q, d, ref from);
                            var mesh = Get(s, "StaticMesh"); var list = Get(s, "Materials");
                            if (mesh == null || mesh.Int != at.Export || list == null || list.Int < 1 || list.Data.Length != 4 + 4L * list.Int) continue;
                            string key = string.Join(",", Enumerable.Range(1, list.Int).Select(i => BitConverter.ToInt32(list.Data, 4 * i)));
                            int n; sets.TryGetValue(key, out n); sets[key] = n + 1;
                        }
                        catch (ModelException) { }
                    }
                    foreach (var one in sets.OrderByDescending(x => x.Value).ThenBy(x => x.Key, StringComparer.Ordinal))
                    {
                        var found = one.Key.Split(',').Select(i => Find(q, int.Parse(i))).ToList();
                        if (found.Any(x => x != null)) return found;
                    }
                }
                return null;
            }

            public Look LookOf(ArkhamPackage p, int index)
            {
                string key = (index == 0 ? "" : p.PathOf(index)) ?? "";
                Look look; if (looks.TryGetValue(key, out look)) return look;
                try { look = new Materials(this).Make(Find(p, index)); }
                catch (ModelException) { look = new Look(); }
                look.Name = key.Length == 0 ? "material" : key.Substring(key.LastIndexOf('.') + 1);
                return looks[key] = look;
            }

            public Picture Picture(Thing t, int limit)
            {
                string key = t.Path; Picture done; if (Pictures.TryGetValue(key, out done)) return done;
                try { done = ReadPicture(t, limit); }
                catch (ModelException) { done = null; }
                catch (IOException) { done = null; }
                catch (IndexOutOfRangeException) { done = null; }
                catch (ArgumentException) { done = null; }
                return Pictures[key] = done;
            }

            Picture ReadPicture(Thing t, int limit)
            {
                byte[] d; int q; var s = SettingsOf(t, out d, out q); bool wide = Knight(t.Package);
                var kind = Get(s, "Format"); string f = kind == null ? "PF_DXT1" : kind.Text ?? "", format = f.Contains("DXT1") ? "DXT1" : f.Contains("DXT3") ? "DXT3" : f.Contains("DXT5") ? "DXT5" : f.Contains("BC7") ? "BC7" : f.Contains("BC5") ? "BC5U" : f.Contains("A8R8G8B8") ? "BGRA" : f == "PF_G8" ? "G8" : null;
                if (format == null) return null;
                var from = Get(s, "TextureFileCacheName", City(t.Package) ? 0x104 : wide ? 0x180 : -2); string store = from == null ? null : from.Text;
                Func<int, int, int> need = (w, h) => format == "BGRA" ? 4 * w * h : format == "G8" ? w * h : (w + 3) / 4 * ((h + 3) / 4) * (format == "DXT1" ? 8 : 16);
                var r = new Reader(d, q); Bulk(r, wide); int count = r.Count(); if (count > 20) return null;
                var sizes = new List<int[]>(); var places = new List<long>();
                for (int i = 0; i < count; i++)
                {
                    int flags = r.Int(), full = r.Int(), packed = r.Int(); long at = (uint)r.Int(); if (wide) at |= (long)r.Int() << 32;
                    int here = r.At; if ((flags & 1) == 0 && packed > 0) r.Skip(packed);
                    int w = r.Int(), h = r.Int();
                    if (packed <= 0 || full <= 0 || (flags & 0x20) != 0 || w < 1 || h < 1 || w > 16384 || h > 16384) continue;
                    sizes.Add(new[] { flags, full, packed, here, w, h }); places.Add(at);
                }
                // The largest that isn't larger than asked for, and that can really be read.
                foreach (int i in Enumerable.Range(0, sizes.Count).OrderBy(i => Math.Max(sizes[i][4], sizes[i][5]) > limit ? 1 : 0).ThenBy(i => Math.Max(sizes[i][4], sizes[i][5]) > limit ? sizes[i][4] : -sizes[i][4]))
                {
                    int[] m = sizes[i]; byte[] b;
                    if ((m[0] & 1) == 0) b = Cut(d, m[3], m[2]); else b = store == null ? null : Stored(store, FileOf(t.Package), places[i], m[2]);
                    if (b == null) continue;
                    if ((m[0] & 0x12) != 0) { try { b = ArkhamPackage.Unpack(b, (m[0] & 2) != 0 ? 1 : 2); } catch (ModelException) { continue; } }
                    int w = m[4], h = m[5]; if (b.Length < need(w, h)) continue;
                    var p = new Picture { Width = w, Height = h, Pixels = new byte[4 * w * h] };
                    if (format == "BGRA") Buffer.BlockCopy(b, 0, p.Pixels, 0, 4 * w * h);
                    else if (format == "G8") for (int k = 0; k < w * h; k++) { p.Pixels[4 * k] = p.Pixels[4 * k + 1] = p.Pixels[4 * k + 2] = b[k]; p.Pixels[4 * k + 3] = 255; }
                    else if (format == "BC7") Bc7.Decode(b, 0, w, h, p.Pixels);
                    else if (format == "BC5U") Bc7.Grey(b, 0, w, h, 16, false, p.Pixels);
                    else Dds.Blocks(b, 0, w, h, format, p.Pixels);
                    while (Math.Max(p.Width, p.Height) > limit) p = p.Halve();
                    return p;
                }
                return null;
            }

            public byte[] Stored(string store, int file, long at, int size)
            {
                string folder = Path.GetDirectoryName(game.files[file]).Substring(Math.Min(game.root.Length, Path.GetDirectoryName(game.files[file]).Length)).TrimStart('\\');
                string path = null;
                for (string f = folder; path == null; f = Path.GetDirectoryName(f) ?? "")
                {
                    if (!game.stores.TryGetValue((f.Length > 0 ? f + "\\" : "") + store + ".tfc", out path)) path = null;
                    if (f.Length == 0) break;
                }
                if (path == null) path = game.stores.Where(x => Path.GetFileNameWithoutExtension(x.Key).Equals(store, StringComparison.OrdinalIgnoreCase)).Select(x => x.Value).FirstOrDefault();
                if (path == null) return null;
                using (var s = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                {
                    if (at < 0 || size < 0 || at + size > s.Length) return null;
                    var d = new byte[size]; s.Position = at; int n = 0, r; while (n < size && (r = s.Read(d, n, size - n)) > 0) n += r;
                    return n == size ? d : null;
                }
            }
        }

        public ModelData Load(ModelEntry entry)
        {
            int file = Array.FindIndex(files, f => f.Equals(entry.File.DiskPath, StringComparison.OrdinalIgnoreCase)), export = int.Parse(entry.Item);
            using (var job = new Job(this))
            {
                try
                {
                    var p = job.Open(file);
                    if (export < 1 || export > p.Exports.Length) throw Bad();
                    var t = new Thing { Package = p, Export = export };
                    byte[] d; int q; job.SettingsOf(t, out d, out q);
                    var model = t.Kind == "SkeletalMesh" ? Moving(job, p, d, q) : Still(job, p, export, d, q);
                    model.Parts.RemoveAll(x => x.Faces.Count == 0);
                    if (model.Parts.Count == 0) throw new ModelException("There is nothing to show in this one: the game uses it only as a marker.");
                    return model;
                }
                catch (OverflowException) { throw Bad(); }
                catch (ArgumentException) { throw Bad(); }
                catch (IndexOutOfRangeException) { throw Bad(); }
                catch (OutOfMemoryException) { throw Bad(); }
            }
        }

        // ---- shapes ----

        class Reader
        {
            readonly byte[] d; public int At;
            public Reader(byte[] d, int at) { this.d = d; At = at; }
            public int Int() { if (At < 0 || At + 4 > d.Length) throw Bad(); int v = BitConverter.ToInt32(d, At); At += 4; return v; }
            public int Short() { if (At < 0 || At + 2 > d.Length) throw Bad(); int v = BitConverter.ToUInt16(d, At); At += 2; return v; }
            public int One() { if (At < 0 || At >= d.Length) throw Bad(); return d[At++]; }
            public int Count() { int n = Int(); if (n < 0 || n > d.Length) throw Bad(); return n; }
            public void Skip(long n) { if (n < 0 || At + n > d.Length) throw Bad(); At += (int)n; }
            public byte[] Block(out int width) { width = Int(); int n = Int(); if (width < 0 || n < 0 || (long)width * n > d.Length - At) throw Bad(); var r = Cut(d, At, width * n); At += r.Length; return r; }
            public void SkipBlock() { int w; Block(out w); }
        }

        class Shape
        {
            public List<Thing> Worn;   // what the game's places give it, when it has no material of its own
            public int Count; public int[] Corners;
            public Func<int, Point3D> Point; public Func<int, Vector3D> Normal; public Func<int, Point> Uv;
            public List<int[]> Sections = new List<int[]>();   // material, first corner, faces
        }

        static double Half(byte[] d, int p)
        {
            int h = BitConverter.ToUInt16(d, p), e = h >> 10 & 31, m = h & 1023; double s = (h & 0x8000) != 0 ? -1 : 1;
            return e == 0 ? s * m / 16777216.0 : e == 31 ? 0 : s * (1 + m / 1024.0) * Math.Pow(2, e - 15);
        }
        // The game's axes: Z up, left handed, in centimetres.
        static Point3D Spot(double x, double y, double z) { return new Point3D(x / 100, z / 100, y / 100); }
        static Point3D SpotAt(byte[] d, int p) { return Spot(BitConverter.ToSingle(d, p), BitConverter.ToSingle(d, p + 4), BitConverter.ToSingle(d, p + 8)); }
        static Vector3D Way(byte[] d, int p) { var v = new Vector3D(d[p] / 127.5 - 1, d[p + 2] / 127.5 - 1, d[p + 1] / 127.5 - 1); if (v.Length > 0) v.Normalize(); return v; }

        static Point UvAt(byte[] d, int p, bool full) { return full ? new Point(BitConverter.ToSingle(d, p), BitConverter.ToSingle(d, p + 4)) : new Point(Half(d, p), Half(d, p + 2)); }

        static int[] CornersOf(byte[] b, int width)
        {
            if (width != 2 && width != 4) throw Bad();
            var r = new int[b.Length / width];
            for (int i = 0; i < r.Length; i++) r[i] = width == 2 ? BitConverter.ToUInt16(b, 2 * i) : BitConverter.ToInt32(b, 4 * i);
            return r;
        }

        ModelData Still(Job job, ArkhamPackage p, int export, byte[] d, int q)
        {
            bool old = Asylum(p), knight = Knight(p);
            var r = new Reader(d, q); r.Skip(32 + (old ? 0 : 24)); r.SkipBlock(); r.SkipBlock();
            r.Int(); r.Skip(knight ? 16 : old ? 4 : 0);
            if (r.Count() < 1) throw new ModelException("There is nothing to show in this one: it has no shape of its own.");
            Bulk(r, knight);
            Shape shape = StillShape(r, old, knight);
            if (Named(p) && shape.Sections.Any(x => x[0] == 0)) shape.Worn = job.Worn(p, export);
            return Build(job, p, shape);
        }

        static void Bulk(Reader r, bool wide) { int flags = r.Int(); r.Int(); int size = r.Int(); r.Skip(wide ? 8 : 4); if ((flags & 1) == 0 && size > 0) r.Skip(size); }

        static Shape StillShape(Reader r, bool old, bool knight)
        {
            var shape = new Shape(); int sections = r.Count();
            for (int i = 0; i < sections; i++)
            {
                int material = r.Int(); r.Skip(12); int first = r.Int(), faces = r.Int(); r.Skip(12); r.Skip(8L * r.Count());
                if (!old) r.Skip(1);
                if (!old && !knight) r.Skip(4);
                shape.Sections.Add(new[] { material, first, faces });
            }
            int kind = old ? 0 : r.One(); r.Int(); shape.Count = r.Count(); r.Int(); int width; byte[] points = r.Block(out width);
            if (!old) r.Skip(8L * r.Count());   // a second set of places on the picture, for footsteps
            if (points.Length < (long)width * shape.Count) throw Bad();
            if (width == 12) { int w = width; shape.Point = i => SpotAt(points, w * i); }
            else if (width == 6 && kind == 4) shape.Point = i => Spot(Half(points, 6 * i), Half(points, 6 * i + 2), Half(points, 6 * i + 4));
            else throw Bad();
            int places = r.Int(), step = r.Int(), count = r.Int(); bool full = r.Int() != 0; if (!old) r.Int(); if (knight) r.Int();
            int wide; byte[] rest = r.Block(out wide);
            if (rest.Length < (long)wide * shape.Count || places < 0 || places > 8) throw Bad();
            int uvs = places * (full ? 8 : 4), lead = wide - uvs; if (lead < 0) throw Bad();
            if (lead >= 8) shape.Normal = i => Way(rest, wide * i + 4);
            if (places > 0) shape.Uv = i => UvAt(rest, wide * i + lead, full);
            if (old) { r.Skip(8); r.SkipBlock(); }
            else { r.Int(); if (r.Int() > 0) r.SkipBlock(); }
            r.Int(); if (!old) r.Int();
            byte[] corners = r.Block(out width); shape.Corners = CornersOf(corners, width);
            return shape;
        }

        ModelData Moving(Job job, ArkhamPackage p, byte[] d, int q)
        {
            bool old = Asylum(p), knight = Knight(p);
            var r = new Reader(d, q); r.Skip(32); r.Skip(28L * r.Count());
            var materials = new int[r.Count()]; for (int i = 0; i < materials.Length; i++) materials[i] = r.Int();
            r.Skip(24); r.Skip((old ? 52L : 44L) * r.Count()); r.Int();
            if (r.Count() < 1) throw new ModelException("There is nothing to show in this one: it has no shape of its own.");
            var shape = new Shape(); int sections = r.Count();
            for (int i = 0; i < sections; i++)
            {
                int material = r.Short(); r.Short(); int first = r.Int(), faces = knight ? r.Int() : r.Short(); if (!old) r.One();
                shape.Sections.Add(new[] { material < materials.Length ? materials[material] : 0, first, faces });
            }
            r.Skip(old ? 0 : knight ? 5 : 4);
            int width; byte[] corners = r.Block(out width); shape.Corners = CornersOf(corners, width);
            if (old) r.Skip(2L * r.Count());
            r.Skip(2L * r.Count());
            if (old) r.Skip(r.Count());
            int chunks = r.Count();
            for (int i = 0; i < chunks; i++) { r.Int(); if (r.Int() != 0 || r.Int() != 0) throw Bad(); r.Skip(2L * r.Count()); r.Skip(12); }
            r.Int(); shape.Count = r.Count();
            if (old) r.Skip(8L * r.Count());
            r.Skip((knight ? 4L : 1L) * r.Count()); Bulk(r, knight);
            int places = 1; bool full; byte[] points;
            if (old)
            {
                full = r.Int() != 0; points = r.Block(out width); int w = width;
                if (w != (full ? 36 : 32)) throw Bad();
                shape.Point = i => SpotAt(points, w * i); shape.Normal = i => Way(points, w * i + 16); shape.Uv = i => UvAt(points, w * i + 28, full);
            }
            else
            {
                r.Int(); places = r.Int(); full = r.Int() != 0; r.Int(); var six = new double[6]; for (int i = 0; i < 6; i++) six[i] = BitConverter.ToSingle(BitConverter.GetBytes(r.Int()), 0);
                if (knight) r.Int();   // how the points are stored, which their size shows too
                points = r.Block(out width); int w = width, uvs = places * (full ? 8 : 4), room = w - 16 - uvs;
                if (places < 0 || places > 8 || room != 4 && room != 8 && room != 12) throw Bad();
                if (room == 12) shape.Point = i => SpotAt(points, w * i + 16);
                else if (room == 4) shape.Point = i => { int v = BitConverter.ToInt32(points, w * i + 16); return Spot((v << 21 >> 21) / 1023.0 * six[0] + six[3], (v << 10 >> 21) / 1023.0 * six[1] + six[4], (v >> 22) / 511.0 * six[2] + six[5]); };
                else shape.Point = i => { int a = w * i + 16; return Spot(BitConverter.ToInt16(points, a) / 32767.0 * six[0] + six[3], BitConverter.ToInt16(points, a + 2) / 32767.0 * six[1] + six[4], BitConverter.ToInt16(points, a + 4) / 32767.0 * six[2] + six[5]); };
                shape.Normal = i => Way(points, w * i + 4);
                if (places > 0) shape.Uv = i => UvAt(points, w * i + 16 + room, full);
            }
            if (points.Length < (long)width * shape.Count) throw Bad();
            return Build(job, p, shape);
        }

        static ModelData Build(Job job, ArkhamPackage p, Shape shape)
        {
            var model = new ModelData();
            for (int n0 = 0; n0 < shape.Sections.Count; n0++)
            {
                int[] s = shape.Sections[n0];
                int first = s[1], faces = s[2];
                if (first < 0 || faces < 0 || first + 3L * faces > shape.Corners.Length) throw Bad();
                if (faces == 0) continue;
                Thing worn = s[0] == 0 && shape.Worn != null && n0 < shape.Worn.Count ? shape.Worn[n0] : null;
                Look look = worn != null ? job.LookOf(worn.Package, worn.Export) : job.LookOf(p, s[0]);
                // Two materials with the same name can come from different places.
                string name = look.Name; for (int n = 2; model.Parts.Any(x => x.Material == name && x.Image != look.Image); n++) name = look.Name + "_" + n;
                Part part = model.PartFor(name, look.Part);
                var map = new Dictionary<int, int>();
                for (int f = 0; f < faces; f++)
                {
                    var c = new int[3];
                    for (int k = 0; k < 3; k++)
                    {
                        int v = shape.Corners[first + 3 * f + k], to;
                        if (v < 0 || v >= shape.Count) throw Bad();
                        if (!map.TryGetValue(v, out to))
                        {
                            map[v] = to = part.Points.Count; Point3D at = shape.Point(v);
                            if (double.IsNaN(at.X + at.Y + at.Z) || double.IsInfinity(at.X + at.Y + at.Z)) throw Bad();
                            part.Points.Add(at); part.Normals.Add(shape.Normal == null ? new Vector3D() : shape.Normal(v));
                            Point uv = shape.Uv == null ? new Point() : shape.Uv(v); part.Uvs.Add(double.IsNaN(uv.X + uv.Y) ? new Point() : uv);
                        }
                        c[k] = to;
                    }
                    if (c[0] == c[1] || c[1] == c[2] || c[0] == c[2]) continue;
                    part.Faces.Add(new[] { c[0], c[1], c[2] });
                }
                if (shape.Normal == null) Smooth(part);
            }
            return model;
        }

        static void Smooth(Part part)
        {
            foreach (int[] f in part.Faces)
            {
                Vector3D n = Vector3D.CrossProduct(part.Points[f[1]] - part.Points[f[0]], part.Points[f[2]] - part.Points[f[0]]);
                foreach (int c in f) part.Normals[c] += n;
            }
            for (int i = 0; i < part.Normals.Count; i++) { var n = part.Normals[i]; if (n.Length > 0) n.Normalize(); part.Normals[i] = n; }
        }

        // ---- materials ----

        class Look
        {
            public string Name, ImageName; public BitmapSource Image; public bool Transparent; public Color Color = Color.FromRgb(0xB4, 0xB8, 0xB6);
            public Part Part() { return new Part { Image = Image, ImageName = ImageName, Transparent = Transparent, Color = Color }; }
        }

        class Slot { public string Name; public Thing Picture; public int Depth = 99; }

        class Materials
        {
            readonly Job job;
            public Materials(Job job) { this.job = job; }
            static readonly Regex Colour = new Regex(@"^(base[ _]?|main[ _]?|body[ _]?|texture[ _]?)?(colou?r|diffuse|albedo)([ _]?(map|tex(ture)?|01|1))?$|^basetex_d$|^base diffuse$|^diff(use)?_?(map|tex)?$", RegexOptions.IgnoreCase);
            static readonly Regex Near = new Regex(@"diffuse|colou?r|albedo|eye_(whites|iris)|^tex(ture)?_?0?1?$|_d$", RegexOptions.IgnoreCase);
            static readonly Regex Never = new Regex(@"normal|\bnrm|_nrm|spec|mask|rough|ramp|reflect|micro|detail|noise|opacity|thickness|bump|sss|wrinkle|aniso|fresnel|lerp|blood|dirt|damage|snow|wet|iced|glide|cube|gradient|occlusion|attributes|options|displace|distort|height|transmission|vignette|lightingbake|emissive|flow", RegexOptions.IgnoreCase);
            static readonly Regex NotColour = new Regex(@"_(n|nrm|norm|normals?|s|sp|spec|m|masks?|r|ramp|a|h|e|ao|dn|sss|wm|noise\d*|microbump|cube)\d*$|default(nrm|normal)|flatnormal|^(black|white|grey|gray)$|micro|mask|ramp|neutral|fadein|detail|pattern|noise|cine_ref|damage_?test", RegexOptions.IgnoreCase);

            public Look Make(Thing t)
            {
                var look = new Look(); if (t == null) return look;
                var slots = new List<Slot>(); var colours = new Dictionary<string, double[]>(); Thing at = t; List<Prop> s = null; string blend = null, light = null; byte[] d = null; int q = 0;
                for (int i = 0; i < 10 && at != null; i++)
                {
                    if (!IsMaterial(at.Kind)) break;
                    s = job.SettingsOf(at, out d, out q);
                    if (!at.Kind.StartsWith("MaterialInstance")) break;
                    foreach (var row in Rows(at.Package, Get(s, "TextureParameterValues")))
                    {
                        var n = row.FirstOrDefault(x => x.Kind == Label); var v = row.FirstOrDefault(x => x.Kind == Ref);
                        if (n == null || v == null || slots.Any(x => x.Name == n.Text)) continue;
                        slots.Add(new Slot { Name = n.Text, Picture = job.Find(at.Package, v.Int) });
                    }
                    foreach (var row in Rows(at.Package, Get(s, "VectorParameterValues")))
                    {
                        var n = row.FirstOrDefault(x => x.Kind == Label); var v = row.FirstOrDefault(x => (x.Kind == Group || x.Kind == 0) && x.Data.Length == 16);
                        if (n != null && v != null && !colours.ContainsKey(n.Text)) colours[n.Text] = Four(v.Data);
                    }
                    var up = Get(s, "Parent", City(at.Package) ? 0x60 : Knight(at.Package) ? 0x84 : -2);
                    if (up == null) { s = null; break; }
                    at = job.Find(at.Package, up.Int); s = null;
                }
                if (s != null && at != null && !at.Kind.StartsWith("MaterialInstance"))
                {
                    var b = Get(s, "BlendMode"); blend = b == null ? null : b.Text ?? b.Int.ToString();
                    var m = Get(s, "LightingModel"); light = m == null ? null : m.Text;
                    Walk(at.Package, s, slots, colours, look);
                    Listed(at.Package, d, q, slots);
                }
                Slot best = slots.Where(x => x.Picture != null && IsPicture(x.Picture.Kind)).Select(x => new { x, v = Score(x) }).Where(x => x.v > 0).OrderByDescending(x => x.v).Select(x => x.x).FirstOrDefault();
                bool glow = blend != null && blend.IndexOf("Additive", StringComparison.OrdinalIgnoreCase) >= 0, clear = blend != null && blend.IndexOf("Transl", StringComparison.OrdinalIgnoreCase) >= 0, cut = blend != null && blend.IndexOf("Mask", StringComparison.OrdinalIgnoreCase) >= 0;
                Picture image = best == null ? null : job.Picture(best.Picture, Largest);
                if (image != null)
                {
                    byte[] px = (byte[])image.Pixels.Clone();
                    Slot hole = slots.Where(x => x.Picture != null && x.Name != null && Regex.IsMatch(x.Name, "opacity|alpha_?map", RegexOptions.IgnoreCase) && x.Picture.Path != best.Picture.Path).FirstOrDefault();
                    Picture holes = (clear || cut) && hole != null ? job.Picture(hole.Picture, Largest) : null;
                    for (int y = 0; y < image.Height; y++)
                        for (int x = 0; x < image.Width; x++)
                        {
                            int i = 4 * (y * image.Width + x);
                            if (glow) px[i + 3] = Math.Max(px[i], Math.Max(px[i + 1], px[i + 2]));
                            else if (!clear && !cut) px[i + 3] = 255;
                            else if (holes != null) { int k = 4 * (y * holes.Height / image.Height * holes.Width + x * holes.Width / image.Width); px[i + 3] = holes.Pixels[k + 1]; }
                            if (cut) px[i + 3] = px[i + 3] > 85 ? (byte)255 : (byte)0;
                        }
                    look.Image = Images.Make(image.Width, image.Height, px); look.ImageName = best.Picture.Path.Substring(best.Picture.Path.LastIndexOf('.') + 1);
                    look.Transparent = (glow || clear || cut) && Images.HasTransparency(look.Image);
                    if (cut || glow) look.ImageName += "_clear";
                    look.Color = Colors.White;
                }
                else
                {
                    var c = colours.Where(x => Regex.IsMatch(x.Key, @"diffuse|colou?r|tint", RegexOptions.IgnoreCase) && !Regex.IsMatch(x.Key, "spec|emis|reflect|sss|glow|rim|aniso|mud|dirt|rain|damage|adjust|multipl|fresnel|blood|light|fog|choice", RegexOptions.IgnoreCase)).OrderBy(x => Regex.IsMatch(x.Key, "base[ _]?colou?r", RegexOptions.IgnoreCase) ? 0 : 1).ThenBy(x => x.Key, StringComparer.Ordinal).Select(x => x.Value).FirstOrDefault();
                    if (c != null) look.Color = Shade(c);
                    // Painted by a strip of colours: there is no picture to show, but there is a colour.
                    Slot strip = c != null ? null : slots.FirstOrDefault(x => x.Picture != null && x.Name != null && Regex.IsMatch(x.Name, "colou?r.*ramp", RegexOptions.IgnoreCase) && IsPicture(x.Picture.Kind));
                    Picture ramp = strip == null ? null : job.Picture(strip.Picture, 256);
                    if (ramp != null) { long r = 0, g = 0, b = 0; int n = ramp.Width * ramp.Height; for (int i = 0; i < n; i++) { b += ramp.Pixels[4 * i]; g += ramp.Pixels[4 * i + 1]; r += ramp.Pixels[4 * i + 2]; } look.Color = Color.FromRgb((byte)(r / n), (byte)(g / n), (byte)(b / n)); }
                    if (glow || clear) { look.Transparent = true; look.Color = Color.FromArgb(70, look.Color.R, look.Color.G, look.Color.B); }
                }
                return look;
            }

            static double[] Four(byte[] d) { return Enumerable.Range(0, 4).Select(i => (double)BitConverter.ToSingle(d, 4 * i)).ToArray(); }
            static Color Shade(double[] c) { Func<double, byte> f = v => { v = Math.Max(0, Math.Min(1, v)); return (byte)(255 * Math.Pow(v, 1 / 2.2) + .5); }; return Color.FromRgb(f(c[0]), f(c[1]), f(c[2])); }

            static int Score(Slot x)
            {
                string path = x.Picture.Path, name = path.Substring(path.LastIndexOf('.') + 1), slot = x.Name ?? "";
                if (Regex.IsMatch(name, "^(black|white|gr[ae]y|neutral.*)$", RegexOptions.IgnoreCase)) return 0;
                int v = x.Depth < 99 ? 40 - Math.Min(20, x.Depth) : 1;
                if (Colour.IsMatch(slot)) v += 100; else if (Never.IsMatch(slot)) v -= 90; else if (Near.IsMatch(slot)) v += 50;
                if (x.Name == null && x.Depth >= 35) v -= 4;   // only known to be used somewhere
                if (Regex.IsMatch(name, @"_(d|dif|diff|diffuse|c|col|colou?r|albedo)\d*$", RegexOptions.IgnoreCase)) v += 45; else if (NotColour.IsMatch(name)) v -= 60;
                return v;
            }

            // Follows the game's material from its colour back to the pictures it comes from.
            void Walk(ArkhamPackage p, List<Prop> s, List<Slot> slots, Dictionary<string, double[]> colours, Look look)
            {
                var seen = new HashSet<int>();
                foreach (string input in new[] { "DiffuseColor", "EmissiveColor", "CustomLighting", "Opacity", "OpacityMask" })
                {
                    var from = Get(s, input); if (from == null) continue;
                    int deep = input == "DiffuseColor" ? 0 : input[0] == 'O' ? 60 : 12;
                    var next = new List<int>(Refs(p, Inner(p, from.Data)));
                    for (int depth = deep; next.Count > 0 && seen.Count < 600; depth++)
                    {
                        var after = new List<int>();
                        foreach (int e in next.Distinct().ToList())
                        {
                            if (e <= 0 || e > p.Exports.Length || !seen.Add(e)) continue;
                            string kind = p.ClassOf(e) ?? ""; if (!kind.StartsWith("MaterialExpression")) continue;
                            List<Prop> x; byte[] d; int q;
                            try { x = job.SettingsOf(new Thing { Package = p, Export = e }, out d, out q); } catch (ModelException) { continue; }
                            var label = x.FirstOrDefault(a => a.Kind == Label && (a.Name == null || a.Name == "ParameterName"));
                            if (kind.Contains("Texture"))
                                foreach (var a in x.Where(a => a.Kind == Ref))
                                {
                                    var to = job.Find(p, a.Int); if (to == null || !IsPicture(to.Kind)) continue;
                                    var had = label == null ? null : slots.FirstOrDefault(z => z.Name == label.Text);
                                    if (had != null) had.Depth = Math.Min(had.Depth, depth); else slots.Add(new Slot { Name = label == null ? null : label.Text, Picture = to, Depth = depth });
                                }
                            if (kind == "MaterialExpressionVectorParameter" && deep == 0)
                            {
                                var c = x.FirstOrDefault(a => (a.Kind == Group || a.Kind == 0) && a.Data.Length == 16);
                                if (c != null && label != null && !colours.ContainsKey(label.Text)) colours[label.Text] = Four(c.Data);
                            }
                            after.AddRange(Refs(p, x));
                        }
                        next = after;
                    }
                }
                // Pictures the colour doesn't lead to, because the game keeps some of its steps elsewhere.
                foreach (var e in Refs(p, s).Distinct().Where(e => e > 0 && !seen.Contains(e) && (p.ClassOf(e) ?? "").Contains("TextureSample")))
                {
                    List<Prop> x; byte[] d; int q;
                    try { x = job.SettingsOf(new Thing { Package = p, Export = e }, out d, out q); } catch (ModelException) { continue; }
                    var label = x.FirstOrDefault(a => a.Kind == Label && (a.Name == null || a.Name == "ParameterName"));
                    foreach (var a in x.Where(a => a.Kind == Ref)) { var to = job.Find(p, a.Int); if (to != null && IsPicture(to.Kind) && !(label != null && slots.Any(z => z.Name == label.Text))) slots.Add(new Slot { Name = label == null ? null : label.Text, Picture = to, Depth = 30 }); }
                }
            }

            // City and Knight leave out most steps, but after the settings comes a list of every picture the material uses.
            void Listed(ArkhamPackage p, byte[] d, int q, List<Slot> slots)
            {
                for (int at = q; at + 8 <= d.Length; at++)
                {
                    int n = BitConverter.ToInt32(d, at); if (n < 1 || n > 32 || at + 4 + 4 * n > d.Length) continue;
                    var all = Enumerable.Range(1, n).Select(i => BitConverter.ToInt32(d, at + 4 * i)).ToList();
                    if (all[0] == 0 || !all.All(i => i == 0 || i <= p.Exports.Length && i >= -p.Imports.Length && (p.ClassOf(i) ?? "").StartsWith("Texture"))) continue;
                    foreach (int i in all)
                    {
                        var to = job.Find(p, i);
                        if (to != null && IsPicture(to.Kind) && !slots.Any(x => x.Picture != null && x.Picture.Path == to.Path)) slots.Add(new Slot { Picture = to, Depth = 35 });
                    }
                    return;
                }
            }

            static IEnumerable<int> Refs(ArkhamPackage p, List<Prop> s)
            {
                foreach (var x in s)
                {
                    if (x.Kind == Ref) yield return x.Int;
                    else if (x.Kind == Group) foreach (int r in Refs(p, Inner(p, x.Data))) yield return r;
                    else if (x.Kind == List && x.Data.Length >= 8)
                    {
                        int n = x.Int;
                        if (n > 0 && x.Data.Length == 4 + 4L * n) { for (int i = 0; i < n; i++) yield return BitConverter.ToInt32(x.Data, 4 + 4 * i); }
                        else foreach (var row in Rows(p, x)) foreach (int r in Refs(p, row)) yield return r;
                    }
                }
            }
        }
    }
}