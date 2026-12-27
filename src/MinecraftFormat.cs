using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;
using System.Windows;
using System.Windows.Media.Imaging;
using System.Windows.Media.Media3D;

namespace ModelConverter
{
    // Minecraft Java Edition block and item models (assets/<pack>/models/*.json).
    public static class MinecraftFormat
    {
        // These textures are stored grey and coloured by the game. This is its plains-biome green.
        static readonly Regex Foliage = new Regex("grass|leaves|fern|vine|lily_pad|stem", RegexOptions.IgnoreCase);
        static readonly byte[] Green = { 0x59, 0xBD, 0x91 };   // blue, green, red

        public static ModelData Read(VFile file, Library library)
        {
            var textures = new Dictionary<string, string>();
            IList elements = null;
            bool sprite = false;
            var seen = new HashSet<VFile>();
            VFile current = file;
            while (current != null)   // a model inherits whatever it doesn't set from its parents
            {
                if (!seen.Add(current)) throw new ModelException("This model's parents refer to each other in a circle.");
                var json = Parse(current);
                var images = Value(json, "textures") as Dictionary<string, object>;
                if (images != null)
                    foreach (var pair in images)
                    {
                        var details = pair.Value as Dictionary<string, object>;
                        string name = (details == null ? pair.Value : Value(details, "sprite")) as string;
                        if (name != null && !textures.ContainsKey(pair.Key)) textures[pair.Key] = name;
                    }
                if (elements == null) elements = Value(json, "elements") as IList;
                string parent = Value(json, "parent") as string;
                if (parent == null) break;
                string id = parent.StartsWith("minecraft:") ? parent.Substring(10) : parent;
                if (id == "builtin/generated") { sprite = true; break; }
                if (id == "builtin/entity") throw new ModelException("The game draws this one with its own code, so its file has no shape to show.");
                current = library.FindAsset(current, AssetPath(parent, "models", ".json"));
                if (current == null && elements == null) throw new ModelException("This model is based on \"" + parent + "\", which isn't in this folder.");
            }

            var model = new ModelData();
            var pictures = new Dictionary<string, Part>();
            if (elements != null) AddElements(model, elements, textures, file, library);
            else if (sprite) AddSprites(model, textures, file, library);
            if (model.FaceCount == 0) throw new ModelException("This file is a template for other models and has no shape of its own.");
            return model;
        }

        static Dictionary<string, object> Parse(VFile file)
        {
            try
            {
                using (var reader = new StreamReader(new MemoryStream(file.Read())))
                {
                    var json = new JavaScriptSerializer { MaxJsonLength = int.MaxValue }.DeserializeObject(reader.ReadToEnd()) as Dictionary<string, object>;
                    if (json != null) return json;
                }
            }
            catch (ArgumentException) { }
            catch (InvalidOperationException) { }
            throw new ModelException("\"" + file.Path + "\" isn't a valid model file.");
        }

        static object Value(Dictionary<string, object> json, string key)
        {
            object value;
            return json.TryGetValue(key, out value) ? value : null;
        }

        static double Number(object value, double fallback) { return value == null ? fallback : Convert.ToDouble(value, CultureInfo.InvariantCulture); }

        static double[] Numbers(object value, int count)
        {
            var list = value as IList;
            if (list == null || list.Count < count) return null;
            return list.Cast<object>().Take(count).Select(v => Number(v, 0)).ToArray();
        }

        static string AssetPath(string id, string kind, string extension)
        {
            int colon = id.IndexOf(':');
            return "assets/" + (colon < 0 ? "minecraft" : id.Substring(0, colon)) + "/" + kind + "/" + id.Substring(colon + 1) + extension;
        }

        // ---- Materials ----

        static Part Material(ModelData model, string reference, Dictionary<string, string> textures, bool tint, VFile file, Library library)
        {
            string id = reference;
            for (int i = 0; i < 20 && id != null; i++)   // "#side" may point at "#all", and so on
            {
                string next;
                if (textures.TryGetValue(id.TrimStart('#'), out next) && next != id) id = next;
                else if (id.StartsWith("#")) id = null;
                else break;
            }
            string name = id == null ? "untextured" : Regex.Replace(id.Contains(":") ? id : "minecraft:" + id, @"[^\w\-.]", "_") + (tint ? "_green" : "");
            return model.PartFor(name, () =>
            {
                var part = new Part();
                var image = id == null ? null : library.FindAsset(file, AssetPath(id, "textures", ".png"));
                if (image == null) return part;
                try { part.Image = Picture(image, tint, library); }
                catch (Exception e) { if (!(e is NotSupportedException || e is FileFormatException || e is IOException || e is ArgumentException)) throw; return part; }
                part.Transparent = Images.HasTransparency(part.Image);
                return part;
            });
        }

