using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Media3D;

namespace ModelConverter
{
    // Resident Evil 2, 3 and 4. Everything is in .pak archives, which list their files by a number worked out from the
    // file's name, not by the name itself. The names are found by reading the game's scenes, which mention them.
    // Archives with a scrambled list (Resident Evil 4's main ones) are left alone.
    public class ResidentEvil
    {
        class Item { public string Pak; public long At; public int Packed, Size; public byte Method; }

        // The versions a game's files have; they are part of each file's name.
        class Edition { public string Mesh, Material, Picture; public bool Later; }

        static readonly Edition[] Editions =
        {
            new Edition { Mesh = ".2109108288", Material = ".21", Picture = ".34" },                          // 2 and 3
            new Edition { Mesh = ".221108797", Material = ".32", Picture = ".143221013", Later = true }       // 4
        };

        class Recipe { public List<ulong> Files = new List<ulong>(); public List<string> Paths = new List<string>(); }

        readonly Dictionary<ulong, Item> items = new Dictionary<ulong, Item>();
        readonly Dictionary<ModelEntry, Recipe> recipes = new Dictionary<ModelEntry, Recipe>();
        readonly Dictionary<string, Dictionary<string, int>> partners = new Dictionary<string, Dictionary<string, int>>();   // shape -> the material files used with it
        readonly Dictionary<string, List<ulong>> materialFiles = new Dictionary<string, List<ulong>>(StringComparer.OrdinalIgnoreCase);   // material -> files that describe it
        Edition edition = Editions[0];

        // ---- Archives ----

        // How many archives were left out because their list is scrambled.
        public int Locked;

        void ReadIndex(string pak)
        {
            using (var stream = WarThunder.OpenShared(pak))
            {
                if (stream.Length < 16) return;
                var head = WarThunder.ReadBytes(stream, 16);
                if (BitConverter.ToUInt32(head, 0) != 0x414B504B || head[4] != 4) return;   // "KPKA"
                if (BitConverter.ToUInt16(head, 6) != 0) { Locked++; return; }
                int count = BitConverter.ToInt32(head, 8);
                if (count < 0 || 16 + 48L * count > stream.Length) return;
                var list = WarThunder.ReadBytes(stream, count * 48);
                for (int i = 0; i < list.Length; i += 48)
                {
                    long at = BitConverter.ToInt64(list, i + 8), packed = BitConverter.ToInt64(list, i + 16), size = BitConverter.ToInt64(list, i + 24);
                    if (at < 0 || packed < 0 || at > stream.Length - packed || packed > 1 << 30 || size < 0 || size > 1 << 30) continue;
                    if (list[i + 34] != 0) continue;   // scrambled
                    items[BitConverter.ToUInt64(list, i)] = new Item { Pak = pak, At = at, Packed = (int)packed, Size = (int)size, Method = (byte)(list[i + 32] & 15) };
                }
            }
        }

        static byte[] Unpack(Item item, byte[] data)
        {
            if (item.Method == 2) return Zstd.Unpack(data, 0, data.Length);
            if (item.Method != 1) return data;
            return Inflate(data, item.Size);
        }

        static byte[] Inflate(byte[] data, int size)
        {
            var result = new byte[size];
            using (var from = new DeflateStream(new MemoryStream(data), CompressionMode.Decompress))
                for (int done = 0, got; done < size; done += got)
                {
                    got = from.Read(result, done, size - done);
                    if (got == 0) { Array.Resize(ref result, done); break; }
                }
            return result;
        }

        static byte[] Read(Stream stream, Item item)
        {
            stream.Position = item.At;
            return Unpack(item, WarThunder.ReadBytes(stream, item.Packed));
        }

        byte[] Read(ulong key) { var item = items[key]; using (var stream = WarThunder.OpenShared(item.Pak)) return Read(stream, item); }

        // The first few thousand bytes, without unpacking the rest.
        static byte[] Peek(Stream stream, Item item)
        {
            stream.Position = item.At;
            var data = WarThunder.ReadBytes(stream, Math.Min(item.Packed, item.Method == 2 ? 140000 : 8192));
            return item.Method == 2 ? Zstd.Start(data) : item.Method == 1 ? Inflate(data, Math.Min(item.Size, 4096)) : data;
        }

        // MurmurHash3 of the name in small letters, then in capitals.
        static ulong Key(string path) { return Hash(path.ToLowerInvariant()) | (ulong)Hash(path.ToUpperInvariant()) << 32; }

        static uint Hash(string text)
        {
            uint h = 0xFFFFFFFF;
            int i = 0;
            for (; i + 1 < text.Length; i += 2) { h ^= Stir(text[i] | (uint)text[i + 1] << 16); h = (h << 13 | h >> 19) * 5 + 0xE6546B64; }
            if (i < text.Length) h ^= Stir(text[i]);
            h ^= (uint)text.Length * 2;
            h = (h ^ h >> 16) * 0x85EBCA6B;
            h = (h ^ h >> 13) * 0xC2B2AE35;
            return h ^ h >> 16;
        }

