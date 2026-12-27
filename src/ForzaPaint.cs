using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace ModelConverter
{
    // Works out what a Forza material looks like: one colour, or a picture.
    // A material on a car only lists what it changes; the rest is in a shared one. Settings go by number, not by name.
    public class ForzaPaint
    {
        const uint PaintColour = 0xc0cb2820, Reflection = 0x1f9b6488, ReflectionSimple = 0x938926b0, Tint = 0x0e29312a, GlassColour = 0x1925d9bf, LensColour = 0x63040d89, LampTint = 0xc308c931;
        const uint Picture1 = 0x810e7224, PictureTint = 0x4c96a196, Cutout = 0x698ca64f, PictureRepeat = 0x7590ab0c, CutoutRepeat = 0x4f90f34b, Livery = 0xbcab0b74, LiveryMask = 0xddb62493, Decal = 0x1fb83fba;
        // Forza Motorsport's own. A picture is spread by the second layout unless one of the Unwrapped is there and zero.
        const uint BaseTint = 0x53a946b6, BasePicture = 0x85e937a9, LampColour = 0x1d6aa640, SimpleColour = 0x1f0bba20, StickerPicture = 0x98265a4c, RepeatAcross = 0x19a7d8f1, RepeatDown = 0x4a3d8375;
        static readonly uint[] Unwrapped = { 0x402b8ed0, 0x71134963, 0xbc079a2b, 0x9a83bc93, 0x5d3e6f2d };
        static readonly uint[] PlainColours = { 0xef5cce09, 0x57c321a6, 0xf51639be, 0x73a9e2df, 0xc017a27e };

        public class Source { public string Kind; public byte[] Data; public int Start, Length; }

        public class Look
        {
            public string Name, ImageName;
            public Color Colour;
            public BitmapSource Image;
            public bool Transparent, Hidden;
            public int UvSet;
            public double RepeatX = 1, RepeatY = 1;
            public string Key { get { return Name + "|" + ImageName + "|" + Colour + "|" + Transparent; } }
        }

        class Material
        {
            public string Shader = "", Parent = "";
            public readonly Dictionary<uint, float[]> Numbers = new Dictionary<uint, float[]>();
            public readonly Dictionary<uint, int> Switches = new Dictionary<uint, int>();
            public readonly Dictionary<uint, string> Pictures = new Dictionary<uint, string>();

            public float[] Number(uint id) { float[] v; return Numbers.TryGetValue(id, out v) ? v : null; }
            public string Picture(uint id)
            {
                string v;
                if (!Pictures.TryGetValue(id, out v)) return null;
                string file = Path.GetFileName(v).ToLowerInvariant();   // these stand for "none"
                return file.StartsWith("default") || file.StartsWith("flat_texture") || file.StartsWith("rotor_edge_012") || file.StartsWith("whitelightmap") || file.StartsWith("whitemask") || file.StartsWith("ch1_normao") || file.StartsWith("blankwhite")
                    || file.StartsWith("mask_default") || v.IndexOf("/cars/", StringComparison.OrdinalIgnoreCase) < 0 ? null : v;
            }
        }

        public static readonly Look Plain = new Look { Name = "plain", Colour = Color.FromRgb(0x50, 0x50, 0x52) };

        readonly Func<string, string, byte[]> readShared;
        readonly Func<string, byte[]> readCar;
        readonly Dictionary<string, Material> bases = new Dictionary<string, Material>(StringComparer.OrdinalIgnoreCase);
        readonly Dictionary<string, Picture> pictures = new Dictionary<string, Picture>(StringComparer.OrdinalIgnoreCase);
        readonly Dictionary<string, BitmapSource> made = new Dictionary<string, BitmapSource>();
        double[] carColour;
        string carPicture;   // some race cars are painted with one
        public bool Motorsport;   // its materials are written a little differently

        // readShared takes "Materials" or "Textures" and a path; readCar a path like "FER_F40_87/textures/...".
        public ForzaPaint(Func<string, string, byte[]> readShared, Func<string, byte[]> readCar) { this.readShared = readShared; this.readCar = readCar; }

        // The first of the maker's own colours.
        public void UseColours(byte[] data)
        {
            if (data == null || data.Length < 0x3E || data[0x2C] == 0) return;
            carColour = new double[] { BitConverter.ToSingle(data, 0x32), BitConverter.ToSingle(data, 0x36), BitConverter.ToSingle(data, 0x3A) };
            if (carColour.Any(c => double.IsNaN(c) || c < 0 || c > 1.01)) carColour = null;
            // The colour is only the one in the menu, as screens show it. The paint itself is named after it.
            if (carColour != null) carColour = carColour.Select(c => Math.Pow(c, 2.2)).ToArray();
            int at = 0x3E;
            float[] real = null;
            try
            {
                var paint = Base(ShortText(data, ref at));
                real = paint.Number(PaintColour);
                carPicture = paint.Picture(BasePicture);
            }
            catch (InvalidDataException) { }
            catch (IndexOutOfRangeException) { }
            if (real != null) carColour = new double[] { real[0], real[1], real[2] };
        }

        // ---- Reading ----

        static string ShortText(byte[] d, ref int at)
        {
            int length = d[at++];
            if (length > 127) length = length & 127 | d[at++] << 7;
            if (length > d.Length - at) throw new InvalidDataException();
            at += length;
            return Encoding.UTF8.GetString(d, at - length, length).Replace('\\', '/');
        }

        void ReadInto(Material m, IEnumerable<Source> blobs)
        {
            foreach (var b in blobs)
            {
                int at = b.Start;
                if (b.Kind == "MATL") m.Shader = Path.GetFileNameWithoutExtension(ShortText(b.Data, ref at)).ToLowerInvariant();
                else if (b.Kind == "MATI") m.Parent = ShortText(b.Data, ref at);
                else if (b.Kind == "MTPR") ReadSettings(m, b.Data, at);
            }
        }

        void ReadSettings(Material m, byte[] d, int at)
        {
            for (int left = d[at++]; left > 0; left--)
            {
                if (d[at] != 3) return;   // a newer kind: use what has been read so far
                uint id = BitConverter.ToUInt32(d, at + 2);
                at += 6;
                if (!Motorsport && d[at++] != 0) at += 4;
                int kind = d[at];
                at += 17;
                if (kind == 6) { m.Pictures[id] = ShortText(d, ref at); at += 4; continue; }
                int count = kind < 2 ? 4 : kind == 11 ? 2 : 1;
                if (kind > 8 && kind != 11) return;
                if (kind != 3 && kind != 4 && kind != 5) m.Numbers[id] = Enumerable.Range(0, count).Select(i => BitConverter.ToSingle(d, at + 4 * i)).ToArray();
                else m.Switches[id] = BitConverter.ToInt32(d, at);
                at += 4 * count;
            }
        }

        static string After(string path, string marker) { int at = path.IndexOf(marker, StringComparison.OrdinalIgnoreCase); return at < 0 ? null : path.Substring(at + marker.Length); }

        Material Base(string path)
        {
            Material m;
            if (bases.TryGetValue(path, out m)) return m;
            m = new Material();
            string inLibrary = After(path, "/cars/_library/materials/"), inCar = After(path, "/cars/");
            var data = inLibrary != null ? readShared("Materials", inLibrary) : inCar != null ? readCar(inCar) : null;
            if (data != null)
                try { ReadInto(m, Blobs(data)); }
                catch (InvalidDataException) { }
                catch (ArgumentException) { }
                catch (IndexOutOfRangeException) { }
            return bases[path] = m;
        }

        static IEnumerable<Source> Blobs(byte[] d)
        {
            for (int i = 0; i < BitConverter.ToInt32(d, 16); i++)
            {
                int at = 20 + 24 * i;
                yield return new Source { Kind = new string(new[] { (char)d[at + 3], (char)d[at + 2], (char)d[at + 1], (char)d[at] }), Data = d, Start = BitConverter.ToInt32(d, at + 12), Length = BitConverter.ToInt32(d, at + 20) };
            }
        }

        // ---- Choosing the look ----

        public Look For(string name, IEnumerable<Source> blobs)
        {
            var own = new Material();
            ReadInto(own, blobs);
            var shared = Base(own.Parent);
            var m = new Material { Shader = shared.Shader, Parent = Path.GetFileNameWithoutExtension(own.Parent).ToLowerInvariant() };
            foreach (var x in new[] { shared, own })
            {
                foreach (var n in x.Numbers) m.Numbers[n.Key] = n.Value;
                foreach (var p in x.Pictures) m.Pictures[p.Key] = p.Value;
                foreach (var w in x.Switches) m.Switches[w.Key] = w.Value;
            }
            int bar = name.IndexOf('|');
            var look = new Look { Name = bar > 0 ? name.Substring(0, bar) : name };
            look.UvSet = m.Shader.Contains("ch2diff") ? 1 : 0;
            if (m.Shader == "car_nodraw" || m.Shader == "car_wheelblur") { look.Hidden = true; return look; }   // shadows, and wheels when turning

            if (IsGlass(m))
            {
                look.Transparent = true;
                look.Colour = Glass(m);
                return look;
            }
            if (Motorsport && m.Shader.StartsWith("car_")) { PaintNew(m, look); return look; }
            double[] colour = BaseColour(m);
            look.Colour = Solid(colour);
            Paint(m, look, colour);
            return look;
        }

        static bool IsGlass(Material m)
        {
            string s = m.Shader;
            return s.Contains("glass") || s.StartsWith("gls") || s.StartsWith("glm") || s.Contains("_gls_") || s.Contains("windsh") || s == "car_window" || m.Parent.StartsWith("gls_") || m.Parent.StartsWith("rad_gls");
        }

        static Color Glass(Material m)
        {
            if (m.Shader.Contains("windsh") || m.Shader == "car_window" || m.Parent.Contains("window")) return Color.FromArgb(0x70, 0x1C, 0x22, 0x26);
            var tint = m.Number(GlassColour) ?? m.Number(LensColour) ?? new float[] { 1, 1, 1 };
            bool clear = tint.Take(3).Min() > 0.5, dark = tint.Take(3).Max() < 0.02;
            var c = clear || dark ? Color.FromRgb(0xDC, 0xE6, 0xEA) : Solid(new double[] { tint[0], tint[1], tint[2] });
            c.A = (byte)(clear || dark ? 0x40 : 0xA0);
            return c;
        }

        // Forza Motorsport's materials: a colour, a picture that it tints, and a picture of the holes.
        void PaintNew(Material m, Look look)
        {
            string s = m.Shader, name = m.Parent;
            string picture = m.Picture(BasePicture), cutout = m.Picture(Cutout), over = null;
            float[] v = m.Number(BaseTint);
            double[] colour = v == null ? null : new double[] { v[0], v[1], v[2] };
            if (s == "car_automotive_paint")
            {
                colour = name == "carpaint" && carColour != null ? carColour : (v = m.Number(PaintColour)) != null ? new double[] { v[0], v[1], v[2] } : new[] { .5, .5, .5 };
                over = picture = name == "carpaint" ? carPicture : null;
            }
            else if (s == "car_blackhole" || s == "car_digitalscreen") colour = new[] { 0.0, 0, 0 };
            else if (s == "car_carbonfiber") colour = new[] { .015, .015, .016 };
            else if (s == "car_mirror") colour = new[] { .65, .7, .72 };
            else if (s.StartsWith("car_tire")) colour = new[] { .012, .012, .013 };
            else if (s == "car_livery") { over = m.Picture(StickerPicture); picture = over; }
            else if (s == "car_standard_emissive" && picture == null)
            {
                v = m.Number(LampColour) ?? new float[] { 1, 1, 1 };
                colour = new double[] { .55 * v[0], .55 * v[1], .55 * v[2] };
            }
            if (colour == null && (v = m.Number(SimpleColour)) != null && over == null) colour = new double[] { v[0], v[1], v[2] };

            int layout;
            bool unwrapped = over != null || Unwrapped.Any(id => m.Switches.TryGetValue(id, out layout) && layout == 0);
            look.UvSet = unwrapped ? 0 : 1;
            var main = Read(picture);
            // Grain only shades the colour around a middle grey.
            var middle = main == null ? null : Average(main);
            bool grain = middle != null && over == null && middle.All(c => c > 105 && c < 150);
            if (colour == null) colour = middle != null ? middle.Select(c => Math.Pow(c / 255, 2.2)).ToArray() : new[] { .12, .12, .12 };
            else if (middle != null && !grain && over == null && !unwrapped) colour = colour.Select((c, i) => c * Math.Pow(middle[i] / 255, 2.2)).ToArray();
            look.Colour = Solid(colour);
            if (!unwrapped || grain) picture = null;   // a repeating pattern, too fine to see
            if (picture == null && cutout == null) return;

            bool tint = m.Number(BaseTint) != null && picture != null;
            float[] across = m.Number(RepeatAcross), down = m.Number(RepeatDown);
            look.UvSet = 0;
            look.ImageName = ShortName(picture ?? cutout) + (cutout != null && picture != null ? "_cut_" + ShortName(cutout) : "") + (picture == null || tint ? "_" + look.Colour.ToString().Substring(3) : "");
            BitmapSource image;
            if (!made.TryGetValue(look.ImageName, out image)) made[look.ImageName] = image = Make(picture, cutout, null, null, tint ? colour : null, look.Colour);
            if (image == null) { look.ImageName = null; return; }
            look.Image = image;
            if (unwrapped && across != null && down != null) { look.RepeatX = across[0]; look.RepeatY = down[0]; }
            look.Transparent = Images.HasTransparency(image);
            if (over != null && over == carPicture) look.Transparent = false;
        }

        static double[] Average(Picture p)
        {
            var sum = new double[3];
            int step = Math.Max(1, p.Width * p.Height / 997), count = 0;
            for (int i = 0; i < p.Width * p.Height; i += step, count++)
                for (int c = 0; c < 3; c++) sum[c] += p.Pixels[i * 4 + 2 - c];
            return sum.Select(x => x / count).ToArray();
        }

        // As light: 0 to 1, before the correction screens need.
        double[] BaseColour(Material m)
        {
            float[] v;
            if (m.Shader.StartsWith("carpaint") || m.Parent.StartsWith("carpaint"))
            {
                if (carColour != null && (m.Parent.StartsWith("carpaint") || !m.Numbers.ContainsKey(PaintColour))) return carColour;
                v = m.Number(PaintColour) ?? m.Number(PlainColours[1]);
                return v == null ? new[] { .5, .5, .5 } : new double[] { v[0], v[1], v[2] };
            }
            if (m.Shader.StartsWith("tire") || m.Shader.StartsWith("sparetire")) return new[] { .012, .012, .013 };
            if (m.Shader == "carmirrors") return new[] { .65, .7, .72 };
            if (m.Shader.StartsWith("lighting"))
            {
                v = m.Number(LampTint) ?? new float[] { 1, 1, 1 };
                return new[] { .55 * v[0], .55 * v[1], .55 * v[2] };
            }
            // Metals have no colour of their own, only that of their reflection.
            var metal = m.Number(ReflectionSimple) ?? m.Number(Reflection);
            if (metal != null && metal.Take(3).Max() > 0.2)
            {
                var tint = m.Number(Tint) ?? new float[] { 1, 1, 1 };
                return new double[] { metal[0] * tint[0], metal[1] * tint[1], metal[2] * tint[2] };
            }
            foreach (var id in PlainColours) if ((v = m.Number(id)) != null) return new double[] { v[0], v[1], v[2] };
            return m.Number(Reflection) != null || m.Shader.Length == 0 ? new[] { .05, .05, .05 } : new[] { .12, .12, .12 };
        }

        static byte Screen(double light) { return (byte)Math.Round(255 * Math.Pow(Math.Max(0, Math.Min(1, light)), 1 / 2.2)); }
        static Color Solid(double[] c) { return Color.FromRgb(Screen(c[0]), Screen(c[1]), Screen(c[2])); }

        void Paint(Material m, Look look, double[] colour)
        {
            string picture = m.Picture(Picture1), cutout = m.Picture(Cutout), over = null, mask = null;
            bool tintsMetal = false;
            if (m.Shader.StartsWith("carpaint") || m.Shader.StartsWith("alphafade"))
            {
                over = m.Picture(Livery) ?? m.Picture(Decal);
                mask = m.Picture(LiveryMask);
                picture = cutout = null;
                if (over == null) return;
                if (m.Shader.StartsWith("alphafade")) { picture = over; over = mask = null; }
            }
            else if (picture == null && (picture = m.Picture(PictureTint)) != null) tintsMetal = true;
            if (picture == null && cutout == null && over == null) return;

            var pictureRepeat = m.Number(PictureRepeat) ?? new float[] { 1, 1 };
            var cutoutRepeat = m.Number(CutoutRepeat) ?? new float[] { 1, 1 };
            if (picture != null && cutout != null && !pictureRepeat.SequenceEqual(cutoutRepeat)) { if (tintsMetal) picture = null; else cutout = null; }   // can't be one picture
            var repeat = picture != null ? pictureRepeat : cutout != null ? cutoutRepeat : new float[] { 1, 1 };

            string first = picture ?? over ?? cutout;
            look.ImageName = ShortName(first) + (cutout != null && cutout != first ? "_cut_" + ShortName(cutout) : "") + (picture == null || tintsMetal ? "_" + look.Colour.ToString().Substring(3) : "");
            BitmapSource image;
            if (!made.TryGetValue(look.ImageName, out image)) made[look.ImageName] = image = Make(picture, cutout, over, mask, tintsMetal ? colour : null, look.Colour);
            if (image == null) { look.ImageName = null; return; }
            look.Image = image;
            look.RepeatX = repeat[0];
            look.RepeatY = repeat[1];
            look.Transparent = Images.HasTransparency(image);
        }

        // "..._diff_a1561f61-6c91-473c-9931-2f0985484332.swatchbin" without the serial number.
        static string ShortName(string path)
        {
            string name = Path.GetFileNameWithoutExtension(path);
            int last = name.LastIndexOf('_');
            if (last == name.Length - 8 && last > 0 && name.Contains("_basecoloralpha_")) return name.Substring(0, last).Replace("_basecoloralpha", "");
            return name.Length > 37 && name[name.Length - 37] == '_' && name[name.Length - 13] == '-' ? name.Substring(0, name.Length - 37) : name;
        }

        BitmapSource Make(string picture, string cutout, string over, string mask, double[] metal, Color colour)
        {
            Picture main = Read(picture ?? over), hole = Read(cutout), where = Read(mask);
            if (main == null && hole == null) return null;
            int width = Math.Max(main == null ? 0 : main.Width, hole == null ? 0 : hole.Width), height = Math.Max(main == null ? 0 : main.Height, hole == null ? 0 : hole.Height);
            var to = new byte[width * height * 4];
            var flat = new[] { colour.B, colour.G, colour.R };
            for (int y = 0; y < height; y++)
                for (int x = 0; x < width; x++)
                {
                    int at = (y * width + x) * 4, from = main == null ? 0 : (y * main.Height / height * main.Width + x * main.Width / width) * 4;
                    for (int c = 0; c < 3; c++) to[at + c] = main == null ? flat[c] : metal == null ? main.Pixels[from + c] : (byte)(main.Pixels[from + c] * flat[c] / 255);
                    to[at + 3] = 255;
                    if (over != null)   // stripes and numbers on top of the paint
                    {
                        int cover = where == null ? main.Pixels[from + 3] : where.Pixels[(y * where.Height / height * where.Width + x * where.Width / width) * 4];
                        for (int c = 0; c < 3; c++) to[at + c] = (byte)((to[at + c] * cover + flat[c] * (255 - cover)) / 255);
                    }
                    else if (hole != null) to[at + 3] = hole.Pixels[(y * hole.Height / height * hole.Width + x * hole.Width / width) * 4];
                    else if (metal == null) to[at + 3] = main.Pixels[from + 3];
                }
            // A picture that is nowhere solid isn't really a cutout.
            bool any = false;
            for (int i = 3; i < to.Length && !any; i += 4) any = to[i] > 24;
            if (!any) for (int i = 3; i < to.Length; i += 4) to[i] = 255;
            return Images.Make(width, height, to);
        }

        // Null if it can't be read.
        Picture Read(string path)
        {
            if (path == null) return null;
            Picture picture;
            if (pictures.TryGetValue(path, out picture)) return picture;
            string inLibrary = After(path, "/cars/_library/textures/");
            var data = inLibrary != null ? readShared("Textures", inLibrary) : readCar(After(path, "/cars/"));
            if (data != null)
                try { picture = Swatch(data, 2048); }
                catch (InvalidDataException) { }
                catch (ArgumentException) { }
                catch (IndexOutOfRangeException) { }
            return pictures[path] = picture;
        }

        public static Picture Swatch(byte[] d, int limit)
        {
            int note = BitConverter.ToInt32(d, 20 + 8), at = BitConverter.ToInt32(d, 20 + 12);
            note += BitConverter.ToUInt16(d, note + 6);
            int width = BitConverter.ToInt32(d, note + 24), height = BitConverter.ToInt32(d, note + 28), levels = d[note + 0x26], format = BitConverter.ToInt32(d, note + 0x40);
            if (width < 1 || height < 1 || width > 16384 || height > 16384) throw new InvalidDataException();
            int perBlock = format == 0 || format == 3 || format == 4 ? 8 : format == 1 || format == 2 || format == 5 || format == 6 || format == 9 ? 16 : 0;
            if (perBlock == 0 && format != 13 && format != 19) return null;
            Func<int> size = () => perBlock > 0 ? (width + 3) / 4 * ((height + 3) / 4) * perBlock : width * height * (format == 13 ? 4 : 1);
            while (Math.Max(width, height) > limit && levels-- > 1) { at += size(); width = Math.Max(1, width / 2); height = Math.Max(1, height / 2); }
            if (at < 0 || size() > d.Length - at) throw new InvalidDataException();
            var picture = new Picture { Width = width, Height = height, Pixels = new byte[width * height * 4] };
            var to = picture.Pixels;
            if (format < 3) Dds.Blocks(d, at, width, height, format == 0 ? "DXT1" : format == 1 ? "DXT3" : "DXT5", to);
            else if (format < 7) Bc7.Grey(d, at, width, height, perBlock, format == 4 || format == 6, to);
            else if (format == 9) Bc7.Decode(d, at, width, height, to);
            else
                for (int i = 0; i < width * height; i++)
                    for (int c = 0; c < 4; c++) to[i * 4 + c] = format == 19 ? (c == 3 ? (byte)255 : d[at + i]) : d[at + i * 4 + (c == 3 ? 3 : 2 - c)];
            while (Math.Max(picture.Width, picture.Height) > limit) picture = picture.Halve();
            return picture;
        }
    }
}
