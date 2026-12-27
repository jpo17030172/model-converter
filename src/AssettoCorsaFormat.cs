using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows;
using System.Windows.Media.Imaging;
using System.Windows.Media.Media3D;

namespace ModelConverter
{
    // Assetto Corsa's .kn5 files: textures, then materials, then a tree of parts.
    // A car's paint is in its "skins" folders, which replace textures by name. A track is several files, listed in models*.ini.
    public class AssettoCorsa
    {
        const long PictureBudget = 512L << 20;   // bytes of unpacked textures; above this, smaller versions are used
        const string WholeTrack = ".ini";

        // ---- Finding models ----

        public List<ModelEntry> List(List<VFile> files, CancellationToken cancel)
        {
            var entries = new List<ModelEntry>();
            foreach (var group in files.GroupBy(f => Path.GetDirectoryName(f.DiskPath), StringComparer.OrdinalIgnoreCase))
            {
                cancel.ThrowIfCancellationRequested();
                var here = group.Where(f => !Path.GetFileName(f.DiskPath).Equals("collider.kn5", StringComparison.OrdinalIgnoreCase)).ToList();   // invisible, only for crashes
                if (here.Count == 0) continue;
                string folder = Slashes(Path.GetDirectoryName(here[0].Path)), name = Path.GetFileName(group.Key);
                foreach (var f in here) entries.Add(new ModelEntry { File = f, Folder = folder, Name = Path.GetFileNameWithoutExtension(f.Path) });

                var layouts = InFolder(group.Key, "models*.ini", false);
                foreach (var ini in layouts)
                {
                    string layout = Path.GetFileNameWithoutExtension(ini).Substring(6).Trim('_', ' ');
                    entries.Add(new ModelEntry { File = here[0], Item = Path.GetFileName(ini), Folder = folder, Name = name + (layout == "" ? "" : " " + layout) + " (whole track)" });
                }
                if (layouts.Length > 0) continue;
                var main = here.OrderByDescending(f => Length(f.DiskPath)).First();
                foreach (var skin in Skins(group.Key))
                    entries.Add(new ModelEntry { File = main, Item = skin, Folder = folder + "/skins", Name = Path.GetFileNameWithoutExtension(main.Path) + " - " + skin });
            }
            return entries;
        }

        static string Slashes(string path) { return path.Replace('\\', '/').Trim('/'); }
        static long Length(string file) { try { return new FileInfo(file).Length; } catch (IOException) { return 0; } }

        static string[] InFolder(string folder, string pattern, bool folders)
        {
            try { return (folders ? Directory.GetDirectories(folder) : Directory.GetFiles(folder, pattern)).OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToArray(); }
            catch (IOException) { return new string[0]; }
            catch (UnauthorizedAccessException) { return new string[0]; }
        }

        static IEnumerable<string> Skins(string folder) { return InFolder(Path.Combine(folder, "skins"), null, true).Select(Path.GetFileName); }

        // ---- Reading ----

        // A place in a file's bytes.
        class Cursor
        {
            public byte[] Data;
            public int At;

            public int Int() { Need(4); At += 4; return BitConverter.ToInt32(Data, At - 4); }
            public float Float() { Need(4); At += 4; return BitConverter.ToSingle(Data, At - 4); }
            public byte Byte() { Need(1); return Data[At++]; }
            public int Skip(long bytes) { Need(bytes); int from = At; At += (int)bytes; return from; }
            public string Text() { int length = Int(); return Encoding.UTF8.GetString(Data, Skip(length), length); }
            void Need(long bytes) { if (bytes < 0 || bytes > Data.Length - At) throw new InvalidDataException(); }

            public Matrix3D Matrix()
            {
                var m = new double[16];
                for (int i = 0; i < 16; i++) m[i] = Float();
                return new Matrix3D(m[0], m[1], m[2], m[3], m[4], m[5], m[6], m[7], m[8], m[9], m[10], m[11], m[12], m[13], m[14], m[15]);
            }
        }

        class Texture { public byte[] Data; public int Start, Length; public string Owner; }

