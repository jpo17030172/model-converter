using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Media.Media3D;

namespace ModelConverter
{
    // Wavefront .obj with its .mtl materials.
    public static class ObjFormat
    {
        static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
        static readonly char[] Space = { ' ', '\t' };

        public static ModelData Read(VFile file, Library library)
        {
            var model = new ModelData();
            var points = new List<Point3D>();
            var uvs = new List<Point>();
            var normals = new List<Vector3D>();
            var materials = new Dictionary<string, Part>();
            string material = "default";
            try
            {
                foreach (var line in Lines(file))
                {
                    var w = line.Split(Space, StringSplitOptions.RemoveEmptyEntries);
                    switch (w[0])
                    {
                        case "v": points.Add(new Point3D(Num(w[1]), Num(w[2]), Num(w[3]))); break;
                        case "vt": uvs.Add(new Point(Num(w[1]), w.Length > 2 ? 1 - Num(w[2]) : 0)); break;
                        case "vn": normals.Add(new Vector3D(Num(w[1]), Num(w[2]), Num(w[3]))); break;
                        case "usemtl": material = Rest(line); break;
                        case "mtllib":
                            var mtl = library.FindBeside(file, Rest(line));
                            if (mtl != null) ReadMaterials(mtl, library, materials);
                            break;
                        case "f":
                            if (w.Length < 4) break;
                            var corners = w.Skip(1).Select(c => c.Split('/')).ToArray();
                            bool hasUv = corners.All(c => c.Length > 1 && c[1] != ""), hasNormal = corners.All(c => c.Length > 2 && c[2] != "");
                            var part = model.PartFor(material, () =>
                            {
                                Part known;
                                return materials.TryGetValue(material, out known)
                                    ? new Part { Image = known.Image, Transparent = known.Transparent, Color = known.Color } : new Part();
                            });
                            part.AddFace(corners.Select(c => points[Index(c[0], points.Count)]).ToArray(),
                                hasUv ? corners.Select(c => uvs[Index(c[1], uvs.Count)]).ToArray() : null,
                                hasNormal ? corners.Select(c => normals[Index(c[2], normals.Count)]).ToArray() : null);
                            break;
                    }
                }
            }
            catch (Exception e)
            {
                if (e is FormatException || e is IndexOutOfRangeException || e is ArgumentOutOfRangeException || e is OverflowException)
                    throw new ModelException("This .obj file is damaged or incomplete.");
                throw;
            }
            if (model.FaceCount == 0) throw new ModelException("This .obj file has no faces in it.");
            return model;
        }

        static void ReadMaterials(VFile file, Library library, Dictionary<string, Part> materials)
        {
            Part part = null;
            foreach (var line in Lines(file))
            {
                var w = line.Split(Space, StringSplitOptions.RemoveEmptyEntries);
                if (w[0] == "newmtl") materials[Rest(line)] = part = new Part();
                else if (part == null) continue;
                else if (w[0] == "Kd" && w.Length > 3)
                    part.Color = Color.FromRgb(Channel(w[1]), Channel(w[2]), Channel(w[3]));
                else if (w[0] == "map_Kd")
                {
                    var image = library.FindBeside(file, Rest(line)) ?? library.FindBeside(file, w[w.Length - 1]);   // the last word, if there are options
                    if (image == null) continue;
                    try { part.Image = Images.Load(image.Read()); part.Transparent = Images.HasTransparency(part.Image); }
                    catch (Exception e) { if (!(e is NotSupportedException || e is FileFormatException || e is IOException || e is ArgumentException)) throw; }
                }
            }
        }

        static IEnumerable<string> Lines(VFile file)
        {
            using (var reader = new StreamReader(new MemoryStream(file.Read())))
            {
                string line;
                while ((line = reader.ReadLine()) != null)
                {
                    while (line.EndsWith("\\")) line = line.Substring(0, line.Length - 1) + " " + reader.ReadLine();
                    line = line.Trim();
                    if (line != "" && line[0] != '#') yield return line;
                }
            }
        }

        static double Num(string text) { return double.Parse(text, NumberStyles.Float, Inv); }
        static byte Channel(string text) { return (byte)(Math.Max(0, Math.Min(1, Num(text))) * 255); }
        static string Rest(string line) { int i = line.IndexOfAny(Space); return i < 0 ? "" : line.Substring(i).Trim(); }
        static int Index(string text, int count) { int i = int.Parse(text, Inv); return i < 0 ? count + i : i - 1; }

