using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media.Imaging;

namespace ModelConverter
{
    // War Thunder's texture packs (.dxp.bin). The same texture can be in several, in different sizes; the largest is used.
    public class WarThunderTextures
    {
        class Entry
        {
            public string File, Format;
            public uint Flags, Position;
            public int Width, Height, Size, PackedSize;
            public bool Patch;
            public long Area { get { return (long)Width * Height * 2 + (Patch ? 1 : 0); } }   // updates win a tie
        }

        public class Painted
        {
            public string Name;
            public BitmapSource Image;
            public bool Transparent;
        }

        readonly Dictionary<string, Entry> index = new Dictionary<string, Entry>(StringComparer.OrdinalIgnoreCase);

        public WarThunderTextures(string root, CancellationToken cancel)
        {
            var packs = new List<string>();
            var folders = new Stack<string>(new[] { root });
            while (folders.Count > 0)
            {
                cancel.ThrowIfCancellationRequested();
                string folder = folders.Pop();
                try { packs.AddRange(Directory.GetFiles(folder, "*.dxp.bin")); } catch (Exception) { continue; }
                foreach (var next in Steam.Folders(folder)) folders.Push(next);
            }
            Parallel.ForEach(packs, new ParallelOptions { MaxDegreeOfParallelism = 6, CancellationToken = cancel }, pack =>
            {
                List<KeyValuePair<string, Entry>> entries;
                try { entries = Read(pack, pack.Substring(root.Length).TrimStart('\\').StartsWith("patch\\", StringComparison.OrdinalIgnoreCase)); }
                catch (Exception) { return; }   // damaged, or in use by the updater
                lock (index)
                    foreach (var e in entries)
                    {
                        Entry old;
                        if (!index.TryGetValue(e.Key, out old) || e.Value.Area > old.Area) index[e.Key] = e.Value;
                    }
            });
        }

        static List<KeyValuePair<string, Entry>> Read(string file, bool patch)
        {
            byte[] b;
            int version;
            using (var stream = WarThunder.OpenShared(file))
            {
                b = WarThunder.ReadBytes(stream, 16);
                version = BitConverter.ToInt32(b, 4);
                if (Encoding.ASCII.GetString(b, 0, 4) != "DxP2" || (version != 2 && version != 3)) throw new InvalidDataException();
                b = WarThunder.ReadBytes(stream, BitConverter.ToInt32(b, 12));
            }
            var d = new Dump(b, 0);
            int names = d.Int(0), count = d.Int(4), headers = d.Int(16), records = d.Int(32);
            var entries = new List<KeyValuePair<string, Entry>>();
            for (int i = 0; i < count; i++)
            {
                int h = headers + 32 * i, r = version == 2 ? records + 24 * i + 12 : records + 12 * i + 4;
                var e = new Entry
                {
                    File = file, Patch = patch, Format = Encoding.ASCII.GetString(b, h + 4, 4), Flags = d.UInt(h + 8), Width = d.UShort(h + 12), Height = d.UShort(h + 14),
                    Size = d.Int(h + 24), Position = d.UInt(r), PackedSize = d.Int(r + 4)
                };
                string name = d.Text(d.Int(names + 8 * i));
                if (name.Contains("$tq") || !Readable(e)) continue;   // $tq: thumbnails
                entries.Add(new KeyValuePair<string, Entry>(Key(name), e));
            }
            return entries;
        }

        // Names carry extras: "name*", "name$hq*", "name*?q0-1-1".
        static string Key(string name)
        {
            int end = name.IndexOfAny(new[] { '*', '$', '?' });
            return end < 0 ? name : name.Substring(0, end);
        }

        static bool Readable(Entry e)
        {
            return e.Width > 0 && e.Height > 0 && (e.Flags & (0x800 | 0x1000 | 0x20000 | 0x200000)) == 0   // not a cube, volume or array, nor stored as a difference from another texture
                && (e.Format == "DXT1" || e.Format == "DXT5" || e.Format == "\x15\0\0\0");
        }

        // ---- Making the picture for a material ----

