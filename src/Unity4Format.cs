using System;
using System.Collections.Generic;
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
    // Construction Simulator 2015, made with Unity 4.7. Nearly everything is ready made in resources.assets, and mainData has a list that
    // says where the makers kept each thing ("CityProps/Bicycle_2"). The town itself is level0.
    public class Unity4 : IDisposable
    {
        const int ThingKind = 1, PlaceKind = 4, MaterialKind = 21, RendererKind = 23, PictureKind = 28, FilterKind = 33, MeshKind = 43, ShaderKind = 48, SkinKind = 137, ListKind = 147, DetailKind = 205;
        static ModelException Bad() { return new ModelException("The game stores this one in a way Model Converter can't read."); }

        string data;
        readonly Dictionary<string, Unity4File> files = new Dictionary<string, Unity4File>(StringComparer.OrdinalIgnoreCase);
        readonly Dictionary<string, UnityDisk> disks = new Dictionary<string, UnityDisk>(StringComparer.OrdinalIgnoreCase);
        readonly Dictionary<string, Town> towns = new Dictionary<string, Town>(StringComparer.OrdinalIgnoreCase);
        readonly Dictionary<string, WeakReference> looks = new Dictionary<string, WeakReference>();
        readonly Dictionary<string, string> sizes = new Dictionary<string, string>(), titles = new Dictionary<string, string>();

        public void Dispose() { lock (files) { foreach (var d in disks.Values) d.Dispose(); disks.Clear(); files.Clear(); towns.Clear(); } }

        Unity4File Open(string name)
        {
            string n = name.Replace('\\', '/'); n = n.Substring(n.LastIndexOf('/') + 1);
            lock (files)
            {
                Unity4File f; if (files.TryGetValue(n, out f)) return f;
                if (n.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) throw new InvalidDataException();
                string path = Path.Combine(data, n); if (!File.Exists(path)) path = Path.Combine(data, "Resources", n); if (!File.Exists(path)) throw new InvalidDataException();
                UnityDisk d; if (!disks.TryGetValue(n, out d)) disks[n] = d = new UnityDisk(path);
                return files[n] = new Unity4File(n, d);
            }
        }
        Unity4File Other(Unity4File from, UnityRef r) { if (r.File == 0) return from; if (r.File < 0 || r.File > from.Others.Length) throw new InvalidDataException(); return Open(from.Others[r.File - 1]); }

        static bool Broken(Exception e) { return e is InvalidDataException || e is IOException || e is IndexOutOfRangeException || e is ArgumentException || e is OverflowException || e is KeyNotFoundException || e is UnauthorizedAccessException || e is NullReferenceException; }

        // ---- what is in a file ----

        class Node { public int Id; public string Name = ""; public bool Active = true; public double[] V; public int[] KidIds; public int FatherId; public Node Father; public List<Node> Kids = new List<Node>(); public Drawn Draw; public int Count; }
        class Drawn { public int Id; public UnityRef Mesh; public UnityRef[] Materials; public int[] Some; public int Batch; public int[] Bones; }
        class Town { public Unity4File File; public Dictionary<int, Node> Places = new Dictionary<int, Node>(), Things = new Dictionary<int, Node>(); }

        static readonly Regex Hidden = new Regex(@"collider|trigger|indicator|shadow|_SC$|_SC(_|\d)|\dSC$|occlu|bounds$|blocker|projector|helper|^BoxTest|naked|nude|particle|\bFX_|RotatingInnerLight|LightCone|LightBeam|flare|dust|sparks|highlight|preview|(Pre|Placement)Mesh", RegexOptions.IgnoreCase);

        Town Read(string name, CancellationToken cancel)
        {
            Town town; lock (towns) if (towns.TryGetValue(name, out town)) return town;
            var f = Open(name); town = new Town { File = f }; var names = new Dictionary<int, KeyValuePair<string, bool>>(); var shapes = new Dictionary<int, UnityRef>(); var draws = new Dictionary<int, Drawn>(); var far = new HashSet<int>();
            f.Each(k => k == ThingKind || k == PlaceKind || k == RendererKind || k == SkinKind || k == FilterKind || k == DetailKind, cancel, (id, kind, r) =>
            {
                if (kind == ThingKind) { int n = r.Count(12); r.P += 12 * n + 4; string s = r.S(); r.P += 2; names[id] = new KeyValuePair<string, bool>(s, r.B() != 0); return; }
                int thing = (int)Unity4File.Ref(r).Id;
                if (kind == PlaceKind)
                {
                    var n = new Node { Id = id, V = new double[10] }; for (int i = 0; i < 10; i++) n.V[i] = r.F();
                    n.KidIds = new int[r.Count(8)]; for (int i = 0; i < n.KidIds.Length; i++) n.KidIds[i] = (int)Unity4File.Ref(r).Id; n.FatherId = (int)Unity4File.Ref(r).Id;
                    town.Places[id] = n; town.Things[thing] = n;
                }
                else if (kind == FilterKind) shapes[thing] = Unity4File.Ref(r);
                else if (kind == DetailKind)
                {
                    r.P += 16; bool first = true;
                    for (int n = r.Count(8); n > 0; n--) { r.F(); int m = r.Count(8); for (int i = 0; i < m; i++) { int x = (int)Unity4File.Ref(r).Id; if (!first) far.Add(x); } if (m > 0) first = false; }
                }
                else
                {
                    bool on = r.B() != 0; r.P += 3 + 16; var d = new Drawn { Id = id }; d.Materials = new UnityRef[r.Count(8)]; for (int i = 0; i < d.Materials.Length; i++) d.Materials[i] = Unity4File.Ref(r);
                    d.Some = new int[r.Count(4)]; for (int i = 0; i < d.Some.Length; i++) d.Some[i] = r.I(); d.Batch = (int)Unity4File.Ref(r).Id;
                    r.B(); r.Align(); r.P += 8; r.I(); r.P += 2; r.Align();
                    if (kind == SkinKind) { r.I(); r.B(); r.Align(); d.Mesh = Unity4File.Ref(r); d.Bones = new int[r.Count(8)]; for (int i = 0; i < d.Bones.Length; i++) d.Bones[i] = (int)Unity4File.Ref(r).Id; }
                    if (on) draws[thing] = d;
                }
            });
            foreach (var p in town.Things)
            {
                var n = p.Value; KeyValuePair<string, bool> s; if (names.TryGetValue(p.Key, out s)) { n.Name = s.Key; n.Active = s.Value; }
                Drawn d; UnityRef shape; if (draws.TryGetValue(p.Key, out d) && !far.Contains(d.Id)) { if (d.Bones == null && shapes.TryGetValue(p.Key, out shape)) d.Mesh = shape; if (d.Mesh.Id != 0 && d.Materials.Length > 0) n.Draw = d; }
            }
            foreach (var n in town.Places.Values) foreach (int k in n.KidIds) { Node kid; if (town.Places.TryGetValue(k, out kid) && kid.FatherId == n.Id && kid.Father == null) { kid.Father = n; n.Kids.Add(kid); } }
            foreach (var n in town.Places.Values) if (n.Father == null) Tally(n, 0);
            lock (towns) towns[name] = town; return town;
        }

        static void Tally(Node n, int depth) { if (depth > 200) throw new InvalidDataException(); n.Count = n.Draw != null ? 1 : 0; foreach (var k in n.Kids) { Tally(k, depth + 1); if (Shown(k)) n.Count += k.Count; } }
        static bool Shown(Node n) { return n.Active && !Hidden.IsMatch(n.Name); }

        // ---- the list ----

        class Found { public string File, Name, Folder, Key; public int Id; public bool Source; }

        static string Clean(string s) { return Regex.Replace(s.Trim(), @"[\x00-\x1f/\\:*?""<>|]+", "-"); }

        // Later versions have globalgamemanagers where this one has mainData.
        static string Data(string folder) { return new[] { folder.TrimEnd('\\') }.Concat(Directory.GetDirectories(folder, "*_Data")).FirstOrDefault(d => File.Exists(Path.Combine(d, "mainData")) && !File.Exists(Path.Combine(d, "globalgamemanagers"))); }
        public static bool Is(string folder) { return Data(folder) != null; }

        public List<ModelEntry> Scan(string folder, List<Source> sources, CancellationToken cancel)
        {
            data = Data(folder);
            var entries = new List<ModelEntry>(); if (data == null) return entries;
            var source = Source.Folder(folder); sources.Add(source); var kept = new Dictionary<string, string>();
            try
            {
                var main = Open("mainData");
                main.Each(k => k == ListKind, cancel, (id, kind, r) => { for (int n = r.Count(12); n > 0; n--) { string path = r.S(); var to = Unity4File.Ref(r); if (to.File > 0 && to.File <= main.Others.Length) { string k = Path.GetFileName(main.Others[to.File - 1]).ToLowerInvariant() + "|" + to.Id; if (!kept.ContainsKey(k)) kept[k] = path; } } });
            }
            catch (Exception e) { if (!Broken(e)) throw; }
            var found = new List<Found>();
            foreach (string name in new[] { "resources.assets" }.Concat(Enumerable.Range(0, 50).Select(i => "sharedassets" + i + ".assets")).Concat(Enumerable.Range(0, 50).Select(i => "level" + i)))
            {
                cancel.ThrowIfCancellationRequested(); if (!File.Exists(Path.Combine(data, name))) continue;
                try
                {
                    var town = Read(name, cancel);
                    if (name.StartsWith("level")) { foreach (var n in town.Places.Values.Where(n => n.Father == null && n.Name == "Environment")) Streets(town, n, "Town", 0, found); continue; }
                    foreach (var p in town.Things.Where(x => x.Value.Father == null && x.Value.Count > 0).OrderBy(x => x.Key))
                    {
                        string path; if (!kept.TryGetValue(name.ToLowerInvariant() + "|" + p.Key, out path)) path = "";
                        if (Hidden.IsMatch(p.Value.Name) || Hidden.IsMatch(path.Substring(path.LastIndexOf('/') + 1))) continue; Add(town, p.Value, path, found);
                    }
                }
                catch (Exception e) { if (!Broken(e)) throw; }
            }
            var seen = new HashSet<string>(); var taken = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var f in found.OrderBy(x => x.Source ? 1 : 0).ThenBy(x => x.Id))
            {
                if (!seen.Add(f.Key)) continue;
                string path = Path.Combine(data, f.File).Substring(folder.TrimEnd('\\').Length + 1).Replace('\\', '/'); if (!source.Files.ContainsKey(path)) source.Add(path);
                int n; string full = f.Folder + "/" + f.Name; taken.TryGetValue(full, out n); taken[full] = n + 1;
                entries.Add(new ModelEntry { File = source.Files[path], Item = f.File + "|" + f.Id, Name = n == 0 ? f.Name : f.Name + " (" + (n + 1) + ")", Folder = f.Folder });
            }
            return entries;
        }

        // In the town a street, a building or a yard is one row.
        void Streets(Town town, Node n, string where, int depth, List<Found> list)
        {
            foreach (var k in n.Kids)
            {
                if (k.Count == 0 || !Shown(k)) continue; bool group = k.Draw == null && (depth < 2 || k.Name == "StaticSites" || k.Name == "Props" || k.Name == "Buildings") && k.Kids.Count(x => x.Count > 0) > 0;
                if (group) Streets(town, k, depth == 0 ? where + "/" + Words(Regex.Replace(k.Name, "_Static$", "")) : where + (k.Name == "StaticSites" || k.Name == "Props" || k.Name == "Buildings" ? "" : "/" + Words(Regex.Replace(k.Name, @"^District\d+_", ""))), depth + 1, list);
                else { int had = list.Count; Add(town, k, "", list); if (list.Count > had) list[had].Folder = where; }
            }
        }

        // "ResidentialAreaMiddleClass" -> "Residential area middle class"
        static string Words(string s) { s = Regex.Replace(Clean(s).Replace('_', ' ').Replace("Pointsof", "Points of "), @"(?<=[a-z])(?=[A-Z0-9])|(?<=[A-Z])(?=[A-Z][a-z])", " "); s = Regex.Replace(s, @"\s+", " ").Trim(); return s.Length < 2 ? s : s.Substring(0, 1).ToUpperInvariant() + s.Substring(1).ToLowerInvariant(); }

        static string Where(string path, string name, bool person)
        {
            string p = path.ToLowerInvariant().Replace("/_source", "").Replace("_source/", ""); int cut = p.LastIndexOf('/'); string dir = cut < 0 ? "" : p.Substring(0, cut);
            if (person || Regex.IsMatch(name, @"^([MF]_(Casual|Business)|NPC)", RegexOptions.IgnoreCase) || Regex.IsMatch(p, "(basti|franziska|gerd|holger|kevin|ming|pia|sven|hape|herbert|johan)$")) return "People"; if (dir == "" && Regex.IsMatch(name, @"^(Tree|Bush)\d", RegexOptions.IgnoreCase)) return "Plants"; if (dir == "wbvehicles") return "Vehicles/Machines and trucks"; if (Regex.IsMatch(name, @"^Car(\d|Sprinter)", RegexOptions.IgnoreCase)) return "Vehicles/Traffic";
            if (Regex.IsMatch(name, "^(Sign|TrafficSign)_", RegexOptions.IgnoreCase)) return "Signs"; if (dir == "vegetation") return "Plants"; if (dir.StartsWith("site") && Regex.IsMatch(dir, @"^site\d+")) return "Building sites/" + Words(dir);
            if (Regex.IsMatch(name, @"^(Site\d+|DiggingTerrain|CraneArea)", RegexOptions.IgnoreCase)) return "Building sites"; if (dir == "") return Regex.IsMatch(name, @"logo|banner|sign", RegexOptions.IgnoreCase) ? "Signs" : "Buildings"; 
            string top = dir.Split('/')[0]; string[] from = { "cityprops", "siteprops", "houseprops", "commercialprops", "constructionprops", "environmentprops", "primitiveprops", "marketplace", "siteways", "cargo", "dlc3_bridge", "dlc4_heavycargo", "dlc5_concrete", "dlccharityhospital", "publicpool", "windgenerator", "steam house", "industrial", "school", "stadium", "christmas objects" };
            string[] to = { "Props/City", "Props/Gardens and yards", "House parts", "Props/Shops", "Props/Construction", "Props/Countryside", "Props/Simple shapes", "Props/Market", "Paths and drives", "Cargo", "Big projects/Bridge", "Cargo/Heavy cargo", "Big projects/Car park", "Big projects/Hospital", "Big projects/Swimming pool", "Big projects/Wind generator", "Big projects/Steam power station", "House parts/Industrial", "Big projects/School", "Big projects/Stadium", "Props/Christmas" };
            int i = Array.IndexOf(from, top); string rest = string.Join("/", dir.Split('/').Skip(1).Select(Words)); return (i < 0 ? "Other/" + Words(top) : to[i]) + (rest == "" ? "" : "/" + rest);
        }

        void Add(Town town, Node n, string path, List<Found> list)
        {
            var parts = new List<string>(); long all = 0; bool person = false; Action<Node, int> take = null;
            take = (k, depth) =>
            {
                if (k.Draw != null)
                {
                    string s = Size(town.File, k.Draw); int at = s.IndexOf('.'); all += long.Parse(s.Substring(0, at)); person |= k.Draw.Bones != null && k.Draw.Bones.Length > 10;
                    parts.Add(s + "." + string.Join(",", k.Draw.Some) + "." + string.Join(",", k.Draw.Materials.Select(m => Title(town.File, m))) + (k.Draw.Materials.All(m => Regex.IsMatch(Title(town.File, m), "^(Default-Diffuse)?$")) ? "|" : ""));
                }
                foreach (var x in k.Kids) if (Shown(x)) take(x, depth + 1);
            };
            take(n, 0); if (all < 6 || parts.All(x => x.EndsWith("|"))) return;   // some were never given materials: the finished ones are listed
            parts.Sort(StringComparer.Ordinal);
            string name = Clean(n.Name); string p = path.ToLowerInvariant(); if (Regex.IsMatch(name, "^(State_|Final$|Pre$|Construction)", RegexOptions.IgnoreCase) && path.Contains("/")) { string dir = path.Split('/').Last(x => x != path.Split('/').Last() && x != "_source"); name = Words(dir) + " - " + name; }
            list.Add(new Found { File = town.File.Name, Id = n.Id, Name = Regex.Replace(name, "^wb(?=[A-Z])", "", RegexOptions.IgnoreCase), Folder = Where(path, name, person), Source = p.Contains("_source"), Key = name.ToLowerInvariant() + "|" + string.Join(";", parts) });
        }

        // How many corners a shape has, and more that tells it from others, without unpacking it.
        string Size(Unity4File file, Drawn d)
        {
            string key = file.Name + "|" + d.Mesh.File + "|" + d.Mesh.Id, s; lock (sizes) if (sizes.TryGetValue(key, out s)) return s; s = "0.";
            try { string name; var f = Other(file, d.Mesh); UnityPiece[] p; try { p = Unity4Mesh.Head(f.Get(d.Mesh.Id, MeshKind, 2048), out name); } catch (InvalidDataException) { p = Unity4Mesh.Head(f.Get(d.Mesh.Id, MeshKind), out name); } s = p.Sum(x => (long)x.Indices) + "." + string.Join(",", p.Select(x => x.Vertices + ":" + x.Box[3].ToString("f2") + ":" + x.Box[4].ToString("f2"))); if (d.Some.Length > 0) s += "@" + d.Mesh.Id; }
            catch (Exception e) { if (!Broken(e)) throw; }
            lock (sizes) sizes[key] = s; return s;
        }
        string Title(Unity4File file, UnityRef r)
        {
            string key = file.Name + "|" + r.File + "|" + r.Id, s; lock (titles) if (titles.TryGetValue(key, out s)) return s; s = "";
            if (r.Id != 0) try { s = Other(file, r).Get(r.Id, MaterialKind, 256).S(); } catch (Exception e) { if (!Broken(e)) throw; }
            lock (titles) titles[key] = s; return s;
        }

        // ---- one model ----

        static Matrix3D Local(Node n)
        {
            double x = n.V[0], y = n.V[1], z = n.V[2], w = n.V[3], a = n.V[7], b = n.V[8], c = n.V[9];
            return new Matrix3D(a * (1 - 2 * (y * y + z * z)), a * 2 * (x * y + z * w), a * 2 * (x * z - y * w), 0, b * 2 * (x * y - z * w), b * (1 - 2 * (x * x + z * z)), b * 2 * (y * z + x * w), 0,
                c * 2 * (x * z + y * w), c * 2 * (y * z - x * w), c * (1 - 2 * (x * x + y * y)), 0, n.V[4], n.V[5], n.V[6], 1);
        }
        static Matrix3D World(Node n) { var m = Local(n); for (int i = 0; (n = n.Father) != null; i++) { if (i > 200) throw new InvalidDataException(); m = m * Local(n); } return m; }

        public ModelData Load(ModelEntry entry)
        {
            try
            {
                var item = entry.Item.Split('|'); var town = Read(item[0], CancellationToken.None); var top = town.Places[int.Parse(item[1])]; var model = new ModelData(); var parts = new Dictionary<string, Part>(); var used = new Dictionary<Part, Dab>(); Action<Node> draw = null;
                draw = n => { if (n.Draw != null) try { Put(town, n, model, parts, used); } catch (Exception e) { if (!Broken(e)) throw; model.Missing++; } foreach (var k in n.Kids) if (Shown(k)) draw(k); };
                draw(top); model.Parts.RemoveAll(p => p.Faces.Count == 0); Finish(model, used); if (model.Parts.Count == 0) throw Bad();
                // Things in the town stand far from its middle.
                double x0 = 1e9, x1 = -1e9, z0 = 1e9, z1 = -1e9, y0 = 1e9; foreach (var p in model.Parts) foreach (var q in p.Points) { x0 = Math.Min(x0, q.X); x1 = Math.Max(x1, q.X); z0 = Math.Min(z0, q.Z); z1 = Math.Max(z1, q.Z); y0 = Math.Min(y0, q.Y); }
                bool far = item[0].StartsWith("level", StringComparison.OrdinalIgnoreCase); var w = World(top); var move = far ? new Vector3D((x0 + x1) / 2, y0, (z0 + z1) / 2) : new Vector3D(-w.OffsetX, w.OffsetY, w.OffsetZ);
                if (move.Length > 1e-4) foreach (var p in model.Parts) for (int i = 0; i < p.Points.Count; i++) p.Points[i] -= move;
                if (entry.Folder == "People") Stand(model);
                return model;
            }
            catch (Exception e) { if (Broken(e) || e is FormatException) throw Bad(); throw; }
        }

        // People in the street have no skeleton of their own, and their shapes are kept lying down.
        static void Stand(ModelData model)
        {
            var all = model.Parts.SelectMany(p => p.Points).ToList(); if (all.Max(p => p.Y) - all.Min(p => p.Y) > .8) return;
            foreach (var p in model.Parts) { for (int i = 0; i < p.Points.Count; i++) { var q = p.Points[i]; p.Points[i] = new Point3D(q.X, q.Z, -q.Y); var n = p.Normals[i]; p.Normals[i] = new Vector3D(n.X, n.Z, -n.Y); } }
            double low = model.Parts.Min(p => p.Points.Min(q => q.Y)); foreach (var p in model.Parts) for (int i = 0; i < p.Points.Count; i++) p.Points[i] -= new Vector3D(0, low, 0);
        }

        void Put(Town town, Node n, ModelData model, Dictionary<string, Part> parts, Dictionary<Part, Dab> used)
        {
            var d = n.Draw; var mesh = new Unity4Mesh(Other(town.File, d.Mesh).Get(d.Mesh.Id, MeshKind)); if (mesh.Points == null) return;
            Matrix3D m = d.Bones != null && d.Bones.Length == 0 && mesh.Bones != null ? Matrix3D.Identity : World(n); Matrix3D[] bones = null; Node root; if (d.Some.Length > 0) m = d.Batch != 0 && town.Places.TryGetValue(d.Batch, out root) ? World(root) : Matrix3D.Identity;   // part of one large shape
            if (d.Bones != null && d.Bones.Length > 0 && mesh.Bones != null && mesh.Binds.Length > 0)
            {
                bones = new Matrix3D[mesh.Binds.Length]; for (int i = 0; i < bones.Length; i++) { Node b; bones[i] = i < d.Bones.Length && town.Places.TryGetValue(d.Bones[i], out b) ? mesh.Binds[i] * World(b) : m; }
            }
            var turned = m; turned.OffsetX = turned.OffsetY = turned.OffsetZ = 0; bool flip = (bones != null ? bones[0] : turned).Determinant < 0; if (turned.HasInverse) turned.Invert(); else turned = Matrix3D.Identity;
            var pieces = d.Some.Length > 0 ? d.Some.Where(i => i >= 0 && i < mesh.Pieces.Length).Select(i => mesh.Pieces[i]).ToArray() : mesh.Pieces;
            // More materials than pieces: the last piece is drawn again with each of the others, such as dirt on top.
            for (int p = 0; p < pieces.Length; p++)
            {
                var look = LookFor(town.File, d.Materials[Math.Min(p, d.Materials.Length - 1)]); if (look.Skip) continue; Part part = null; Dictionary<int, int> made = null; bool painted = look.Paint != Paint.None && mesh.Colours != null;
                var pots = new Dictionary<string, KeyValuePair<Part, Dictionary<int, int>>>(); var corners = mesh.Triangles(pieces[p]);
                Action<string> choose = colour =>
                {
                    KeyValuePair<Part, Dictionary<int, int>> pot;
                    if (!pots.TryGetValue(colour, out pot))
                    {
                        string key = look.Key + "#" + colour; Part one; if (!parts.TryGetValue(key, out one)) { parts[key] = one = new Part { Material = key, Image = look.Image, ImageName = look.ImageName, Color = look.Colour, Transparent = look.Transparent }; model.Parts.Add(one); used[one] = new Dab { Look = look, Colour = colour }; }
                        pots[colour] = pot = new KeyValuePair<Part, Dictionary<int, int>>(one, new Dictionary<int, int>());
                    }
                    part = pot.Key; made = pot.Value;
                }; choose(look.Car && mesh.Colours == null ? "d4d8dc" : "");   // the game picks the paint of cars in the street by chance: here they are silver
                Func<int, int> corner = v =>
                {
                    int at; if (made.TryGetValue(v, out at)) return at; made[v] = at = part.Points.Count;
                    var point = new Point3D(mesh.Points[3 * v], mesh.Points[3 * v + 1], mesh.Points[3 * v + 2]); var normal = mesh.Normals == null ? new Vector3D() : new Vector3D(mesh.Normals[3 * v], mesh.Normals[3 * v + 1], mesh.Normals[3 * v + 2]);
                    if (bones == null) { point = m.Transform(point); normal = new Vector3D(normal.X * turned.M11 + normal.Y * turned.M12 + normal.Z * turned.M13, normal.X * turned.M21 + normal.Y * turned.M22 + normal.Z * turned.M23, normal.X * turned.M31 + normal.Y * turned.M32 + normal.Z * turned.M33); }
                    else
                    {
                        double x = 0, y = 0, z = 0, sum = 0; var nn = new Vector3D();
                        for (int k = 0; k < 4 && 4 * v + k < mesh.Weights.Length; k++) { double w = mesh.Weights[4 * v + k]; int b = mesh.Bones[4 * v + k]; if (w <= 0 || b < 0 || b >= bones.Length) continue; var q = bones[b].Transform(point); x += w * q.X; y += w * q.Y; z += w * q.Z; nn += w * bones[b].Transform(normal); sum += w; }
                        point = sum > 0 ? new Point3D(x / sum, y / sum, z / sum) : m.Transform(point); normal = nn;
                    }
                    if (double.IsNaN(point.X + point.Y + point.Z) || double.IsInfinity(point.X + point.Y + point.Z)) throw new InvalidDataException(); if (normal.LengthSquared > 0) normal.Normalize();
                    // Unity counts the other way from left to right, and pictures from the bottom up.
                    part.Points.Add(new Point3D(-point.X, point.Y, point.Z)); part.Normals.Add(new Vector3D(-normal.X, normal.Y, normal.Z));
                    part.Uvs.Add(mesh.Uvs == null ? new Point() : new Point(mesh.Uvs[2 * v] * look.U[0] + look.U[2], 1 - (mesh.Uvs[2 * v + 1] * look.U[1] + look.U[3]))); return at;
                };
                for (int i = 0; i + 2 < corners.Length; i += 3)
                {
                    if (painted) choose(look.Paint == Paint.People ? Shade(mesh.Colours, corners[i], corners[i + 1], corners[i + 2], 4) : Shade(mesh.Colours, corners[i], corners[i + 1], corners[i + 2], 3));
                    int a = corner(corners[i]), b = corner(corners[i + 1]), c = corner(corners[i + 2]); if (a == b || b == c || a == c) continue;
                    if (mesh.Normals == null) { var flat = Vector3D.CrossProduct(part.Points[c] - part.Points[a], part.Points[b] - part.Points[a]); if (flip) flat = -flat; if (flat.Length > 0) flat.Normalize(); part.Normals[a] = part.Normals[b] = part.Normals[c] = flat; }
                    part.Faces.Add(flip ? new[] { a, b, c } : new[] { a, c, b });
                }
            }
        }

        // ---- paint ----

        // Many materials take their paint from colours at the corners of the shape: added where the picture says so, added everywhere, or multiplied.
        enum Paint { None, Masked, Added, Times, People }
        class Dab { public Look Look; public string Colour; }

        static readonly double[] Light = Enumerable.Range(0, 256).Select(i => i / 255.0 <= .04045 ? i / 255.0 / 12.92 : Math.Pow((i / 255.0 + .055) / 1.055, 2.4)).ToArray();
        static byte Dark(double v) { v = v <= 0 ? 0 : v >= 1 ? 1 : v <= .0031308 ? v * 12.92 : 1.055 * Math.Pow(v, 1 / 2.4) - .055; return (byte)(v * 255 + .5); }

        // The colour of a triangle, a little rounded.
        static string Shade(byte[] c, int x, int y, int z, int channels)
        {
            string s = ""; for (int k = 0; k < channels; k++) { double v = (c[4 * x + k] + c[4 * y + k] + c[4 * z + k]) / 3.0; int q = channels == 4 ? (int)Math.Round(v / 85) * 85 : (int)Math.Min(255, Math.Round(Dark(v / 255) / 12.0) * 12); s += (q > 250 ? 255 : q).ToString("x2"); }
            return s;
        }
        static int Hex(string s, int k) { return Convert.ToInt32(s.Substring(2 * k, 2), 16); }

        // Gives every part its picture in its colour. Where light and shade make too many colours, the rare ones go to the nearest common one.
        void Finish(ModelData model, Dictionary<Part, Dab> used)
        {
            if (model.Parts.Any(p => used[p].Look.Name != "Default-Diffuse")) model.Parts.RemoveAll(p => used[p].Look.Name == "Default-Diffuse");   // boxes that mark a place
            foreach (var group in model.Parts.Where(p => used[p].Colour != "").GroupBy(p => used[p].Look).ToList())
            {
                var all = group.OrderByDescending(p => p.Faces.Count).ToList(); int most = group.Key.Paint == Paint.Times ? 6 : 16; if (all.Count <= most) continue;
                var keep = all.Take(most).ToList();
                foreach (var p in all.Skip(most))
                {
                    string c = used[p].Colour; var to = keep.OrderBy(k => Enumerable.Range(0, c.Length / 2).Sum(i => Math.Abs(Hex(used[k].Colour, i) - Hex(c, i)))).First(); int at = to.Points.Count;
                    to.Points.AddRange(p.Points); to.Normals.AddRange(p.Normals); to.Uvs.AddRange(p.Uvs); foreach (var f in p.Faces) to.Faces.Add(f.Select(v => v + at).ToArray()); model.Parts.Remove(p);
                }
            }
            // Awnings have two sheets in the same place, one for each side: the upper one stays.
            var sheets = new Dictionary<string, KeyValuePair<Part, int>>(); var gone = new Dictionary<Part, HashSet<int>>();
            if (model.Parts.Count > 1) foreach (var p in model.Parts.Where(p => used[p].Look.Paint != Paint.None)) for (int i = 0; i < p.Faces.Count; i++)
                    {
                        var f = p.Faces[i]; string key = string.Join(";", f.Select(v => Math.Round(p.Points[v].X, 3) + "," + Math.Round(p.Points[v].Y, 3) + "," + Math.Round(p.Points[v].Z, 3)).OrderBy(x => x, StringComparer.Ordinal)); KeyValuePair<Part, int> had;
                        if (!sheets.TryGetValue(key, out had)) { sheets[key] = new KeyValuePair<Part, int>(p, i); continue; } if (had.Key == p) continue;
                        var mine = p.Normals[f[0]]; var his = had.Key.Normals[had.Key.Faces[had.Value][0]]; if (Vector3D.DotProduct(mine, his) > -.5) continue;
                        bool better = mine.Y > his.Y; var lose = better ? had : new KeyValuePair<Part, int>(p, i); if (better) sheets[key] = new KeyValuePair<Part, int>(p, i);
                        HashSet<int> set; if (!gone.TryGetValue(lose.Key, out set)) gone[lose.Key] = set = new HashSet<int>(); set.Add(lose.Value);
                    }
            foreach (var x in gone) { var stay = x.Key.Faces.Where((f, i) => !x.Value.Contains(i)).ToList(); x.Key.Faces.Clear(); x.Key.Faces.AddRange(stay); } model.Parts.RemoveAll(p => p.Faces.Count == 0);
            var names = new HashSet<string>();
            foreach (var p in model.Parts)
            {
                var d = used[p]; string name = d.Look.Name + (d.Colour == "" || d.Colour.Trim('f') == "" ? "" : "_" + d.Colour), own = name; for (int i = 2; !names.Add(own); i++) own = name + "_" + i; p.Material = own;
                if (d.Colour != "") Colour(p, d);
            }
        }

        void Colour(Part part, Dab dab)
        {
            var look = dab.Look; string c = dab.Colour; double r = Light[Hex(c, 0)], g = Light[Hex(c, 1)], b = Light[Hex(c, 2)]; if (look.Paint == Paint.Times && c == "ffffff") return; if (look.Paint != Paint.Times && c.Trim('0') == "") return;
            if (look.Image == null)
            {
                var o = look.Colour; if (look.Paint == Paint.Times) part.Color = Color.FromArgb(o.A, Dark(Light[o.R] * r), Dark(Light[o.G] * g), Dark(Light[o.B] * b)); else if (look.Paint != Paint.People) part.Color = Color.FromArgb(o.A, Dark(Light[o.R] + r), Dark(Light[o.G] + g), Dark(Light[o.B] + b)); return;
            }
            string key = look.Key + "#" + c; WeakReference w; BitmapSource made = null; lock (dyed) if (dyed.TryGetValue(key, out w)) made = (BitmapSource)w.Target;
            if (made == null)
            {
                int wide = look.Image.PixelWidth, high = look.Image.PixelHeight; var px = Images.Pixels(look.Image); double[] add = { b, g, r };
                if (look.Paint == Paint.Times) { var map = new byte[3][]; for (int k = 0; k < 3; k++) map[k] = Light.Select(v => Dark(v * add[k])).ToArray(); for (int i = 0; i < px.Length; i++) if ((i & 3) != 3) px[i] = map[i & 3][px[i]]; }
                else for (int i = 0; i + 3 < px.Length; i += 4)
                    {
                        double a = look.Paint == Paint.Added || look.Mask == null ? 1 : look.Mask[i / 4] / 255.0; if (a < .002) continue;
                        if (look.Paint != Paint.People) { for (int k = 0; k < 3; k++) px[i + k] = Dark(Light[px[i + k]] + add[k] * a); continue; }
                        double red = Hex(c, 0) / 255.0; for (int k = 0; k < 3; k++) { double v = Light[px[i + k]]; for (int n = 0; n < 4; n++) if (look.Dyes[n] != null) v += a * (v * red + Hex(c, n) / 255.0 * look.Dyes[n][k]); px[i + k] = Dark(v); }
                    }
                made = Images.Make(wide, high, px); lock (dyed) dyed[key] = new WeakReference(made);
            }
            part.Image = made; part.ImageName = look.ImageName + "_" + c;
        }
        readonly Dictionary<string, WeakReference> dyed = new Dictionary<string, WeakReference>();

        // ---- materials ----

        class Look { public string Key, Name = "material", ImageName; public BitmapSource Image; public Color Colour = Color.FromRgb(0xC9, 0xCF, 0xCA); public bool Transparent, Skip, Car; public Paint Paint; public byte[] Mask; public double[][] Dyes; public double[] U = { 1, 1, 0, 0 }; }

        Look LookFor(Unity4File file, UnityRef r)
        {
            Unity4File f = null; string key = "none"; if (r.Id != 0) try { f = Other(file, r); key = f.Name + "|" + r.Id; } catch (Exception e) { if (!Broken(e)) throw; }
            Look look; WeakReference w; lock (looks) if (looks.TryGetValue(key, out w) && (look = (Look)w.Target) != null) return look;
            look = new Look { Key = key }; if (f != null) try { ReadLook(f, r.Id, look); } catch (Exception e) { if (!Broken(e)) throw; }
            lock (looks) looks[key] = new WeakReference(look); return look;
        }

        void ReadLook(Unity4File f, long id, Look look)
        {
            var r = f.Get(id, MaterialKind); string own = r.S(); look.Name = Regex.Replace(own == "" ? "material" : own, @"[^\w\-]+", "_"); var shader = Unity4File.Ref(r); string words = ""; for (int n = r.Count(4); n > 0; n--) words += r.S() + " "; int queue = r.I();
            var pictures = new Dictionary<string, UnityRef>(); var shifts = new Dictionary<string, double[]>(); var numbers = new Dictionary<string, float>(); var colours = new Dictionary<string, float[]>();
            for (int n = r.Count(28); n > 0; n--) { string k = r.S(); var p = Unity4File.Ref(r); var u = new double[] { r.F(), r.F(), r.F(), r.F() }; if (p.Id != 0) { pictures[k] = p; shifts[k] = u; } }
            for (int n = r.Count(8); n > 0; n--) { string k = r.S(); numbers[k] = r.F(); }
            for (int n = r.Count(20); n > 0; n--) { string k = r.S(); colours[k] = new[] { r.F(), r.F(), r.F(), r.F() }; }
            string text = ""; try { var s = Other(f, shader).Get(shader.Id, ShaderKind, 60000); s.S(); int n = s.I(); text = Encoding.UTF8.GetString(s.D, s.P, Math.Max(0, Math.Min(n, s.D.Length - s.P))); } catch (Exception e) { if (!Broken(e)) throw; }
            var called = Regex.Match(text, "Shader\\s+\"([^\"]*)\""); string program = called.Success ? called.Groups[1].Value : ""; string says = Regex.Match(text, "\"RenderType\"\\s*=\\s*\"(\\w+)\"", RegexOptions.IgnoreCase).Groups[1].Value + " " + Regex.Match(text, "\"Queue\"\\s*=\\s*\"(\\w+)", RegexOptions.IgnoreCase).Groups[1].Value;
            bool cut = Regex.IsMatch(program + " " + says, "cutout|alphatest|TreeLeaf|Terrain Tree|BillboardTree", RegexOptions.IgnoreCase), clear = !cut && (Regex.IsMatch(program + " " + says, @"transparent|alpha\b|glass|decal", RegexOptions.IgnoreCase) || queue >= 2900) && !Regex.IsMatch(says, "opaque", RegexOptions.IgnoreCase);
            if (Regex.IsMatch(program, "shadow caster|depthmask|invisible|HiddenTerrain", RegexOptions.IgnoreCase)) { look.Skip = true; return; }
            float[] tint; if (!colours.TryGetValue("_Color", out tint) || text != "" && text.IndexOf("_Color", StringComparison.Ordinal) < 0) tint = null;
            look.Car = program.Contains("Static Car Colored"); look.Paint = Regex.IsMatch(program, "Masked Add|Vertex Colored Cars|Static Car Colored") ? Paint.Masked : program.Contains("Vertex Color Add") ? Paint.Added : Regex.IsMatch(program, "Vertex Colou?r(ed)? Multiply") ? Paint.Times : program.Contains("People Mask") ? Paint.People : Paint.None;
            if (look.Paint == Paint.People) look.Dyes = new[] { "_ColorEye", "_ColorHair", "_ColorCloth", "_ColorShoe" }.Select(k => { float[] c; return colours.TryGetValue(k, out c) ? new double[] { Light[Byte(c[2])], Light[Byte(c[1])], Light[Byte(c[0])] } : null; }).ToArray();
            if (tint != null && tint.Take(3).Max() - tint.Take(3).Min() < .06 && tint[0] > .25) tint = new[] { 1f, 1f, 1f, tint[3] };   // grey only turns the light down
            string use = new[] { "_MainTex", "_Diffuse", "_DiffuseMap", "_BaseMap", "_Tex", "_Texture" }.FirstOrDefault(pictures.ContainsKey) ?? pictures.Keys.FirstOrDefault(k => !Regex.IsMatch(k, "bump|normal|spec|gloss|mask|cube|reflect|light|noise|detail|emis|illum", RegexOptions.IgnoreCase));
            Picture picture = null; string title = null; if (use != null) { look.U = shifts[use]; try { picture = ReadPicture(Other(f, pictures[use]), pictures[use].Id, out title); } catch (Exception e) { if (!Broken(e)) throw; } }
            if (picture == null) { if (tint != null) look.Colour = Color.FromArgb(clear ? (byte)Math.Max(40, (int)Byte(tint[3])) : (byte)255, Byte(tint[0]), Byte(tint[1]), Byte(tint[2])); else if (clear) look.Colour = Color.FromArgb(90, 0x9F, 0xB4, 0xBC); look.Transparent = clear; return; }
            var px = picture.Pixels; if (look.Paint == Paint.Masked || look.Paint == Paint.People) { look.Mask = new byte[px.Length / 4]; for (int i = 0; i < look.Mask.Length; i++) look.Mask[i] = px[4 * i + 3]; }
            float limit; if (!numbers.TryGetValue("_Cutoff", out limit) || limit <= 0 || limit >= 1) limit = .4f; bool any = false, colour = tint != null && (tint[0] < .98f || tint[1] < .98f || tint[2] < .98f);
            for (int i = 0; i < px.Length; i += 4)
            {
                if (colour) for (int c = 0; c < 3; c++) px[i + c] = (byte)Math.Min(255, px[i + c] * Math.Max(0, tint[2 - c]));
                if (cut) px[i + 3] = px[i + 3] < limit * 255 ? (byte)0 : (byte)255; else if (!clear) px[i + 3] = 255; else if (tint != null && tint[3] < .98f) px[i + 3] = (byte)(px[i + 3] * Math.Max(.1f, tint[3])); any |= px[i + 3] < 255;
            }
            look.Image = Images.Make(picture.Width, picture.Height, px); look.Transparent = any; look.ImageName = Regex.Replace(title, @"[^\w\-]+", "_") + (colour ? "_" + Byte(tint[0]).ToString("x2") + Byte(tint[1]).ToString("x2") + Byte(tint[2]).ToString("x2") : "") + (any ? cut ? "_cut" : "_clear" : "") + (id & 0xFFFF).ToString("x4");
        }
        static byte Byte(float v) { return (byte)Math.Max(0, Math.Min(255, v * 255 + 0.5)); }

        static Picture ReadPicture(Unity4File f, long id, out string name)
        {
            var r = f.Get(id, PictureKind); name = r.S(); int w = r.I(), h = r.I(); r.I(); int format = r.I(); r.P += 3; r.Align(); r.I(); int shape = r.I(); r.P += 24; int size = r.Count(1), at = r.P; var d = r.D;
            if (w < 1 || h < 1 || w > 8192 || h > 8192 || shape != 2) return null; int one = format == 1 ? 1 : format == 2 || format == 7 || format == 13 ? 2 : format == 3 ? 3 : format == 4 || format == 5 || format == 14 ? 4 : 0;
            long need = format == 10 ? (w + 3L) / 4 * ((h + 3) / 4) * 8 : format == 12 ? (w + 3L) / 4 * ((h + 3) / 4) * 16 : (long)one * w * h; if (need == 0) return null; if (need > size) throw new InvalidDataException();
            var px = new byte[w * h * 4]; if (format == 10 || format == 12) Dds.Blocks(d, at, w, h, format == 10 ? "DXT1" : "DXT5", px);
            else for (int i = 0; i < w * h; i++)
                {
                    int o = 4 * i, p = at + one * i, v = one == 2 ? d[p] | d[p + 1] << 8 : 0;
                    if (format == 1) { px[o] = px[o + 1] = px[o + 2] = 255; px[o + 3] = d[p]; }
                    else if (format == 2) { px[o] = (byte)((v & 15) * 17); px[o + 1] = (byte)((v >> 4 & 15) * 17); px[o + 2] = (byte)((v >> 8 & 15) * 17); px[o + 3] = (byte)((v >> 12) * 17); }
                    else if (format == 13) { px[o + 3] = (byte)((v & 15) * 17); px[o] = (byte)((v >> 4 & 15) * 17); px[o + 1] = (byte)((v >> 8 & 15) * 17); px[o + 2] = (byte)((v >> 12) * 17); }
                    else if (format == 7) { px[o] = (byte)((v & 31) * 255 / 31); px[o + 1] = (byte)((v >> 5 & 63) * 255 / 63); px[o + 2] = (byte)((v >> 11) * 255 / 31); px[o + 3] = 255; }
                    else if (format == 14) { px[o] = d[p]; px[o + 1] = d[p + 1]; px[o + 2] = d[p + 2]; px[o + 3] = d[p + 3]; }
                    else if (format == 5) { px[o] = d[p + 3]; px[o + 1] = d[p + 2]; px[o + 2] = d[p + 1]; px[o + 3] = d[p]; }
                    else { px[o] = d[p + 2]; px[o + 1] = d[p + 1]; px[o + 2] = d[p]; px[o + 3] = one == 4 ? d[p + 3] : (byte)255; }
                }
            var row = new byte[w * 4]; for (int y = 0; y < h / 2; y++) { Buffer.BlockCopy(px, y * w * 4, row, 0, row.Length); Buffer.BlockCopy(px, (h - 1 - y) * w * 4, px, y * w * 4, row.Length); Buffer.BlockCopy(row, 0, px, (h - 1 - y) * w * 4, row.Length); }
            return new Picture { Width = w, Height = h, Pixels = px };
        }
    }
}