        // Writes <file>.obj, its .mtl, and the pictures in a "textures" folder beside them.
        public static Dictionary<string, Dictionary<string, string>> Write(ModelData model, string file)
        {
            string folder = Path.GetDirectoryName(file), name = Path.GetFileNameWithoutExtension(file);
            // Some OBJ readers cannot handle spaces in material-library filenames. Keep distinct
            // names distinct even when replacing spaces or punctuation.
            string stem = SafeStem(name);
            stem = ExportPaths.Compact(stem, ExportPaths.NameLimit(folder, ".textures.json"),
                string.Equals(stem, name, StringComparison.Ordinal) ? null : name);
            string mtlName = stem + ".mtl";
            Directory.CreateDirectory(folder);
            var mtl = new StringBuilder("# Model Converter\r\n");
            var maps = new Dictionary<string, Dictionary<string, string>>();
            using (var obj = new StreamWriter(file)) Write(model, folder, obj, mtl, "# Model Converter\r\nmtllib " + mtlName + "\r\no " + name.Replace(' ', '_') + "\r\n", maps);
            File.WriteAllText(Path.Combine(folder, mtlName), mtl.ToString());
            File.WriteAllText(Path.Combine(folder, stem + ".textures.json"), new JavaScriptSerializer { MaxJsonLength = int.MaxValue }.Serialize(maps));
            return maps;
        }

        static void Write(ModelData model, string folder, TextWriter obj, StringBuilder mtl, string start, Dictionary<string, Dictionary<string, string>> maps)
        {
            obj.Write(start);
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var pictures = new Dictionary<BitmapSource, string>();
            var v = new Pool(obj, "v");
            var vt = new Pool(obj, "vt");
            var vn = new Pool(obj, "vn");
            foreach (var part in model.Parts)
            {
                string clean = SafeStem(part.Material);
                if (clean.Length > 48) clean = ExportPaths.Compact(clean, 48, part.Material);
                string material = clean;
                for (int i = 2; !names.Add(material); i++) material = clean + "_" + i;
                var textures = new Dictionary<string, string>();
                mtl.Append("\r\nnewmtl " + material + "\r\n");
                if (part.Image == null)
                {
                    mtl.Append(string.Format(Inv, "Kd {0:0.####} {1:0.####} {2:0.####}\r\n", part.Color.R / 255.0, part.Color.G / 255.0, part.Color.B / 255.0));
                    if (part.Color.A < 255) mtl.Append(string.Format(Inv, "d {0:0.###}\r\n", part.Color.A / 255.0));   // glass
                }
                else
                {
                    string picture = SavePicture(folder, part.ImageName ?? material, part.Image, pictures);
                    mtl.Append("Kd 1 1 1\r\nmap_Kd " + picture + "\r\n");
                    textures["baseColor"] = picture;
                    if (part.Transparent)
                    {
                        var alpha = AlphaPicture(part.Image);
                        string mask = SavePicture(folder, (part.ImageName ?? material) + "_opacity", alpha, pictures);
                        mtl.Append("map_d " + picture + "\r\n");   // Blender reads the alpha of this one, and the mask has none
                        textures["opacity"] = mask;
                    }
                }
                foreach (var map in part.TextureMaps.Where(t => t.Image != null && !string.IsNullOrEmpty(t.Role)))
                {
                    if (textures.ContainsKey(map.Role)) continue;
                    string picture = SavePicture(folder, map.Name ?? material + "_" + map.Role, map.Image, pictures);
                    textures[map.Role] = picture;
                    switch (map.Role)
                    {
                        case "normal": mtl.Append("norm " + picture + "\r\n"); break;
                        case "metallic": mtl.Append("map_Pm " + picture + "\r\n"); break;
                        case "roughness": mtl.Append("map_Pr " + picture + "\r\n"); break;
                        case "emissive": mtl.Append("Ke 1 1 1\r\nmap_Ke " + picture + "\r\n"); break;
                        default: mtl.Append("# Texture " + SafeStem(map.Role) + " " + picture + "\r\n"); break;
                    }
                }
                if (textures.Count > 0) maps[material] = textures;

                var faces = new StringBuilder("usemtl " + material + "\r\n");
                var corners = new string[part.Points.Count];
                foreach (var face in part.Faces)
                {
                    faces.Append('f');
                    foreach (int i in face)
                    {
                        if (corners[i] == null)
                        {
                            Point3D p = part.Points[i];
                            Point t = part.Uvs[i];
                            Vector3D n = part.Normals[i];
                            corners[i] = " " + v.Add(p.X, p.Y, p.Z) + "/" + vt.Add(t.X, 1 - t.Y, 0) + "/" + vn.Add(n.X, n.Y, n.Z);
                        }
                        faces.Append(corners[i]);
                    }
                    faces.Append("\r\n");
                }
                obj.Write(faces);
            }
        }