        class Material
        {
            public string Name, Shader;
            public bool Blended, Tested;
            public readonly Dictionary<string, float> Settings = new Dictionary<string, float>();
            public readonly Dictionary<string, string> Textures = new Dictionary<string, string>();
            public float Setting(string name, float otherwise) { float value; return Settings.TryGetValue(name, out value) ? value : otherwise; }
            public string TextureName(string slot) { string name; return Textures.TryGetValue(slot, out name) ? name : null; }
        }

        class Mesh
        {
            public int Material, Vertices, VertexCount, Stride, Indices, IndexCount;
            public Matrix3D Place;
            public List<KeyValuePair<string, Matrix3D>> Bones;   // null: not bendy
        }

        class Kn5
        {
            public string Name;
            public Cursor Data;
            public readonly Dictionary<string, Texture> Textures = new Dictionary<string, Texture>(StringComparer.OrdinalIgnoreCase);
            public readonly List<Material> Materials = new List<Material>();
            public readonly List<Mesh> Meshes = new List<Mesh>();
            public readonly Dictionary<string, Matrix3D> Nodes = new Dictionary<string, Matrix3D>();
            readonly HashSet<string> names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            public Kn5(string file, bool texturesOnly)
            {
                Name = Path.GetFileNameWithoutExtension(file);
                using (var stream = WarThunder.OpenShared(file)) Data = new Cursor { Data = WarThunder.ReadBytes(stream, checked((int)stream.Length)) };
                if (Encoding.ASCII.GetString(Data.Data, Data.Skip(6), 6) != "sc6969") throw new InvalidDataException();
                int version = Data.Int();
                if (version > 5) Data.Int();
                for (int i = Data.Int(); i > 0; i--)
                {
                    Data.Int();
                    string name = Data.Text();
                    int length = Data.Int();
                    Textures[name] = new Texture { Data = Data.Data, Start = Data.Skip(length), Length = length, Owner = Name };
                }
                if (texturesOnly) return;
                for (int i = Data.Int(); i > 0; i--)
                {
                    var m = new Material { Name = Data.Text(), Shader = Data.Text(), Blended = Data.Byte() == 1, Tested = Data.Byte() != 0 };
                    if (version > 4) Data.Int();
                    for (int k = Data.Int(); k > 0; k--) { string name = Data.Text(); m.Settings[name] = Data.Float(); Data.Skip(36); }
                    for (int k = Data.Int(); k > 0; k--) { string slot = Data.Text(); Data.Int(); m.Textures[slot] = Data.Text(); }
                    Materials.Add(m);
                }
                int start = Data.At;
                ReadNode(Matrix3D.Identity, true, 0, true);   // first the names, to know which parts have a better version
                Data.At = start;
                ReadNode(Matrix3D.Identity, true, 0, false);
            }

            void ReadNode(Matrix3D place, bool visible, int depth, bool namesOnly)
            {
                if (depth > 200) throw new InvalidDataException();
                int type = Data.Int();
                string name = Data.Text();
                int children = Data.Int();
                visible &= Data.Byte() != 0;
                if (namesOnly) names.Add(name);
                else visible &= !IsSpare(name);
                if (type == 1)
                {
                    place = Data.Matrix() * place;
                    if (!namesOnly && !Nodes.ContainsKey(name)) Nodes[name] = place;
                }
                else if (type == 2 || type == 3)
                {
                    Data.Skip(3);
                    var mesh = new Mesh { Place = place, Stride = type == 2 ? 44 : 76 };
                    if (type == 3)
                    {
                        mesh.Bones = new List<KeyValuePair<string, Matrix3D>>();
                        for (int i = Data.Int(); i > 0; i--) { string bone = Data.Text(); mesh.Bones.Add(new KeyValuePair<string, Matrix3D>(bone, Data.Matrix())); }
                    }
                    mesh.VertexCount = Data.Int();
                    mesh.Vertices = Data.Skip((long)mesh.VertexCount * mesh.Stride);
                    mesh.IndexCount = Data.Int();
                    mesh.Indices = Data.Skip((long)mesh.IndexCount * 2);
                    mesh.Material = Data.Int();
                    Data.Skip(12);   // layer, and the distances it shows between
                    if (type == 2) { Data.Skip(16); visible &= Data.Byte() != 0; }
                    if (visible && !namesOnly) Meshes.Add(mesh);
                }
                else throw new InvalidDataException();
                for (int i = 0; i < children; i++) ReadNode(place, visible, depth + 1, namesOnly);
            }

