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
    // Empire: Total War and Napoleon: Total War. Everything is in big .pack files. Buildings and props are .rigid_model files,
    // cannons .animatable_rigid_model, ships .rigid_naval_model (their masts, sails and ropes are in a text file beside them),
    // and people and horses .variant_weighted_mesh. Napoleon puts most soldiers together from parts, listed in a .unit_variant.
    public class TotalWar
    {
        class Item { public string File; public long At; public int Size; }

        // The packs of one game.
        class Store
        {
            public string Folder;
            public readonly Dictionary<string, Item> Files = new Dictionary<string, Item>(StringComparer.OrdinalIgnoreCase);
            public readonly Dictionary<string, List<string>> Pictures = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            Dyes dyes;
            public Dyes Dyes { get { lock (Files) return dyes ?? (dyes = new Dyes(this)); } }

            public byte[] Read(string path, int most = int.MaxValue)
            {
                Item item;
                if (!Files.TryGetValue(path, out item)) return null;
                using (var stream = new FileStream(item.File, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    if (item.At + item.Size > stream.Length) throw new InvalidDataException();
                    stream.Position = item.At;
                    var data = new byte[Math.Min(most, item.Size)];
                    for (int have = 0; have < data.Length; )
                    {
                        int got = stream.Read(data, have, data.Length - have);
                        if (got == 0) throw new EndOfStreamException();
                        have += got;
                    }
                    return data;
                }
            }
        }

        // Uniforms are drawn in white, and coloured for each country from the games' own tables.
        class Dyes
        {
            readonly Dictionary<string, Color[]> countries = new Dictionary<string, Color[]>(StringComparer.OrdinalIgnoreCase), uniforms = new Dictionary<string, Color[]>(StringComparer.OrdinalIgnoreCase);
            readonly Dictionary<string, string> owners = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            public Dyes(Store store)
            {
                Read(store, "factions_tables\\factions", ReadCountries);
                Read(store, "units_to_exclusive_faction_permissions_tables\\units_to_exclusive_faction_permissions", r =>
                {
                    for (int n = r.Count(5); n > 0; n--)
                    {
                        string unit = r.Text(), country = r.Text();
                        if (r.Byte() != 0) owners[unit] = owners.ContainsKey(unit) ? "" : country;
                    }
                });
                Read(store, "faction_uniform_colours_tables\\faction_uniform_colours", r => { for (int n = r.Count(38); n > 0; n--) { string country = r.Text(); uniforms[country] = Three(r); } });
                Read(store, "uniform_to_faction_colours_tables\\uniform_to_faction_colours", r =>
                {
                    for (int n = r.Count(40); n > 0; n--)
                    {
                        string uniform = r.Text();
                        r.Text();
                        var colours = Three(r);
                        if (!uniforms.ContainsKey(uniform)) uniforms[uniform] = colours;
                    }
                });
                Read(store, "uniforms_tables\\uniforms", r =>
                {
                    for (int n = r.Count(8); n > 0; n--)
                    {
                        string uniform = r.Text();
                        r.Text();
                        string file = r.Text();
                        r.Text();
                        Color[] colours;
                        if (!uniforms.ContainsKey(file) && uniforms.TryGetValue(uniform, out colours)) uniforms[file] = colours;
                    }
                });
            }

            static void Read(Store store, string table, Action<Reader> read)
            {
                var data = store.Read("db\\" + table);
                if (data == null) return;
                try { read(new Reader(data) { At = 1 }); }
                catch (Exception e) { if (!Damaged(e)) throw; }   // without it, uniforms stay white
            }

            static Color[] Three(Reader r) { return new[] { One(r), One(r), One(r) }; }
            static Color One(Reader r) { byte red = (byte)r.Int(), green = (byte)r.Int(), blue = (byte)r.Int(); return Color.FromRgb(red, green, blue); }

            // Each row names the country's pictures, and then its three colours, twice over. The third is for uniforms.
            void ReadCountries(Reader r)
            {
                string country = null;
                for (int i = 5; i + 74 < r.Data.Length; i++)
                {
                    int letters = BitConverter.ToUInt16(r.Data, i);
                    if (letters > 5 && letters < 200 && r.Data[i + 2] == 'd' && i + 2 + letters * 2 + 72 <= r.Data.Length)
                    {
                        string text = Encoding.Unicode.GetString(r.Data, i + 2, letters * 2).Replace('/', '\\');
                        if (text.StartsWith("data\\ui\\", StringComparison.OrdinalIgnoreCase))
                        {
                            if (text.IndexOf("\\units\\", StringComparison.OrdinalIgnoreCase) > 0 || country == null) country = text.Substring(text.LastIndexOf('\\') + 1);
                            i += 1 + letters * 2;
                            continue;
                        }
                    }
                    if (country == null) continue;
                    var all = new float[18];
                    for (int k = 0; k < 18; k++) all[k] = BitConverter.ToSingle(r.Data, i + k * 4);
                    if (all.Any(v => !(v >= 0 && v <= 255 && v == Math.Floor(v))) || all.All(v => v == 0)) continue;
                    if (!countries.ContainsKey(country)) countries[country] = new[] { Color.FromRgb((byte)all[12], (byte)all[13], (byte)all[14]) };
                    country = null;
                    i += 71;
                }
            }

            public Color[] ForUniform(string name)
            {
                Color[] colours;
                if (uniforms.TryGetValue(name, out colours)) return colours;
                for (string s = name; s.Contains("_"); ) { s = s.Substring(0, s.LastIndexOf('_')); if (uniforms.TryGetValue(s, out colours)) return colours; }
                return null;
            }

            // The country is in the picture's or the soldier's name, or else only one country has them.
            public Color[] ForSoldier(string name)
            {
                string padded = "_" + name.ToLowerInvariant() + "_", owner;
                var country = countries.Keys.Where(c => padded.Contains("_" + c.ToLowerInvariant() + "_") || padded.StartsWith("_" + c.ToLowerInvariant().TrimEnd('s') + "_")).OrderByDescending(c => c.Length).FirstOrDefault();
                if (country == null && owners.TryGetValue(name, out owner) && countries.ContainsKey(owner)) country = owner;
                return country == null ? null : countries[country];
            }
        }

        enum Kind { Rigid, Building, Engine, Ship, Person, Variant, Equipment }

        class Recipe
        {
            public Store Store;
            public Kind Kind;
            public List<string> Files;
            public string Picture, Piece;
        }

        readonly Dictionary<ModelEntry, Recipe> recipes = new Dictionary<ModelEntry, Recipe>();

        const uint Marker = 0x12345678;

        // ---- Finding models ----

        public List<ModelEntry> Scan(string root, List<Source> sources, CancellationToken cancel)
        {
            var home = Source.Folder(root);
            sources.Add(home);
            var found = new List<Tuple<uint, string>>();
            var folders = new Stack<string>();
            folders.Push(root);
            while (folders.Count > 0)
            {
                cancel.ThrowIfCancellationRequested();
                FileSystemInfo[] items;
                try { items = new DirectoryInfo(folders.Pop()).GetFileSystemInfos(); }
                catch (Exception) { continue; }   // no permission: leave it out
                foreach (var item in items)
                {
                    if (item is DirectoryInfo) { if ((item.Attributes & FileAttributes.ReparsePoint) == 0) folders.Push(item.FullName); }
                    else if (item.Extension.Equals(".pack", StringComparison.OrdinalIgnoreCase))
                    {
                        uint order;
                        if (IsPack(item.FullName, out order)) found.Add(Tuple.Create(order, item.FullName));
                    }
                }
            }

            // Updates come after the files they replace.
            var stores = new Dictionary<string, Store>(StringComparer.OrdinalIgnoreCase);
            foreach (var pack in found.OrderBy(p => p.Item1).ThenBy(p => p.Item2, StringComparer.OrdinalIgnoreCase))
            {
                cancel.ThrowIfCancellationRequested();
                string folder = Path.GetDirectoryName(pack.Item2);
                Store store;
                if (!stores.TryGetValue(folder, out store)) stores[folder] = store = new Store { Folder = folder };
                try { ReadIndex(pack.Item2, store); }
                catch (Exception e) { if (!Damaged(e) && !(e is IOException) && !(e is UnauthorizedAccessException)) throw; }
            }

            var entries = new List<ModelEntry>();
            foreach (var store in stores.Values)
            {
                foreach (var path in store.Files.Keys.Where(p => p.EndsWith(".dds", StringComparison.OrdinalIgnoreCase) || p.EndsWith(".tga", StringComparison.OrdinalIgnoreCase)))
                {
                    List<string> same;
                    string name = Path.GetFileNameWithoutExtension(path);
                    if (!store.Pictures.TryGetValue(name, out same)) store.Pictures[name] = same = new List<string>();
                    same.Add(path);
                }
                string label = stores.Count < 2 ? "" : Path.GetFileName(Path.GetDirectoryName(store.Folder)) + "/";
                Func<string, string, Recipe, bool> add = (folder, name, recipe) =>
                {
                    recipe.Store = store;
                    string file = store.Files[recipe.Files[0]].File.Substring(root.Length).Replace('\\', '/');
                    if (!home.Files.ContainsKey(file)) home.Add(file);
                    var entry = new ModelEntry { File = home.Files[file], Item = recipe.Files[0] + "|" + recipe.Picture + recipe.Piece, Name = name, Folder = (label + folder).Trim('/') };
                    recipes[entry] = recipe;
                    entries.Add(entry);
                    return true;
                };
                List(store, add, cancel);
            }
            return entries;
        }

        static bool IsPack(string file, out uint order)
        {
            order = 0;
            try
            {
                using (var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (var reader = new BinaryReader(stream))
                {
                    if (stream.Length < 24 || reader.ReadUInt32() != 0x30484650) return false;   // "PFH0"
                    order = reader.ReadUInt32();
                    return true;
                }
            }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
        }

        static void ReadIndex(string file, Store store)
        {
            using (var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (var reader = new BinaryReader(stream))
            {
                stream.Position = 12;
                uint skip = reader.ReadUInt32(), count = reader.ReadUInt32(), size = reader.ReadUInt32();
                if (24L + skip + size > stream.Length) throw new InvalidDataException();
                stream.Position += skip;
                var index = reader.ReadBytes((int)size);
                long at = stream.Position;
                for (int i = 0; count > 0; count--)
                {
                    int bytes = BitConverter.ToInt32(index, i), end = Array.IndexOf(index, (byte)0, i + 4);
                    if (bytes < 0 || end < 0) throw new InvalidDataException();
                    store.Files[Encoding.Default.GetString(index, i + 4, end - i - 4).Replace('/', '\\')] = new Item { File = file, At = at, Size = bytes };
                    at += bytes;
                    i = end + 1;
                }
            }
        }

        static readonly Regex Building = new Regex(@"^(.*)_piece(\d+)_destruct(\d+)_(?:gate_closed_)?(?:lod(\d+)(_alphatest)?\.rigid_model|windows_doors\.windows_model)$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        static readonly Regex Detail = new Regex(@"_lod(\d*)(?=\.|$)", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        // Weapons and packs: Empire's are together in this file, and Napoleon uses it for the ones it didn't make anew.
        const string Armoury = "unitmodels\\euro_equipment.variant_weighted_mesh";

        static void List(Store store, Func<string, string, Recipe, bool> add, CancellationToken cancel)
        {
            var buildings = new Dictionary<string, List<Match>>(StringComparer.OrdinalIgnoreCase);
            var equipment = new Dictionary<string, Recipe>(StringComparer.OrdinalIgnoreCase);
            var others = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);   // the same model in more and less detail
            foreach (var path in store.Files.Keys)
            {
                string low = path.ToLowerInvariant();
                // Test files, and shapes only the game's designers see.
                if (low.StartsWith("testdata\\") || low.Contains("\\warscapeframe\\") || low.Contains("\\testdata\\") || low.Contains("_test_model") || low.StartsWith("uniteditor")) continue;
                string ext = Path.GetExtension(low);
                bool armoury = low == Armoury;
                if (ext == ".rigid_model" || ext == ".windows_model")
                {
                    var match = Building.Match(path);
                    if (match.Success)
                    {
                        List<Match> pieces;
                        if (!buildings.TryGetValue(match.Groups[1].Value, out pieces)) buildings[match.Groups[1].Value] = pieces = new List<Match>();
                        pieces.Add(match);
                        continue;
                    }
                }
                if (!armoury && (ext == ".rigid_model" || ext == ".animatable_rigid_model" || ext == ".rigid_naval_model" || ext == ".variant_weighted_mesh" || (ext == ".rigid_mesh" && low.StartsWith("rigidmodels\\"))))
                {
                    string plain = Detail.Replace(path, "");
                    List<string> versions;
                    if (!others.TryGetValue(plain, out versions)) others[plain] = versions = new List<string>();
                    versions.Add(path);
                }
                else if (ext == ".unit_variant")
                    add(FolderFor(path), Path.GetFileNameWithoutExtension(path), new Recipe { Kind = Kind.Variant, Files = new List<string> { path } });
                else if (armoury || (ext == ".variant_part_mesh" && low.StartsWith("variantmodels\\equipment\\")))
                {
                    try
                    {
                        foreach (var name in ReadEquipment(store, path).Select(p => p.Name).Where(n => n.StartsWith("rigid_", StringComparison.OrdinalIgnoreCase) && !Regex.IsMatch(n, "_lod[2-9]", RegexOptions.IgnoreCase)))
                            {
                            string plain = Detail.Replace(name, "").Substring(6);
                            if (!armoury || !equipment.ContainsKey(plain)) equipment[plain] = new Recipe { Kind = Kind.Equipment, Files = new List<string> { path }, Piece = name };
                        }
                    }
                    catch (Exception e) { if (!Damaged(e)) throw; }
                }
            }
            cancel.ThrowIfCancellationRequested();

            foreach (var thing in equipment) add("equipment", thing.Key, thing.Value);
            foreach (var building in buildings)
            {
                var whole = Pieces(building.Value, false);
                if (whole.Count == 0) continue;
                string folder = Path.GetDirectoryName(building.Key), name = Path.GetFileName(building.Key);
                add(FolderFor(building.Key), name, new Recipe { Kind = Kind.Building, Files = whole });
                var ruin = Pieces(building.Value, true);
                if (ruin.Count > 0 && !ruin.SequenceEqual(whole)) add(FolderFor(building.Key), name + "_destroyed", new Recipe { Kind = Kind.Building, Files = ruin });
            }

            var people = others.Where(o => o.Key.EndsWith(".variant_weighted_mesh", StringComparison.OrdinalIgnoreCase)).Select(o => Path.GetFileNameWithoutExtension(o.Key)).ToList();
            var known = new HashSet<string>(people, StringComparer.OrdinalIgnoreCase);
            // Uniforms are named after the soldiers who wear them, with the country at the end.
            var uniforms = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            foreach (var picture in store.Files.Keys.Where(p => p.StartsWith("unitmodels\\", StringComparison.OrdinalIgnoreCase) && p.EndsWith("_diffuse.dds", StringComparison.OrdinalIgnoreCase)))
            {
                string name = Path.GetFileName(picture), wearer = name.Substring(0, name.Length - 12);
                if (known.Contains(wearer)) continue;
                while (wearer.Contains("_") && !known.Contains(wearer)) wearer = wearer.Substring(0, wearer.LastIndexOf('_'));
                if (!known.Contains(wearer)) continue;
                List<string> list;
                if (!uniforms.TryGetValue(wearer, out list)) uniforms[wearer] = list = new List<string>();
                list.Add(picture);
            }

            foreach (var other in others)
            {
                cancel.ThrowIfCancellationRequested();
                string ext = Path.GetExtension(other.Key).ToLowerInvariant(), name = Path.GetFileNameWithoutExtension(other.Key), folder = FolderFor(other.Key);
                var versions = other.Value.OrderBy(Level).ToList();
                if (ext == ".variant_weighted_mesh")
                {
                    // A few are in an older form, and those of the downloadable extra units are locked by the game's maker.
                    string best = versions.FirstOrDefault(v => IsPerson(store, v));
                    if (best == null) continue;
                    add(folder, name, new Recipe { Kind = Kind.Person, Files = new List<string> { best } });
                    List<string> list;
                    if (uniforms.TryGetValue(name, out list))
                        foreach (var picture in list)
                            add(folder, Path.GetFileName(picture).Substring(0, Path.GetFileName(picture).Length - 12), new Recipe { Kind = Kind.Person, Files = new List<string> { best }, Picture = picture });
                    continue;
                }
                if (ext == ".rigid_naval_model")
                {
                    folder = "naval/ships";
                    string ship = Path.GetFileName(Path.GetDirectoryName(other.Key));
                    name = name.Equals("ship", StringComparison.OrdinalIgnoreCase) ? ship : ship + "_" + name;
                }
                add(folder, name, new Recipe { Kind = ext == ".rigid_naval_model" ? Kind.Ship : ext == ".animatable_rigid_model" ? Kind.Engine : Kind.Rigid, Files = new List<string> { versions[0] } });
            }
        }

        static int Level(string path)
        {
            var match = Detail.Match(path);
            int level;
            return !match.Success ? 0 : int.TryParse(match.Groups[1].Value, out level) ? level : 9;
        }

        static bool IsPerson(Store store, string path)
        {
            try
            {
                var start = store.Read(path, 8);
                return start.Length == 8 && BitConverter.ToUInt32(start, 0) == Marker && BitConverter.ToUInt32(start, 4) == 1;
            }
            catch (IOException) { return false; }
            catch (InvalidDataException) { return false; }
        }

        // The files that make up a building, standing or in ruins, in the most detail there is.
        static List<string> Pieces(List<Match> all, bool ruined)
        {
            var files = new List<string>();
            foreach (var piece in all.GroupBy(m => int.Parse(m.Groups[2].Value)).OrderBy(g => g.Key))
            {
                Func<Match, int> state = m => int.Parse(m.Groups[3].Value);
                int use = ruined ? piece.Max(state) : piece.Min(state);
                var ones = piece.Where(m => state(m) == use).ToList();
                foreach (var kind in ones.GroupBy(m => m.Groups[4].Success ? m.Groups[5].Success ? 1 : 0 : 2).OrderBy(g => g.Key))
                    files.Add(kind.OrderBy(m => m.Groups[4].Success ? int.Parse(m.Groups[4].Value) : 0).First().Value);
            }
            return files;
        }

        static string FolderFor(string path)
        {
            string folder = Path.GetDirectoryName(path).Replace('\\', '/'), name = Path.GetFileNameWithoutExtension(path);
            if (folder.EndsWith("/" + name, StringComparison.OrdinalIgnoreCase)) folder = folder.Substring(0, folder.Length - name.Length - 1);
            var match = Regex.Match(folder, "^(rigidmodels|unitmodels|enginemodels|variantmodels/units)(/|$)", RegexOptions.IgnoreCase);
            if (!match.Success) return folder;
            string first = match.Groups[1].Value.ToLowerInvariant(), rest = folder.Substring(match.Length);
            return ((first == "rigidmodels" ? "" : first == "enginemodels" ? "artillery" : "units") + "/" + rest).Trim('/');
        }

        // ---- Loading ----

        public ModelData Load(ModelEntry entry)
        {
            try { return new Builder(recipes[entry]).Build(); }
            catch (Exception e)
            {
                if (Damaged(e)) throw new ModelException("This model is damaged, or stored in a way Model Converter doesn't know.");
                throw;
            }
        }

        static bool Damaged(Exception e) { return e is InvalidDataException || e is EndOfStreamException || e is IndexOutOfRangeException || e is ArgumentException || e is OverflowException || e is FormatException; }

        class Reader
        {
            public readonly byte[] Data;
            public int At;
            public Reader(byte[] data) { if (data == null) throw new InvalidDataException(); Data = data; }
            public byte Byte() { return Data[At++]; }
            public int Int() { int v = BitConverter.ToInt32(Data, At); At += 4; return v; }
            public float Float() { float v = BitConverter.ToSingle(Data, At); At += 4; return v; }
            public string Text() { int n = BitConverter.ToUInt16(Data, At); if (n > 500) throw new InvalidDataException(); string s = Encoding.Unicode.GetString(Data, At + 2, n * 2); At += 2 + n * 2; return s; }

            public int Count(int size)
            {
                int n = Int();
                if (n < 0 || (long)n * size > Data.Length - At) throw new InvalidDataException();
                return n;
            }

            public void Settings()
            {
                for (int n = Count(6); n > 0; n--) { Text(); At += 4; }
                for (int n = Count(18); n > 0; n--) { Text(); At += 16; }
            }

            public int[] Corners(int points, bool small)
            {
                int n = Count(small ? 2 : 4);
                return CornersOf(n, points, small);
            }

            public int[] CornersOf(int n, int points, bool small)
            {
                if (n < 0 || n % 3 != 0 || (long)n * (small ? 2 : 4) > Data.Length - At) throw new InvalidDataException();
                var corners = new int[n];
                for (int i = 0; i < n; i++)
                {
                    corners[i] = small ? BitConverter.ToUInt16(Data, At + i * 2) : BitConverter.ToInt32(Data, At + i * 4);
                    if (corners[i] < 0 || corners[i] >= points) throw new InvalidDataException();
                }
                At += n * (small ? 2 : 4);
                return corners;
            }
        }

        class Mesh
        {
            public string Name, Picture = "";
            public Point3D[] Points;
            public Vector3D[] Normals;
            public Point[] Uvs;
            public int[] Corners;
            public int Bone = -1;

            public Mesh() { }
            public Mesh(int points) { Points = new Point3D[points]; Normals = new Vector3D[points]; Uvs = new Point[points]; }
        }

        // One mesh of a building, cannon or ship: 80 bytes a point, or 72 in the oldest.
        static Mesh ReadMesh(Reader r, bool ship)
        {
            if ((uint)r.Int() != Marker) throw new InvalidDataException();
            int version = r.Int();
            if (version < 1 || version > 5) throw new InvalidDataException();
            if (ship) r.Text();
            string picture;
            if (version == 1) picture = r.Text();
            else
            {
                r.Byte();
                picture = r.Text();
                for (int i = 0; i < 2; i++) { r.Byte(); r.Text(); }
            }
            if (version > 2) r.Text();
            if (version > 3) r.Settings();
            if (ship) r.At += 8;
            var mesh = ReadPoints(r, version == 1 ? 72 : 80);
            mesh.Picture = picture;
            if (ship) r.At += 16;
            mesh.Corners = r.Corners(mesh.Points.Length, false);
            return mesh;
        }

        static Mesh ReadPoints(Reader r, int size)
        {
            int n = r.Count(size);
            var mesh = new Mesh(n);
            for (int i = 0; i < n; i++, r.At += size)
            {
                mesh.Points[i] = new Point3D(BitConverter.ToSingle(r.Data, r.At), BitConverter.ToSingle(r.Data, r.At + 4), BitConverter.ToSingle(r.Data, r.At + 8));
                mesh.Normals[i] = new Vector3D(BitConverter.ToSingle(r.Data, r.At + 12), BitConverter.ToSingle(r.Data, r.At + 16), BitConverter.ToSingle(r.Data, r.At + 20));
                mesh.Uvs[i] = new Point(BitConverter.ToSingle(r.Data, r.At + 24), BitConverter.ToSingle(r.Data, r.At + 28));
            }
            return mesh;
        }

        static Vector3D Packed(byte[] d, int at) { return new Vector3D(d[at + 2] / 127.5 - 1, d[at + 1] / 127.5 - 1, d[at] / 127.5 - 1); }

        static double Half(byte[] d, int at)
        {
            int h = BitConverter.ToUInt16(d, at), e = (h >> 10) & 31, m = h & 1023;
            double v = e == 0 ? m / 16777216.0 : e == 31 ? 0 : (1 + m / 1024.0) * Math.Pow(2, e - 15);
            return (h & 0x8000) != 0 ? -v : v;
        }

        // Napoleon's soldier parts: worn (bent with the body), or stiff things that hang from one bone.
        class Worn : Mesh
        {
            public int[] Bones;            // two for each point
            public Point3D[] Second;
            public Vector3D[] SecondNormals;
            public double[] Share;
            public Worn(int points) : base(points) { Bones = new int[points * 2]; Second = new Point3D[points]; SecondNormals = new Vector3D[points]; Share = new double[points]; }
        }

        static List<Mesh> ReadParts(byte[] data)
        {
            var r = new Reader(data);
            if (r.Int() != 0x46504D56) throw new InvalidDataException();   // "VMPF"
            r.At = 8;
            int kind = r.Int();
            r.At = 16;
            int count = r.Int();
            r.At = 36;
            if (kind < 0 || kind > 2 || count < 0 || count > 10000) throw new InvalidDataException();
            var meshes = new List<Mesh>();
            for (int k = 0; k < count; k++)
            {
                string name = "";
                int bone = -1;
                if (kind == 2)
                {
                    name = Encoding.Unicode.GetString(r.Data, r.At, 80).Split('\0')[0];
                    r.At += 80;
                    bone = r.Int();
                }
                int n = r.Int(), corners = r.Int(), size = kind == 1 ? 40 : 64;
                if (n < 0 || (long)n * size > r.Data.Length - r.At) throw new InvalidDataException();
                var worn = kind == 1 ? new Worn(n) : null;
                var mesh = worn ?? new Mesh(n);
                for (int i = 0; i < n; i++, r.At += size)
                {
                    int at = r.At;
                    if (worn == null)
                    {
                        mesh.Points[i] = new Point3D(BitConverter.ToSingle(data, at), BitConverter.ToSingle(data, at + 4), BitConverter.ToSingle(data, at + 8));
                        mesh.Normals[i] = Packed(data, at + 16);
                        mesh.Uvs[i] = new Point(BitConverter.ToSingle(data, at + 28), BitConverter.ToSingle(data, at + 32));
                        continue;
                    }
                    mesh.Points[i] = new Point3D(Half(data, at), Half(data, at + 2), Half(data, at + 4));
                    worn.Second[i] = new Point3D(Half(data, at + 8), Half(data, at + 10), Half(data, at + 12));
                    mesh.Uvs[i] = new Point(Half(data, at + 6), Half(data, at + 14));
                    mesh.Normals[i] = Packed(data, at + 24);
                    worn.SecondNormals[i] = Packed(data, at + 28);
                    worn.Bones[i * 2] = data[at + 27];
                    worn.Bones[i * 2 + 1] = data[at + 31];
                    worn.Share[i] = data[at + 35] / 255.0;
                }
                mesh.Corners = r.CornersOf(corners, n, true);
                mesh.Name = name;
                mesh.Bone = bone;
                meshes.Add(mesh);
            }
            return meshes;
        }

        static List<Mesh> ReadEquipment(Store store, string path)
        {
            if (path.EndsWith(".variant_part_mesh", StringComparison.OrdinalIgnoreCase)) return ReadParts(store.Read(path));
            var r = new Reader(store.Read(path));
            r.At = 8;
            r.Settings();
            if (r.Int() != 0) throw new InvalidDataException();   // things that bend: there are none
            var meshes = new List<Mesh>();
            for (int count = r.Count(8); count > 0; count--)
            {
                if ((uint)r.Int() != Marker || r.Int() != 5) throw new InvalidDataException();
                string name = r.Text();
                int bone = r.Int();
                for (int i = 0; i < 3; i++) { r.Byte(); r.Text(); }
                r.Text();
                r.Settings();
                var mesh = ReadPoints(r, 80);
                mesh.Corners = r.Corners(mesh.Points.Length, false);
                mesh.Name = name;
                mesh.Bone = bone;
                meshes.Add(mesh);
            }
            return meshes;
        }

        // Where each bone is at the start of a movement.
        static Matrix3D[] Pose(Store store, string path)
        {
            var data = store.Read("animations\\" + path + ".anim");
            if (data == null) return null;
            var r = new Reader(data);
            r.At = 8;
            int n = r.Count(6);
            var parents = new int[n];
            for (int i = 0; i < n; i++) { r.Text(); parents[i] = r.Int(); }
            if (r.Int() < 1) return null;
            var bones = new Matrix3D[n];
            for (int i = 0; i < n; i++)
            {
                double x = r.Float(), y = r.Float(), z = r.Float();
                double a = r.Float(), b = r.Float(), c = r.Float(), w = r.Float(), size = a * a + b * b + c * c + w * w;
                r.At += 12;
                if (size < 1e-9) { w = 1; size = 1; }
                double s = 2 / size;
                var m = new Matrix3D(1 - s * (b * b + c * c), s * (a * b + c * w), s * (a * c - b * w), 0,
                                     s * (a * b - c * w), 1 - s * (a * a + c * c), s * (b * c + a * w), 0,
                                     s * (a * c + b * w), s * (b * c - a * w), 1 - s * (a * a + b * b), 0, x, y, z, 1);
                if (parents[i] >= i) throw new InvalidDataException();
                bones[i] = parents[i] < 0 ? m : m * bones[parents[i]];
            }
            return bones;
        }

        class Builder
        {
            readonly Recipe recipe;
            readonly Store store;
            readonly ModelData model = new ModelData();
            readonly Dictionary<string, Look> looks = new Dictionary<string, Look>(StringComparer.OrdinalIgnoreCase);
            Color[] own;   // the colour a soldier's file suggests
            readonly HashSet<string> names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            class Look { public Part Part; public bool Cut; }

            public Builder(Recipe recipe) { this.recipe = recipe; store = recipe.Store; }

            public ModelData Build()
            {
                switch (recipe.Kind)
                {
                    case Kind.Rigid: AddRigid(recipe.Files[0], Matrix3D.Identity); break;
                    case Kind.Building:
                        var places = Layout();
                        foreach (var file in recipe.Files)
                        {
                            List<Matrix3D> spots;
                            if (!places.TryGetValue(int.Parse(Building.Match(file).Groups[2].Value), out spots)) spots = new List<Matrix3D> { Matrix3D.Identity };
                            foreach (var spot in spots) TryAdd(() => AddRigid(file, spot));
                        }
                        break;
                    case Kind.Engine: AddEngine(recipe.Files[0]); break;
                    case Kind.Ship: AddShip(recipe.Files[0]); break;
                    case Kind.Person: AddPerson(recipe.Files[0]); break;
                    case Kind.Variant: AddVariant(recipe.Files[0]); break;
                    case Kind.Equipment:
                        foreach (var mesh in ReadEquipment(store, recipe.Files[0]).Where(m => m.Name == recipe.Piece)) Add(mesh, LookFor(EquipmentPicture(recipe.Files[0]), recipe.Files[0], false), Matrix3D.Identity);
                        break;
                }
                foreach (var look in looks.Values.Where(l => l.Cut && l.Part.Faces.Count > 0)) Settle(look.Part);
                model.Parts.RemoveAll(p => p.Faces.Count == 0);
                if (model.Parts.Count == 0) throw model.Missing > 0 ? new InvalidDataException() : (Exception)new ModelException("This file has no shape of its own. The game uses it as a marker or a helper.");
                return model;
            }

            // One damaged piece shouldn't lose the whole model.
            void TryAdd(Action add)
            {
                try { add(); }
                catch (Exception e) { if (!Damaged(e)) throw; model.Missing++; }
            }

            // Forts, bridges and some others put their pieces together from a layout, often using one several times.
            Dictionary<int, List<Matrix3D>> Layout()
            {
                var places = new Dictionary<int, List<Matrix3D>>();
                var data = store.Read(Building.Match(recipe.Files[0]).Groups[1].Value + "_tech.cs2.parsed");
                if (data == null) return places;
                byte[] start = Encoding.Unicode.GetBytes("piece"), word = Encoding.Unicode.GetBytes("_placement");
                for (int at = Array.IndexOf(data, start[0]); at >= 0 && at + 102 <= data.Length; at = Array.IndexOf(data, start[0], at + 1))
                {
                    if (!Has(data, at, start) || !Has(data, at + 14, word)) continue;
                    int piece;
                    if (!int.TryParse(Encoding.Unicode.GetString(data, at + 10, 4), out piece)) continue;
                    var m = new double[16];
                    for (int k = 0; k < 16; k++) m[k] = BitConverter.ToSingle(data, at + 38 + k * 4);
                    var place = new Matrix3D(m[0], m[1], m[2], 0, m[4], m[5], m[6], 0, m[8], m[9], m[10], 0, m[12], m[13], m[14], 1);
                    if (!(Math.Abs(place.Determinant - 1) < 0.1)) continue;
                    List<Matrix3D> list;
                    if (!places.TryGetValue(piece, out list)) places[piece] = list = new List<Matrix3D>();
                    list.Add(place);
                }
                return places;
            }

            static bool Has(byte[] data, int at, byte[] word)
            {
                for (int i = 0; i < word.Length; i++) if (data[at + i] != word[i]) return false;
                return true;
            }

            void AddRigid(string file, Matrix3D place)
            {
                var r = new Reader(store.Read(file));
                int count;
                if (file.EndsWith(".windows_model", StringComparison.OrdinalIgnoreCase))
                {
                    count = r.Count(4);
                    for (int i = 0; i < count; i++) { int letters = r.Count(2); r.At += letters * 2; }
                }
                else count = file.EndsWith(".rigid_mesh", StringComparison.OrdinalIgnoreCase) ? 1 : r.Count(8);
                for (int i = 0; i < count; i++)
                {
                    var mesh = ReadMesh(r, false);
                    Add(mesh, LookFor(mesh.Picture, file, true), place);
                }
            }

            void AddEngine(string file)
            {
                string low = file.ToLowerInvariant(), pose = low.Contains("campaign") ? "campaignpieces\\campaign_ship_anim_idle"
                    : low.Contains("congreve") || low.Contains("rocket") ? "engine\\congreve\\congreve_launcher_anim_idle"
                    : low.Contains("puckle") ? "engine\\puckle\\puckle_gun_barrel_anim_idle"
                    : low.Contains("mortar") ? "engine\\mortar\\mortar_anim_idle"
                    : low.Contains("naval") || low.Contains("carronade") ? "engine\\navalcannon\\naval_cannon_anim_idle" : "engine\\cannon\\cannon_anim_idle";
                var bones = Pose(store, pose);
                var r = new Reader(store.Read(file));
                for (int count = r.Count(8); count > 0; count--)
                {
                    var mesh = ReadMesh(r, false);
                    int bone = r.Int();
                    Add(mesh, LookFor(mesh.Picture, file, true), bones != null && bone >= 0 && bone < bones.Length ? bones[bone] : Matrix3D.Identity);
                }
            }

            // ---- People and animals ----

            static readonly string[] Bodies = { "men\\captain\\cap_stand", "animals\\horse\\horse_stand", "animals\\camel\\camel_stand", "animals\\elephant\\elephant_stand", "campaignpieces\\euro_campaign_ship_anim_unfurled_idle", "campaignpieces\\east_campaign_ship_anim_unfurled_idle" };

            void AddPerson(string file)
            {
                var r = new Reader(store.Read(file));
                r.At = 8;
                own = OwnColour(r);
                var pieces = new List<string>();
                for (int n = r.Count(10); n > 0; n--) { pieces.Add(r.Text()); r.At += 8; }
                var starts = new List<int[]>();
                var corners = new List<int[]>();
                foreach (var piece in pieces)
                {
                    int n = r.Count(84);
                    var at = new int[n];
                    for (int i = 0; i < n; i++)
                    {
                        at[i] = r.At;
                        int bones = BitConverter.ToInt32(r.Data, r.At + 32);
                        if (bones < 1 || bones > 8) throw new InvalidDataException();
                        r.At += 52 + 32 * bones;
                    }
                    if (r.At > r.Data.Length) throw new InvalidDataException();
                    starts.Add(at);
                    corners.Add(r.Corners(n, false));
                }

                // The file doesn't say which skeleton it's for: with the right one, a point is in the same place whichever of its bones you follow.
                Matrix3D[] body = null;
                double best = double.MaxValue;
                foreach (var path in Bodies)
                {
                    var pose = Pose(store, path);
                    if (pose == null) continue;
                    double gap = 0;
                    int seen = 1, step = Math.Max(1, starts.Sum(s => s.Length) / 1500);
                    bool fits = true;
                    foreach (int at in starts.SelectMany(s => s).Where((s, i) => i % step == 0))
                    {
                        int a = BitConverter.ToInt32(r.Data, at + 36), b = BitConverter.ToInt32(r.Data, at + 32) > 1 ? BitConverter.ToInt32(r.Data, at + 68) : a;
                        if (a < 0 || b < 0 || a >= pose.Length || b >= pose.Length) { fits = false; break; }
                        if (a == b) continue;
                        gap += (pose[a].Transform(PointAt(r.Data, at + 40)) - pose[b].Transform(PointAt(r.Data, at + 72))).Length;
                        seen++;
                    }
                    if (fits && gap / seen < best) { best = gap / seen; body = pose; }
                }
                if (body == null) throw new InvalidDataException();

                string picture = recipe.Picture ?? PersonPicture(file);
                // Soldiers come with several heads, hats and coats to mix; one of each makes a person.
                var used = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var name in pieces.OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
                {
                    string slot = Regex.Replace(name, @"(_nohair)?_?\d+[a-z]?$", "", RegexOptions.IgnoreCase);
                    if (!used.ContainsKey(slot)) used[slot] = name;
                }
                for (int k = 0; k < pieces.Count; k++)
                {
                    if (!used.ContainsValue(pieces[k])) continue;
                    var mesh = new Mesh(starts[k].Length) { Corners = corners[k] };
                    for (int i = 0; i < starts[k].Length; i++)
                    {
                        int at = starts[k][i], n = BitConverter.ToInt32(r.Data, at + 32);
                        var point = new Vector3D();
                        var normal = new Vector3D();
                        double total = 0;
                        for (int b = 0; b < n; b++)
                        {
                            int from = at + 36 + b * 32, bone = BitConverter.ToInt32(r.Data, from);
                            double share = BitConverter.ToSingle(r.Data, from + 28);
                            if (share <= 0) continue;
                            if (bone < 0 || bone >= body.Length) throw new InvalidDataException();
                            point += (Vector3D)body[bone].Transform(PointAt(r.Data, from + 4)) * share;
                            normal += body[bone].Transform((Vector3D)PointAt(r.Data, from + 16)) * share;
                            total += share;
                        }
                        if (total <= 0) throw new InvalidDataException();
                        mesh.Points[i] = (Point3D)(point / total);
                        mesh.Normals[i] = normal;
                        mesh.Uvs[i] = new Point(BitConverter.ToSingle(r.Data, at), BitConverter.ToSingle(r.Data, at + 4));
                    }
                    Add(mesh, LookFor(picture, file, true), Matrix3D.Identity);
                }
            }

            static Color[] OwnColour(Reader r)
            {
                Color[] colour = null;
                for (int n = r.Count(6); n > 0; n--) { r.Text(); r.At += 4; }
                for (int n = r.Count(18); n > 0; n--)
                {
                    bool wanted = r.Text().Equals("colourmapfactor", StringComparison.OrdinalIgnoreCase);
                    double red = r.Float(), green = r.Float(), blue = r.Float();
                    r.At += 4;
                    if (wanted && red >= 0 && red <= 1 && green >= 0 && green <= 1 && blue >= 0 && blue <= 1) colour = new[] { Color.FromRgb((byte)(red * 255), (byte)(green * 255), (byte)(blue * 255)) };
                }
                return colour;
            }

            void Dye(Picture image, string path)
            {
                string name = path.Substring(0, path.Length - Path.GetExtension(path).Length);
                if (name.EndsWith("_diffuse", StringComparison.OrdinalIgnoreCase)) name = name.Substring(0, name.Length - 8);
                string mask = null;
                Color[] colours;
                if (recipe.Kind == Kind.Variant)
                {
                    foreach (var start in new[] { name, Regex.Replace(name, @"\[\d+\]$", "") }) if (mask == null && store.Files.ContainsKey(start + "_colour_mask.dds")) mask = start + "_colour_mask.dds";
                    colours = store.Dyes.ForUniform(Path.GetFileName(recipe.Files[0]).Split('.')[0]);
                }
                else
                {
                    for (string s = name; mask == null; s = s.Substring(0, s.LastIndexOf('_')))
                    {
                        if (store.Files.ContainsKey(s + "_gloss_map.dds")) mask = s + "_gloss_map.dds";
                        if (Path.GetFileName(s).IndexOf('_') < 0) break;
                    }
                    string low = path.ToLowerInvariant();
                    bool animal = low.Contains("horse_") || low.Contains("horse\\") || low.Contains("camel") || low.Contains("elephant");
                    colours = store.Dyes.ForSoldier(Path.GetFileName(name)) ?? store.Dyes.ForSoldier(Detail.Replace(Path.GetFileNameWithoutExtension(recipe.Files[0]), "")) ?? (animal ? null : own);
                }
                if (mask == null || colours == null) return;
                var where = Open(mask);
                if (where == null) return;
                for (int y = 0; y < image.Height; y++)
                    for (int x = 0; x < image.Width; x++)
                    {
                        int at = (y * image.Width + x) * 4, from = (y * where.Height / image.Height * where.Width + x * where.Width / image.Width) * 4;
                        for (int k = 0; k < colours.Length; k++)
                        {
                            // Pixels are blue, green, red, see-through.
                            double share = where.Pixels[from + (colours.Length == 1 ? 3 : 2 - k)] / 255.0;
                            if (share == 0) continue;
                            image.Pixels[at] = Blend(image.Pixels[at], colours[k].B, share);
                            image.Pixels[at + 1] = Blend(image.Pixels[at + 1], colours[k].G, share);
                            image.Pixels[at + 2] = Blend(image.Pixels[at + 2], colours[k].R, share);
                        }
                    }
            }

            // As the game does it: on real brightness, not on the numbers in the picture.
            static byte Blend(byte from, byte dye, double share)
            {
                double full = Math.Pow(dye / 255.0, 2.2);
                return (byte)(from * Math.Pow(1 - share + share * full, 1 / 2.2) + 0.5);
            }

            static Point3D PointAt(byte[] d, int at) { return new Point3D(BitConverter.ToSingle(d, at), BitConverter.ToSingle(d, at + 4), BitConverter.ToSingle(d, at + 8)); }

            // The one with the same name, or the nearest to it: every kind of horse shares a picture.
            string PersonPicture(string file)
            {
                string name = Detail.Replace(Path.GetFileNameWithoutExtension(file), "");
                foreach (var start in new[] { name, Regex.Replace(name, "^campaign_", "") })
                    for (string s = start; ; s = s.Substring(0, s.LastIndexOf('_')))
                    {
                        foreach (var wanted in new[] { s, s.TrimEnd('s'), s.Replace("_a_", "_") })
                            if (store.Pictures.ContainsKey(wanted + "_diffuse")) return wanted + "_diffuse";
                        if (!s.Contains("_")) break;
                    }
                return "";
            }

            // ---- Napoleon's soldiers ----

            class Choice { public string Mesh, Picture; }

            static string EquipmentPicture(string file) { return file.StartsWith("unitmodels", StringComparison.OrdinalIgnoreCase) ? "unitmodels\\textures\\equip_diffuse" : Path.GetDirectoryName(file) + (file.EndsWith("mesh2.variant_part_mesh", StringComparison.OrdinalIgnoreCase) ? "\\texture2" : "\\texture") + "_diffuse"; }

            void AddVariant(string file)
            {
                var data = store.Read(file);
                if (data == null || BitConverter.ToInt32(data, 0) != 0x544E5256) throw new InvalidDataException();   // "VRNT"
                int slots = BitConverter.ToInt32(data, 8), first = BitConverter.ToInt32(data, 12), list = BitConverter.ToInt32(data, 16);
                if (slots < 0 || slots > 100 || first < 0 || list < 0) throw new InvalidDataException();
                var equipment = new Dictionary<string, KeyValuePair<Mesh, string>>(StringComparer.OrdinalIgnoreCase);
                var parts = new List<Choice>();
                var held = new List<KeyValuePair<Mesh, string>>();
                for (int s = 0; s < slots; s++)
                {
                    int at = first + s * 528, count = BitConverter.ToInt32(data, at + 520), from = BitConverter.ToInt32(data, at + 524);
                    // One of each: but a drummer's things are a drum and two sticks.
                    bool several = Encoding.Unicode.GetString(data, at, 512).Contains("equipment_") && !Encoding.Unicode.GetString(data, at, 512).Contains("_weapon");
                    var had = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    if (count < 0 || count > 1000 || from < 0) throw new InvalidDataException();
                    for (int i = from; i < from + count; i++)
                    {
                        int here = checked(list + i * 1026);
                        string mesh = Encoding.Unicode.GetString(data, here, 512).Split('\0')[0].Replace('/', '\\'), picture = Encoding.Unicode.GetString(data, here + 512, 512).Split('\0')[0].Replace('/', '\\');
                        if (data[here + 1024] == 0)
                        {
                            if (!store.Files.ContainsKey(mesh + ".variant_part_mesh")) continue;
                            parts.Add(new Choice { Mesh = mesh + ".variant_part_mesh", Picture = picture });
                            break;
                        }
                        if (equipment.Count == 0)
                            foreach (var path in new[] { Armoury, "variantmodels\\equipment\\mesh.variant_part_mesh", "variantmodels\\equipment\\mesh2.variant_part_mesh" })
                                if (store.Files.ContainsKey(path)) TryAdd(() => { foreach (var m in ReadEquipment(store, path)) equipment[m.Name] = new KeyValuePair<Mesh, string>(m, path); });
                        string bare = Regex.Replace(mesh, @"\d+$", "");
                        KeyValuePair<Mesh, string> thing;
                        if (!equipment.TryGetValue(mesh + "_lod1", out thing) && !equipment.TryGetValue(bare + "_lod1", out thing) && !equipment.TryGetValue(mesh, out thing)) continue;
                        if (had.Add(bare)) held.Add(thing);
                        if (!several) break;
                    }
                }

                // Hold what they carry the way the game does: muskets with both hands, flags and lances upright.
                var body = held.Any(h => h.Key.Bone == 1) ? Pose(store, "men\\musket\\mus_stand_irregular\\mus_idle") : held.Any(h => h.Key.Bone == 3) ? Pose(store, "men\\pike\\pik_charged\\pik_stando") : null;
                body = body ?? Pose(store, Bodies[0]);
                if (body == null) throw new InvalidDataException();

                var ends = new Dictionary<string, Matrix3D>(StringComparer.OrdinalIgnoreCase);   // where a plume goes on a hat
                foreach (var part in parts.OrderBy(p => p.Mesh.IndexOf("\\plumes\\", StringComparison.OrdinalIgnoreCase) >= 0))
                    TryAdd(() =>
                    {
                        var bytes = store.Read(part.Mesh);
                        var mesh = ReadParts(bytes).FirstOrDefault();   // the most detailed comes first
                        if (mesh == null) return;
                        var look = LookFor(store.Files.ContainsKey(part.Picture + "_diffuse.dds") ? part.Picture + "_diffuse" : part.Picture + "[01]_diffuse", part.Mesh, true);
                        var worn = mesh as Worn;
                        if (worn == null)
                        {
                            if (ends.ContainsKey("plumes")) Add(mesh, look, ends["plumes"]);
                            return;
                        }
                        for (int i = 0; i < mesh.Points.Length; i++)
                        {
                            int a = worn.Bones[i * 2], b = worn.Bones[i * 2 + 1];
                            double share = worn.Share[i];
                            if (a >= body.Length || (share < 1 && b >= body.Length)) throw new InvalidDataException();
                            var point = (Vector3D)body[a].Transform(mesh.Points[i]);
                            var normal = body[a].Transform(mesh.Normals[i]);
                            if (share < 0.999)
                            {
                                point = point * share + (Vector3D)body[b].Transform(worn.Second[i]) * (1 - share);
                                normal = normal * share + body[b].Transform(worn.SecondNormals[i]) * (1 - share);
                            }
                            mesh.Points[i] = (Point3D)point;
                            mesh.Normals[i] = normal;
                        }
                        Add(mesh, look, Matrix3D.Identity);
                        if (BitConverter.ToInt32(bytes, 12) == 1) FindEnd(bytes, body, ends);
                    });
                foreach (var thing in held)
                    TryAdd(() =>
                    {
                        int bone = thing.Key.Bone;
                        if (bone < 0 || bone >= body.Length) return;
                        // A sword that isn't drawn is parked away from the body.
                        var at = new Point3D(body[bone].OffsetX, body[bone].OffsetY, body[bone].OffsetZ);
                        if (bone > 0 && bone < 4 && new[] { 0, 29, 30 }.Min(b => (at - new Point3D(body[b].OffsetX, body[b].OffsetY, body[b].OffsetZ)).Length) > (bone == 3 ? 1.6 : 0.7)) return;
                        Add(thing.Key, LookFor(EquipmentPicture(thing.Value), thing.Value, true), body[bone]);
                    });
            }

            // After the shapes: a name, where it is, and the bone it moves with.
            static void FindEnd(byte[] data, Matrix3D[] body, Dictionary<string, Matrix3D> ends)
            {
                var word = Encoding.Unicode.GetBytes("plumes\0");
                for (int at = data.Length - 100; at > 36 && at > data.Length - 3000; at--)
                {
                    if (!Has(data, at, word)) continue;
                    var m = new double[16];
                    for (int k = 0; k < 16; k++) m[k] = BitConverter.ToSingle(data, at + 32 + k * 4);
                    int bone = BitConverter.ToInt32(data, at + 96);
                    if (bone >= 0 && bone < body.Length) ends["plumes"] = new Matrix3D(m[0], m[4], m[8], 0, m[1], m[5], m[9], 0, m[2], m[6], m[10], 0, m[3], m[7], m[11], 1) * body[bone];
                    return;
                }
            }

            // ---- Ships ----

            void AddShip(string file)
            {
                var r = new Reader(store.Read(file));
                for (int count = r.Count(8); count > 0; count--)
                {
                    string use = r.Text();
                    var mesh = ReadMesh(r, true);
                    // The others are for reflections in the water, and holes made by cannonballs.
                    if (use.Equals("display", StringComparison.OrdinalIgnoreCase)) Add(mesh, LookFor(mesh.Picture, file, true), Matrix3D.Identity);
                }
                string folder = Path.GetDirectoryName(file) + "\\", rigging = store.Files.Keys.Where(k => k.StartsWith(folder, StringComparison.OrdinalIgnoreCase) && k.EndsWith(".rigging", StringComparison.OrdinalIgnoreCase)).OrderBy(k => k.Length).FirstOrDefault();
                if (rigging != null) TryAdd(() => new Rigging(this, rigging).Add());
            }

            class Rigging
            {
                class Block
                {
                    public string Kind, Name, Picture, Model;
                    public double Radius = 0.1;
                    public readonly Dictionary<string, Point3D> Points = new Dictionary<string, Point3D>(StringComparer.OrdinalIgnoreCase);
                    public readonly Dictionary<string, Point> Uvs = new Dictionary<string, Point>(StringComparer.OrdinalIgnoreCase);
                    public readonly List<string[]> Ropes = new List<string[]>();
                }

                const string Naval = "rigidmodels\\naval\\";
                static readonly Regex Spot = new Regex(@"([pt])\(\s*([^,)]+),\s*([^,)]+)(?:,\s*([^,)]+))?\)");
                readonly Builder builder;
                readonly Dictionary<string, Block> blocks = new Dictionary<string, Block>(StringComparer.OrdinalIgnoreCase);

                public Rigging(Builder builder, string file)
                {
                    this.builder = builder;
                    Block block = null;
                    string before = "";
                    foreach (var raw in Encoding.ASCII.GetString(builder.store.Read(file)).Split('\n'))
                    {
                        string line = raw.Trim();
                        if (line == "{")
                        {
                            var words = before.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                            block = new Block { Kind = words.Length > 0 ? words[0] : "", Name = words.Length > 1 ? words[1] : "" };
                            blocks[block.Name] = block;
                        }
                        else if (line == "}") block = null;
                        else if (block != null && line != "") Read(block, line);
                        if (line != "") before = line;
                    }
                }

                static Point3D? Place(string text)
                {
                    var m = Spot.Match(text);
                    if (!m.Success || !m.Groups[4].Success) return null;
                    // Along the ship is Y here, and up is Z.
                    return new Point3D(Number(m.Groups[2].Value), Number(m.Groups[4].Value), Number(m.Groups[3].Value));
                }

                static double Number(string text) { return double.Parse(text.Trim(), CultureInfo.InvariantCulture); }

                static void Read(Block block, string line)
                {
                    // Bring the numbers of a place together, so words can be split at the spaces.
                    var words = Regex.Replace(line, @",\s+", ",").Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                    if (words[0] == "particle" && words.Length > 2)
                    {
                        var at = Place(words[2]);
                        if (at != null) block.Points[words[1]] = at.Value;
                        var uv = words.Length > 3 ? Spot.Match(words[3]) : Match.Empty;
                        if (uv.Success) block.Uvs[words[1]] = new Point(Number(uv.Groups[2].Value), 1 - Number(uv.Groups[3].Value));
                    }
                    else if (words[0] == "radius" && words.Length > 1) block.Radius = Number(words[1]);
                    else if (words[0] == "texture" && words.Length > 1) block.Picture = words[1];
                    else if (words[0] == "model" && words.Length > 1) block.Model = words[1];
                    else if ((words[0].EndsWith("rope") || words[0].EndsWith("anchor")) && words.Length > 3) block.Ropes.Add(words);
                }

                public void Add()
                {
                    var points = new List<Point3D>();
                    var normals = new List<Vector3D>();
                    var corners = new List<int>();
                    foreach (var block in blocks.Values)
                    {
                        if (block.Kind == "mast") AddMast(block);
                        else if (block.Kind == "yard" && block.Points.ContainsKey("left") && block.Points.ContainsKey("right"))
                        {
                            Point3D a = block.Points["left"], b = block.Points["right"];
                            AddPole(a, b, 0.05 + (b - a).Length * 0.009);
                        }
                        else if (block.Uvs.Count > 0) AddSail(block);
                        foreach (var rope in block.Ropes)
                        {
                            if (rope.Contains("invisible")) continue;
                            var a = Find(block, rope[2], null);
                            if (a == null) a = Find(block, rope[2], Find(block, rope[3], null));
                            var b = Find(block, rope[3], a);
                            if (a == null || b == null || (a.Value - b.Value).Length < 0.01 || (a.Value - b.Value).Length > 80) continue;
                            Tube(points, normals, corners, a.Value, b.Value, 0.025, 0.025, 3);
                        }
                    }
                    if (corners.Count == 0) return;
                    builder.Add(new Mesh { Points = points.ToArray(), Normals = normals.ToArray(), Uvs = new Point[points.Count], Corners = corners.ToArray() }, builder.Plain("rigging_ropes", Color.FromRgb(0x4A, 0x3B, 0x2B)), Matrix3D.Identity);
                }

                // "7", "top", "mast_07.8", "yard_003.rod" (anywhere along it) or a place of its own.
                Point3D? Find(Block block, string name, Point3D? near)
                {
                    if (name.StartsWith("p(")) return Place(name);
                    Point3D at;
                    int dot = name.IndexOf('.');
                    if (dot >= 0) { if (!blocks.TryGetValue(name.Substring(0, dot), out block)) return null; name = name.Substring(dot + 1); }
                    if (block.Points.TryGetValue(name, out at)) return at;
                    if (name != "rod" || near == null || !block.Points.ContainsKey("left") || !block.Points.ContainsKey("right")) return null;
                    Point3D a = block.Points["left"], b = block.Points["right"];
                    double t = Vector3D.DotProduct(near.Value - a, b - a) / Math.Max(1e-6, (b - a).LengthSquared);
                    return a + (b - a) * Math.Max(0, Math.Min(1, t));
                }

                // The game has one mast, and stretches it.
                void AddMast(Block block)
                {
                    if (!block.Points.ContainsKey("bottom") || !block.Points.ContainsKey("top")) return;
                    Point3D from = block.Points["bottom"], to = block.Points["top"];
                    string file = Naval + "variant\\" + (block.Model ?? "mast") + ".rigid_model";
                    if (!builder.store.Files.ContainsKey(file)) file = Naval + "variant\\mast.rigid_model";
                    var data = builder.store.Read(file);
                    if (data == null) { AddPole(from, to, block.Radius); return; }
                    Vector3D up = to - from, side = Vector3D.CrossProduct(up, new Vector3D(0, 0, 1));
                    double length = up.Length;
                    if (length < 0.01) return;
                    up.Normalize();
                    if (side.Length < 1e-3) side = new Vector3D(1, 0, 0); else side.Normalize();
                    var ahead = Vector3D.CrossProduct(side, up);
                    double wide = block.Radius / 0.37, tall = length / 20.29;
                    var place = new Matrix3D(side.X * wide, side.Y * wide, side.Z * wide, 0, up.X * tall, up.Y * tall, up.Z * tall, 0, ahead.X * wide, ahead.Y * wide, ahead.Z * wide, 0, from.X, from.Y, from.Z, 1);
                    var r = new Reader(data);
                    for (int count = r.Count(8); count > 0; count--)
                    {
                        var mesh = ReadMesh(r, false);
                        builder.Add(mesh, builder.LookFor(mesh.Picture, file, true), place);
                    }
                }

                void AddPole(Point3D a, Point3D b, double radius)
                {
                    var points = new List<Point3D>();
                    var normals = new List<Vector3D>();
                    var corners = new List<int>();
                    var middle = a + (b - a) / 2;
                    Tube(points, normals, corners, middle, a, radius, radius * 0.55, 8);
                    Tube(points, normals, corners, middle, b, radius, radius * 0.55, 8);
                    var uvs = points.Select((p, i) => new Point(i / 2 % 9 / 8.0, i % 2 == 0 ? 0 : (b - a).Length / 8)).ToArray();
                    builder.Add(new Mesh { Points = points.ToArray(), Normals = normals.ToArray(), Uvs = uvs, Corners = corners.ToArray() }, builder.LookFor("yard_diffuse", Naval + "variant\\x", true), Matrix3D.Identity);
                }

                static void Tube(List<Point3D> points, List<Vector3D> normals, List<int> corners, Point3D a, Point3D b, double wideA, double wideB, int sides)
                {
                    var along = b - a;
                    along.Normalize();
                    var across = Vector3D.CrossProduct(along, Math.Abs(along.Y) < 0.9 ? new Vector3D(0, 1, 0) : new Vector3D(1, 0, 0));
                    across.Normalize();
                    var other = Vector3D.CrossProduct(along, across);
                    int first = points.Count;
                    for (int i = 0; i <= sides; i++)
                    {
                        double angle = 2 * Math.PI * i / sides;
                        var way = across * Math.Cos(angle) + other * Math.Sin(angle);
                        points.Add(a + way * wideA);
                        points.Add(b + way * wideB);
                        normals.Add(way);
                        normals.Add(way);
                        if (i == sides) break;
                        int c = first + i * 2;
                        corners.AddRange(new[] { c, c + 1, c + 2, c + 1, c + 3, c + 2 });
                    }
                }

                // A sail is a net of points joined by unseen ropes; every three that are all joined make a piece of cloth.
                void AddSail(Block block)
                {
                    var ids = block.Uvs.Keys.ToList();
                    var number = ids.Select((id, i) => new { id, i }).ToDictionary(x => x.id, x => x.i, StringComparer.OrdinalIgnoreCase);
                    var joined = ids.Select(i => new HashSet<int>()).ToArray();
                    foreach (var rope in block.Ropes)
                    {
                        int a, b;
                        if (!rope.Contains("invisible") || !number.TryGetValue(rope[2], out a) || !number.TryGetValue(rope[3], out b) || a == b) continue;
                        joined[Math.Min(a, b)].Add(Math.Max(a, b));
                    }
                    var mesh = new Mesh(ids.Count);
                    for (int i = 0; i < ids.Count; i++) { mesh.Points[i] = block.Points[ids[i]]; mesh.Uvs[i] = block.Uvs[ids[i]]; }
                    var corners = new List<int>();
                    for (int a = 0; a < ids.Count; a++)
                        foreach (int b in joined[a])
                            foreach (int c in joined[b].Where(c => joined[a].Contains(c)))
                            {
                                // All facing the same way, going by the picture on them.
                                Vector u = mesh.Uvs[b] - mesh.Uvs[a], v = mesh.Uvs[c] - mesh.Uvs[a];
                                bool turn = Vector.CrossProduct(u, v) < 0;
                                corners.AddRange(new[] { a, turn ? c : b, turn ? b : c });
                                var flat = Vector3D.CrossProduct(mesh.Points[turn ? c : b] - mesh.Points[a], mesh.Points[turn ? b : c] - mesh.Points[a]);
                                foreach (int k in new[] { a, b, c }) mesh.Normals[k] += flat;
                            }
                    mesh.Corners = corners.ToArray();
                    string picture = block.Picture ?? "sailsa";
                    builder.Add(mesh, builder.LookFor(picture.Equals("ensign", StringComparison.OrdinalIgnoreCase) ? "ensign_britain_diffuse" : picture + "_diffuse", Naval + "textures\\x", true, picture + "_alpha"), Matrix3D.Identity);
                }
            }

            // ---- Putting it together ----

            // The games' left is our right, so everything is mirrored; that also turns the faces over.
            void Add(Mesh mesh, Look look, Matrix3D place)
            {
                var part = look.Part;
                double votes = 0;
                // A few points don't say which way they face: go by the faces around them.
                if (mesh.Normals.Any(n => !(n.LengthSquared > 1e-6)))
                {
                    var around = new Vector3D[mesh.Points.Length];
                    for (int i = 0; i + 2 < mesh.Corners.Length; i += 3)
                    {
                        int a = mesh.Corners[i], b = mesh.Corners[i + 1], c = mesh.Corners[i + 2];
                        var flat = Vector3D.CrossProduct(mesh.Points[b] - mesh.Points[a], mesh.Points[c] - mesh.Points[a]);
                        if (Vector3D.DotProduct(flat, mesh.Normals[a] + mesh.Normals[b] + mesh.Normals[c]) < 0) flat = -flat;
                        around[a] += flat; around[b] += flat; around[c] += flat;
                    }
                    for (int i = 0; i < around.Length; i++) if (!(mesh.Normals[i].LengthSquared > 1e-6)) mesh.Normals[i] = around[i].LengthSquared > 0 ? around[i] : new Vector3D(0, 1, 0);
                }
                for (int i = 0; i + 2 < mesh.Corners.Length; i += 3)
                {
                    int a = mesh.Corners[i], b = mesh.Corners[i + 1], c = mesh.Corners[i + 2];
                    votes += Vector3D.DotProduct(Vector3D.CrossProduct(mesh.Points[b] - mesh.Points[a], mesh.Points[c] - mesh.Points[a]), mesh.Normals[a] + mesh.Normals[b] + mesh.Normals[c]);
                }
                var points = new Point3D[mesh.Points.Length];
                var normals = new Vector3D[points.Length];
                for (int i = 0; i < points.Length; i++)
                {
                    var p = place.Transform(mesh.Points[i]);
                    var n = place.Transform(mesh.Normals[i]);
                    if (double.IsNaN(p.X + p.Y + p.Z) || double.IsInfinity(p.X + p.Y + p.Z)) throw new InvalidDataException();
                    if (n.LengthSquared > 0) n.Normalize();
                    if (double.IsNaN(n.X + n.Y + n.Z)) n = new Vector3D(0, 1, 0);
                    points[i] = new Point3D(-p.X, p.Y, p.Z);
                    normals[i] = new Vector3D(-n.X, n.Y, n.Z);
                }
                int first = part.Points.Count;
                part.Points.AddRange(points);
                part.Normals.AddRange(normals);
                // The star fort has a few that make no sense.
                part.Uvs.AddRange(mesh.Uvs.Select(uv => Math.Abs(uv.X) < 10000 && Math.Abs(uv.Y) < 10000 ? uv : new Point()));
                for (int i = 0; i + 2 < mesh.Corners.Length; i += 3)
                {
                    int a = first + mesh.Corners[i], b = first + mesh.Corners[i + 1], c = first + mesh.Corners[i + 2];
                    if (a != b && b != c && a != c) part.Faces.Add(votes >= 0 ? new[] { a, c, b } : new[] { a, b, c });
                }
            }

            Look Plain(string name, Color colour)
            {
                Look look;
                if (looks.TryGetValue("|" + name, out look)) return look;
                looks["|" + name] = look = new Look { Part = new Part { Material = name, Color = colour } };
                model.Parts.Add(look.Part);
                return look;
            }

            Look LookFor(string picture, string near, bool cut, string holes = null)
            {
                string path = FindPicture(picture, near);
                if (path == null) return Plain(picture == "" ? "plain" : Regex.Replace(Path.GetFileNameWithoutExtension(picture.Split('\\').Last()), "_diffuse$", "", RegexOptions.IgnoreCase), Color.FromRgb(0x9A, 0x98, 0x92));
                Look look;
                if (looks.TryGetValue(path, out look)) return look;
                string name = Regex.Replace(Path.GetFileNameWithoutExtension(path), "_diffuse$", "", RegexOptions.IgnoreCase);
                if (name.StartsWith("texture", StringComparison.OrdinalIgnoreCase))
                {
                    // Named after the folder it's in, passing over ones like "tex".
                    string folder = Path.GetDirectoryName(path);
                    while (Regex.IsMatch(Path.GetFileName(folder), @"^(tex.*|\d+)$", RegexOptions.IgnoreCase)) folder = Path.GetDirectoryName(folder);
                    name = Path.GetFileName(folder);
                }
                string unique = name;
                for (int i = 2; !names.Add(unique); i++) unique = name + "_" + i;
                look = new Look { Part = new Part { Material = unique, ImageName = unique }, Cut = cut };
                try
                {
                    var image = Open(path);
                    if (image != null && holes != null && FindPicture(holes, near) != null)
                    {
                        var mask = Open(FindPicture(holes, near));
                        if (mask != null)
                            for (int y = 0; y < image.Height; y++)
                                for (int x = 0; x < image.Width; x++)
                                    image.Pixels[(y * image.Width + x) * 4 + 3] = mask.Pixels[(y * mask.Height / image.Height * mask.Width + x * mask.Width / image.Width) * 4 + 1];
                    }
                    if (image != null)
                    {
                        if (recipe.Kind == Kind.Person || (recipe.Kind == Kind.Variant && !near.StartsWith("variantmodels\\equipment", StringComparison.OrdinalIgnoreCase) && !near.Equals(Armoury, StringComparison.OrdinalIgnoreCase))) Dye(image, path);
                        for (int i = 3; i < image.Pixels.Length; i += 4) image.Pixels[i] = (byte)(!cut || image.Pixels[i] > 127 ? 255 : 0);
                        look.Part.Image = Images.Make(image.Width, image.Height, image.Pixels);
                    }
                }
                catch (Exception e) { if (!Damaged(e)) throw; }
                look.Cut = cut && look.Part.Image != null;
                looks[path] = look;
                model.Parts.Add(look.Part);
                return look;
            }

            Picture Open(string path)
            {
                var data = store.Read(path);
                return Dds.Is(data, 0, data.Length) ? Dds.Read(data, 0, data.Length, 2048) : Tga.Read(data, 2048);
            }

            // Only the name is given; several pictures can share it, and the right one is near the model.
            string FindPicture(string picture, string near)
            {
                if (picture.Contains("\\"))
                    foreach (var ext in new[] { "", ".dds", ".tga" }) if (store.Files.ContainsKey(picture + ext)) return picture + ext;
                string name = picture.Split('\\', '/').Last();
                List<string> found;
                if (!store.Pictures.TryGetValue(name, out found) && !store.Pictures.TryGetValue(Path.GetFileNameWithoutExtension(name), out found) && !store.Pictures.TryGetValue(name + "_diffuse", out found)) return null;
                for (string folder = Path.GetDirectoryName(near); !string.IsNullOrEmpty(folder); folder = Path.GetDirectoryName(folder))
                {
                    var closest = found.Where(f => f.StartsWith(folder + "\\", StringComparison.OrdinalIgnoreCase)).OrderBy(f => f.Length).FirstOrDefault();
                    if (closest != null) return closest;
                }
                return found.FirstOrDefault(f => !f.StartsWith("testdata", StringComparison.OrdinalIgnoreCase)) ?? found[0];
            }

            static readonly double[,] Spots = { { .34, .33 }, { .02, .02 }, { .96, .02 }, { .02, .96 }, { .5, .48 }, { .48, .02 }, { .02, .48 } };

            // A see-through picture only matters where a face really uses it.
            static void Settle(Part part)
            {
                int w = part.Image.PixelWidth, h = part.Image.PixelHeight;
                var pixels = Images.Pixels(part.Image);
                foreach (var face in part.Faces)
                    for (int i = 0; i < Spots.GetLength(0); i++)
                    {
                        double a = Spots[i, 0], b = Spots[i, 1], c = 1 - a - b;
                        Point p = part.Uvs[face[0]], q = part.Uvs[face[1]], r = part.Uvs[face[2]];
                        double u = p.X * a + q.X * b + r.X * c, v = p.Y * a + q.Y * b + r.Y * c;
                        int x = Math.Max(0, Math.Min(w - 1, (int)((u - Math.Floor(u)) * w))), y = Math.Max(0, Math.Min(h - 1, (int)((v - Math.Floor(v)) * h)));
                        if (pixels[(y * w + x) * 4 + 3] < 128) { part.Transparent = true; return; }
                    }
                for (int i = 3; i < pixels.Length; i += 4) pixels[i] = 255;
                part.Image = Images.Make(w, h, pixels);
            }
        }
    }
}