        static BitmapSource AlphaPicture(BitmapSource image)
        {
            var converted = image.Format == PixelFormats.Bgra32 ? image : new FormatConvertedBitmap(image, PixelFormats.Bgra32, null, 0);
            var p = Images.Pixels(converted);
            for (int i = 0; i < p.Length; i += 4) { p[i] = p[i + 1] = p[i + 2] = p[i + 3]; p[i + 3] = 255; }
            return Images.Make(image.PixelWidth, image.PixelHeight, p);
        }

        // Content-specific names prevent one livery or another model in a batch from replacing
        // a different picture that has the same in-game name. Never overwrite an edited file.
        static string SavePicture(string folder, string name, BitmapSource image, Dictionary<BitmapSource, string> known)
        {
            string relative;
            if (known.TryGetValue(image, out relative)) return relative;
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(image));
            byte[] bytes;
            using (var stream = new MemoryStream()) { encoder.Save(stream); bytes = stream.ToArray(); }
            string textureFolder = Path.Combine(folder, "textures");
            Directory.CreateDirectory(textureFolder);
            string hash = ExportPaths.Hash(bytes);
            int limit = ExportPaths.NameLimit(textureFolder, ".png");
            for (int i = 1; ; i++)
            {
                string suffix = i == 1 ? "" : "_" + i;
                string stem = ExportPaths.WithHash(SafeStem(name), limit - suffix.Length, hash);
                relative = "textures/" + stem + suffix + ".png";
                string path = Path.Combine(folder, relative.Replace('/', Path.DirectorySeparatorChar));
                FileStream output;
                try { output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None); }
                catch (IOException)
                {
                    if (!File.Exists(path)) throw;
                    if (new FileInfo(path).Length == bytes.Length && File.ReadAllBytes(path).SequenceEqual(bytes)) break;
                    continue;
                }
                // A write failure (for example a full disk) is an export error, not a name conflict.
                using (output) output.Write(bytes, 0, bytes.Length);
                break;
            }
            known[image] = relative;
            return relative;
        }

        static string SafeStem(string name)
        {
            string stem = Regex.Replace(name ?? "", @"[^A-Za-z0-9_\-.]", "_").Trim('.');
            if (stem.Length > 64) stem = stem.Substring(0, 64).TrimEnd('.');
            // Windows device names are reserved, even when followed by an extension.
            if (stem.Length == 0 || Regex.IsMatch(stem, @"^(con|prn|aux|nul|com[1-9]|lpt[1-9])(\.|$)", RegexOptions.IgnoreCase))
                stem = "_" + stem;
            return stem;
        }


        // Writes each distinct value once, so faces that touch share their corners.
        class Pool
        {
            readonly Dictionary<Point3D, int> known = new Dictionary<Point3D, int>();
            readonly TextWriter output;
            readonly string prefix;
            readonly bool pair;
            public Pool(TextWriter output, string prefix) { this.output = output; this.prefix = prefix; pair = prefix == "vt"; }

            public int Add(double x, double y, double z)
            {
                var value = new Point3D(Tidy(x), Tidy(y), Tidy(z));
                int index;
                if (known.TryGetValue(value, out index)) return index;
                output.Write(prefix + " " + value.X.ToString("0.######", Inv) + " " + value.Y.ToString("0.######", Inv) + (pair ? "" : " " + value.Z.ToString("0.######", Inv)) + "\r\n");
                return known[value] = known.Count + 1;
            }

            static double Tidy(double x) { return Math.Round(x, 6) + 0.0; }
        }
    }
}