        static uint Stir(uint k) { k *= 0xCC9E2D51; return (k << 15 | k >> 17) * 0x1B873593; }

        static ulong Named(string path, string version) { return Key("natives/stm/" + path + version); }

        // ---- Finding models ----

        class Found
        {
            public readonly HashSet<string> Names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            public readonly List<KeyValuePair<string, string>> Pairs = new List<KeyValuePair<string, string>>();
            public readonly List<KeyValuePair<string, ulong>> Materials = new List<KeyValuePair<string, ulong>>();
            public readonly Dictionary<ulong, string> Shapes = new Dictionary<ulong, string>();   // shapes, with a material's name; null if there's nothing to see
        }

        public List<ModelEntry> Scan(string root, List<Source> sources, CancellationToken cancel)
        {
            var home = Source.Folder(root);
            sources.Add(home);
            var paks = new List<string>();
            var folders = new Stack<string>();
            folders.Push(root);
            while (folders.Count > 0)
            {
                cancel.ThrowIfCancellationRequested();
                FileSystemInfo[] inside;
                try { inside = new DirectoryInfo(folders.Pop()).GetFileSystemInfos(); }
                catch (Exception) { continue; }   // no permission: leave it out
                foreach (var item in inside)
                    if (item is DirectoryInfo) { if ((item.Attributes & FileAttributes.ReparsePoint) == 0) folders.Push(item.FullName); }
                    else if (item.Extension.Equals(".pak", StringComparison.OrdinalIgnoreCase)) paks.Add(item.FullName);
            }
            // Updates come after the files they replace: "x.pak", then "x.pak.patch_001.pak".
            foreach (var pak in paks.OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
            {
                cancel.ThrowIfCancellationRequested();
                try { ReadIndex(pak); }
                catch (Exception e) { if (!Damaged(e) && !(e is IOException) && !(e is UnauthorizedAccessException)) throw; }
            }

            var found = new Found();
            Visit(items.Where(i => i.Value.Size < 200000), true, found, cancel);
            string[] shapes = found.Names.Where(n => n.EndsWith(".mesh", StringComparison.OrdinalIgnoreCase)).ToArray();
            edition = Editions.OrderByDescending(e => shapes.Count(n => items.ContainsKey(Named(n, e.Mesh)))).First();

            // Then the start of the big ones that nothing has named yet.
            var known = new HashSet<ulong>();
            foreach (var name in found.Names)
            {
                string kind = Path.GetExtension(name).ToLowerInvariant();
                if (kind == ".mesh") known.Add(Named(name, edition.Mesh));
                else if (kind == ".tex") { known.Add(Named(name, edition.Picture)); known.Add(Named("streaming/" + name, edition.Picture)); }
            }
            Visit(items.Where(i => i.Value.Size >= 200000 && !known.Contains(i.Key)), false, found, cancel);

            foreach (var pair in found.Pairs)
            {
                Dictionary<string, int> with;
                int count;
                if (!partners.TryGetValue(pair.Key, out with)) partners[pair.Key] = with = new Dictionary<string, int>();
                with.TryGetValue(pair.Value, out count);
                with[pair.Value] = count + 1;
            }
            foreach (var pair in found.Materials.OrderBy(p => p.Value))
            {
                List<ulong> files;
                if (!materialFiles.TryGetValue(pair.Key, out files)) materialFiles[pair.Key] = files = new List<ulong>();
                files.Add(pair.Value);
            }

            var entries = new List<ModelEntry>();
            Action<string, string, Recipe> add = (folder, name, recipe) =>
            {
                string file = items[recipe.Files[0]].Pak.Substring(root.Length).Replace('\\', '/');
                if (!home.Files.ContainsKey(file)) home.Add(file);
                var entry = new ModelEntry { File = home.Files[file], Item = string.Join("|", recipe.Files.Select(f => f.ToString("x16"))), Name = name, Folder = folder };
                recipes[entry] = recipe;
                entries.Add(entry);
            };
            var named = new HashSet<ulong>();
            var characters = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
            foreach (var name in found.Names.Where(n => n.EndsWith(".mesh", StringComparison.OrdinalIgnoreCase)).OrderBy(n => n, StringComparer.OrdinalIgnoreCase))
            {
                ulong key = Named(name, edition.Mesh);
                string seen;
                if (!items.ContainsKey(key) || !named.Add(key) || (found.Shapes.TryGetValue(key, out seen) && seen == null)) continue;
                string bare = name.Substring(0, name.Length - 5);
                int slash = bare.LastIndexOf('/');
                add(slash < 0 ? "" : Tidy(bare.Substring(0, slash)), bare.Substring(slash + 1), new Recipe { Files = { key }, Paths = { name.ToLowerInvariant() } });
                var person = Person.Match(name);
                if (!person.Success) continue;
                Dictionary<string, string> set;
                if (!characters.TryGetValue(person.Groups[1].Value, out set)) characters[person.Groups[1].Value] = set = new Dictionary<string, string>();
                set[person.Groups[2].Value] = name;
            }
            foreach (var shape in found.Shapes.Where(s => s.Value != null && !named.Contains(s.Key)))
                add("Unnamed", (Regex.Replace(shape.Value, @"(_Mat\w*|__\w+)$", "", RegexOptions.IgnoreCase) + " " + (shape.Key & 0xFFFFFF).ToString("x6")).Trim(), new Recipe { Files = { shape.Key }, Paths = { "" } });
            foreach (var set in characters) Whole(set.Key, set.Value, add, edition.Mesh);
            return entries;
        }

        // A character's folder and piece: "Player/pl2000/.../pl2001.mesh", or "ch/cha0/cha000/10/cha000_10.mesh".
        static readonly Regex Person = new Regex(@"^(.*/(?:Player/pl\d{4}|ch/ch\w\w/ch\w{4}))/(?:.*/)?(?:pl\d\d|ch\w{4}_)(\d\d)(?:_\w+Hair|_TU\d)?\.mesh$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        // The game only numbers its characters. These are the ones that are easy to recognise.
        static readonly Dictionary<string, string> Cast = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            { "SectionRoot/Character/Player/pl0000", "Leon" }, { "SectionRoot/Character/Player/pl1000", "Claire" }, { "SectionRoot/Character/Player/pl2000", "Ada" },
            { "SectionRoot/Character/Player/pl3000", "Sherry" }, { "SectionRoot/Character/Player/pl4000", "Hunk" }, { "SectionRoot/Character/Player/pl5000", "Kendo" },
            { "SectionRoot/Character/Player/pl5100", "Irons" }, { "SectionRoot/Character/Player/pl5200", "Ben" }, { "SectionRoot/Character/Player/pl5300", "Annette" },
            { "SectionRoot/Character/Player/pl5700", "Marvin" }, { "SectionRoot/Character/Player/pl6000", "William" },
            { "Escape/Character/Player/Pl0000", "Carlos" }, { "Escape/Character/Player/Pl2000", "Jill" }, { "Escape/Character/Player/Pl4000", "Nicholai" },
            { "Escape/Character/Player/Pl8000", "Brad" }, { "Escape/Character/Player/Pl8010", "Tyrell" }
        };

        // Bodies, heads and hair are separate models that fit together; every outfit is offered with the head and hair on.
        static void Whole(string folder, Dictionary<string, string> set, Action<string, string, Recipe> add, string version)
        {
            string head, hair, body;
            Func<string, string> piece = n => { string found; return set.TryGetValue(n, out found) ? found : null; };
            string[] bodies;
            bool person = Path.GetFileName(folder).StartsWith("ch", StringComparison.OrdinalIgnoreCase);   // Resident Evil 4, where 30 and 40 are clothes
            if (person) { head = piece("10"); hair = piece("20"); bodies = new[] { "00" }; }
            else if (piece("50") != null) { head = piece("50"); hair = piece("70"); bodies = new[] { "00", "01", "02", "03", "06" }; }
            else
            {
                // Resident Evil 3 counts on from the folder's own number: 1 is the head and 5 the hair; 10 and 15 are a second outfit.
                int first = int.Parse(folder.Substring(folder.Length - 2));
                Func<int, string> near = n => piece((first + n).ToString("00"));
                head = near(1);
                hair = near(5);
                bodies = new[] { first.ToString("00"), (first + 10).ToString("00") };
                if (near(15) != null) set[bodies[1] + "hair"] = near(15);
            }
            if (head == null) return;
            foreach (var n in bodies)
            {
                if ((body = piece(n)) == null) continue;
                var recipe = new Recipe();
                foreach (var name in new[] { body, head, piece(n + "hair") ?? hair }.Concat(person && piece("30") != null && piece("40") != null ? new[] { piece("30"), piece("40") } : new string[0]).Where(p => p != null)) { recipe.Files.Add(Named(name, version)); recipe.Paths.Add(name); }
                string who;
                Cast.TryGetValue(folder, out who);
                add("Whole characters", (who + " " + Path.GetFileNameWithoutExtension(body)).Trim(), recipe);
            }
        }

        static string Tidy(string folder) { return folder.TrimStart('_'); }

        // Reads many files at once, noting the names in them and which materials go with which shapes.
        void Visit(IEnumerable<KeyValuePair<ulong, Item>> which, bool whole, Found all, CancellationToken cancel)
        {
            var list = which.OrderBy(i => i.Value.Pak, StringComparer.OrdinalIgnoreCase).ThenBy(i => i.Value.At).ToArray();
            var options = new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, Math.Min(6, Environment.ProcessorCount - 1)), CancellationToken = cancel };
            if (list.Length > 0)
                Parallel.ForEach(Partitioner.Create(0, list.Length, 256), options, range =>
                {
                    var found = new Found();
                    FileStream stream = null;
                    string pak = null;
                    try
                    {
                        for (int i = range.Item1; i < range.Item2; i++)
                        {
                            cancel.ThrowIfCancellationRequested();
                            var item = list[i].Value;
                            try
                            {
                                if (item.Pak != pak)
                                {
                                    if (stream != null) stream.Dispose();
                                    stream = null;
                                    pak = null;
                                    stream = WarThunder.OpenShared(item.Pak);
                                    pak = item.Pak;
                                }
                                var data = whole ? Read(stream, item) : Peek(stream, item);
                                string kind = data.Length < 4 ? "" : Encoding.ASCII.GetString(data, 0, 4);
                                if (kind == "TEX\0" || kind == "BKHD" || kind == "AKPK") continue;
                                if (!whole && (kind == "SCN\0" || kind == "PFB\0" || kind == "MDF\0" || (kind == "MESH" && item.Size < 60000000))) data = Read(stream, item);
                                else if (!whole) continue;
                                if (kind == "MESH") found.Shapes[list[i].Key] = HasFaces(data) ? MaterialNames(data).FirstOrDefault() ?? "" : null;
                                else if (kind == "MDF\0") foreach (var name in Material.Names(data)) found.Materials.Add(new KeyValuePair<string, ulong>(name, list[i].Key));
                                Strings(data, kind == "SCN\0" || kind == "PFB\0", found);
                            }
                            catch (Exception e) { if (!Damaged(e) && !(e is IOException)) throw; }
                        }
                    }
                    finally { if (stream != null) stream.Dispose(); }
                    lock (all)
                    {
                        all.Names.UnionWith(found.Names);
                        all.Pairs.AddRange(found.Pairs);
                        all.Materials.AddRange(found.Materials);
                        foreach (var shape in found.Shapes) all.Shapes[shape.Key] = shape.Value;
                    }
                });
        }

