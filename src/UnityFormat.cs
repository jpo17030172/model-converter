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
    // Lawn Mowing Simulator, made with Unity 2021.3. Mowers and people are in .bundle files. Everything else stands in the maps
    // (level3 and so on), where the same thing can stand thousands of times, so those are searched for things that differ.
    // Two Point Hospital is made with the same version. It keeps most things ready made in sharedassets3.assets and the like.
    // Two Point Campus, made with 2020.3, keeps them in .bundle files again; what is special about it is in UnityCampus.cs.
    public partial class Unity : IDisposable
    {
        const int Largest = 4096;
        const int ThingKind = 1, PlaceKind = 4, MaterialKind = 21, RendererKind = 23, PictureKind = 28, FilterKind = 33, MeshKind = 43, ShaderKind = 48, SkinKind = 137, SettingsKind = 141, DetailKind = 205;

        static ModelException Bad() { return new ModelException("The game stores this one in a way Model Converter can't read."); }

        string root, data;
        bool twoPoint;
        readonly Dictionary<string, UnityFile> files = new Dictionary<string, UnityFile>(StringComparer.OrdinalIgnoreCase);
        readonly Dictionary<string, string> inside = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);   // a file in a bundle -> the bundle
        readonly Dictionary<string, UnityBundle> bundles = new Dictionary<string, UnityBundle>(StringComparer.OrdinalIgnoreCase);
        readonly Dictionary<string, UnityStore> stores = new Dictionary<string, UnityStore>(StringComparer.OrdinalIgnoreCase);
        readonly Dictionary<string, WeakReference> looks = new Dictionary<string, WeakReference>();   // kept only as long as something shows them
        readonly Dictionary<string, string> shaders = new Dictionary<string, string>();
        readonly Dictionary<string, Measure> measures = new Dictionary<string, Measure>();
        readonly Dictionary<string, WeakReference> meshes = new Dictionary<string, WeakReference>();

        public void Dispose()
        {
            lock (stores)
            {
                foreach (var s in stores.Values) { var d = s as IDisposable; if (d != null) d.Dispose(); }
                foreach (var b in bundles.Values) b.Dispose();
                stores.Clear(); bundles.Clear(); files.Clear();
            }
        }

        // ---- files ----

        // Finds a file by the name other files call it by.
        UnityStore Store(string name)
        {
            string n = name.Replace('\\', '/'); n = n.Substring(n.LastIndexOf('/') + 1);
            lock (stores)
            {
                UnityStore s; string bundle;
                if (stores.TryGetValue(n, out s)) return s;
                if (inside.TryGetValue(n, out bundle))
                {
                    UnityBundle b;
                    if (!bundles.TryGetValue(bundle, out b)) bundles[bundle] = b = new UnityBundle(bundle);
                    return stores[n] = b.Files[n];
                }
                string path = Path.Combine(data, n);
                if (!File.Exists(path)) path = Path.Combine(data, "Resources", n);
                if (!File.Exists(path)) throw new InvalidDataException();
                return stores[n] = new UnityDisk(path);
            }
        }

        UnityFile Open(string name)
        {
            string n = name.Replace('\\', '/'); n = n.Substring(n.LastIndexOf('/') + 1);
            lock (files)
            {
                UnityFile f;
                if (!files.TryGetValue(n, out f)) files[n] = f = new UnityFile(n, Store(n));
                return f;
            }
        }

        UnityFile Other(UnityFile from, UnityRef r)
        {
            if (r.File == 0) return from;
            if (r.File < 0) return Open(Extra2(r).Key);
            if ( r.File > from.Others.Length) throw new InvalidDataException();
            return Open(from.Others[r.File - 1]);
        }

        static bool Broken(Exception e)
        {
            return e is InvalidDataException || e is IOException || e is IndexOutOfRangeException || e is ArgumentException || e is OverflowException || e is KeyNotFoundException || e is UnauthorizedAccessException || e is NullReferenceException;
        }

        // ---- what stands where ----

        class Node
        {
            public long Id, Thing, FatherId; public string Name = ""; public bool Active = true, Detail; public double[] Q, T, S; public long[] KidIds;
            public Node Father; public List<Node> Kids = new List<Node>(); public Drawn Draw; public int Count, Details;
        }
        class Drawn { public long Id; public bool On; public UnityRef[] Materials; public int First, Pieces; public long Batch; public UnityRef Mesh; public long[] Bones; }

        static Node ReadPlace(long id, UnityReader r)
        {
            var n = new Node { Id = id, Thing = r.Ref().Id, Q = new double[4], T = new double[3], S = new double[3] };
            for (int i = 0; i < 4; i++) n.Q[i] = r.F();
            for (int i = 0; i < 3; i++) n.T[i] = r.F();
            for (int i = 0; i < 3; i++) n.S[i] = r.F();
            n.KidIds = new long[r.Count(12)]; for (int i = 0; i < n.KidIds.Length; i++) n.KidIds[i] = r.Ref().Id;
            n.FatherId = r.Ref().Id;
            return n;
        }

        static long[] ReadThing(UnityReader r, out string name, out bool active)
        {
            var c = new long[r.Count(12)]; for (int i = 0; i < c.Length; i++) c[i] = r.Ref().Id;
            r.I(); name = r.S(); r.P += 2; active = r.B() != 0;
            return c;
        }

        static Drawn ReadDraw(long id, UnityReader r, bool skin, out long thing)
        {
            thing = r.Ref().Id;
            var d = new Drawn { Id = id, On = r.B() != 0 }; r.P += 11 + 12 + 32;
            d.Materials = new UnityRef[r.Count(12)]; for (int i = 0; i < d.Materials.Length; i++) d.Materials[i] = r.Ref();
            d.First = r.B() | r.B() << 8; d.Pieces = r.B() | r.B() << 8; d.Batch = r.Ref().Id;
            if (!skin) return d;
            r.P += 24 + 4 + 4 + 4 + 4;
            d.Mesh = r.Ref(); d.Bones = new long[r.Count(12)]; for (int i = 0; i < d.Bones.Length; i++) d.Bones[i] = r.Ref().Id;
            return d;
        }

        // Things have versions for different distances. Near: drawn close by; Far: only further away.
        static void ReadDetail(UnityReader r, out long thing, out long[] near, out long[] far)
        {
            thing = r.Ref().Id; r.P += 12 + 4 + 4 + 4;
            var levels = new List<long[]>();
            for (int n = r.Count(12); n > 0; n--) { r.P += 8; var ids = new long[r.Count(12)]; for (int i = 0; i < ids.Length; i++) ids[i] = r.Ref().Id; levels.Add(ids); }
            var first = levels.FirstOrDefault(l => l.Length > 0) ?? new long[0];
            near = first; far = levels.SelectMany(l => l).Except(first).ToArray();
        }

        static Matrix3D Local(Node n)
        {
            double x = n.Q[0], y = n.Q[1], z = n.Q[2], w = n.Q[3], a = n.S[0], b = n.S[1], c = n.S[2];
            return new Matrix3D(
                a * (1 - 2 * (y * y + z * z)), a * 2 * (x * y + z * w), a * 2 * (x * z - y * w), 0,
                b * 2 * (x * y - z * w), b * (1 - 2 * (x * x + z * z)), b * 2 * (y * z + x * w), 0,
                c * 2 * (x * z + y * w), c * 2 * (y * z - x * w), c * (1 - 2 * (x * x + y * y)), 0,
                n.T[0], n.T[1], n.T[2], 1);
        }

        static Matrix3D World(Node n) { var m = Local(n); for (int i = 0; (n = n.Father) != null; i++) { if (i > 200) throw new InvalidDataException(); m = m * Local(n); } return m; }

        // Moves a thing from where it stands in the map to the middle, upright, and facing the way it was made; its size stays.
        static Matrix3D Straight(Matrix3D w)
        {
            double[] l = { Math.Sqrt(w.M11 * w.M11 + w.M12 * w.M12 + w.M13 * w.M13), Math.Sqrt(w.M21 * w.M21 + w.M22 * w.M22 + w.M23 * w.M23), Math.Sqrt(w.M31 * w.M31 + w.M32 * w.M32 + w.M33 * w.M33) };
            if (!w.HasInverse || l.Any(v => v < 1e-9)) return Matrix3D.Identity;
            double x = w.M12 / l[0], y = w.M22 / l[1], z = w.M32 / l[2], ax = Math.Abs(x), ay = Math.Abs(y), az = Math.Abs(z);
            Matrix3D c;
            if (ay >= ax && ay >= az) c = y >= 0 ? new Matrix3D(l[0], 0, 0, 0, 0, l[1], 0, 0, 0, 0, l[2], 0, 0, 0, 0, 1) : new Matrix3D(l[0], 0, 0, 0, 0, -l[1], 0, 0, 0, 0, -l[2], 0, 0, 0, 0, 1);
            else if (az >= ax) c = z >= 0 ? new Matrix3D(l[0], 0, 0, 0, 0, 0, -l[1], 0, 0, l[2], 0, 0, 0, 0, 0, 1) : new Matrix3D(l[0], 0, 0, 0, 0, 0, l[1], 0, 0, -l[2], 0, 0, 0, 0, 0, 1);
            else c = x >= 0 ? new Matrix3D(0, l[0], 0, 0, -l[1], 0, 0, 0, 0, 0, l[2], 0, 0, 0, 0, 1) : new Matrix3D(0, -l[0], 0, 0, l[1], 0, 0, 0, 0, 0, l[2], 0, 0, 0, 0, 1);
            w.Invert();
            return w * c;
        }

        // ---- the list ----

        class Found { public string File, Name, Key, Place; public long Id; public bool Alone, Prefab, Piece; public string Deck = "", Worn, Folder; public string[] Looks = new string[0]; public double Uneven; public int Order; public HashSet<string> Places = new HashSet<string>(); }

        static readonly Regex Number = new Regex(@"(\s*\(\d+\)|\(Clone\)|\(MOW\)|_RPL)+\s*$", RegexOptions.IgnoreCase);
        static readonly Regex Hidden = new Regex(@"ghost|collider|collision|blocker|blockout|whitebox|skybox|sky_?dome|^PFX|_PFX|\bFX_|^GrassPile|particle|shadow_?(caster|proxy)|occlu|navmesh|trigger|waypoint|grid_?overlay|naked|nude|topless|minimap|cubemap|^Flag_\d+tris|MeshBaker|bakedClone|HEAD_DISC|^Grass ?Patch$|^output\d+_", RegexOptions.IgnoreCase);
        static readonly Regex Plants = new Regex(@"plant(s|_|$)|tree|bush|flower|hedge|grass|weed|_desktop|palm|fern|shrub|willow|oak_|daisy|lavend|topiary|sapling|clover|bamboo|leaf|leaves|ivy|petnuia|petunia|prefab_(terrain|grey|flower)", RegexOptions.IgnoreCase);
        static readonly Regex People = new Regex(@"_highpoly$|^Man_?\d+|^Woman_?\d+|Interior_(Wo)?Man$|soldier\d?$", RegexOptions.IgnoreCase);
        static readonly Regex Vehicles = new Regex(@"(^|_)(car|van|truck|lorry|trailer|tractor|caravan|coach|bus|boat|aeroplane|airplane|helicopter|bike|bicycle|motorbike|quad|suv|minibus)(_|\d|$)|^RealisticCar", RegexOptions.IgnoreCase);

        static readonly Regex Plain = new Regex(@"^(GameObject|Mesh|LOD_?\d|default|polySurface\d*|pCube\d*|Group\d*|(Cube|Plane|Cylinder|Sphere|Circle|Object|Low|Box\d*|Line\d*|Curve|screws|Main)([._]\d+)?|[a-z]{1,2}\d*)$", RegexOptions.IgnoreCase);

        static readonly Regex Loose = new Regex(@"^(polySurface|nurbsToPoly|pCylinder|pCone|pCube|pPlane|pSphere|pTorus|group|block_)\d*", RegexOptions.IgnoreCase);
        static readonly Regex Useless = new Regex(@"^Cursor |Error_Cube|_BASE_RIG:|^Quad( |$)|HeatHaze|^Cloud Plane|^water\d+$|^shadow caster$|^(Outter_|Base )?Terrain|^UFO_terrain$|^Pass\d$|^Clouds$|^Void$|^Exit(_Points\w*)?$|_Del(ete)?(_V\d+)?$|^polySurface\d+Shape$|^Waves \(|^TD_|^PF_InteractionPoint", RegexOptions.IgnoreCase);

        static readonly Regex Deck = new Regex(@"^Deck_?(\d)_Mesh$", RegexOptions.IgnoreCase);   // cutting decks of which a mower wears one

        // Of a lamp that is on and off, and a belt that is open and closed, one is enough.
        static bool Twin(string name, IEnumerable<string> others)
        {
            string other = Regex.Replace(Regex.Replace(name, "(?<=_)ON(?=_M$|$)", "OFF"), "Closed(?=_M$|$)", "Open");
            return other != name && others.Any(o => o.Replace("SeatrBelt", "SeatBelt").Equals(other, StringComparison.OrdinalIgnoreCase));
        }

        static string Clean(string name) { return Regex.Replace(Number.Replace(name, "").Trim(), @"[\x00-\x1f/\\:*?""<>|]+", "-"); }

        // "UK_CountryCottage01" -> "Country Cottage 01"
        static string Nice(string scene)
        {
            string n = Regex.Replace(scene.Substring(scene.LastIndexOf('/') + 1), @"\.unity$", "");
            n = Regex.Replace(n, @"^(DLC_)?(UK_)?", "");
            n = Regex.Replace(n.Replace('_', ' '), @"(?<=[a-z])(?=[A-Z0-9])|(?<=[A-Z])(?=[A-Z][a-z])", " ");
            return Regex.Replace(n, @"\s+", " ").Trim();
        }

        public List<ModelEntry> Scan(string folder, List<Source> sources, CancellationToken cancel)
        {
            root = folder; data = null;
            foreach (string d in new[] { folder.TrimEnd('\\') }.Concat(Directory.GetDirectories(folder, "*_Data"))) if (File.Exists(Path.Combine(d, "globalgamemanagers"))) { data = d; break; }
            if (data == null) return new List<ModelEntry>();
            campus = Path.GetFileName(data).Equals("TPC_Data", StringComparison.OrdinalIgnoreCase);
            twoPoint = campus || Path.GetFileName(data).Equals("TPH_Data", StringComparison.OrdinalIgnoreCase);
            var source = Source.Folder(root); sources.Add(source);

            var packs = Directory.Exists(Path.Combine(data, "StreamingAssets")) ? Directory.GetFiles(Path.Combine(data, "StreamingAssets"), "*.bundle", SearchOption.AllDirectories) : new string[0];
            if (campus && Directory.Exists(Path.Combine(root, "DLCs"))) packs = packs.Concat(Directory.GetFiles(Path.Combine(root, "DLCs"), "*.bundle", SearchOption.AllDirectories)).ToArray();
            var starts = new List<string[]>();   // file, place, path
            Parallel.ForEach(packs, new ParallelOptions { CancellationToken = cancel, MaxDegreeOfParallelism = 4 }, p =>
            {
                try
                {
                    var b = new UnityBundle(p);
                    lock (stores)
                    {
                        bundles[p] = b;
                        foreach (string f in b.Files.Keys) { inside[f] = p; if (!f.Contains(".")) starts.Add(new[] { f, campus ? Level(Path.GetFileName(p)) : "", p }); }
                    }
                }
                catch (Exception e) { if (!Broken(e)) throw; }
            });
            starts = starts.OrderBy(s => s[2], StringComparer.OrdinalIgnoreCase).ToList();
            var scenes = new string[0];
            try { var g = Open("globalgamemanagers"); long id = g.Ids[Array.IndexOf(g.Kinds, (byte)SettingsKind)]; var r = g.Get(id, SettingsKind); scenes = new string[r.Count(4)]; for (int i = 0; i < scenes.Length; i++) scenes[i] = r.S(); }
            catch (Exception e) { if (!Broken(e)) throw; }
            for (int i = 0; i < 1000; i++) if (File.Exists(Path.Combine(data, "level" + i))) starts.Add(new[] { "level" + i, i < scenes.Length && !string.IsNullOrEmpty(scenes[i]) ? Nice(scenes[i]) : "Level " + i, Path.Combine(data, "level" + i) });
            foreach (string f in new[] { "resources.assets" }.Concat(Enumerable.Range(0, 200).Select(i => "sharedassets" + i + ".assets")))
                if (File.Exists(Path.Combine(data, f))) starts.Add(new[] { f, "Other", Path.Combine(data, f) });

            var found = new List<Found>[starts.Count];
            Parallel.For(0, starts.Count, new ParallelOptions { CancellationToken = cancel, MaxDegreeOfParallelism = Math.Max(2, Math.Min(6, Environment.ProcessorCount)) }, i =>
            {
                var list = new List<Found>();
                try { if (!campus || starts[i][1] != "Other" || !Unwanted(Path.GetFileName(starts[i][2]))) Search(Open(starts[i][0]), starts[i][1], starts[i][2], i, list, cancel); }
                catch (Exception e) { if (!Broken(e)) throw; }
                found[i] = list;
            });
            if (campus && found.Length > 0)
                try { Students(starts, found[0], cancel); }
                catch (Exception e) { if (!Broken(e)) throw; }
            foreach (var b in bundles.Values) b.Forget();

            // A car's door needs no row of its own where the car is listed, not even if it also stands somewhere by itself.
            var pieces = new HashSet<string>(found.SelectMany(x => x).Where(f => f.Piece).Select(f => f.Key));
            var best = new Dictionary<string, Found>();
            foreach (var f in found.SelectMany(x => x))
            {
                if (f.Piece || pieces.Contains(f.Key)) continue;
                Found old;
                if (!best.TryGetValue(f.Key, out old)) { best[f.Key] = f; f.Places.Add(f.Place); }
                else
                {
                    old.Places.Add(f.Place);
                    if (campus && f.Worn == null) { if (Rank(f) < Rank(old)) { f.Places.UnionWith(old.Places); best[f.Key] = f; } continue; }
                    if (f.Uneven < old.Uneven - 0.01 && !old.Prefab) { old.File = f.File; old.Id = f.Id; old.Alone = f.Alone; old.Uneven = f.Uneven; old.Order = f.Order; }
                }
            }
            var entries = new List<ModelEntry>();
            foreach (var same in best.Values.Select(f => new { f, Folder = Where(f) }).GroupBy(x => x.Folder + "/" + x.f.Name, StringComparer.OrdinalIgnoreCase))
            {
                int n = 0; var all = same.ToList(); var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var x in all)
                {
                    // Where only the materials differ they say which is which: "I_Wall_Blank_A_V1 - Toilet".
                    string more = twoPoint && all.Count > 1 && x.f.Worn == null ? x.f.Looks.Where(l => l != "" && l != "Lit" && !all.All(o => o.f.Looks.Contains(l))).Select(l => Difference(x.f.Name, l)).FirstOrDefault(l => l != "") ?? "" : "";
                    if (more != "" && !taken.Add(more)) more = "";
                    string path = starts[x.f.Order][2].Substring(root.Length).Replace('\\', '/');
                    if (!source.Files.ContainsKey(path)) source.Add(path);
                    entries.Add(new ModelEntry { File = source.Files[path], Item = x.f.Worn != null ? x.f.File + "|worn|" + x.f.Worn : x.f.File + "|" + x.f.Id + (x.f.Alone ? "|" : x.f.Deck != "" ? "|" + x.f.Deck : ""), Name = more != "" ? x.f.Name + " - " + more : ++n == 1 ? x.f.Name : x.f.Name + " (" + n + ")", Folder = x.Folder });
                }
            }
            return entries;
        }

        // Of a thing that is there under several names the best one: ready made rather than in a map, and the shortest.
        static int Rank(Found f) { return (f.Prefab ? 0 : 10000) + (f.Alone ? 5000 : 0) + (f.Name.StartsWith("A_") ? 0 : 1000) + f.Name.Length; }

        string Where(Found f)
        {
            if (twoPoint) return Ward(f);
            if (f.Prefab) return f.Place;
            if (People.IsMatch(f.Name)) return "People";
            if (Vehicles.IsMatch(f.Name)) return "Vehicles";
            if (Plants.IsMatch(f.Name)) return "Plants";
            var maps = f.Places.Where(p => p != "Other").ToList();
            return maps.Count == 0 ? "Other" : maps.Count > 2 ? "Maps/In several maps" : "Maps/" + maps[0];
        }

        // In Two Point Hospital names start with what a thing is for: RI_ stands in a room, A_LS_ in the landscape.
        static string Ward(Found f)
        {
            string n = f.Name;
            if (f.Folder != null) return f.Folder;
            if (Regex.IsMatch(n, "^(BASE_RIG-)?(CHR_|Head_)|_Head_BS_|^MONOBEAST|^CUBISM", RegexOptions.IgnoreCase)) return "Characters";
            if (f.Places.All(p => p.StartsWith("Metagame"))) return "County map";
            if (Regex.IsMatch(n, "^(RI|P_CS)_|^A_Machine", RegexOptions.IgnoreCase)) return "Room items";
            if (Regex.IsMatch(n, "^(\\d_|I_|A_)?(Room_)?(Wall|Corner|Scaffolding|Floor)_|^D_(Outer|Inner)|(^|_)Doors?(_|$)|^(Internal|External|General)[ _]Door|^(Rec|Cafe)_|^Floor tile|_Window_", RegexOptions.IgnoreCase)) return "Walls, doors and floors";
            if (!Regex.IsMatch(n, "Pav|Road|Cable_Car|Sign|Park|Station|Gate|Landing|Shelter|Bay_|Platform|Lift|Advert", RegexOptions.IgnoreCase) && Regex.IsMatch(n, "(^|_)(cars?|van|truck|lorry|trailer|tractor|bus|boat|helicopter|ambulance|jeep|rover|rowboat|yacht|snow_?mobile)(_|\\d|$)", RegexOptions.IgnoreCase)) return "Vehicles";
            if (Regex.IsMatch(n, "(^|_)(trees?|bush(es)?|hedges?|plants?|flowers?|palms?|ferns?|shrubs?|grass|crops|cactus|cacti)(_|\\d|$)", RegexOptions.IgnoreCase)) return "Plants";
            if (Regex.IsMatch(n, "^A_(Prop|Festive|DB|Set|Administration)_|^A_Emergency|^Award_|_Outdoor$", RegexOptions.IgnoreCase)) return "Props";
            if (Regex.IsMatch(n, "^A_(Meta_)?Map_|^Meta_", RegexOptions.IgnoreCase)) return "County map";
            if (Regex.IsMatch(n, "^A_(LS|ST|RD|DC|DR|Grid|Alien|Tropical|Metro|Water|SP)_", RegexOptions.IgnoreCase)) return "Outdoors";
            var maps = f.Places.Where(p => p != "Other").ToList();
            if (maps.Count == 0 && n.StartsWith("A_")) return "Outdoors";
            return maps.Count == 0 ? "Other" : maps.Count > 2 ? "Maps/In several maps" : "Maps/" + Regex.Replace(maps[0], "^Scene ", "");
        }

        // Finds the things in one file that are worth listing.
        void Search(UnityFile file, string place, string path, int order, List<Found> list, CancellationToken cancel)
        {
            if (!file.Kinds.Any(k => k == RendererKind || k == SkinKind)) return;
            var nodes = new Dictionary<long, Node>(); var names = new Dictionary<long, KeyValuePair<string, bool>>(); var draws = new Dictionary<long, Drawn>();
            var shapes = new Dictionary<long, UnityRef>(); var far = new HashSet<long>(); var detail = new HashSet<long>();
            file.Each(k => k == ThingKind || k == PlaceKind || k == RendererKind || k == SkinKind || k == FilterKind || k == DetailKind || k == 224, cancel, (id, kind, r) =>
            {
                long thing;
                if (kind == PlaceKind || kind == 224) nodes[id] = ReadPlace(id, r);
                else if (kind == ThingKind) { string n; bool a; ReadThing(r, out n, out a); names[id] = new KeyValuePair<string, bool>(n, a); }
                else if (kind == FilterKind) { thing = r.Ref().Id; shapes[thing] = r.Ref(); }
                else if (kind == DetailKind) { long[] near, away; ReadDetail(r, out thing, out near, out away); detail.Add(thing); foreach (long d in away) far.Add(d); }
                else { var d = ReadDraw(id, r, kind == SkinKind, out thing); draws[thing] = d; }
            });
            var tops = new List<Node>();
            foreach (var n in nodes.Values)
            {
                KeyValuePair<string, bool> name; Drawn d; UnityRef shape;
                if (names.TryGetValue(n.Thing, out name)) { n.Name = name.Key; n.Active = name.Value; }
                n.Detail = detail.Contains(n.Thing);
                if (draws.TryGetValue(n.Thing, out d) && d.On && !far.Contains(d.Id))
                {
                    if (d.Bones == null && shapes.TryGetValue(n.Thing, out shape)) d.Mesh = shape;
                    if (d.Mesh.Id != 0 && d.Materials.Length > 0) n.Draw = d;
                }
                Node father;
                if (n.FatherId != 0 && nodes.TryGetValue(n.FatherId, out father)) { n.Father = father; father.Kids.Add(n); } else tops.Add(n);
            }
            foreach (var n in tops) Tally(n, 0);
            bool prefabs = place == "";
            if (prefabs)
            {
                string pack = Path.GetFileName(path);
                foreach (var n in tops)
                {
                    if (n.Count == 0 || Hidden.IsMatch(n.Name)) continue;
                    int had = list.Count;
                    Add(file, n, false, pack.StartsWith("player", StringComparison.OrdinalIgnoreCase) ? "People" : "Machines", order, true, list);
                    if (list.Count == had) continue;
                    var decks = nodes.Values.Where(x => x.Father != null && x.Active && x.Count > 0 && Deck.IsMatch(x.Name)).GroupBy(x => x.Father).Where(g => g.Count() > 1 && Under(g.Key, n)).SelectMany(g => g).Select(x => Deck.Match(x.Name).Groups[1].Value).Distinct().OrderBy(x => x).ToList();
                    var one = list[had];
                    if (decks.Count > 1) list.RemoveAt(had);
                    if (decks.Count > 1) foreach (string d in decks) list.Add(new Found { File = one.File, Id = one.Id, Name = one.Name + " - deck " + d, Key = one.Key + "|" + d, Place = one.Place, Order = one.Order, Prefab = true, Deck = d });
                }
                return;
            }
            if (twoPoint && place == "Other")   // each is a thing by itself
            {
                if (campus)
                {
                    string pack = Path.GetFileName(path).ToLowerInvariant(); var paths = Contents(file);
                    Func<Node, List<string>> shapesOf = null; shapesOf = n => { var l = n.Kids.SelectMany(shapesOf).ToList(); if (n.Draw != null) l.Add(n.Draw.Mesh.File + "." + n.Draw.Mesh.Id); return l; };
                    Func<Node, string> outline = n => string.Join(";", shapesOf(n).OrderBy(x => x, StringComparer.Ordinal));
                    Func<Node, bool> raw = n => { string from; return paths.TryGetValue(n.Thing, out from) && from.EndsWith(".fbx", StringComparison.OrdinalIgnoreCase); };
                    var ready = new HashSet<string>(tops.Where(n => n.Count > 0 && !raw(n)).Select(outline));
                    foreach (var n in tops)
                    {
                        string from; if (n.Count == 0 || !paths.TryGetValue(n.Thing, out from)) from = "";
                        if (n.Count > 0 && raw(n) && ready.Contains(outline(n))) continue;   // the same shape is there finished, with its materials
                        if (n.Count == 0 || Hidden.IsMatch(n.Name) || Useless.IsMatch(n.Name) || Regex.IsMatch(from, "/Modular/|/Debug_Assets/|/Rigs?/|/Terrain/Prefabs|/Test")) continue;
                        if (pack.StartsWith("character-shared") && !from.Contains("/Unique/")) continue;
                        int had = list.Count; Add(file, n, false, place, order, false, list);
                        if (list.Count > had) { list[had].Prefab = true; list[had].Folder = CampusFolder(pack, from, n.Name); }
                    }
                    return;
                }
                var dressed = Wardrobe(file, nodes, order, list, cancel);
                foreach (var n in tops) if (n.Count > 0 && !dressed.Contains(n.Id) && !Hidden.IsMatch(n.Name) && !Useless.IsMatch(n.Name) && !(n.Name.StartsWith("CHR_") && Bare.IsMatch(n.Name))) Add(file, n, false, place, order, false, list);
                return;
            }
            // A group that is there several times over was made as one thing.
            var often = new Dictionary<string, int>();
            foreach (var n in nodes.Values) if (n.Draw == null && !n.Detail && n.Count > 1) { string k = Clean(n.Name) + "|" + n.Count; int c; often.TryGetValue(k, out c); often[k] = c + 1; }
            foreach (var n in tops) Walk(file, n, place, order, often, false, list, 0);
            if (campus) list.RemoveAll(f => !f.Name.StartsWith("A_") || f.Name.StartsWith("A_VFX") || f.Name.Contains("_Level_Edg"));   // the rest are pieces of things that are ready made elsewhere
        }

        static bool Under(Node n, Node top) { for (int i = 0; n != null && i < 200; i++, n = n.Father) if (n == top) return true; return false; }

        static void Tally(Node n, int depth)
        {
            if (depth > 200) throw new InvalidDataException();
            n.Count = n.Draw != null ? 1 : 0; n.Details = n.Detail ? 1 : 0;
            foreach (var k in n.Kids) { Tally(k, depth + 1); if (k.Active && !Hidden.IsMatch(k.Name)) n.Count += k.Count; n.Details += k.Details; }
        }

        void Walk(UnityFile file, Node n, string place, int order, Dictionary<string, int> often, bool within, List<Found> list, int depth)
        {
            if (n.Count == 0 && n.Active) { bool any = false; foreach (var k in n.Kids) any |= k.Count > 0; if (!any) return; }
            if (Hidden.IsMatch(n.Name)) return;
            if (n.Detail) { Add(file, n, false, place, order, false, list); return; }
            if (twoPoint && (Useless.IsMatch(n.Name) || Bare.IsMatch(n.Name) && n.Name.Contains("CHR_"))) return;
            if (twoPoint && place.StartsWith("Metagame"))   // the county is made of thousands of nameless pieces: a town is one thing
            {
                if (n.Draw != null && Loose.IsMatch(Clean(n.Name))) return;
                if (n.Draw == null && n.Kids.Count(k => k.Draw != null && Loose.IsMatch(Clean(k.Name))) > 1) { Add(file, n, false, place, order, false, list); return; }
            }
            if (n.Draw != null)
            {
                if (n.Details == 0 || n.Count == 1) { Add(file, n, false, place, order, false, list, within); return; }
                Add(file, n, true, place, order, false, list, within);
            }
            else if (!within && n.Father != null && n.Count > 1 && n.Count <= 600 && Whole(file, n, often))
            {
                Add(file, n, false, place, order, false, list);
                within = true;   // of what is in it only things that are complete by themselves are listed as well
            }
            foreach (var k in n.Kids) Walk(file, k, place, order, often, within, list, depth + 1);
        }

        // Whether a group is one thing (a car and its doors) and not just several that were put together (a row of trees).
        bool Whole(UnityFile file, Node n, Dictionary<string, int> often)
        {
            string name = Clean(n.Name); int times;
            if (Regex.IsMatch(name, @"^(GameObject|Group|New|Root|Props?|Misc|Scenery|Terrain|Buildings?|Obstacles?|Boundaries|Lighting|Static|Dynamic)$", RegexOptions.IgnoreCase)) return false;
            bool one = often.TryGetValue(name + "|" + n.Count, out times) && times >= 3 && n.Count <= 80;
            if (!one)
            {
                int alike = 0, all = 0;
                foreach (var k in n.Kids.Where(k => k.Count > 0 && k.Active)) { all++; string c = Clean(k.Name); if (Alike(name, c) || Plain.IsMatch(c) || Regex.IsMatch(c, @"\.\d{3}$")) alike++; }
                one = all > 0 && alike * 2 >= all;
            }
            if (!one) return false;
            double[] box = { 1e9, 1e9, 1e9, -1e9, -1e9, -1e9 };
            Spread(file, n, box, 0);
            return Math.Max(box[3] - box[0], box[5] - box[2]) < 60;
        }

        static bool Alike(string a, string b)
        {
            string[] x = a.Split('_', ' '), y = b.Split('_', ' '); int n = 0;
            while (n < x.Length && n < y.Length && x[n].Equals(y[n], StringComparison.OrdinalIgnoreCase)) n++;
            return n >= 2 || (n == 1 && x[0].Length >= 5);
        }

        void Spread(UnityFile file, Node n, double[] box, int depth)
        {
            if (n.Draw != null)
            {
                Matrix3D m = World(n); var s = Size(file, n.Draw);
                if (n.Draw.Pieces > 0) m = Matrix3D.Identity;
                foreach (var p in s.Used(n.Draw))
                    for (int c = 0; c < 8; c++)
                    {
                        var q = m.Transform(new Point3D(p.Box[0] + ((c & 1) * 2 - 1) * p.Box[3], p.Box[1] + ((c & 2) - 1) * p.Box[4], p.Box[2] + ((c & 4) / 2 - 1) * p.Box[5]));
                        box[0] = Math.Min(box[0], q.X); box[1] = Math.Min(box[1], q.Y); box[2] = Math.Min(box[2], q.Z); box[3] = Math.Max(box[3], q.X); box[4] = Math.Max(box[4], q.Y); box[5] = Math.Max(box[5], q.Z);
                    }
            }
            foreach (var k in n.Kids) if (k.Count > 0 && k.Active) Spread(file, k, box, depth + 1);
        }

        class Measure
        {
            public string Name = ""; public UnityPiece[] Pieces = new UnityPiece[0]; public bool Plain;
            public IEnumerable<UnityPiece> Used(Drawn d) { return d.Pieces > 0 ? Pieces.Skip(d.First).Take(d.Pieces) : Pieces; }
        }

        // How large the pieces of a shape are, without unpacking it.
        Measure Size(UnityFile file, Drawn d)
        {
            string key = (d.Mesh.File == 0 ? file.Name : d.Mesh.File <= file.Others.Length && d.Mesh.File > 0 ? file.Others[d.Mesh.File - 1] : "") + "|" + d.Mesh.Id;
            Measure m;
            lock (measures) if (measures.TryGetValue(key, out m)) return m;
            m = new Measure();
            try
            {
                var f = Other(file, d.Mesh);
                m.Plain = f.Name.StartsWith("unity default", StringComparison.OrdinalIgnoreCase);
                try { m.Pieces = UnityMesh.Head(f.Get(d.Mesh.Id, MeshKind, 4096), out m.Name); }
                catch (InvalidDataException) { m.Pieces = UnityMesh.Head(f.Get(d.Mesh.Id, MeshKind), out m.Name); }
            }
            catch (Exception e) { if (!Broken(e)) throw; }
            lock (measures) measures[key] = m;
            return m;
        }

        void Add(UnityFile file, Node n, bool alone, string place, int order, bool prefab, List<Found> list, bool piece = false)
        {
            string name = Clean(n.Name);
            var parts = new List<string>(); var seen = new List<string>(); long corners = 0; bool plain = true, blank = true;
            Action<Node, int> take = null;
            take = (k, depth) =>
            {
                if (k.Draw != null)
                {
                    var s = Size(file, k.Draw); int c = 0; uint v = 0, i = 0;
                    foreach (var p in s.Used(k.Draw)) { v += p.Vertices; i += p.Indices; c++; }
                    if (i > 0)
                    {
                        plain &= s.Plain; corners += i;
                        var looks = k.Draw.Materials.Take(Math.Max(1, c)).Select(m => MaterialName(file, m)).ToArray();
                        blank &= looks.All(m => m == "" || m == "Default-Material" || campus && (!m.StartsWith("M_") || m.Contains("Whitebox")) || m.StartsWith("T_Test_") || m.StartsWith("M_Gameplay"));
                        seen.AddRange(looks);
                        parts.Add(v + "." + i + "." + string.Join(",", looks));
                    }
                }
                if (!alone) foreach (var x in k.Kids) if (x.Active && !Hidden.IsMatch(x.Name)) take(x, depth + 1);
            };
            take(n, 0);
            if (corners < 6 || plain || blank) return;   // nothing, or only a box or ball that marks a place, or a shape nobody finished
            if (name == "" || Plain.IsMatch(name))
            {
                if (n.Father != null && Clean(n.Father.Name) != "") name = Clean(n.Father.Name) + " - " + (name == "" ? "part" : name);
            }
            name = Regex.Replace(name, @"_LOD_?0$", "", RegexOptions.IgnoreCase);
            parts.Sort(StringComparer.Ordinal);
            string key = (campus ? "" : name.ToLowerInvariant() + "|") + string.Join(";", parts);
            if (key.Length > 400) key = (campus ? "" : name.ToLowerInvariant() + "|") + Hash(key);
            Matrix3D w; try { w = World(n); } catch (InvalidDataException) { return; }
            double[] l = { new Vector3D(w.M11, w.M12, w.M13).Length, new Vector3D(w.M21, w.M22, w.M23).Length, new Vector3D(w.M31, w.M32, w.M33).Length };
            double uneven = l.Min() <= 0 ? 1e9 : l.Max() / l.Min() - 1;
            list.Add(new Found { File = file.Name, Id = n.Id, Alone = alone, Name = name, Key = prefab ? order + "|" + n.Id : key, Place = place, Uneven = uneven, Order = order, Prefab = prefab, Piece = piece, Looks = twoPoint ? seen.Distinct().ToArray() : new string[0] });
        }

        static string Hash(string s) { using (var h = System.Security.Cryptography.SHA256.Create()) return Convert.ToBase64String(h.ComputeHash(Encoding.UTF8.GetBytes(s))); }

        readonly Dictionary<string, string> titles = new Dictionary<string, string>();
        string MaterialName(UnityFile file, UnityRef r)
        {
            string key = (r.File == 0 ? file.Name : r.File <= file.Others.Length && r.File > 0 ? file.Others[r.File - 1] : "") + "|" + r.Id, name;
            lock (titles) if (titles.TryGetValue(key, out name)) return name;
            name = "";
            if (r.Id != 0) try { name = Other(file, r).Get(r.Id, MaterialKind, 512).S(); } catch (Exception e) { if (!Broken(e)) throw; }
            lock (titles) titles[key] = name;
            return name;
        }

        // ---- one model ----

        class Scene { public UnityFile File; public Dictionary<long, Node> Nodes = new Dictionary<long, Node>(); public Dictionary<long, long> Places = new Dictionary<long, long>(); public HashSet<long> Far = new HashSet<long>(); }

        // Reads a place, and those it hangs from.
        Node At(Scene s, long id)
        {
            Node n;
            if (s.Nodes.TryGetValue(id, out n)) return n;
            n = ReadPlace(id, s.File.Get(id, s.File.Kind(id) == 224 ? 224 : PlaceKind));
            s.Nodes[id] = n;
            if (n.FatherId != 0) { if (s.Nodes.Count > 500000) throw new InvalidDataException(); n.Father = At(s, n.FatherId); }
            return n;
        }

        void Fill(Scene s, Node n, bool alone, string deck, int depth)
        {
            if (depth > 200) throw new InvalidDataException();
            UnityRef mesh = new UnityRef(); bool filter = false;
            foreach (long c in ReadThing(s.File.Get(n.Thing, ThingKind), out n.Name, out n.Active))
            {
                int kind = s.File.Kind(c); long thing;
                if (kind == RendererKind || kind == SkinKind) n.Draw = ReadDraw(c, s.File.Get(c, kind), kind == SkinKind, out thing);
                else if (kind == FilterKind) { var r = s.File.Get(c, kind); r.Ref(); mesh = r.Ref(); filter = true; }
                else if (kind == DetailKind) { long[] near, far; ReadDetail(s.File.Get(c, kind), out thing, out near, out far); foreach (long x in far) s.Far.Add(x); }
            }
            if (n.Draw != null && n.Draw.Bones == null) { if (filter && mesh.Id != 0) n.Draw.Mesh = mesh; else n.Draw = null; }
            if (n.Draw != null && (!n.Draw.On || n.Draw.Mesh.Id == 0)) n.Draw = null;
            if (alone) return;
            foreach (long k in n.KidIds) { Node kid; try { kid = At(s, k); Fill(s, kid, false, deck, depth + 1); } catch (Exception e) { if (!Broken(e)) throw; continue; } if (kid.Active && !Hidden.IsMatch(kid.Name) && (deck == "" || !Deck.IsMatch(kid.Name) || Deck.Match(kid.Name).Groups[1].Value == deck)) n.Kids.Add(kid); }
            n.Kids.RemoveAll(k => Twin(k.Name, n.Kids.Select(x => x.Name).ToList()));
        }

        public ModelData Load(ModelEntry entry)
        {
            try
            {
                var item = entry.Item.Split('|');
                if (item.Length > 2 && item[1] == "worn") { var somebody = Dress(item[0], item[2]); somebody.Parts.RemoveAll(p => p.Faces.Count == 0); if (somebody.Parts.Count == 0) throw Bad(); return somebody; }
                var s = new Scene { File = Open(item[0]) };
                var top = At(s, long.Parse(item[1]));
                Fill(s, top, item.Length > 2 && item[2] == "", item.Length > 2 ? item[2] : "", 0);
                var model = new ModelData(); var parts = new Dictionary<string, Part>();
                Draw(s, top, model, parts);
                model.Parts.RemoveAll(p => p.Faces.Count == 0);
                if (model.Parts.Count == 0) throw Bad();
                return model;
            }
            catch (Exception e) { if (Broken(e) || e is FormatException) throw Bad(); throw; }
        }

        void Draw(Scene s, Node top, ModelData model, Dictionary<string, Part> parts)
        {
                // A shape that bones move stands the way the bones do, which hang beside it.
                var straight = Straight(World(top.Draw != null && top.Draw.Bones != null && top.Draw.Bones.Length > 0 && top.Father != null ? top.Father : top));
                if (top.Draw != null && top.Draw.Bones != null) straight = straight * OnFeet(s, top.Draw, straight);
                Action<Node> draw = null;
                draw = n =>
                {
                    if (n.Draw != null && !s.Far.Contains(n.Draw.Id))
                        try { Put(s, n, straight, model, parts); }
                        catch (Exception e) { if (!Broken(e)) throw; model.Missing++; }
                    foreach (var k in n.Kids) draw(k);
                };
                draw(top);
        }

        // Some people were made lying down. Where their head, feet and toes are tells how to put them upright.
        Matrix3D OnFeet(Scene s, Drawn d, Matrix3D straight)
        {
            Point3D? head = null, foot = null, toe = null;
            foreach (long b in d.Bones)
            {
                if (b == 0) continue;
                try
                {
                    var n = At(s, b); string name; bool active; ReadThing(s.File.Get(n.Thing, ThingKind), out name, out active);
                    if (!Regex.IsMatch(name, @"head$|(\bL|_L|left).*(foot|toe)|(foot|toe).*(_L|left)", RegexOptions.IgnoreCase) || Regex.IsMatch(name, "nub|end$", RegexOptions.IgnoreCase)) continue;
                    var p = (World(n) * straight).Transform(new Point3D());
                    if (Regex.IsMatch(name, "head$", RegexOptions.IgnoreCase)) head = head ?? p; else if (Regex.IsMatch(name, "toe", RegexOptions.IgnoreCase)) toe = toe ?? p; else foot = foot ?? p;
                }
                catch (Exception e) { if (!Broken(e)) throw; }
            }
            if (head == null || foot == null || toe == null) return Matrix3D.Identity;
            Vector3D up = head.Value - foot.Value, ahead = toe.Value - foot.Value;
            if (up.Length < 1e-6) return Matrix3D.Identity; up.Normalize();
            ahead -= Vector3D.DotProduct(ahead, up) * up; if (ahead.Length < 1e-6) return Matrix3D.Identity; ahead.Normalize();
            if (up.Y > 0.7 && ahead.Z > 0.5) return Matrix3D.Identity;
            var side = Vector3D.CrossProduct(up, ahead);
            return new Matrix3D(side.X, up.X, ahead.X, 0, side.Y, up.Y, ahead.Y, 0, side.Z, up.Z, ahead.Z, 0, 0, 0, 0, 1);
        }

        static bool Close(Matrix3D a, Matrix3D b)
        {
            return Math.Abs(a.M11 - b.M11) + Math.Abs(a.M12 - b.M12) + Math.Abs(a.M13 - b.M13) + Math.Abs(a.M21 - b.M21) + Math.Abs(a.M22 - b.M22) + Math.Abs(a.M23 - b.M23) + Math.Abs(a.M31 - b.M31) + Math.Abs(a.M32 - b.M32) + Math.Abs(a.M33 - b.M33)
                <= 0.01 * (Math.Abs(a.M11) + Math.Abs(a.M12) + Math.Abs(a.M13) + 1e-6) + 0.001 && (new Vector3D(a.OffsetX - b.OffsetX, a.OffsetY - b.OffsetY, a.OffsetZ - b.OffsetZ)).Length < 0.01;
        }

        UnityMesh Mesh(UnityFile f, long id)
        {
            string key = f.Name + "|" + id; WeakReference w; UnityMesh m;
            lock (meshes) if (meshes.TryGetValue(key, out w) && (m = (UnityMesh)w.Target) != null) return m;
            m = UnityMesh.Read(f.Get(id, MeshKind), (path, at, size) => Store(path).Read(at, size));
            lock (meshes) meshes[key] = new WeakReference(m);
            return m;
        }

        void Put(Scene s, Node n, Matrix3D straight, ModelData model, Dictionary<string, Part> parts)
        {
            var d = n.Draw; var mesh = Mesh(Other(s.File, d.Mesh), d.Mesh.Id);
            if (mesh.Points == null || mesh.Pieces.Length == 0) return;
            int first = d.Pieces > 0 ? d.First : 0, count = d.Pieces > 0 ? d.Pieces : mesh.Pieces.Length;
            Matrix3D m; Matrix3D[] bones = null;
            if (d.Pieces > 0) m = d.Batch == 0 ? Matrix3D.Identity : World(At(s, d.Batch));   // made part of one large shape, already where it stands
            else m = World(n);
            // People whose bones the game keeps elsewhere: their shape lies on its side, however the thing itself is turned.
            if (d.Bones != null && d.Bones.Length == 0 && mesh.Binds.Length > 10) { m = new Matrix3D(1, 0, 0, 0, 0, 0, -1, 0, 0, 1, 0, 0, 0, 0, 0, 1); straight = Matrix3D.Identity; }
            if (d.Bones != null && d.Bones.Length > 0 && mesh.Bones != null && mesh.Binds.Length > 0)
            {
                bones = new Matrix3D[mesh.Binds.Length];
                for (int i = 0; i < bones.Length; i++)
                {
                    bones[i] = m;
                    if (i < d.Bones.Length && d.Bones[i] != 0) try { bones[i] = mesh.Binds[i] * World(At(s, d.Bones[i])); } catch (Exception e) { if (!Broken(e)) throw; }
                    bones[i] = bones[i] * straight;
                }
                // Somebody who stands the way they were made, but for a bone or two the game sets right later.
                var usual = bones.OrderByDescending(b => bones.Count(o => Close(b, o))).First(); int odd = bones.Count(b => !Close(b, usual));
                if (odd > 0 && odd * 10 <= bones.Length) for (int i = 0; i < bones.Length; i++) if (!Close(bones[i], usual)) bones[i] = usual;
            }
            m = m * straight;
            var turned = m; turned.OffsetX = turned.OffsetY = turned.OffsetZ = 0;
            bool flip = (bones != null ? bones[0] : turned).Determinant < 0;
            if (turned.HasInverse) turned.Invert(); else turned = Matrix3D.Identity;
            for (int p = 0; p < count; p++)
            {
                if (first + p >= mesh.Pieces.Length) break;
                if (d.Materials.Length == 0) break;
                var look = LookFor(s.File, d.Materials[Math.Min(p, d.Materials.Length - 1)]);
                Part part;
                if (!parts.TryGetValue(look.Key, out part))
                {
                    string name = look.Name; for (int i = 2; model.Parts.Any(x => x.Material == name); i++) name = look.Name + "_" + i;
                    parts[look.Key] = part = new Part { Material = name, Image = look.Image, ImageName = look.ImageName, Color = look.Colour, Transparent = look.Transparent };
                    model.Parts.Add(part);
                }
                var corners = mesh.Triangles(first + p); var made = new Dictionary<int, int>();
                Func<int, int> corner = v =>
                {
                    int at;
                    if (made.TryGetValue(v, out at)) return at;
                    made[v] = at = part.Points.Count;
                    var point = new Point3D(mesh.Points[3 * v], mesh.Points[3 * v + 1], mesh.Points[3 * v + 2]);
                    var normal = mesh.Normals == null ? new Vector3D() : new Vector3D(mesh.Normals[3 * v], mesh.Normals[3 * v + 1], mesh.Normals[3 * v + 2]);
                    if (bones == null)
                    {
                        point = m.Transform(point);
                        normal = new Vector3D(normal.X * turned.M11 + normal.Y * turned.M12 + normal.Z * turned.M13, normal.X * turned.M21 + normal.Y * turned.M22 + normal.Z * turned.M23, normal.X * turned.M31 + normal.Y * turned.M32 + normal.Z * turned.M33);
                    }
                    else
                    {
                        double x = 0, y = 0, z = 0, sum = 0; var nn = new Vector3D();
                        for (int k = 0; k < 4; k++)
                        {
                            double w = mesh.Weights[4 * v + k]; int b = mesh.Bones[4 * v + k];
                            if (w <= 0 || b < 0 || b >= bones.Length) continue;
                            var q = bones[b].Transform(point); x += w * q.X; y += w * q.Y; z += w * q.Z; nn += w * bones[b].Transform(normal); sum += w;
                        }
                        point = sum > 0 ? new Point3D(x / sum, y / sum, z / sum) : m.Transform(point); normal = nn;
                    }
                    if (double.IsNaN(point.X + point.Y + point.Z) || double.IsInfinity(point.X + point.Y + point.Z)) throw new InvalidDataException();
                    if (normal.LengthSquared > 0) normal.Normalize();
                    // Unity counts the other way from left to right, and pictures from the bottom up.
                    part.Points.Add(new Point3D(-point.X, point.Y, point.Z)); part.Normals.Add(new Vector3D(-normal.X, normal.Y, normal.Z));
                    part.Uvs.Add(mesh.Uvs == null ? new Point() : new Point(mesh.Uvs[2 * v] * look.U[0] + look.U[2], 1 - (mesh.Uvs[2 * v + 1] * look.U[1] + look.U[3])));
                    return at;
                };
                for (int i = 0; i + 2 < corners.Length; i += 3)
                {
                    int a = corner(corners[i]), b = corner(corners[i + 1]), c = corner(corners[i + 2]);
                    if (a == b || b == c || a == c) continue;
                    if (mesh.Normals == null)
                    {
                        var flat = Vector3D.CrossProduct(part.Points[c] - part.Points[a], part.Points[b] - part.Points[a]); if (flip) flat = -flat;
                        if (flat.Length > 0) flat.Normalize();
                        part.Normals[a] = part.Normals[b] = part.Normals[c] = flat;
                    }
                    part.Faces.Add(flip ? new[] { a, b, c } : new[] { a, c, b });
                }
            }
        }

        // ---- materials ----

        class Look { public string Key, Name = "material", ImageName; public BitmapSource Image; public Color Colour = Color.FromRgb(0xC9, 0xCF, 0xCA); public bool Transparent; public double[] U = { 1, 1, 0, 0 }; }

        static readonly string[] ColourSlots = { "_MainTex", "_BaseMap", "_BaseColorMap", "_BaseColor", "_Albedo", "_AlbedoMap", "_Diffuse", "_BaseColour", "_Texture", "_Texture1", "_BaseColour1", "_Tex" };

        Look LookFor(UnityFile file, UnityRef r)
        {
            string key = "none"; UnityFile f = null;
            if (r.File < 0) { var dyed = Extra2(r); if (dyed.Key == "*") return ClothLook((int)dyed.Value); r.Id = dyed.Value; try { f = Open(dyed.Key); key = f.Name + "|" + r.Id; } catch (Exception e) { if (!Broken(e)) throw; } }
            else if (r.Id != 0) { try { f = Other(file, r); key = f.Name + "|" + r.Id; } catch (Exception e) { if (!Broken(e)) throw; } }
            Look look; WeakReference w;
            lock (looks) if (looks.TryGetValue(key, out w) && (look = (Look)w.Target) != null) return look;
            look = new Look { Key = key };
            if (f != null) try { ReadLook(f, r.Id, look); } catch (Exception e) { if (!Broken(e)) throw; }
            lock (looks) looks[key] = new WeakReference(look);
            return look;
        }

        // The name of a material's program, the numbers and pictures it takes, and how it says it is drawn.
        string Shader(UnityFile file, UnityRef r)
        {
            if (r.Id == 0) return "";
            UnityFile f = Other(file, r); string key = f.Name + "|" + r.Id, text;
            lock (shaders) if (shaders.TryGetValue(key, out text)) return text;
            var b = f.Get(r.Id, ShaderKind, 1 << 22).D;
            var said = new StringBuilder();
            string all = Encoding.GetEncoding(28591).GetString(b);
            foreach (Match m in Regex.Matches(all, @"_[A-Za-z]\w{2,60}(?=\x00|[^\w])")) if (said.Length < 200000 && Array.IndexOf(ColourSlots, m.Value) >= 0 | m.Value == "_Color" && said.ToString().IndexOf(m.Value + ";", StringComparison.Ordinal) < 0) said.Append(m.Value + ";");
            foreach (string tag in new[] { "RenderType", "RENDERTYPE", "QUEUE", "Queue" })
                for (int at = all.IndexOf(tag, StringComparison.Ordinal); at >= 0; at = all.IndexOf(tag, at + 1, StringComparison.Ordinal))
                {
                    int p = (at + tag.Length + 3) & ~3; if (p + 4 > b.Length) break;
                    int n = BitConverter.ToInt32(b, p); if (n > 2 && n < 40 && p + 4 + n <= b.Length) { said.Append(tag.ToUpperInvariant() + "=" + all.Substring(p + 4, n) + ";"); break; }
                }
            string name = ""; foreach (Match m in Regex.Matches(all.Substring(0, Math.Min(all.Length, 1 << 22)), @"[\x03-\x50]\x00\x00\x00([\w ]+(/[\w .\-()]+)+)")) { name = m.Groups[1].Value; break; }
            text = name + "|" + said;
            lock (shaders) shaders[key] = text;
            return text;
        }

        void ReadLook(UnityFile f, long id, Look look)
        {
            var r = f.Get(id, MaterialKind);
            look.Name = r.S(); if (look.Name == "") look.Name = "material";
            look.Name = Regex.Replace(look.Name, @"[^\w\-]+", "_");
            var shader = r.Ref(); string words = "";
            if (f.Old) words = r.S() + " ";
            else { for (int n = r.Count(4); n > 0; n--) words += r.S() + " "; for (int n = r.Count(4); n > 0; n--) r.S(); }
            r.I(); r.P += 2; r.Align(); int queue = r.I(); string tags = "";
            for (int n = r.Count(8); n > 0; n--) { string k = r.S(); tags += k + "=" + r.S() + ";"; }
            for (int n = r.Count(4); n > 0; n--) r.S();
            var pictures = new Dictionary<string, UnityRef>(); var shifts = new Dictionary<string, double[]>(); var numbers = new Dictionary<string, float>(); var colours = new Dictionary<string, float[]>();
            for (int n = r.Count(32); n > 0; n--) { string k = r.S(); var p = r.Ref(); var u = new double[] { r.F(), r.F(), r.F(), r.F() }; if (p.Id != 0) { pictures[k] = p; shifts[k] = u; } }
            if (!f.Old) for (int n = r.Count(8); n > 0; n--) { string k = r.S(); numbers[k] = r.I(); }
            for (int n = r.Count(8); n > 0; n--) { string k = r.S(); numbers[k] = r.F(); }
            for (int n = r.Count(20); n > 0; n--) { string k = r.S(); colours[k] = new[] { r.F(), r.F(), r.F(), r.F() }; }
            string program = ""; try { program = Shader(f, shader); } catch (Exception e) { if (!Broken(e)) throw; }

            bool cut = words.Contains("_ALPHATEST_ON") || tags.Contains("TransparentCutout") || (queue >= 2450 && queue < 2900)
                || (queue < 0 && Regex.IsMatch(program, "RENDERTYPE=(TransparentCutout|TreeLeaf|Grass)|QUEUE=AlphaTest", RegexOptions.IgnoreCase)) || (program.IndexOf("SpeedTree", StringComparison.OrdinalIgnoreCase) >= 0 && !words.Contains("GEOM_TYPE_BRANCH "));
            bool clear = !cut && (words.Contains("_ALPHABLEND_ON") || words.Contains("_ALPHAPREMULTIPLY_ON") || queue >= 2900 || tags.Contains("=Transparent;")
                || (queue < 0 && Regex.IsMatch(program, "RENDERTYPE=Transparent;|QUEUE=Transparent", RegexOptions.IgnoreCase)));
            Func<string, bool> uses = slot => program == "" || program.Contains(slot + ";");

            float[] tint; if (!uses("_Color") || !colours.TryGetValue("_Color", out tint)) tint = null;
            string use = ColourSlots.FirstOrDefault(s => pictures.ContainsKey(s) && uses(s)) ?? ColourSlots.FirstOrDefault(s => pictures.ContainsKey(s));
            Picture picture = null; string title = null;
            if (use != null)
            {
                look.U = shifts[use];
                try { picture = ReadPicture(Other(f, pictures[use]), pictures[use].Id, out title); } catch (Exception e) { if (!Broken(e)) throw; }
            }
            if (picture == null)
            {
                if (tint == null) foreach (string s in new[] { "_Color", "_BaseColor", "_BaseColour", "_Tint", "_TintColor", "_MainColor", "_AlbedoColor", "_GlassColor", "_Colour" }) if (colours.TryGetValue(s, out tint)) break;
                if (tint != null) look.Colour = Color.FromArgb(clear ? (byte)Math.Max(40, (int)Byte(tint[3])) : (byte)255, Byte(tint[0]), Byte(tint[1]), Byte(tint[2]));
                else if (clear) look.Colour = Color.FromArgb(90, 0x9F, 0xB4, 0xBC);
                look.Transparent = clear;
                return;
            }
            var px = picture.Pixels; string more = ""; float masks;
            if (campus && numbers.TryGetValue("_EnableTintMasks", out masks) && masks > 0)   // up to three more colours, where masks say so
            {
                more = "_dyed" + (id & 0xFFFF).ToString("x4"); var dye = new double[px.Length / 4, 3];
                var ground = tint ?? new[] { 1f, 1f, 1f, 1f }; for (int i = 0; i < dye.GetLength(0); i++) for (int c = 0; c < 3; c++) dye[i, c] = ground[2 - c];
                for (int k = 1; k < 4; k++)
                {
                    UnityRef at; float[] to; string unused; Picture mask = null; if (!pictures.TryGetValue("_TintMask" + k, out at) || !colours.TryGetValue("_TintColor" + k, out to)) continue;
                    try { mask = ReadPicture(Other(f, at), at.Id, out unused); } catch (Exception e) { if (!Broken(e)) throw; } if (mask == null) continue;
                    for (int y = 0; y < picture.Height; y++) for (int x = 0; x < picture.Width; x++)
                        {
                            double part = mask.Pixels[4 * ((int)((long)y * mask.Height / picture.Height) * mask.Width + (int)((long)x * mask.Width / picture.Width)) + 2] / 255.0;
                            if (part > 0) for (int c = 0; c < 3; c++) dye[y * picture.Width + x, c] += (to[2 - c] - dye[y * picture.Width + x, c]) * part;
                        }
                }
                for (int i = 0; i < px.Length; i++) if ((i & 3) != 3) px[i] = (byte)Math.Max(0, Math.Min(255, px[i] * dye[i / 4, i & 3]));
                if (tint != null) tint = new[] { 1f, 1f, 1f, tint[3] };
            }
            float limit; if (!numbers.TryGetValue("_Cutoff", out limit) || limit <= 0 || limit >= 1) limit = 0.33f;
            bool colour = tint != null && (tint[0] < 0.98f || tint[1] < 0.98f || tint[2] < 0.98f), thin = clear && tint != null && tint[3] < 0.98f, any = false;
            for (int i = 0; i < px.Length; i += 4)
            {
                if (colour) for (int c = 0; c < 3; c++) px[i + c] = (byte)Math.Min(255, px[i + c] * Math.Max(0, tint[2 - c]));
                if (cut) px[i + 3] = px[i + 3] < limit * 255 ? (byte)0 : (byte)255;
                else if (!clear) px[i + 3] = 255;
                else if (thin) px[i + 3] = (byte)(px[i + 3] * Math.Max(0.1f, tint[3]));
                any |= px[i + 3] < 255;
            }
            if (colour || thin) more += "_" + Byte(tint[0]).ToString("x2") + Byte(tint[1]).ToString("x2") + Byte(tint[2]).ToString("x2") + (thin ? Byte(tint[3]).ToString("x2") : "");
            if (any) more += cut ? "_cut" : "_clear";
            look.Image = Images.Make(picture.Width, picture.Height, px); look.Transparent = any;
            look.ImageName = Regex.Replace(title, @"[^\w\-]+", "_") + more + (pictures[use].Id & 0xFFFF).ToString("x4");
        }

        static byte Byte(float v) { return (byte)Math.Max(0, Math.Min(255, v * 255 + 0.5)); }

        Picture ReadPicture(UnityFile f, long id, out string name)
        {
            var r = f.Get(id, PictureKind);
            name = r.S(); r.I(); r.P += 2; r.Align();
            int w = r.I(), h = r.I(); r.I(); r.I(); int format = r.I(), steps = r.I(); r.P += 4; r.I(); r.I(); int shape = r.I();
            r.P += 24 + 4 + 4; r.Skip(1);
            int size = r.Count(1), at = r.P; r.P += size; r.Align();
            long offset = r.L(); int length = r.I(); string path = r.S();
            if (w < 1 || h < 1 || w > 16384 || h > 16384 || shape != 2) return null;
            Func<int, int, long> need = (x, y) => format == 10 || format == 26 ? (x + 3L) / 4 * ((y + 3) / 4) * 8 : format == 12 || format == 25 || format == 27 ? (x + 3L) / 4 * ((y + 3) / 4) * 16
                : format == 4 || format == 5 || format == 14 ? 4L * x * y : format == 3 ? 3L * x * y : format == 1 || format == 63 ? (long)x * y : 0;
            if (need(w, h) == 0) return null;
            long skip = 0;
            while ((w > Largest || h > Largest) && steps > 1) { skip += need(w, h); w = Math.Max(1, w / 2); h = Math.Max(1, h / 2); steps--; }
            int bytes = checked((int)need(w, h)); byte[] d;
            if (length > 0 && path != "") { d = Store(path).Read(offset + skip, bytes); at = 0; }
            else { d = r.D; at = checked((int)(at + skip)); if (skip + bytes > size) throw new InvalidDataException(); }
            var px = new byte[w * h * 4];
            if (format == 10 || format == 12) Dds.Blocks(d, at, w, h, format == 10 ? "DXT1" : "DXT5", px);
            else if (format == 25) Bc7.Decode(d, at, w, h, px);
            else if (format == 26 || format == 27)
            {
                Bc7.Grey(d, at, w, h, format == 26 ? 8 : 16, false, px);
            }
            else for (int i = 0; i < w * h; i++)
                {
                    int o = 4 * i;
                    if (format == 4) { int p = at + 4 * i; px[o] = d[p + 2]; px[o + 1] = d[p + 1]; px[o + 2] = d[p]; px[o + 3] = d[p + 3]; }
                    else if (format == 5) { int p = at + 4 * i; px[o] = d[p + 3]; px[o + 1] = d[p + 2]; px[o + 2] = d[p + 1]; px[o + 3] = d[p]; }
                    else if (format == 14) { Buffer.BlockCopy(d, at + o, px, o, 4); }
                    else if (format == 3) { int p = at + 3 * i; px[o] = d[p + 2]; px[o + 1] = d[p + 1]; px[o + 2] = d[p]; px[o + 3] = 255; }
                    else if (format == 63) { px[o] = px[o + 1] = px[o + 2] = d[at + i]; px[o + 3] = 255; }
                    else { px[o] = px[o + 1] = px[o + 2] = 255; px[o + 3] = d[at + i]; }
                }
            var row = new byte[w * 4];   // the first row is the lowest one
            for (int y = 0; y < h / 2; y++)
            {
                Buffer.BlockCopy(px, y * w * 4, row, 0, row.Length); Buffer.BlockCopy(px, (h - 1 - y) * w * 4, px, y * w * 4, row.Length); Buffer.BlockCopy(row, 0, px, (h - 1 - y) * w * 4, row.Length);
            }
            return new Picture { Width = w, Height = h, Pixels = px };
        }
    }
}