            // Parts the game swaps in: broken glass, spinning wheels, belts around a driver, and simple versions for a distance.
            bool IsSpare(string name)
            {
                name = name.ToUpperInvariant();
                return name.StartsWith("DAMAGE_GLASS") || (name.StartsWith("RIM_BLUR") && names.Contains(name.Replace("_BLUR", "")))
                    || (name == "COCKPIT_LR" && names.Contains("COCKPIT_HR")) || (name == "STEER_LR" && names.Contains("STEER_HR"))
                    || (name == "CINTURE_ON" && names.Contains("CINTURE_OFF"));
            }
        }

        // ---- Loading ----

        public ModelData Load(ModelEntry entry)
        {
            string file = entry.File.DiskPath, folder = Path.GetDirectoryName(file);
            try
            {
                var model = new ModelData();
                var painter = new Painter(folder);
                var pieces = new List<KeyValuePair<Kn5, Matrix3D>>();
                if (entry.Item != null && entry.Item.EndsWith(WholeTrack, StringComparison.OrdinalIgnoreCase))
                    foreach (var piece in Layout(Path.Combine(folder, entry.Item)))
                    {
                        string path = Path.Combine(folder, Path.GetFileName(piece.Key));
                        if (File.Exists(path)) pieces.Add(new KeyValuePair<Kn5, Matrix3D>(new Kn5(path, false), piece.Value));
                    }
                else pieces.Add(new KeyValuePair<Kn5, Matrix3D>(new Kn5(file, false), Matrix3D.Identity));

                // The game's own choice when nobody picks a paint job is the first.
                painter.UseSkin(entry.Item != null && !entry.Item.EndsWith(WholeTrack, StringComparison.OrdinalIgnoreCase) ? entry.Item : Skins(folder).FirstOrDefault());
                foreach (var p in pieces) painter.Add(p.Key);
                painter.Measure(pieces.SelectMany(p => p.Key.Meshes.Select(m => m.Material).Distinct().Where(m => m >= 0 && m < p.Key.Materials.Count).Select(m => p.Key.Materials[m])));
                foreach (var p in pieces) AddTo(model, p.Key, p.Value, painter);
                model.Parts.RemoveAll(p => p.Faces.Count == 0);
                if (model.Parts.Count == 0) throw new ModelException("This model has no visible shape in it.");
                return model;
            }
            catch (Exception e)
            {
                if (e is InvalidDataException || e is EndOfStreamException || e is IndexOutOfRangeException || e is ArgumentException || e is OverflowException)
                    throw new ModelException("This model is damaged, or stored in a way Model Converter doesn't know.");
                throw;
            }
        }

        // The files that make up a track, and where each goes.
        static IEnumerable<KeyValuePair<string, Matrix3D>> Layout(string ini)
        {
            foreach (Match section in Regex.Matches(File.ReadAllText(ini), @"\[MODEL_\d+\]([^\[]*)", RegexOptions.IgnoreCase))
            {
                Func<string, string> get = key => Regex.Match(section.Groups[1].Value, @"^\s*" + key + @"\s*=\s*([^;\r\n]*)", RegexOptions.IgnoreCase | RegexOptions.Multiline).Groups[1].Value.Trim();
                if (get("FILE") == "") continue;
                double[] move = Three(get("POSITION")), turn = Three(get("ROTATION"));
                var place = Matrix3D.Identity;
                place.Rotate(new Quaternion(new Vector3D(0, 0, 1), turn[2]));
                place.Rotate(new Quaternion(new Vector3D(1, 0, 0), turn[1]));
                place.Rotate(new Quaternion(new Vector3D(0, 1, 0), -turn[0]));   // the heading turns clockwise seen from above
                place.Translate(new Vector3D(move[0], move[1], move[2]));
                yield return new KeyValuePair<string, Matrix3D>(get("FILE"), place);
            }
        }