        // Notes every run of plain letters that is a file name, such as "a/b/c.mesh".
        static void Strings(byte[] d, bool scene, Found found)
        {
            string shape = null;
            for (int i = 0, first = -1; i + 1 < d.Length; i += 2)
            {
                if (d[i + 1] == 0 && d[i] >= 32 && d[i] < 127) { if (first < 0) first = i; continue; }
                if (first >= 0 && i - first > 16)
                {
                    int end = i - 2;
                    char last = (char)(d[end] | 32);
                    if (last == 'h' || last == 'x' || last == '2')
                    {
                        string text = Encoding.Unicode.GetString(d, first, i - first).TrimStart('@');
                        bool isShape = text.EndsWith(".mesh", StringComparison.OrdinalIgnoreCase), isMaterial = text.EndsWith(".mdf2", StringComparison.OrdinalIgnoreCase);
                        if (isShape || isMaterial || text.EndsWith(".tex", StringComparison.OrdinalIgnoreCase)) found.Names.Add(text);
                        if (scene && isShape) shape = text.ToLowerInvariant();
                        else if (scene && isMaterial && shape != null) { found.Pairs.Add(new KeyValuePair<string, string>(shape, text.ToLowerInvariant())); shape = null; }
                    }
                }
                first = -1;
            }
        }