        // Null if the material has no texture that can be read.
        public Painted Paint(WarThunder.Material m)
        {
            bool glass = m.Class.Contains("glass") || m.Class.Contains("lens");
            Entry colour = Find(m.Textures[0]);
            if (colour == null)
            {
                if (!glass || m.Textures[0] != null) return null;
                return new Painted { Name = "glass", Transparent = true, Image = Images.Make(4, 4, Enumerable.Repeat(new byte[] { 0xB4, 0xAA, 0x96, 0x50 }, 16).SelectMany(p => p).ToArray()) };
            }
            string name = Key(m.Textures[0]);
            byte[] pixels;
            try { pixels = Pixels(colour); }
            catch (IOException) { return null; }
            catch (InvalidDataException) { return null; }

            bool masked = m.Class.StartsWith("dynamic_masked");
            bool cutout = m.Setting("atest", 0) > 0 && m.Class != "dynamic_masked_ship" && m.Class != "dynamic_masked_tank";
            bool seeThrough = (glass && !masked) || m.Class == "dynamic_alpha_blend" || m.Class == "dynamic_simple_glass";
            Entry camouflage = masked && m.Textures[1] != null && Key(m.Textures[1]).IndexOf("camo", StringComparison.OrdinalIgnoreCase) >= 0 ? Find(m.Textures[1]) : null;
            if (camouflage != null)
            {
                byte[] over = null;
                try { over = Pixels(camouflage); }
                catch (IOException) { }
                catch (InvalidDataException) { }
                if (over != null)
                {
                    Camouflage(pixels, colour, over, camouflage, m.Setting("detail_scale_x", 2), m.Setting("detail_scale_y", 2));
                    name += "_" + Key(m.Textures[1]);
                }
            }
            if (cutout) name += "_cutout";
            else if (seeThrough) { name += "_glass"; for (int i = 3; i < pixels.Length; i += 4) pixels[i] = Math.Max(pixels[i], (byte)64); }
            else for (int i = 3; i < pixels.Length; i += 4) pixels[i] = 255;   // here alpha means something else, such as where the paint goes
            var image = Images.Make(colour.Width, colour.Height, pixels);
            return new Painted { Name = name, Image = image, Transparent = (cutout || seeThrough) && Images.HasTransparency(image) };
        }

        Entry Find(string name)
        {
            Entry found;
            return name != null && index.TryGetValue(Key(name), out found) ? found : null;
        }

        // Paints the camouflage where the texture's alpha asks for it.
        static void Camouflage(byte[] pixels, Entry size, byte[] over, Entry overSize, double repeatX, double repeatY)
        {
            if (!(Math.Abs(repeatX) >= 0.01 && Math.Abs(repeatX) <= 1000)) repeatX = 2;
            if (!(Math.Abs(repeatY) >= 0.01 && Math.Abs(repeatY) <= 1000)) repeatY = 2;
            Parallel.For(0, size.Height, y =>
            {
                int oy = Wrap(y * repeatY * overSize.Height / size.Height, overSize.Height);
                for (int x = 0; x < size.Width; x++)
                {
                    int to = (y * size.Width + x) * 4, from = (oy * overSize.Width + Wrap(x * repeatX * overSize.Width / size.Width, overSize.Width)) * 4, amount = pixels[to + 3];
                    for (int c = 0; c < 3; c++) pixels[to + c] = (byte)((pixels[to + c] * (255 - amount) + over[from + c] * amount) / 255);
                }
            });
        }

        static int Wrap(double value, int size) { int i = (int)Math.Floor(value) % size; return i < 0 ? i + size : i; }

        // ---- Unpacking ----

        // The full-size picture as blue, green, red, alpha.
        static byte[] Pixels(Entry e)
        {
            byte[] data;
            using (var stream = WarThunder.OpenShared(e.File))
            {
                if (e.Position > stream.Length) throw new InvalidDataException();
                stream.Position = e.Position;
                data = WarThunder.ReadBytes(stream, e.PackedSize);
            }
            switch (e.Flags & 0xE0000000)
            {
                case 0: break;
                case 0x60000000: data = Oodle.Unpack(data, 0, data.Length, e.Size); break;
                case 0x20000000: data = Zstd.Unpack(data, 0, data.Length); break;
                case 0x80000000:
                    using (var from = new DeflateStream(new MemoryStream(data, 2, data.Length - 2), CompressionMode.Decompress))
                    using (var to = new MemoryStream()) { from.CopyTo(to); data = to.ToArray(); }
                    break;
                default: throw new InvalidDataException();
            }
            bool blocks = e.Format != "\x15\0\0\0";
            int size = blocks ? ((e.Width + 3) / 4) * ((e.Height + 3) / 4) * (e.Format == "DXT1" ? 8 : 16) : e.Width * e.Height * 4;
            bool smallestFirst = (e.Flags & 0x40000) != 0 && (e.Flags & 0x6000) == 0;
            int start = smallestFirst ? data.Length - size : 0;
            if (start < 0 || size > data.Length) throw new InvalidDataException();
            var pixels = new byte[e.Width * e.Height * 4];
            if (blocks) Dds.Blocks(data, start, e.Width, e.Height, e.Format, pixels);
            else Buffer.BlockCopy(data, start, pixels, 0, size);
            return pixels;
        }
    }
}