        static double[] Three(string text)
        {
            var values = new double[3];
            var parts = text.Split(',');
            for (int i = 0; i < 3 && i < parts.Length; i++) double.TryParse(parts[i], NumberStyles.Float, CultureInfo.InvariantCulture, out values[i]);
            return values;
        }

        static void AddTo(ModelData model, Kn5 kn5, Matrix3D place, Painter painter)
        {
            bool hasGlass = kn5.Materials.Any(m => m.Blended && m.Shader != "ksWindscreen" && m.Shader != "ksBrokenGlass");
            foreach (var group in kn5.Meshes.GroupBy(m => m.Material))
            {
                var material = group.Key >= 0 && group.Key < kn5.Materials.Count ? kn5.Materials[group.Key] : new Material { Name = "default", Shader = "" };
                if (material.Shader == "ksWindscreen" && hasGlass) continue;   // glare on the inside of the glass, only seen against the sun
                var part = painter.Paint(material);
                model.Parts.Add(part);
                double repeat = material.Shader.EndsWith("_UVMult") ? material.Setting("diffuseMult", 1) : 1;
                foreach (var mesh in group) AddMesh(part, kn5, mesh, place, repeat);
            }
        }

        static void AddMesh(Part part, Kn5 kn5, Mesh mesh, Matrix3D place, double repeat)
        {
            var data = kn5.Data.Data;
            int first = part.Points.Count;
            var whole = mesh.Place * place;
            Matrix3D[] bones = null;
            if (mesh.Bones != null)
                bones = mesh.Bones.Select(b => { Matrix3D now; return kn5.Nodes.TryGetValue(b.Key, out now) ? b.Value * now * place : whole; }).ToArray();
            for (int i = 0; i < mesh.VertexCount; i++)
            {
                int at = mesh.Vertices + i * mesh.Stride;
                Func<int, double> f = n => BitConverter.ToSingle(data, at + 4 * n);
                var point = new Point3D(f(0), f(1), f(2));
                var normal = new Vector3D(f(3), f(4), f(5));
                if (bones == null) { point = whole.Transform(point); normal = whole.Transform(normal); }
                else
                {
                    var p = new Vector3D();
                    var n = new Vector3D();
                    double total = 0;
                    for (int k = 0; k < 4; k++)   // each corner follows up to four bones
                    {
                        double weight = f(11 + k);
                        int bone = (int)f(15 + k);
                        if (weight <= 0 || bone < 0 || bone >= bones.Length) continue;
                        p += (Vector3D)bones[bone].Transform(point) * weight;
                        n += bones[bone].Transform(normal) * weight;
                        total += weight;
                    }
                    if (total > 0) { point = (Point3D)(p / total); normal = n; }
                    else { point = whole.Transform(point); normal = whole.Transform(normal); }
                }
                if (normal.LengthSquared > 0) normal.Normalize();
                part.Points.Add(point);
                part.Normals.Add(normal);
                part.Uvs.Add(new Point(f(6) * repeat, f(7) * repeat));
            }
            for (int i = 0; i + 2 < mesh.IndexCount; i += 3)
            {
                int a = BitConverter.ToUInt16(data, mesh.Indices + 2 * i), b = BitConverter.ToUInt16(data, mesh.Indices + 2 * i + 2), c = BitConverter.ToUInt16(data, mesh.Indices + 2 * i + 4);
                if (Math.Max(a, Math.Max(b, c)) >= mesh.VertexCount) throw new InvalidDataException();
                if (a != b && b != c && a != c) part.Faces.Add(new[] { first + a, first + b, first + c });
            }
        }

        // ---- Making the pictures ----

        class Painter
        {
            readonly string folder;
            readonly Dictionary<string, Texture> textures = new Dictionary<string, Texture>(StringComparer.OrdinalIgnoreCase);
            readonly Dictionary<string, BitmapSource> made = new Dictionary<string, BitmapSource>(StringComparer.OrdinalIgnoreCase);
            readonly Dictionary<string, double[]> averages = new Dictionary<string, double[]>(StringComparer.OrdinalIgnoreCase);
            Kn5 current;
            string skin;
            Dictionary<string, string> skinFiles = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            readonly Dictionary<Material, Kn5> owners = new Dictionary<Material, Kn5>();
            int limit = 16384;
            bool lookedBeside;