        static bool Damaged(Exception e) { return e is InvalidDataException || e is EndOfStreamException || e is IndexOutOfRangeException || e is ArgumentException || e is OverflowException; }

        static string Text(byte[] d, int at)
        {
            int end = at;
            while (end + 1 < d.Length && (d[end] != 0 || d[end + 1] != 0)) end += 2;
            return Encoding.Unicode.GetString(d, at, end - at);
        }

        static int Offset(byte[] d, int at)
        {
            long value = BitConverter.ToInt64(d, at);
            if (value < 0 || value > d.Length) throw new InvalidDataException();
            return (int)value;
        }

        // ---- Shapes ----

        static bool IsLater(byte[] d) { return BitConverter.ToUInt32(d, 4) > 200000000; }

        // The list of materials, in the order the shape's pieces number them.
        static List<string> MaterialNames(byte[] d)
        {
            var names = new List<string>();
            bool later = IsLater(d);
            int geometry = Offset(d, later ? 0x20 : 0x18), order = Offset(d, later ? 0x70 : 0x60), texts = Offset(d, later ? 0x90 : 0x78);
            if (geometry == 0 || order == 0 || texts == 0) return names;
            for (int i = 0; i < d[geometry + 1]; i++)
            {
                int at = Offset(d, texts + 8 * BitConverter.ToUInt16(d, order + 2 * i)), end = Array.IndexOf(d, (byte)0, at);
                names.Add(Encoding.ASCII.GetString(d, at, Math.Max(0, end - at)));
            }
            return names;
        }

        // Some shapes are only for shadows or for working out what is hidden, and have no faces of their own.
        static bool HasFaces(byte[] d)
        {
            int geometry = Offset(d, IsLater(d) ? 0x20 : 0x18), buffer = Offset(d, IsLater(d) ? 0x48 : 0x50);
            return geometry != 0 && buffer != 0 && d[geometry] != 0;
        }