        static BitmapSource Picture(VFile file, bool tint, Library library)
        {
            var image = Images.Load(file.Read());
            int w = image.PixelWidth, h = image.PixelHeight;
            bool animated = h > w && h % w == 0 && library.FindBeside(file, Path.GetFileName(file.Path) + ".mcmeta") != null;
            if (!animated && !tint) return image;
            var pixels = Images.Pixels(image);
            if (animated) { h = w; Array.Resize(ref pixels, w * h * 4); }   // keep the first frame
            if (tint)
                for (int i = 0; i < pixels.Length; i++)
                    if (i % 4 != 3) pixels[i] = (byte)(pixels[i] * Green[i % 4] / 255);
            return Images.Make(w, h, pixels);
        }

        // ---- Boxes ----

        static void AddElements(ModelData model, IList elements, Dictionary<string, string> textures, VFile file, Library library)
        {
            var layers = new Dictionary<string, int>();
            foreach (var element in elements.OfType<Dictionary<string, object>>())
            {
                double[] a = Numbers(Value(element, "from"), 3), b = Numbers(Value(element, "to"), 3);
                var faces = Value(element, "faces") as Dictionary<string, object>;
                if (a == null || b == null || faces == null) continue;
                var turn = Rotation(Value(element, "rotation") as Dictionary<string, object>);
                foreach (var pair in faces)
                {
                    var face = pair.Value as Dictionary<string, object>;
                    Point3D[] corners;
                    double[] uv;
                    if (face == null || !Side(pair.Key, a, b, out corners, out uv)) continue;
                    uv = Numbers(Value(face, "uv"), 4) ?? uv;

                    int spin = (int)Number(Value(face, "rotation"), 0) / 90;
                    var uvs = new Point[4];
                    for (int i = 0; i < 4; i++)
                    {
                        int j = ((i + spin) % 4 + 4) % 4;
                        uvs[i] = new Point(uv[j < 2 ? 0 : 2] / 16, uv[j == 0 || j == 3 ? 1 : 3] / 16);
                    }

                    for (int i = 0; i < 4; i++) corners[i] = turn(corners[i]);
                    var normal = Vector3D.CrossProduct(corners[1] - corners[0], corners[2] - corners[1]);
                    if (normal.Length > 0) normal.Normalize();

                    // Overlays sit exactly on the face below. Lift them slightly so they don't flicker.
                    string key = pair.Key + string.Join(";", corners.Select(c => c.ToString(CultureInfo.InvariantCulture)));
                    int layer;
                    layers.TryGetValue(key, out layer);
                    layers[key] = layer + 1;
                    for (int i = 0; i < 4; i++) corners[i] = Place(corners[i] + normal * (0.02 * layer));

                    bool tint = Number(Value(face, "tintindex"), -1) >= 0 && Foliage.IsMatch(file.Path);
                    string texture = Value(face, "texture") as string ?? "#missing";
                    Material(model, texture.StartsWith("#") ? texture : "#" + texture, textures, tint, file, library).AddFace(corners, uvs, null);
                }
            }
        }

        // The game measures in sixteenths of a block. Make one block one unit, centred on the origin.
        static Point3D Place(Point3D p) { return new Point3D((p.X - 8) / 16, p.Y / 16, (p.Z - 8) / 16); }

        // Corners in the order top-left, bottom-left, bottom-right, top-right, seen from outside.
        static bool Side(string side, double[] a, double[] b, out Point3D[] c, out double[] uv)
        {
            double x0 = a[0], y0 = a[1], z0 = a[2], x1 = b[0], y1 = b[1], z1 = b[2];
            switch (side)
            {
                case "north": c = Quad(x1, y1, z0, x1, y0, z0, x0, y0, z0, x0, y1, z0); uv = new[] { 16 - x1, 16 - y1, 16 - x0, 16 - y0 }; return true;
                case "south": c = Quad(x0, y1, z1, x0, y0, z1, x1, y0, z1, x1, y1, z1); uv = new[] { x0, 16 - y1, x1, 16 - y0 }; return true;
                case "west": c = Quad(x0, y1, z0, x0, y0, z0, x0, y0, z1, x0, y1, z1); uv = new[] { z0, 16 - y1, z1, 16 - y0 }; return true;
                case "east": c = Quad(x1, y1, z1, x1, y0, z1, x1, y0, z0, x1, y1, z0); uv = new[] { 16 - z1, 16 - y1, 16 - z0, 16 - y0 }; return true;
                case "up": c = Quad(x0, y1, z0, x0, y1, z1, x1, y1, z1, x1, y1, z0); uv = new[] { x0, z0, x1, z1 }; return true;
                case "down": case "bottom": c = Quad(x0, y0, z1, x0, y0, z0, x1, y0, z0, x1, y0, z1); uv = new[] { x0, 16 - z1, x1, 16 - z0 }; return true;
                default: c = null; uv = null; return false;
            }
        }