            public Painter(string folder) { this.folder = folder; }

            public void UseSkin(string name)
            {
                if (name == null) return;
                skin = name;
                foreach (var file in InFolder(Path.Combine(folder, "skins", name), "*", false)) skinFiles[Path.GetFileName(file)] = file;
            }

            public void Add(Kn5 kn5) { foreach (var m in kn5.Materials) owners[m] = kn5; }

            // Picks a texture size that fits in memory.
            public void Measure(IEnumerable<Material> materials)
            {
                var sizes = new Dictionary<string, int[]>();
                foreach (var m in materials)
                {
                    current = owners[m];
                    var texture = Find(m.TextureName("txDiffuse"));
                    if (texture == null || !Dds.Is(texture.Data, texture.Start, texture.Length)) continue;
                    int w, h;
                    Dds.Size(texture.Data, texture.Start, out w, out h);
                    sizes[PictureName(m, texture)] = new[] { w, h };
                }
                while (limit > 256 && sizes.Values.Sum(s => { double k = Math.Min(1.0, (double)limit / Math.Max(s[0], s[1])); return s[0] * k * s[1] * k * 4; }) > PictureBudget) limit /= 2;
            }

            Texture Find(string name)
            {
                if (string.IsNullOrEmpty(name)) return null;
                Texture found;
                string file;
                if (skinFiles.TryGetValue(name, out file))
                {
                    if (textures.TryGetValue("skin|" + name, out found)) return found;
                    try
                    {
                        var bytes = File.ReadAllBytes(file);
                        return textures["skin|" + name] = new Texture { Data = bytes, Length = bytes.Length, Owner = skin };
                    }
                    catch (IOException) { }
                }
                if (current.Textures.TryGetValue(name, out found)) return found;
                if (owners.Values.Distinct().Any(k => k.Textures.TryGetValue(name, out found))) return found;
                if (!lookedBeside)   // simple versions of a car borrow the textures of the full one
                {
                    lookedBeside = true;
                    var largest = InFolder(folder, "*.kn5", false).OrderByDescending(Length).FirstOrDefault();
                    if (largest != null && !Path.GetFileNameWithoutExtension(largest).Equals(current.Name, StringComparison.OrdinalIgnoreCase))
                        try { foreach (var t in new Kn5(largest, true).Textures) textures["beside|" + t.Key] = t.Value; }
                        catch (InvalidDataException) { }
                        catch (IOException) { }
                }
                return textures.TryGetValue("beside|" + name, out found) ? found : null;
            }

            static bool HasDetail(Material m) { return m.Setting("useDetail", 0) > 0 && m.TextureName("txDetail") != null; }
            static bool IsLayered(Material m) { return m.Shader.StartsWith("ksMultilayer") && m.TextureName("txMask") != null; }

            string PictureName(Material m, Texture texture)
            {
                string name = texture.Owner + "_" + Path.GetFileNameWithoutExtension(m.TextureName("txDiffuse"));
                if (HasDetail(m) || IsLayered(m)) name += "_" + m.Name + (skin == null || skin == texture.Owner ? "" : "_" + skin);   // mixed with others
                return m.Blended ? name + "_glass" : m.Tested ? name + "_cutout" : name;
            }

            public Part Paint(Material m)
            {
                var part = new Part { Material = m.Name };
                if (!owners.TryGetValue(m, out current)) return part;
                var texture = Find(m.TextureName("txDiffuse"));
                if (texture == null) return part;
                string name = PictureName(m, texture);
                BitmapSource image;
                if (!made.TryGetValue(name, out image)) made[name] = image = Make(m, texture);
                if (image == null) return part;
                part.Image = image;
                part.ImageName = name;
                part.Transparent = (m.Blended || m.Tested) && Images.HasTransparency(image);
                return part;
            }