        static double Half(byte[] d, int at)
        {
            int h = d[at] | d[at + 1] << 8, exponent = (h >> 10) & 31, fraction = h & 1023;
            double value = exponent == 0 ? fraction / 16777216.0 : exponent == 31 ? 0 : (1 + fraction / 1024.0) * Math.Pow(2, exponent - 15);
            return (h & 0x8000) != 0 ? -value : value;
        }

        static double Signed(byte b) { return Math.Max(-1, (sbyte)b / 127.0); }

        void AddShape(byte[] d, List<Material> looks, ModelData model, Dictionary<Material, Part> parts)
        {
            if (d.Length < 0xA8 || Encoding.ASCII.GetString(d, 0, 4) != "MESH") throw new InvalidDataException();
            bool later = IsLater(d);
            int geometry = Offset(d, later ? 0x20 : 0x18), buffer = Offset(d, later ? 0x48 : 0x50);
            if (geometry == 0 || buffer == 0 || d[geometry] == 0) return;   // nothing to see, such as a shape that only blocks light
            int detail = Offset(d, Offset(d, geometry + 0x38)), groups = d[detail], groupList = Offset(d, detail + 8);
            int layout = Offset(d, buffer), points = Offset(d, buffer + 8), corners, kinds = BitConverter.ToUInt16(d, buffer + (later ? 0x20 : 0x28));
            corners = later ? checked(points + BitConverter.ToInt32(d, buffer + 0x1C)) : Offset(d, buffer + 16);
            var at = new int[8];
            var size = new int[8];
            for (int i = 0; i < kinds; i++)
            {
                int kind = BitConverter.ToUInt16(d, layout + 8 * i);
                if (kind > 7) continue;
                size[kind] = BitConverter.ToUInt16(d, layout + 8 * i + 2);
                at[kind] = checked(points + BitConverter.ToInt32(d, layout + 8 * i + 4));
            }
            if (size[0] != 12) throw new InvalidDataException();

            for (int g = 0; g < groups; g++)
            {
                int group = Offset(d, groupList + 8 * g), pieces = d[group + 1];
                for (int p = 0; p < pieces; p++)
                {
                    int piece = group + 16 + 24 * p, material = BitConverter.ToUInt16(d, piece), count = BitConverter.ToInt32(d, piece + 4);
                    int first = BitConverter.ToInt32(d, piece + 8), start = BitConverter.ToInt32(d, piece + 12);
                    if (count < 0 || first < 0 || start < 0 || material >= looks.Count) throw new InvalidDataException();
                    var look = looks[material];
                    if (look.Hidden) continue;
                    Part part;
                    if (!parts.TryGetValue(look, out part))
                    {
                        parts[look] = part = new Part { Material = look.Name, Image = look.Image, ImageName = look.ImageName, Color = look.Colour, Transparent = look.Transparent };
                        model.Parts.Add(part);
                    }
                    int uv = look.SecondUv && size[3] == 4 ? 3 : 2;
                    var made = new Dictionary<int, int>();
                    for (int i = 0; i + 2 < count; i += 3)
                    {
                        var face = new int[3];
                        for (int k = 0; k < 3; k++)
                        {
                            int v = checked(start + BitConverter.ToUInt16(d, checked(corners + 2 * (first + i + k))));
                            if (!made.TryGetValue(v, out face[k]))
                            {
                                made[v] = face[k] = part.Points.Count;
                                int o = checked(at[0] + 12 * v);
                                var point = new Point3D(BitConverter.ToSingle(d, o), BitConverter.ToSingle(d, o + 4), BitConverter.ToSingle(d, o + 8));
                                if (!(Math.Abs(point.X) + Math.Abs(point.Y) + Math.Abs(point.Z) < 1e6)) throw new InvalidDataException();
                                var normal = new Vector3D(0, 1, 0);
                                if (size[1] >= 4) { o = at[1] + size[1] * v; normal = new Vector3D(Signed(d[o]), Signed(d[o + 1]), Signed(d[o + 2])); }
                                if (normal.LengthSquared > 0) normal.Normalize();
                                var place = new Point();
                                if (size[uv] == 4) { o = at[uv] + 4 * v; place = new Point(Half(d, o) * look.Repeat[0] + look.Repeat[2], Half(d, o + 2) * look.Repeat[1] + look.Repeat[3]); }
                                part.Points.Add(point);
                                part.Normals.Add(normal);
                                part.Uvs.Add(place);
                            }
                        }
                        if (face[0] != face[1] && face[1] != face[2] && face[0] != face[2]) part.Faces.Add(face);
                    }
                }
            }
        }

        // ---- Materials ----

        class Material
        {
            public string Name, Shader, ImageName;
            public int Kind;
            public uint Flags;
            public readonly List<KeyValuePair<string, string>> Pictures = new List<KeyValuePair<string, string>>();
            public readonly Dictionary<string, float[]> Settings = new Dictionary<string, float[]>();

            // Worked out by Paint.
            public bool Hidden, Transparent, SecondUv;
            public double[] Repeat = { 1, 1, 0, 0 };
            public Color Colour = Color.FromRgb(0x9A, 0x98, 0x92);
            public System.Windows.Media.Imaging.BitmapSource Image;