        static Point3D[] Quad(params double[] v)
        {
            return Enumerable.Range(0, 4).Select(i => new Point3D(v[i * 3], v[i * 3 + 1], v[i * 3 + 2])).ToArray();
        }

        static Func<Point3D, Point3D> Rotation(Dictionary<string, object> rotation)
        {
            if (rotation == null) return p => p;
            var o = Numbers(Value(rotation, "origin"), 3) ?? new double[] { 8, 8, 8 };
            string axis = Value(rotation, "axis") as string;
            if (axis == null) throw new ModelException("This model uses a newer kind of rotation that Model Converter can't read yet.");
            double angle = Number(Value(rotation, "angle"), 0);
            var direction = new Vector3D(axis == "x" ? 1 : 0, axis == "y" ? 1 : 0, axis == "z" ? 1 : 0);
            var centre = new Point3D(o[0], o[1], o[2]);
            var matrix = Matrix3D.Identity;
            matrix.RotateAt(new Quaternion(direction, angle), centre);
            if (true.Equals(Value(rotation, "rescale")))   // stretch back to full size across the axis
            {
                double s = 1 / Math.Cos(angle * Math.PI / 180);
                matrix.ScaleAt(new Vector3D(axis == "x" ? 1 : s, axis == "y" ? 1 : s, axis == "z" ? 1 : s), centre);
            }
            return p => matrix.Transform(p);
        }

        // ---- Flat items: the picture, one sixteenth thick ----

        static void AddSprites(ModelData model, Dictionary<string, string> textures, VFile file, Library library)
        {
            for (int layer = 0; textures.ContainsKey("layer" + layer); layer++)
            {
                var part = Material(model, "#layer" + layer, textures, false, file, library);
                double grow = layer * 0.02, back = 7.5 - grow, front = 8.5 + grow;
                Point3D[] c;
                double[] unused;
                var corners = new Point[] { new Point(0, 0), new Point(0, 1), new Point(1, 1), new Point(1, 0) };
                Side("south", new[] { 0, 0, back }, new[] { 16, 16, front }, out c, out unused);
                part.AddFace(c.Select(Place).ToArray(), corners, null);
                Side("north", new[] { 0, 0, back }, new[] { 16, 16, front }, out c, out unused);
                part.AddFace(c.Select(Place).ToArray(), corners.Select(p => new Point(1 - p.X, p.Y)).ToArray(), null);
                if (part.Image == null) continue;

                int w = part.Image.PixelWidth, h = part.Image.PixelHeight;
                if (w > 128 || h > 128) continue;   // too many edge pixels to be worth outlining
                var pixels = Images.Pixels(part.Image);
                Func<int, int, bool> solid = (x, y) => x >= 0 && y >= 0 && x < w && y < h && pixels[(y * w + x) * 4 + 3] > 0;
                double sx = 16.0 / w, sy = 16.0 / h;
                for (int y = 0; y < h; y++)
                    for (int x = 0; x < w; x++)
                    {
                        if (!solid(x, y)) continue;
                        double[] a = { x * sx, 16 - (y + 1) * sy, back }, b = { (x + 1) * sx, 16 - y * sy, front };
                        var colour = Enumerable.Repeat(new Point((x + 0.5) / w, (y + 0.5) / h), 4).ToArray();
                        foreach (var edge in new[] {
                            solid(x - 1, y) ? null : "west", solid(x + 1, y) ? null : "east",
                            solid(x, y - 1) ? null : "up", solid(x, y + 1) ? null : "down" })
                            if (edge != null && Side(edge, a, b, out c, out unused))
                                part.AddFace(c.Select(Place).ToArray(), colour, null);
                    }
            }
        }
    }
}