            // Null if the texture can't be read.
            Picture Read(Texture t, int largest)
            {
                if (t == null) return null;
                try
                {
                    if (Dds.Is(t.Data, t.Start, t.Length)) return Dds.Read(t.Data, t.Start, t.Length, largest);
                    var image = Images.Load(t.Data.Skip(t.Start).Take(t.Length).ToArray());
                    var picture = new Picture { Width = image.PixelWidth, Height = image.PixelHeight, Pixels = Images.Pixels(image) };
                    while (Math.Max(picture.Width, picture.Height) > largest) picture = picture.Halve();
                    return picture;
                }
                catch (Exception e)
                {
                    if (e is InvalidDataException || e is NotSupportedException || e is FileFormatException || e is IOException || e is ArgumentException || e is IndexOutOfRangeException) return null;
                    throw;
                }
            }

            BitmapSource Make(Material m, Texture texture)
            {
                var picture = Read(texture, limit);
                if (picture == null) return null;
                var p = picture.Pixels;
                if (HasDetail(m))
                {
                    // Where the texture's alpha is low, a small repeating texture shows through: usually the paint colour.
                    var colour = Average(m.TextureName("txDetail"));
                    if (colour != null)
                        for (int i = 0; i < p.Length; i += 4)
                            for (int c = 0; c < 3; c++) p[i + c] = (byte)(p[i + c] * (colour[c] * (255 - p[i + 3]) / 255 + p[i + 3]) / 255);
                }
                if (IsLayered(m)) MixLayers(m, picture);
                if (m.Blended || m.Tested) UseNormalAlpha(m, picture);
                if (!m.Blended && !m.Tested) for (int i = 3; i < p.Length; i += 4) p[i] = 255;   // here alpha means something else
                return Images.Make(picture.Width, picture.Height, p);
            }

            // Materials with a normal map usually keep their transparency there, not in the colour texture.
            void UseNormalAlpha(Material m, Picture picture)
            {
                var p = picture.Pixels;
                var normal = Read(Find(m.TextureName("txNormal")), limit);
                int lowest = 255, highest = 0;
                if (normal != null) for (int i = 3; i < normal.Pixels.Length; i += 4) { lowest = Math.Min(lowest, normal.Pixels[i]); highest = Math.Max(highest, normal.Pixels[i]); }
                if (lowest < 255 && highest > 0)
                    for (int y = 0; y < picture.Height; y++)
                        for (int x = 0; x < picture.Width; x++)
                            p[(y * picture.Width + x) * 4 + 3] = normal.Pixels[(y * normal.Height / picture.Height * normal.Width + x * normal.Width / picture.Width) * 4 + 3];
                else if (HasDetail(m)) for (int i = 3; i < p.Length; i += 4) p[i] = 255;   // its alpha was for the detail texture
            }

            // Ground: a mask says how much of four repeating textures (tarmac, grass, sand...) to mix in.
            void MixLayers(Material m, Picture picture)
            {
                var mask = Read(Find(m.TextureName("txMask")), limit);
                var layers = new[] { "txDetailB", "txDetailG", "txDetailR", "txDetailA" }.Select(s => Average(m.TextureName(s))).ToArray();   // in the order pixels are stored
                if (mask == null || layers.All(l => l == null)) return;
                double strength = m.Setting("magicMult", 1);
                for (int y = 0; y < picture.Height; y++)
                    for (int x = 0; x < picture.Width; x++)
                    {
                        int to = (y * picture.Width + x) * 4, from = (y * mask.Height / picture.Height * mask.Width + x * mask.Width / picture.Width) * 4;
                        for (int c = 0; c < 3; c++)
                        {
                            double sum = 0;
                            for (int k = 0; k < 4; k++) if (layers[k] != null) sum += layers[k][c] * mask.Pixels[from + k] / 255;
                            picture.Pixels[to + c] = (byte)Math.Max(0, Math.Min(255, picture.Pixels[to + c] * sum * strength / 255));
                        }
                    }
            }

            // The overall colour of a texture that repeats too finely to draw.
            double[] Average(string name)
            {
                double[] known;
                if (name == null) return null;
                string key = current.Name + "|" + name;
                if (averages.TryGetValue(key, out known)) return known;
                var picture = Read(Find(name), 256);
                if (picture == null) return averages[key] = null;
                var sum = new double[3];
                for (int i = 0; i < picture.Pixels.Length; i++) if (i % 4 < 3) sum[i % 4] += picture.Pixels[i];
                return averages[key] = sum.Select(s => s / (picture.Pixels.Length / 4)).ToArray();
            }
        }
    }
}