            static int Stride(byte[] d)
            {
                // The first material's list of pictures comes right after all the materials.
                int count = BitConverter.ToUInt16(d, 6);
                if (d.Length < 0x60 || count == 0) return 0;
                foreach (int stride in new[] { 0x50, 0x64 })
                    if (16 + count * stride <= d.Length && BitConverter.ToInt64(d, 16 + (stride == 0x50 ? 0x30 : 0x3C)) == 16 + (long)count * stride) return stride;
                return 0;
            }

            public static List<string> Names(byte[] d)
            {
                int stride = Stride(d);
                return stride == 0 ? new List<string>() : Enumerable.Range(0, BitConverter.ToUInt16(d, 6)).Select(i => Text(d, Offset(d, 16 + i * stride))).ToList();
            }

            public static List<Material> Read(byte[] d)
            {
                var list = new List<Material>();
                int stride = Stride(d);
                if (stride == 0) return list;
                for (int i = 0; i < BitConverter.ToUInt16(d, 6); i++)
                {
                    int at = 16 + i * stride, more = at + (stride == 0x50 ? 0x28 : 0x34);
                    var m = new Material { Name = Text(d, Offset(d, at)), Kind = BitConverter.ToInt32(d, more - 8 - (stride == 0x50 ? 0 : 8)), Flags = BitConverter.ToUInt32(d, more - 4 - (stride == 0x50 ? 0 : 8)) };
                    int settings = BitConverter.ToInt32(d, at + 16), pictures = BitConverter.ToInt32(d, at + 20);
                    int settingList = Offset(d, more), pictureList = Offset(d, more + 8), values = Offset(d, more + 24);
                    m.Shader = Text(d, Offset(d, more + 32)).Split('/').Last();
                    for (int k = 0; k < pictures; k++)
                        m.Pictures.Add(new KeyValuePair<string, string>(Text(d, Offset(d, pictureList + 32 * k)), Text(d, Offset(d, pictureList + 32 * k + 16)).TrimStart('@')));
                    for (int k = 0; k < settings; k++)
                    {
                        int s = settingList + 24 * k, from = BitConverter.ToInt32(d, s + 16), count = BitConverter.ToInt32(d, s + 20);
                        if (count < 1 || count > 4 || from < 0) continue;
                        m.Settings[Text(d, Offset(d, s))] = Enumerable.Range(0, count).Select(n => BitConverter.ToSingle(d, checked(values + from + 4 * n))).ToArray();
                    }
                    list.Add(m);
                }
                return list;
            }

            public float[] Four(string name) { float[] v; return Settings.TryGetValue(name, out v) && v.Length == 4 && v.All(x => !float.IsNaN(x) && !float.IsInfinity(x)) ? v : null; }
            public double One(string name, double other) { float[] v; return Settings.TryGetValue(name, out v) && !float.IsNaN(v[0]) ? v[0] : other; }
            public string Picture(string slot) { return Pictures.Where(p => p.Key == slot).Select(p => p.Value).FirstOrDefault(); }
        }

        static readonly string[] BaseSlots = { "BaseMetalMap", "BaseDielectricMapBase", "BaseDielectricMap", "BaseAlphaMap", "BaseMap", "BaseShiftMap", "BaseAlbedoMap", "ColorMap", "EmissiveMap" };
        static readonly Regex Unseen = new Regex(@"Eye_?Tear|EyeBlur|EyeTransparent|Cornea|Character_AO|_Shadow|Invisible|distortion|Distortion|WiringNode|LaserSight", RegexOptions.Compiled);
        static bool IsBlank(string picture) { return Path.GetFileName(picture).StartsWith("Null", StringComparison.OrdinalIgnoreCase); }

        class Pictures
        {
            public readonly Dictionary<string, Picture> Open = new Dictionary<string, Picture>(StringComparer.OrdinalIgnoreCase);
            public readonly HashSet<string> Names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }

