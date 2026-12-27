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
    // Transport Fever 2. A .mdl lists the pieces of a model and where they go, a .msh (with its .msh.blob) holds one piece's shape
    // and a .mtl says which pictures cover it. The game, its extra packs and each mod keep them in a "res" folder, loose or zipped.
    public class TransportFever
    {
        static readonly HashSet<string> Useful = new HashSet<string> { ".mdl", ".msh", ".blob", ".mtl", ".dds", ".tga" };

        // One "res" folder: the game's own, or a mod's.
        class Pack
        {
            public string Folder, Label;
            public readonly Dictionary<string, VFile> Files = new Dictionary<string, VFile>(StringComparer.OrdinalIgnoreCase);
        }

        readonly Dictionary<string, Pack> packs = new Dictionary<string, Pack>(StringComparer.OrdinalIgnoreCase);
        readonly Dictionary<ModelEntry, Pack> owners = new Dictionary<ModelEntry, Pack>();
        readonly Dictionary<string, VFile> all = new Dictionary<string, VFile>(StringComparer.OrdinalIgnoreCase);
        Pack game = new Pack();

        // ---- Finding models ----

        public List<ModelEntry> Scan(string root, List<Source> sources, CancellationToken cancel)
        {
            root = root.TrimEnd('\\');
            var folders = new Stack<string>();
            folders.Push(root);
            // Mods from the Steam Workshop are kept next to the game's library.
            var common = Path.GetDirectoryName(root);
            if (common != null && Path.GetFileName(common).Equals("common", StringComparison.OrdinalIgnoreCase))
            {
                string workshop = Path.Combine(Path.GetDirectoryName(common), @"workshop\content\1066780");
                if (Directory.Exists(workshop)) folders.Push(workshop);
            }
            var loose = new Dictionary<string, Source>(StringComparer.OrdinalIgnoreCase);
            while (folders.Count > 0)
            {
                cancel.ThrowIfCancellationRequested();
                FileSystemInfo[] items;
                try { items = new DirectoryInfo(folders.Pop()).GetFileSystemInfos(); }
                catch (Exception) { continue; }   // no permission: leave it out
                foreach (var item in items)
                {
                    if (item is DirectoryInfo)
                    {
                        if ((item.Attributes & FileAttributes.ReparsePoint) == 0) folders.Push(item.FullName);
                        continue;
                    }
                    int res = item.FullName.IndexOf(@"\res\", StringComparison.OrdinalIgnoreCase);
                    string ext = item.Extension.ToLowerInvariant();
                    if (res < 0 || (ext != ".zip" && !Useful.Contains(ext))) continue;
                    string home = item.FullName.Substring(0, res), path = item.FullName.Substring(res + 5).Replace('\\', '/');
                    if (ext == ".zip")
                    {
                        cancel.ThrowIfCancellationRequested();
                        if (path.StartsWith("audio/", StringComparison.OrdinalIgnoreCase)) continue;
                        Source zip;
                        try { zip = Source.Archive(item.FullName, "", p => Useful.Contains(Path.GetExtension(p).ToLowerInvariant())); }
                        catch (Exception) { continue; }   // damaged or not really a zip
                        sources.Add(zip);
                        string inside = path.Contains("/") ? path.Substring(0, path.LastIndexOf('/') + 1) : "";
                        foreach (var file in zip.Files.Values) Add(home, inside + file.Path, file);
                    }
                    else
                    {
                        Source folder;
                        if (!loose.TryGetValue(home, out folder)) { loose[home] = folder = Source.Folder(home + "\\res\\"); sources.Add(folder); }
                        folder.Add(path);
                        Add(home, path, folder.Files[path]);
                    }
                }
            }

            game = packs.Values.FirstOrDefault(p => p.Label == "") ?? game;
            var entries = new List<ModelEntry>();
            foreach (var pack in packs.Values)
                foreach (var file in pack.Files.Where(f => f.Key.StartsWith("models/model/", StringComparison.OrdinalIgnoreCase) && f.Value.Extension == ".mdl"))
                {
                    cancel.ThrowIfCancellationRequested();
                    if (!HasShape(file.Value) || file.Key.IndexOf(".mdl/", StringComparison.OrdinalIgnoreCase) >= 0) continue;   // the second kind are the game's own leftovers
                    string path = file.Key.Substring(13, file.Key.Length - 17);
                    int slash = path.LastIndexOf('/');
                    string folder = slash < 0 ? "" : path.Substring(0, slash);
                    var entry = new ModelEntry { File = file.Value, Name = path.Substring(slash + 1), Folder = (pack.Label + "/" + folder).Trim('/') };
                    owners[entry] = pack;
                    entries.Add(entry);
                }
            return entries;
        }

        static readonly Regex Piece = new Regex("\\b(?:mesh|skin)\\s*=\\s*[\"'][^\"']");

        // Many files only mark where people walk or lights shine.
        static bool HasShape(VFile file)
        {
            try { return Piece.IsMatch(Encoding.UTF8.GetString(file.Read())); }
            catch (Exception) { return true; }   // damaged: explained when it's opened
        }

        void Add(string home, string path, VFile file)
        {
            Pack pack;
            if (!packs.TryGetValue(home, out pack)) packs[home] = pack = new Pack { Folder = home, Label = LabelFor(home) };
            pack.Files[path] = file;
            if (!all.ContainsKey(path)) all[path] = file;
        }

        // "" for the game itself, otherwise "Mods/" and the mod's name.
        static string LabelFor(string home)
        {
            string parent = Path.GetFileName(Path.GetDirectoryName(home) ?? "").ToLowerInvariant(), name = Path.GetFileName(home);
            if (parent != "mods" && parent != "dlcs" && !parent.All(char.IsDigit) && !name.All(char.IsDigit)) return "";
            try
            {
                string about = File.ReadAllText(Path.Combine(home, "mod.lua")), words = Path.Combine(home, "strings.lua");
                var match = Regex.Match(about, "\\bname\\s*=\\s*(?:_\\s*\\(\\s*)?[\"']([^\"'\\r\\n]+)[\"']");
                if (match.Success)
                {
                    string found = match.Groups[1].Value;
                    if (File.Exists(words))   // a stand-in, with the real name kept with the translations
                    {
                        string text = File.ReadAllText(words), key = "\\[?[\"']?" + Regex.Escape(found) + "[\"']?\\]?\\s*=\\s*[\"]([^\"\\r\\n]+)[\"]";
                        int english = Math.Max(0, Regex.Match(text, "\\ben\\s*=\\s*\\{").Index);
                        var real = Regex.Match(text.Substring(english), key);
                        if (real.Success) found = real.Groups[1].Value;
                    }
                    if (!Regex.IsMatch(found, "^[A-Z0-9_]+$|^mod_?name$", RegexOptions.IgnoreCase) || found.Contains(" ")) name = found;
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            name = Regex.Replace(name, "^urbangames_|_\\d+$", "").Replace('_', ' ').Replace('/', '-').Trim();
            return "Mods/" + name;
        }

        // ---- Loading ----

        public ModelData Load(ModelEntry entry)
        {
            try { return new Builder(this, owners[entry], entry).Build(); }
            catch (Exception e)
            {
                if (Damaged(e)) throw new ModelException("This model is damaged, or stored in a way Model Converter doesn't know.");
                throw;
            }
        }

        static bool Damaged(Exception e) { return e is InvalidDataException || e is EndOfStreamException || e is IndexOutOfRangeException || e is ArgumentException || e is OverflowException; }

        class Builder
        {
            readonly TransportFever tf;
            readonly Pack pack;
            readonly ModelData model = new ModelData();
            readonly LuaTable file;
            readonly bool vehicle;
            readonly List<double[]> colours = new List<double[]>();   // the first set the model can come in
            readonly Dictionary<string, Shape> shapes = new Dictionary<string, Shape>(StringComparer.OrdinalIgnoreCase);
            readonly Dictionary<string, Look> looks = new Dictionary<string, Look>(StringComparer.OrdinalIgnoreCase);
            readonly Dictionary<string, Picture> pictures = new Dictionary<string, Picture>(StringComparer.OrdinalIgnoreCase);
            readonly Dictionary<string, string> names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            int limit = 2048;

            public Builder(TransportFever tf, Pack pack, ModelEntry entry)
            {
                this.tf = tf;
                this.pack = pack;
                file = LuaTable.Read(Encoding.UTF8.GetString(entry.File.Read()));
                vehicle = ("/" + entry.Folder + "/").IndexOf("/vehicle/", StringComparison.OrdinalIgnoreCase) >= 0;
                var about = file.Table("metadata");
                var choices = about == null || about.Table("colorConfig") == null ? null : about.Table("colorConfig").Table("configs");
                var first = choices == null ? null : choices.Tables.FirstOrDefault();
                if (first != null) colours.AddRange(first.Tables.Select(c => c.Numbers).Where(c => c.Length == 3));
            }

            // Mods can use the game's own files, and now and then another mod's.
            byte[] Read(string path)
            {
                VFile found;
                if (!pack.Files.TryGetValue(path, out found) && !tf.game.Files.TryGetValue(path, out found) && !tf.all.TryGetValue(path, out found)) return null;
                return found.Read();
            }

            public ModelData Build()
            {
                var versions = file.Table("lods");   // from the most detailed to the simplest
                var nodes = new List<KeyValuePair<LuaTable, Matrix3D>>();
                if (versions != null)
                    foreach (var version in versions.Tables)
                    {
                        if (version.Table("node") != null) Collect(version.Table("node"), Matrix3D.Identity, nodes, 0);
                        if (nodes.Count > 0) break;
                    }
                if (nodes.SelectMany(n => Materials(n.Key)).Distinct().Count() > 24) limit = 1024;
                foreach (var node in nodes) AddNode(node.Key, node.Value);
                Finish();
                if (model.Parts.Count == 0) throw model.Missing > 0 ? new InvalidDataException() : (Exception)new ModelException("This file has no shape of its own. The game uses it as a marker or a helper.");
                return model;
            }

            static IEnumerable<string> Materials(LuaTable node)
            {
                var list = node.Table("materials") ?? node.Table("skinMaterials");
                return list == null ? Enumerable.Empty<string>() : list.Items.Select(m => m as string ?? "");
            }

            static void Collect(LuaTable node, Matrix3D place, List<KeyValuePair<LuaTable, Matrix3D>> nodes, int depth)
            {
                if (depth > 100) throw new InvalidDataException();
                var own = node.Table("transf");
                var m = own == null ? null : own.Numbers;
                // People and animals are stored standing where they belong; their own position is for the bones that move them.
                if (node.Text("skin") != null) nodes.Add(new KeyValuePair<LuaTable, Matrix3D>(node, place));
                if (m != null && m.Length == 16) place = new Matrix3D(m[0], m[1], m[2], m[3], m[4], m[5], m[6], m[7], m[8], m[9], m[10], m[11], m[12], m[13], m[14], m[15]) * place;
                if (node.Text("mesh") != null && node.Text("skin") == null) nodes.Add(new KeyValuePair<LuaTable, Matrix3D>(node, place));
                var children = node.Table("children");
                if (children != null) foreach (var child in children.Tables) Collect(child, place, nodes, depth + 1);
            }

            void AddNode(LuaTable node, Matrix3D place)
            {
                string name = node.Text("mesh") ?? node.Text("skin");
                Shape shape;
                if (!shapes.TryGetValue(name, out shape))
                {
                    // One damaged piece shouldn't lose the whole model.
                    try
                    {
                        byte[] about = Read("models/mesh/" + name), data = Read("models/mesh/" + name + ".blob");
                        if (about == null || data == null) throw new InvalidDataException();
                        shape = new Shape(LuaTable.Read(Encoding.UTF8.GetString(about)), data);
                    }
                    catch (Exception e)
                    {
                        if (!Damaged(e)) throw;
                        model.Missing++;
                    }
                    shapes[name] = shape;
                }
                if (shape == null) return;
                var materials = Materials(node).ToList();
                for (int i = 0; i < shape.Groups.Count; i++)
                {
                    var look = LookFor(i < materials.Count ? materials[i] : materials.LastOrDefault() ?? "");
                    if (look == null) continue;
                    if (look.Part == null)
                    {
                        look.Part = new Part { Material = look.Name, Color = look.Colour, Image = look.Image, ImageName = look.ImageName, Transparent = look.Image != null && Images.HasTransparency(look.Image) };
                        model.Parts.Add(look.Part);
                    }
                    try { shape.AddTo(look.Part, shape.Groups[i], place); }
                    catch (Exception e)
                    {
                        if (!Damaged(e)) throw;
                        model.Missing++;
                    }
                }
            }

            // Parts that share a picture with glass aren't see-through themselves; glass comes last, so what's behind it shows.
            void Finish()
            {
                model.Parts.RemoveAll(p => p.Faces.Count == 0);
                foreach (var look in looks.Values.Where(l => l != null && l.Part != null && l.Part.Transparent && !l.Glass)) look.Part.Transparent = HasHoles(look.Part);
                var glass = new HashSet<Part>(looks.Values.Where(l => l != null && l.Glass).Select(l => l.Part));
                var order = model.Parts.OrderBy(p => glass.Contains(p)).ToList();
                model.Parts.Clear();
                model.Parts.AddRange(order);
            }

            static readonly double[,] Spots = { { .34, .33 }, { .02, .02 }, { .96, .02 }, { .02, .96 }, { .5, .48 }, { .48, .02 }, { .02, .48 }, { .6, .2 }, { .2, .6 }, { .2, .2 } };

            static bool HasHoles(Part part)
            {
                int w = part.Image.PixelWidth, h = part.Image.PixelHeight;
                var pixels = Images.Pixels(part.Image);
                foreach (var face in part.Faces)
                    for (int i = 0; i < Spots.GetLength(0); i++)
                    {
                        double a = Spots[i, 0], b = Spots[i, 1], c = 1 - a - b;
                        Point p = part.Uvs[face[0]], q = part.Uvs[face[1]], r = part.Uvs[face[2]];
                        double u = p.X * a + q.X * b + r.X * c, v = p.Y * a + q.Y * b + r.Y * c;
                        int x = Math.Min(w - 1, (int)((u - Math.Floor(u)) * w)), y = Math.Min(h - 1, (int)((v - Math.Floor(v)) * h));
                        if (pixels[(y * w + x) * 4 + 3] < 128) return true;
                    }
                return false;
            }

            // ---- Materials ----

            class Look
            {
                public string Name, ImageName;
                public Color Colour = Color.FromRgb(0x9A, 0x9C, 0x9E);
                public BitmapSource Image;
                public bool Glass;
                public Part Part;
            }

            Look LookFor(string material)
            {
                Look look;
                if (looks.TryGetValue(material, out look)) return look;
                look = new Look { Name = Path.GetFileNameWithoutExtension(material) };
                if (look.Name == "") look.Name = "plain";
                looks[material] = look;
                LuaTable about;
                try
                {
                    var data = Read("models/material/" + material);
                    if (data == null) return look;
                    about = LuaTable.Read(Encoding.UTF8.GetString(data));
                }
                catch (Exception e) { if (!Damaged(e)) throw; return look; }

                var settings = about.Table("params") ?? new LuaTable();
                string kind = about.Text("type") ?? "";
                // Lamps that are lit are drawn over the lamps themselves; billboards are flat stand-ins for far away.
                if (kind.StartsWith("BILLBOARD") || (kind == "EMISSIVE" && vehicle)) return looks[material] = null;

                bool hasAlpha = kind.Contains("TRANSPARENT") || kind == "LEAF_CARD";
                var test = settings.Table("alpha_test") ?? new LuaTable();
                look.Glass = hasAlpha && !test.Flag("cutout");
                double alphaScale = settings.Table("alpha_scale") == null ? 1 : settings.Table("alpha_scale").Number("alphaScale", 1);
                double threshold = look.Glass ? -1 : test.Number("alphaThreshold", 0.5) * 255;
                var scale = settings.Table("albedo_scale") == null || settings.Table("albedo_scale").Table("albedoScale") == null ? null : settings.Table("albedo_scale").Table("albedoScale").Numbers;
                if (scale == null || scale.Length != 3 || scale.All(v => v == 1)) scale = null;

                string main = PictureName(settings, "map_albedo_opacity") ?? PictureName(settings, "map_albedo") ?? PictureName(settings, "map_emissive");
                var picture = Find(main);
                if (picture == null) return look;
                Picture mask = null;
                var blend = settings.Table("color_blend");
                if (colours.Count > 0 && kind.Contains("CBLEND")) mask = Find(PictureName(settings, "map_cblend_dirt_rust") ?? PictureName(settings, "map_cblend"));
                var strengths = blend == null || blend.Table("albedoScales") == null ? new double[0] : blend.Table("albedoScales").Numbers;

                string key = main + "|" + (hasAlpha ? look.Glass ? "glass" + alphaScale : "cut" + threshold : "") + "|" + (mask == null ? "" : "paint" + string.Join(",", strengths)) + "|" + (scale == null ? "" : string.Join(",", scale));
                look.ImageName = NameFor(key, Path.GetFileNameWithoutExtension(main) + (hasAlpha && look.Glass ? "_glass" : ""));
                var twin = looks.Values.FirstOrDefault(l => l != null && l != look && l.Image != null && l.ImageName == look.ImageName);
                look.Image = twin != null ? twin.Image : Paint(picture, mask, strengths, kind.Contains("CBLEND4") ? 4 : 1, scale, hasAlpha, alphaScale, threshold);
                return look;
            }

            static string PictureName(LuaTable settings, string which) { return settings.Table(which) == null ? null : settings.Table(which).Text("fileName"); }

            // Different pictures can have the same file name.
            string NameFor(string key, string name)
            {
                string other, wanted = name;
                for (int i = 2; names.TryGetValue(wanted, out other) && other != key; i++) wanted = name + "_" + i;
                names[wanted] = key;
                return wanted;
            }

            // Follows the game's own rules: where the mask is dark, the surface takes on the paint's colour.
            BitmapSource Paint(Picture from, Picture mask, double[] strengths, int layers, double[] scale, bool hasAlpha, double alphaScale, double threshold)
            {
                var to = new byte[from.Pixels.Length];
                var paints = colours.Take(layers).ToList();
                System.Threading.Tasks.Parallel.For(0, from.Height, y =>
                {
                    var c = new double[3];
                    for (int x = 0; x < from.Width; x++)
                    {
                        int at = (y * from.Width + x) * 4;
                        for (int k = 0; k < 3; k++) c[k] = from.Pixels[at + 2 - k] / 255.0;
                        if (mask != null)
                        {
                            int m = (y * mask.Height / from.Height * mask.Width + x * mask.Width / from.Width) * 4;
                            for (int layer = 0; layer < paints.Count; layer++)
                            {
                                double keep = mask.Pixels[m + (layer < 3 ? 2 - layer : 3)] / 255.0;
                                if (keep >= 1 || paints[layer][0] < 0) continue;
                                double grey = (0.2126 * c[0] + 0.7152 * c[1] + 0.0722 * c[2]) * (layer < strengths.Length ? strengths[layer] : 1);
                                for (int k = 0; k < 3; k++)
                                {
                                    double paint = paints[layer][k], under = grey + (c[k] - grey) * keep;
                                    double mixed = paint < 0.5 ? 2 * under * paint : 1 - 2 * (1 - under) * (1 - paint);
                                    mixed = Math.Max(0, Math.Min(1, mixed));
                                    c[k] = mixed + (c[k] - mixed) * keep;
                                }
                            }
                        }
                        for (int k = 0; k < 3; k++) to[at + 2 - k] = (byte)Math.Round(255 * Math.Max(0, Math.Min(1, scale == null ? c[k] : c[k] * scale[k])));
                        double alpha = hasAlpha ? from.Pixels[at + 3] * alphaScale : 255;
                        to[at + 3] = threshold < 0 ? (byte)Math.Min(255, alpha) : (byte)(alpha > threshold ? 255 : 0);
                    }
                });
                return Images.Make(from.Width, from.Height, to);
            }

            // Null if it's missing, damaged, or a kind that isn't supported.
            Picture Find(string name)
            {
                if (name == null) return null;
                Picture picture;
                if (pictures.TryGetValue(name, out picture)) return picture;
                string path = "textures/" + name.Replace('\\', '/'), bare = path.Contains(".") ? path.Substring(0, path.LastIndexOf('.')) : path;
                var data = Read(path) ?? Read(bare + ".dds") ?? Read(bare + ".tga");
                if (data != null)
                    try { picture = Dds.Is(data, 0, data.Length) ? Dds.Read(data, 0, data.Length, limit) : Tga.Read(data, limit); }
                    catch (Exception e) { if (!Damaged(e)) throw; }
                return pictures[name] = picture;
            }
        }

        // ---- Shapes ----

        // Positions, normals and texture places are separate lists, each with its own numbering.
        class Shape
        {
            class List { public int Start, Count, Size; }
            public class Group { public int[] Points, Normals, Uvs, Offsets; public bool Cards; }

            readonly byte[] data;
            readonly List points, middles, normals, uvs, offsets;   // leaves are laid out around the middle of their cluster
            public readonly System.Collections.Generic.List<Group> Groups = new System.Collections.Generic.List<Group>();

            public Shape(LuaTable about, byte[] data)
            {
                this.data = data;
                var lists = about.Table("vertexAttr");
                if (lists == null || about.Table("subMeshes") == null) throw new InvalidDataException();
                points = Find(lists, "position");
                middles = Find(lists, "positionAmbient");
                normals = Find(lists, "normal");
                uvs = Find(lists, "uv0");
                offsets = Find(lists, "offset");
                if ((points == null || points.Size < 3) && (middles == null || middles.Size < 3)) throw new InvalidDataException();
                foreach (var group in about.Table("subMeshes").Tables)
                {
                    var numbers = group.Table("indices");
                    if (numbers == null) { Groups.Add(new Group { Points = new int[0] }); continue; }
                    bool cards = numbers.Table("position") == null;
                    var at = Numbers(numbers, cards ? "positionAmbient" : "position") ?? new int[0];
                    Groups.Add(new Group { Points = at, Normals = Numbers(numbers, "normal"), Uvs = Numbers(numbers, "uv0"), Offsets = Numbers(numbers, "offset"), Cards = cards });
                }
            }

            List Find(LuaTable lists, string name)
            {
                var t = lists.Table(name);
                if (t == null) return null;
                int start = checked((int)t.Number("offset", 0)), bytes = checked((int)t.Number("count", 0)), size = (int)t.Number("numComp", 0);
                if (start < 0 || bytes < 0 || size < 1 || size > 4 || start > data.Length - bytes) throw new InvalidDataException();
                return new List { Start = start, Count = bytes / (4 * size), Size = size };
            }

            int[] Numbers(LuaTable numbers, string name)
            {
                var t = numbers.Table(name);
                if (t == null) return null;
                int start = checked((int)t.Number("offset", 0)), bytes = checked((int)t.Number("count", 0));
                if (start < 0 || bytes < 0 || start > data.Length - bytes) throw new InvalidDataException();
                var all = new int[bytes / 4];
                Buffer.BlockCopy(data, start, all, 0, all.Length * 4);
                return all;
            }

            float Get(List list, int item, int part)
            {
                if (item < 0 || item >= list.Count) throw new InvalidDataException();
                return BitConverter.ToSingle(data, list.Start + 4 * (item * list.Size + part));
            }

            public void AddTo(Part part, Group group, Matrix3D place)
            {
                bool hasNormals = normals != null && normals.Size >= 3 && group.Normals != null && group.Normals.Length >= group.Points.Length;
                bool hasUvs = uvs != null && uvs.Size >= 2 && group.Uvs != null && group.Uvs.Length >= group.Points.Length;
                var places = group.Cards ? middles : points;
                if (places == null && group.Points.Length > 0) throw new InvalidDataException();
                bool cards = offsets != null && offsets.Size >= 3 && group.Offsets != null && group.Offsets.Length >= group.Points.Length;
                bool mirrored = place.Determinant < 0;
                var known = new Dictionary<Tuple<int, int, int, int>, int>();
                // Read everything first, so a damaged piece adds nothing.
                var p = new System.Collections.Generic.List<Point3D>();
                var n = new System.Collections.Generic.List<Vector3D>();
                var t = new System.Collections.Generic.List<Point>();
                var faces = new System.Collections.Generic.List<int[]>();
                int first = part.Points.Count;
                for (int i = 0; i + 2 < group.Points.Length; i += 3)
                {
                    var face = new int[3];
                    for (int k = 0; k < 3; k++)
                    {
                        int at = i + k, number;
                        var key = Tuple.Create(group.Points[at], hasNormals ? group.Normals[at] : -1, hasUvs ? group.Uvs[at] : -1, cards ? group.Offsets[at] : -1);
                        if (!known.TryGetValue(key, out number))
                        {
                            known[key] = number = p.Count;
                            var point = new Point3D(Get(places, key.Item1, 0), Get(places, key.Item1, 1), Get(places, key.Item1, 2));
                            if (cards) point += new Vector3D(Get(offsets, key.Item4, 0), Get(offsets, key.Item4, 1), Get(offsets, key.Item4, 2));
                            point = place.Transform(point);
                            var normal = hasNormals ? place.Transform(new Vector3D(Get(normals, key.Item2, 0), Get(normals, key.Item2, 1), Get(normals, key.Item2, 2))) : new Vector3D();
                            if (normal.LengthSquared > 0) normal.Normalize();
                            if (double.IsNaN(point.X + point.Y + point.Z) || double.IsInfinity(point.X + point.Y + point.Z)) throw new InvalidDataException();
                            // The game's "up" is Z.
                            p.Add(new Point3D(point.X, point.Z, -point.Y));
                            n.Add(new Vector3D(normal.X, normal.Z, -normal.Y));
                            t.Add(hasUvs ? new Point(Get(uvs, key.Item3, 0), Get(uvs, key.Item3, 1)) : new Point());
                        }
                        face[mirrored && k > 0 ? 3 - k : k] = number;
                    }
                    if (face[0] == face[1] || face[1] == face[2] || face[0] == face[2]) continue;
                    if (!hasNormals)
                    {
                        var flat = Vector3D.CrossProduct(p[face[1]] - p[face[0]], p[face[2]] - p[face[0]]);
                        foreach (int corner in face) n[corner] += flat;
                    }
                    faces.Add(new[] { first + face[0], first + face[1], first + face[2] });
                }
                part.Points.AddRange(p);
                part.Normals.AddRange(n);
                part.Uvs.AddRange(t);
                part.Faces.AddRange(faces);
            }
        }
    }

    // Targa pictures: plain or run-length packed, in colour or grey.
    public static class Tga
    {
        public static Picture Read(byte[] d, int limit)
        {
            int kind = d[2], width = BitConverter.ToUInt16(d, 12), height = BitConverter.ToUInt16(d, 14), bytes = d[16] / 8, at = 18 + d[0];
            if (width < 1 || height < 1 || width > 16384 || height > 16384 || d[1] != 0) return null;
            bool packed = kind == 10 || kind == 11, grey = kind == 3 || kind == 11;
            if ((kind != 2 && !packed && !grey) || (grey ? bytes != 1 : bytes != 3 && bytes != 4)) return null;
            bool fromTop = (d[17] & 32) != 0;
            var picture = new Picture { Width = width, Height = height, Pixels = new byte[checked(width * height * 4)] };
            int left = 0;
            bool repeat = false;
            for (int i = 0; i < width * height; i++)
            {
                if (packed && left == 0) { repeat = d[at] > 127; left = (d[at++] & 127) + 1; }
                int to = ((fromTop ? i / width : height - 1 - i / width) * width + i % width) * 4;
                for (int c = 0; c < 4; c++) picture.Pixels[to + c] = c == 3 && bytes < 4 ? (byte)255 : d[at + (grey ? 0 : c)];
                left--;
                if (!packed || !repeat || left == 0) at += bytes;
            }
            while (Math.Max(picture.Width, picture.Height) > limit) picture = picture.Halve();
            return picture;
        }
    }
}