        void Paint(Material m, Pictures pictures)
        {
            bool decal = m.Kind >= 1 && m.Kind <= 3, cut = (m.Flags & 2) != 0;
            bool glass = !decal && (m.Shader.Contains("Glass") || m.Shader.Contains("Transparent"));
            bool seeThrough = glass || m.Shader.Contains("Env_Alpha.") || m.Shader.Contains("Liquid");
            m.Hidden = Unseen.IsMatch(m.Shader);
            if (m.Hidden) return;

            string slot = BaseSlots.FirstOrDefault(s => m.Picture(s) != null && !IsBlank(m.Picture(s))), path = slot == null ? null : m.Picture(slot);
            var tint = m.Four("BaseColor") ?? new float[] { 1, 1, 1, 1 };
            if (slot == "EmissiveMap") tint = new float[] { 1, 1, 1, 1 };
            var repeat = m.Four(slot == "BaseAlphaMap" ? "BaseAlphaMap_Tiling_Offset" : slot == "BaseDielectricMapBase" ? "UV_Tiling_Offset" : "BasicMap_Tiling_Offset");
            if (repeat != null && repeat[0] != 0 && repeat[1] != 0 && repeat.All(v => Math.Abs(v) < 1000)) m.Repeat = repeat.Select(v => (double)v).ToArray();
            m.SecondUv = slot != "BaseDielectricMapBase" && m.One("BasicMap_UseSecondaryUV", 0) > 0.5;

            string blank = BaseSlots.Select(m.Picture).FirstOrDefault(p => p != null && IsBlank(p));
            double shade = blank != null && blank.IndexOf("Black", StringComparison.OrdinalIgnoreCase) > 0 && blank.IndexOf("White", StringComparison.OrdinalIgnoreCase) < 0 ? 0 : 1;
            m.Colour = Color.FromRgb(Tone(tint[0] * shade), Tone(tint[1] * shade), Tone(tint[2] * shade));

            Picture image = path == null ? null : OpenPicture(path, pictures), mask = null;
            if (decal || cut || seeThrough)
            {
                string holes = m.Pictures.Where(p => p.Key.StartsWith("AlphaTranslucent") || p.Key == "AlphaMap").Select(p => p.Value).FirstOrDefault(p => !IsBlank(p));
                if (holes != null) mask = OpenPicture(holes, pictures);
            }
            bool ownAlpha = slot == "BaseAlphaMap" || (path != null && Regex.IsMatch(path, @"_ALBA\.tex$", RegexOptions.IgnoreCase));
            if (image == null && mask == null && !glass) return;

            int w = Math.Max(image == null ? 4 : image.Width, mask == null ? 4 : mask.Width), h = Math.Max(image == null ? 4 : image.Height, mask == null ? 4 : mask.Height);
            var table = Enumerable.Range(0, 3).Select(c => Enumerable.Range(0, 256).Select(v => (byte)Math.Max(0, Math.Min(255, v * Math.Pow(Math.Max(0, (double)tint[2 - c]), 1 / 2.2) + 0.5))).ToArray()).ToArray();
            double limit = 255 * Math.Max(0.02, Math.Min(0.9, m.One("AlphaTestRef", 0.5)));
            var pixels = new byte[w * h * 4];
            bool holesSeen = false;
            for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++)
                {
                    int to = (y * w + x) * 4, alpha = 255;
                    if (image != null)
                    {
                        int from = (y * image.Height / h * image.Width + x * image.Width / w) * 4;
                        for (int c = 0; c < 3; c++) pixels[to + c] = table[c][image.Pixels[from + c]];
                        if (ownAlpha) alpha = image.Pixels[from + 3];
                    }
                    else { pixels[to] = m.Colour.B; pixels[to + 1] = m.Colour.G; pixels[to + 2] = m.Colour.R; }
                    if (mask != null) alpha = alpha * mask.Pixels[(y * mask.Height / h * mask.Width + x * mask.Width / w) * 4 + 2] / 255;
                    if (glass) alpha = mask == null && !ownAlpha ? 70 : Math.Max(40, alpha * 3 / 4);
                    else if (cut && !decal) alpha = alpha >= limit ? 255 : 0;
                    else if (!decal && !seeThrough) alpha = 255;
                    if (alpha < 255) holesSeen = true;
                    pixels[to + 3] = (byte)alpha;
                }
            m.Transparent = holesSeen;
            m.Image = Images.Make(w, h, pixels);
            string name = path != null ? Path.GetFileNameWithoutExtension(path) : m.Name;
            m.ImageName = name;
            for (int i = 2; !pictures.Names.Add(m.ImageName); i++) m.ImageName = name + "_" + i;
        }

        static byte Tone(double light) { return (byte)Math.Round(255 * Math.Pow(Math.Max(0, Math.Min(1, light)), 1 / 2.2)); }

        // ---- Pictures ----

        Picture OpenPicture(string path, Pictures pictures)
        {
            Picture picture;
            if (pictures.Open.TryGetValue(path, out picture)) return picture;
            // The same picture is there twice: a small one, and a sharp one that the game loads when you come near.
            foreach (var folder in new[] { "streaming/", "" })
            {
                ulong key = Named(folder + path, edition.Picture);
                if (picture != null || !items.ContainsKey(key)) continue;
                try { picture = ReadPicture(Read(key), 2048); }
                catch (Exception e) { if (!Damaged(e)) throw; }
            }
            pictures.Open[path] = picture;
            return picture;
        }

        static Picture ReadPicture(byte[] d, int limit)
        {
            if (d.Length < 56 || Encoding.ASCII.GetString(d, 0, 4) != "TEX\0") throw new InvalidDataException();
            int width = BitConverter.ToUInt16(d, 8), height = BitConverter.ToUInt16(d, 10), sizes = d[15] / 16, kind = BitConverter.ToInt32(d, 16);
            if (width < 1 || height < 1 || width > 16384 || height > 16384 || sizes < 1) throw new InvalidDataException();
            int level = 0;
            while (level + 1 < sizes && Math.Max(width >> level, height >> level) > limit) level++;
            int at = Offset(d, 40 + 16 * level), row = BitConverter.ToInt32(d, 48 + 16 * level);
            width = Math.Max(1, width >> level);
            height = Math.Max(1, height >> level);
            var picture = new Picture { Width = width, Height = height, Pixels = new byte[width * height * 4] };
            int blocks = (width + 3) / 4 * ((height + 3) / 4);
            bool small = kind == 71 || kind == 72 || kind == 80;
            if (kind >= 70 && kind <= 99 && (long)at + blocks * (small ? 8 : 16) > d.Length) throw new InvalidDataException();
            if (kind == 71 || kind == 72) Dds.Blocks(d, at, width, height, "DXT1", picture.Pixels);
            else if (kind == 74 || kind == 75) Dds.Blocks(d, at, width, height, "DXT3", picture.Pixels);
            else if (kind == 77 || kind == 78) Dds.Blocks(d, at, width, height, "DXT5", picture.Pixels);
            else if (kind == 80 || kind == 83) Bc7.Grey(d, at, width, height, small ? 8 : 16, false, picture.Pixels);
            else if (kind == 98 || kind == 99) Bc7.Decode(d, at, width, height, picture.Pixels);
            else if (kind == 28 || kind == 29 || kind == 61 || kind == 87 || kind == 91)
            {
                int each = kind == 61 ? 1 : 4;
                if (row < width * each || (long)at + (long)row * height > d.Length) throw new InvalidDataException();
                for (int y = 0; y < height; y++)
                    for (int x = 0; x < width; x++)
                    {
                        int from = at + y * row + x * each, to = (y * width + x) * 4;
                        for (int c = 0; c < 4; c++) picture.Pixels[to + c] = each == 1 ? (c == 3 ? (byte)255 : d[from]) : d[from + (c == 3 || kind > 80 ? c : 2 - c)];
                    }
            }
            else return null;
            while (Math.Max(picture.Width, picture.Height) > limit) picture = picture.Halve();
            return picture;
        }

        // ---- Loading ----

        public ModelData Load(ModelEntry entry)
        {
            var recipe = recipes[entry];
            var model = new ModelData();
            var parts = new Dictionary<Material, Part>();
            var pictures = new Pictures();
            try
            {
                for (int i = 0; i < recipe.Files.Count; i++)
                {
                    var data = Read(recipe.Files[i]);
                    if (data.Length < 0xA8) throw new InvalidDataException();
                    var looks = Looks(MaterialNames(data), recipe.Paths[i], pictures);
                    // Films over eyes, glows and the like are left out, unless that's all there is.
                    if (recipe.Files.Count == 1 && looks.All(l => l.Hidden)) foreach (var look in looks) look.Hidden = false;
                    AddShape(data, looks, model, parts);
                }
            }
            catch (Exception e)
            {
                if (e is FileNotFoundException || e is DirectoryNotFoundException) throw new ModelException("The game's archive isn't there any more. Refresh the list.");
                if (!Damaged(e)) throw;
                throw new ModelException("This model's file is damaged or is a kind Model Converter doesn't know.");
            }
            model.Parts.RemoveAll(p => p.Faces.Count == 0);
            if (model.Parts.Count == 0) throw new ModelException("This model has nothing to show. The game uses it for shadows or effects.");
            return model;
        }

        // Finds each material by name, in the file the game's scenes use with this shape or else in any other.
        List<Material> Looks(List<string> names, string path, Pictures pictures)
        {
            var known = new Dictionary<string, Material>(StringComparer.OrdinalIgnoreCase);
            var files = new List<ulong>();
            Dictionary<string, int> with;
            if (path != "")
            {
                string bare = path.ToLowerInvariant().Substring(0, path.Length - 5);
                if (!partners.TryGetValue(bare + ".mesh", out with)) with = new Dictionary<string, int>();
                var beside = new[] { bare + ".mdf2", bare + "_mat.mdf2" };
                files.AddRange(beside.Concat(with.OrderByDescending(p => p.Value).ThenBy(p => p.Key.Length).ThenBy(p => p.Key, StringComparer.Ordinal).Select(p => p.Key)).Select(p => Named(p, edition.Material)));
            }
            foreach (var name in names)
            {
                List<ulong> others;
                if (materialFiles.TryGetValue(name, out others)) files.AddRange(others.Take(1));
            }
            foreach (var file in files.Distinct())
            {
                if (names.All(known.ContainsKey)) break;
                if (!items.ContainsKey(file)) continue;
                try { foreach (var m in Material.Read(Read(file))) if (!known.ContainsKey(m.Name)) known[m.Name] = m; }
                catch (Exception e) { if (!Damaged(e)) throw; }
            }
            var looks = new List<Material>();
            foreach (var name in names)
            {
                Material m;
                if (!known.TryGetValue(name, out m)) known[name] = m = new Material { Name = name, Shader = "" };
                else if (!looks.Contains(m)) Paint(m, pictures);
                looks.Add(m);
            }
            return looks;
        }
    }
}