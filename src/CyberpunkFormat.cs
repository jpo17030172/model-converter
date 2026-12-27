using System;
using System.Collections.Concurrent;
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
    // Cyberpunk 2077. Everything is in .archive files, which list what they hold by a number worked out from the file's
    // name (FNV-1a), not by the name itself. The names are found by reading every file, as they mention each other.
    // Each file says what all of its values are called and what kind they are, so little has to be assumed about them.
    public class Cyberpunk
    {
        class Archive { public string File; public long[] At; public int[] Packed, Size; }
        struct Item { public Archive Archive; public int First, End; }

        readonly Dictionary<ulong, Item> items = new Dictionary<ulong, Item>();
        readonly Dictionary<ulong, ulong> users = new Dictionary<ulong, ulong>();   // a list of outfits -> the thing that wears them

        internal static bool Damaged(Exception e)
        {
            return e is InvalidDataException || e is EndOfStreamException || e is IndexOutOfRangeException || e is ArgumentException || e is OverflowException
                || e is KeyNotFoundException || e is InvalidCastException || e is NullReferenceException || e is FormatException;
        }

        // ---- Archives ----

        internal static ulong Key(string path)
        {
            ulong h = 0xCBF29CE484222325;
            foreach (char c in path) h = (h ^ (byte)(c == '/' ? '\\' : c >= 'A' && c <= 'Z' ? c + 32 : c)) * 0x100000001B3;
            return h;
        }

        void ReadIndex(string file)
        {
            using (var stream = WarThunder.OpenShared(file))
            {
                if (stream.Length < 40) return;
                var head = WarThunder.ReadBytes(stream, 40);
                long at = BitConverter.ToInt64(head, 8), size = BitConverter.ToUInt32(head, 16);
                if (BitConverter.ToUInt32(head, 0) != 0x52414452 || at < 0 || size < 28 || size > 1 << 30 || at > stream.Length - size) return;   // "RDAR"
                stream.Position = at;
                var list = WarThunder.ReadBytes(stream, (int)size);
                int count = BitConverter.ToInt32(list, 16), pieces = BitConverter.ToInt32(list, 20);
                if (count < 0 || pieces < 0 || 28 + 56L * count + 16L * pieces > size) return;
                var archive = new Archive { File = file, At = new long[pieces], Packed = new int[pieces], Size = new int[pieces] };
                for (int i = 0, p = 28 + 56 * count; i < pieces; i++, p += 16)
                {
                    archive.At[i] = BitConverter.ToInt64(list, p);
                    archive.Packed[i] = BitConverter.ToInt32(list, p + 8);
                    archive.Size[i] = BitConverter.ToInt32(list, p + 12);
                }
                for (int i = 0, p = 28; i < count; i++, p += 56)
                {
                    int first = BitConverter.ToInt32(list, p + 20), end = BitConverter.ToInt32(list, p + 24);
                    if (first >= 0 && first < end && end <= pieces) items[BitConverter.ToUInt64(list, p)] = new Item { Archive = archive, First = first, End = end };
                }
            }
        }

        static byte[] Read(Stream stream, Archive archive, int piece)
        {
            long at = archive.At[piece];
            int packed = archive.Packed[piece];
            if (at < 0 || packed < 0 || at > stream.Length - packed) throw new InvalidDataException();
            stream.Position = at;
            var data = WarThunder.ReadBytes(stream, packed);
            if (packed < 8 || BitConverter.ToUInt32(data, 0) != 0x4B52414B) return data;   // "KARK"
            return Oodle.Unpack(data, 8, packed - 8, BitConverter.ToInt32(data, 4));
        }

        // The same, between buffers that are used again and again. Gives how much there is.
        static int Read(Stream stream, Archive archive, int piece, ref byte[] packed, ref byte[] data)
        {
            long at = archive.At[piece];
            int count = archive.Packed[piece];
            if (at < 0 || count < 8 || at > stream.Length - count) return 0;
            if (packed.Length < count) packed = new byte[count + count / 2];
            stream.Position = at;
            var head = WarThunder.ReadBytes(stream, 8);
            if (BitConverter.ToUInt32(head, 0) == 0x57325243)   // not packed
            {
                stream.Position = at;
                data = WarThunder.ReadBytes(stream, count);
                return count;
            }
            if (BitConverter.ToUInt32(head, 0) != 0x4B52414B) return 0;
            for (int done = 0; done < count - 8;)
            {
                int got = stream.Read(packed, done, count - 8 - done);
                if (got == 0) throw new EndOfStreamException();
                done += got;
            }
            int size = BitConverter.ToInt32(head, 4);
            Oodle.Unpack(packed, count - 8, ref data, size);
            return size;
        }

        // Piece 0 is the file; the rest are blocks of data it refers to by number.
        byte[] Read(ulong key, int piece)
        {
            Item item;
            if (!items.TryGetValue(key, out item)) return null;
            if (piece < 0 || piece >= item.End - item.First) throw new InvalidDataException();
            using (var stream = WarThunder.OpenShared(item.Archive.File)) return Read(stream, item.Archive, item.First + piece);
        }

        // ---- Files ----

        // Another file.
        class Link
        {
            public string Path;
            public ulong Key;
            public Link(string path) { Path = path ?? ""; Key = Path == "" ? 0 : Cyberpunk.Key(Path); }
            public Link(ulong key) { Path = ""; Key = key; }
        }

        // Named values.
        class Node
        {
            public string Kind = "";
            readonly Dictionary<string, object> values = new Dictionary<string, object>();
            public object this[string name] { get { object v; return values.TryGetValue(name, out v) ? v : null; } set { values[name] = value; } }
            public IEnumerable<string> Names { get { return values.Keys; } }
            public double Number(string name, double other = 0) { var v = this[name]; return v is double ? (double)v : v is ulong ? (double)(ulong)v : other; }
            public int Whole(string name, int other = 0) { double v = Number(name, other); return v >= int.MinValue && v <= int.MaxValue ? (int)v : other; }
            public string Text(string name) { return this[name] as string ?? ""; }
            public Node Sub(string name) { return this[name] as Node ?? new Node(); }
            public List<object> List(string name) { return this[name] as List<object> ?? new List<object>(); }
            public IEnumerable<Node> Nodes(string name) { return List(name).OfType<Node>(); }
            public Link Link(string name) { var v = this[name] as Link; return v == null || v.Key == 0 ? null : v; }
        }

        static object Simple(string type, byte[] d, ref int at)
        {
            int size;
            object value;
            switch (type)
            {
                case "Bool": case "Uint8": value = (double)d[at]; size = 1; break;
                case "Int8": value = (double)(sbyte)d[at]; size = 1; break;
                case "Uint16": value = (double)BitConverter.ToUInt16(d, at); size = 2; break;
                case "Int16": value = (double)BitConverter.ToInt16(d, at); size = 2; break;
                case "Uint32": value = (double)BitConverter.ToUInt32(d, at); size = 4; break;
                case "Int32": value = (double)BitConverter.ToInt32(d, at); size = 4; break;
                case "Float": value = (double)BitConverter.ToSingle(d, at); size = 4; break;
                case "Double": value = BitConverter.ToDouble(d, at); size = 8; break;
                case "Uint64": case "Int64": case "CRUID": case "TweakDBID": value = BitConverter.ToUInt64(d, at); size = 8; break;
                default: return null;
            }
            at += size;
            return value;
        }

        // What a list holds, or null if the kind isn't a list.
        static string Inside(string type)
        {
            if (type.StartsWith("array:")) return type.Substring(6);
            if (type.StartsWith("static:")) return type.Substring(type.IndexOf(',') + 1);
            return type[0] == '[' ? type.Substring(type.IndexOf(']') + 1) : null;
        }

        static string TextAt(byte[] d, int at, int limit)
        {
            int end = at;
            while (end < limit && d[end] != 0) end++;
            return Encoding.UTF8.GetString(d, at, end - at);
        }

        // An ordinary file of the game ("CR2W"): tables of names, links and objects, then the objects.
        class Document
        {
            readonly byte[] d;
            readonly string[] names;
            public ulong Key;
            public readonly Link[] Links;
            public readonly KeyValuePair<ulong, int>[] Inside;   // other files packed into this one, and which object each is
            public readonly string[] Kinds;
            readonly int[] starts, sizes;

            public static bool Is(byte[] d) { return d != null && d.Length >= 160 && BitConverter.ToUInt32(d, 0) == 0x57325243; }

            public Document(byte[] data)
            {
                if (!Is(data)) throw new InvalidDataException();
                d = data;
                int text = Int(40), end = Math.Min(d.Length, checked(text + Int(44)));
                names = Table(1, 8, p => TextAt(d, checked(text + Int(p)), end));
                Links = Table(2, 8, p => new Link(TextAt(d, checked(text + Int(p)), end)));
                Inside = Table(6, 16, p => new KeyValuePair<ulong, int>(Links[Int(p) - 1].Key, Int(p + 4)));
                Kinds = Table(4, 24, p => names[BitConverter.ToUInt16(d, p)]);
                sizes = Table(4, 24, p => Int(p + 8));
                starts = Table(4, 24, p => Int(p + 12));
                if (Kinds.Length == 0) throw new InvalidDataException();
            }

            int Int(int at) { return BitConverter.ToInt32(d, at); }

            T[] Table<T>(int which, int size, Func<int, T> read)
            {
                int at = Int(40 + 12 * which), count = Int(44 + 12 * which);
                if (at < 0 || count < 0 || at + (long)count * size > d.Length) throw new InvalidDataException();
                return Enumerable.Range(0, count).Select(i => read(at + i * size)).ToArray();
            }

            public Node Read(int which) { int end; return Read(which, out end); }

            public Node Read(int which, out int end)
            {
                if (which < 0 || which >= starts.Length) throw new InvalidDataException();
                end = starts[which];
                return Object(ref end, Kinds[which], 0);
            }

            // What follows an object's named values.
            public byte[] Rest(int which, int from)
            {
                int count = Math.Min(d.Length, checked(starts[which] + sizes[which])) - from;
                if (count < 0) throw new InvalidDataException();
                var rest = new byte[count];
                Buffer.BlockCopy(d, from, rest, 0, count);
                return rest;
            }

            Node Object(ref int at, string kind, int depth)
            {
                if (depth > 40) throw new InvalidDataException();
                var node = new Node { Kind = kind };
                at++;
                while (true)
                {
                    int name = BitConverter.ToUInt16(d, at);
                    at += 2;
                    if (name == 0) return node;
                    string type = names[BitConverter.ToUInt16(d, at)];
                    int start = at + 2, size = Int(start), end = checked(start + size);
                    if (size < 4 || end > d.Length) throw new InvalidDataException();
                    int read = start + 4;
                    node[names[name]] = Value(type, ref read, end, depth + 1);
                    at = end;
                }
            }

            object Value(string type, ref int at, int end, int depth)
            {
                object simple = Simple(type, d, ref at);
                if (simple != null) return simple;
                if (type == "") return null;
                if (type == "CName") { at += 2; return names[BitConverter.ToUInt16(d, at - 2)]; }
                string inside = Inside(type);
                if (inside != null)
                {
                    int count = Int(at);
                    at += 4;
                    if (count < 0 || count > end - at) throw new InvalidDataException();
                    var list = new List<object>();
                    for (int i = 0; i < count; i++) list.Add(Value(inside, ref at, end, depth + 1));
                    return list;
                }
                if (type.StartsWith("handle:") || type.StartsWith("whandle:")) { at += 4; return (double)(Int(at - 4) - 1); }
                if (type.StartsWith("rRef:") || type.StartsWith("raRef:"))
                {
                    int link = BitConverter.ToUInt16(d, at);
                    at += 2;
                    return link == 0 ? null : Links[link - 1];
                }
                if (type.EndsWith("DataBuffer")) { bool wide = end - at >= 4; at = end; return (double)(wide ? Int(at - 4) & 0x3FFFFFFF : BitConverter.ToUInt16(d, at - 2)); }
                if (type == "String" || type == "NodeRef" || type == "LocalizationString") { at = end; return null; }
                if (d[at] != 0 || end - at < 3 || type == "EMeshChunkFlags")   // one or more words from a fixed set
                {
                    var words = new List<string>();
                    while (at + 2 <= end)
                    {
                        int word = BitConverter.ToUInt16(d, at);
                        at += 2;
                        if (word == 0) break;
                        words.Add(names[word]);
                        if (type != "EMeshChunkFlags") break;
                    }
                    return string.Join(" ", words);
                }
                return Object(ref at, type, depth + 1);
            }

            // A material's own settings follow its named values, each with its length, name and kind.
            public void Settings(int which, int at, Dictionary<string, object> into)
            {
                int count = Int(at);
                at += 4;
                for (int i = 0; i < count; i++)
                {
                    int size = Int(at), end = checked(at + size), read = at + 8;
                    if (size < 8 || end > d.Length) throw new InvalidDataException();
                    object value = Value(names[BitConverter.ToUInt16(d, at + 6)], ref read, end, 1);
                    if (value != null) into[names[BitConverter.ToUInt16(d, at + 4)]] = value;
                    at = end;
                }
            }
        }

        // The tighter kind of file, for the parts of a car or a person: objects are lists of name, kind and place.
        class Package
        {
            readonly byte[] d;
            readonly string[] names;
            readonly Link[] links;
            public readonly string[] Kinds;
            readonly int[] starts;

            public Package(byte[] data)
            {
                d = data;
                var at = Enumerable.Range(0, 6).Select(i => Int(8 + 4 * i)).ToArray();
                int home = 36 + 8 * BitConverter.ToUInt16(d, 34);
                Func<int, int, int, int[]> table = (a, b, size) =>
                {
                    if (a < 0 || b < a || (long)home + b > d.Length) throw new InvalidDataException();
                    return Enumerable.Range(0, (b - a) / size).Select(i => home + a + i * size).ToArray();
                };
                links = table(at[0], at[1], 4).Select(p =>
                {
                    int place = home + (Int(p) & 0x7FFFFF), size = Int(p) >> 23 & 0xFF;
                    string text = size > 4 ? Encoding.ASCII.GetString(d, place, size) : "";
                    return size == 8 && !text.All(c => c >= ' ' && c < 127 && c != '?') ? new Link(BitConverter.ToUInt64(d, place)) : new Link(text);
                }).ToArray();
                names = table(at[2], at[3], 4).Select(p => { int place = home + (Int(p) & 0xFFFFFF); return TextAt(d, place, Math.Min(d.Length, place + (Int(p) >> 24 & 0xFF))); }).ToArray();
                var objects = table(at[4], at[5], 8);
                Kinds = objects.Select(p => names[Int(p)]).ToArray();
                starts = objects.Select(p => checked(home + Int(p + 4))).ToArray();
            }

            int Int(int at) { return BitConverter.ToInt32(d, at); }

            public Node Read(int which)
            {
                if (which < 0 || which >= starts.Length) throw new InvalidDataException();
                int at = starts[which];
                return Object(ref at, Kinds[which], 0);
            }

            Node Object(ref int at, string kind, int depth)
            {
                if (depth > 40) throw new InvalidDataException();
                var node = new Node { Kind = kind };
                int start = at, count = BitConverter.ToUInt16(d, at);
                at += 2 + 8 * count;
                for (int i = 0; i < count; i++)
                {
                    int row = start + 2 + 8 * i, read = checked(start + Int(row + 4));
                    node[names[BitConverter.ToUInt16(d, row)]] = Value(names[BitConverter.ToUInt16(d, row + 2)], ref read, depth + 1);
                    if (read > at) at = read;
                }
                return node;
            }

            object Value(string type, ref int at, int depth)
            {
                object simple = Simple(type, d, ref at);
                if (simple != null) return simple;
                if (type == "") return null;
                if (type == "CName") { at += 2; return names[BitConverter.ToUInt16(d, at - 2)]; }
                string inside = Inside(type);
                if (inside != null)
                {
                    int count = Int(at);
                    at += 4;
                    if (count < 0 || count > d.Length - at) throw new InvalidDataException();
                    var list = new List<object>();
                    for (int i = 0; i < count; i++) list.Add(Value(inside, ref at, depth + 1));
                    return list;
                }
                if (type.StartsWith("handle:") || type.StartsWith("whandle:")) { at += 4; return (double)Int(at - 4); }
                int first = BitConverter.ToUInt16(d, at);
                if (type.StartsWith("rRef:") || type.StartsWith("raRef:")) { at += 2; return first < links.Length ? links[first] : null; }
                if (type == "String" || type == "NodeRef") { at += 2 + (first & 0x7FFF); return null; }
                // An object starts with how many values it has, and the first of them comes right after the list. A word from a fixed set doesn't fit that.
                if (first == 0 || (at + 10L <= d.Length && first < 500 && Int(at + 6) == 2 + 8 * first)) return Object(ref at, type, depth + 1);
                at += 2;
                return first < names.Length ? names[first] : null;
            }
        }

        // ---- Finding models ----

        class Found
        {
            public readonly HashSet<string> Names = new HashSet<string>();
            public readonly List<KeyValuePair<ulong, string>> Shapes = new List<KeyValuePair<ulong, string>>();   // with a picture's name, for want of its own
            public readonly List<Outfit> Outfits = new List<Outfit>();
            public readonly List<KeyValuePair<ulong, ulong>> Users = new List<KeyValuePair<ulong, ulong>>();
        }

        class Outfit { public ulong File; public string Name; public int Piece; }

        static readonly Regex Passed = new Regex(@"^(lang_|audio_|basegame_5_video)|_gi\.archive$", RegexOptions.IgnoreCase);

        public List<ModelEntry> Scan(string root, List<Source> sources, CancellationToken cancel)
        {
            var home = Source.Folder(root);
            sources.Add(home);
            foreach (var folder in new[] { @"archive\pc\content", @"archive\pc\ep1" }.Select(f => Path.Combine(root, f)).Where(Directory.Exists))
                foreach (var file in Directory.GetFiles(folder, "*.archive").OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
                {
                    cancel.ThrowIfCancellationRequested();
                    if (Passed.IsMatch(Path.GetFileName(file))) continue;
                    try { ReadIndex(file); }
                    catch (Exception e) { if (!Damaged(e) && !(e is IOException) && !(e is UnauthorizedAccessException)) throw; }
                }
            var entries = new List<ModelEntry>();
            if (items.Count == 0) return entries;
            Oodle.Beside = Path.Combine(root, @"bin\x64");

            var found = Visit(cancel);
            var names = new Dictionary<ulong, string>();
            foreach (var name in found.Names) names[Key(name)] = name.ToLowerInvariant().Replace('/', '\\');
            foreach (var pair in found.Users.OrderBy(p => p.Value)) if (!users.ContainsKey(pair.Key)) users[pair.Key] = pair.Value;

            Action<ulong, string, string, string> add = (key, item, folder, name) =>
            {
                string file = items[key].Archive.File.Substring(root.Length).TrimStart('\\').Replace('\\', '/');
                if (!home.Files.ContainsKey(file)) home.Add(file);
                entries.Add(new ModelEntry { File = home.Files[file], Item = item, Name = name, Folder = folder });
            };
            foreach (var shape in found.Shapes)
            {
                string path, item = "shape " + shape.Key.ToString("x16");
                if (names.TryGetValue(shape.Key, out path))
                {
                    if (path.Contains("shadowmesh") || path.Contains("naked") || path.EndsWith("_shadow.mesh")) continue;
                    var parts = Folders(path);
                    add(shape.Key, item, string.Join("/", parts.Take(parts.Count - 1)), parts.Last());
                    continue;
                }
                var near = shape.Value == null ? null : Folders(shape.Value);
                string code = (shape.Key & 0xFFFFFF).ToString("x6");
                if (near == null) add(shape.Key, item, "Unnamed", "model " + code);
                else add(shape.Key, item, "Unnamed/" + string.Join("/", near.Take(near.Count - 1)), Regex.Replace(near.Last(), @"^ml_|(_masksset|_mask|_d|_n|_r|_m|_[dnrm]\d\d)$", "") + " " + code);
            }
            foreach (var outfit in found.Outfits)
            {
                string path;
                if (!names.TryGetValue(outfit.File, out path)) path = "unnamed\\" + (outfit.File & 0xFFFFFF).ToString("x6") + ".app";
                if (path.Contains("player_base_")) continue;   // thousands of single pieces for building the player's face and body
                var parts = Folders(path);
                parts.Remove("appearances");
                add(outfit.File, "outfit " + outfit.File.ToString("x16") + " " + outfit.Piece, "Whole models/" + string.Join("/", parts), parts.Last() + " " + outfit.Name);
            }
            // Hats and masks have an empty copy for when the player wears them and can't see them.
            var known = new HashSet<string>(entries.Select(e => e.Folder + "/" + e.Name));
            entries.RemoveAll(e => e.Name.EndsWith("_fpp") && e.Item.StartsWith("outfit") && Regex.IsMatch(e.Folder + "/" + e.Name, "/items/(head|face)/|[/_][hf]1_") && known.Contains(e.Folder + "/" + e.Name.Substring(0, e.Name.Length - 4)));
            // A few share a name and folder: number them, so one can't replace another when exported.
            foreach (var same in entries.GroupBy(e => e.Folder + "/" + e.Name, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1).ToList())
            {
                int number = 0;
                foreach (var entry in same.OrderBy(e => e.Item, StringComparer.Ordinal)) if (++number > 1) entry.Name += " (" + number + ")";
            }
            return entries;
        }

        // "base\vehicles\sport\x\entities\meshes\door.mesh" -> vehicles, sport, x, door
        static List<string> Folders(string path)
        {
            var parts = path.Substring(0, path.LastIndexOf('.')).Split(new[] { '\\' }, StringSplitOptions.RemoveEmptyEntries).ToList();
            if (parts.Count > 1 && parts[0] == "base") parts.RemoveAt(0);
            else if (parts.Count > 1 && parts[0] == "ep1") parts[0] = "phantom liberty";
            string last = parts.Last();
            parts.RemoveAt(parts.Count - 1);
            parts.RemoveAll(p => p == "entities" || p == "meshes" || p == "textures");
            parts.Add(last);
            return parts;
        }

        static readonly HashSet<string> Named = new HashSet<string> { ".mesh", ".app", ".ent", ".morphtarget" };

        // Reads the first piece of every file.
        Found Visit(CancellationToken cancel)
        {
            var all = new Found();
            var list = items.OrderBy(i => i.Value.Archive.File, StringComparer.OrdinalIgnoreCase).ThenBy(i => i.Value.Archive.At[i.Value.First]).ToArray();
            int step = 200, next = 0;
            var options = new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, Math.Min(16, Environment.ProcessorCount - 2)), CancellationToken = cancel };
            Parallel.For(0, options.MaxDegreeOfParallelism, options, worker =>
            {
                var mine = new Found();
                var open = new Dictionary<string, FileStream>();
                byte[] packed = new byte[1 << 16], data = new byte[1 << 18];
                try
                {
                    for (int from; (from = Interlocked.Add(ref next, step) - step) < list.Length;)
                    {
                        cancel.ThrowIfCancellationRequested();
                        for (int i = from; i < Math.Min(list.Length, from + step); i++)
                            try
                            {
                                var item = list[i].Value;
                                FileStream stream;
                                if (!open.TryGetValue(item.Archive.File, out stream)) open[item.Archive.File] = stream = WarThunder.OpenShared(item.Archive.File);
                                int size = Read(stream, item.Archive, item.First, ref packed, ref data);   // first, as it may replace "data"
                                Note(list[i].Key, data, size, mine);
                            }
                            catch (Exception e) { if (!Damaged(e) && !(e is IOException) && !(e is UnauthorizedAccessException)) throw; }
                    }
                }
                finally { foreach (var stream in open.Values) stream.Dispose(); }
                lock (all)
                {
                    all.Names.UnionWith(mine.Names);
                    all.Shapes.AddRange(mine.Shapes);
                    all.Outfits.AddRange(mine.Outfits);
                    all.Users.AddRange(mine.Users);
                }
            });
            return all;
        }

        static void Note(ulong key, byte[] d, int size, Found found)
        {
            if (size < 160 || !Document.Is(d)) return;
            int text = BitConverter.ToInt32(d, 40), end = Math.Min(size, checked(text + BitConverter.ToInt32(d, 44)));
            int rows = BitConverter.ToInt32(d, 52), objects = BitConverter.ToInt32(d, 88);
            string kind = TextAt(d, checked(text + BitConverter.ToInt32(d, rows + 8 * BitConverter.ToUInt16(d, objects))), end), picture = null;
            bool shape = kind == "CMesh" || kind == "MorphTargetMesh", solid = false, shadow = false;
            var outfits = new List<string>();
            for (int at = text; at < end;)
            {
                int start = at, dot = -1;
                bool path = false;
                for (; at < end && d[at] != 0; at++) if (d[at] == '\\') { path = true; dot = -1; } else if (d[at] == '.') dot = at;
                int length = at - start;
                at++;
                if (path && dot > 0)
                {
                    string ending = Encoding.ASCII.GetString(d, dot, at - 1 - dot).ToLowerInvariant();
                    bool wanted = Named.Contains(ending);
                    if (!wanted && !(shape && picture == null && (ending == ".mlsetup" || ending == ".xbm"))) continue;
                    string name = Encoding.ASCII.GetString(d, start, length);
                    if (wanted) found.Names.Add(name);
                    else if (!name.StartsWith("engine", StringComparison.OrdinalIgnoreCase) && !name.StartsWith(@"base\surfaces", StringComparison.OrdinalIgnoreCase)
                        && !name.StartsWith(@"base\materials", StringComparison.OrdinalIgnoreCase)) picture = name.ToLowerInvariant();
                    if (ending == ".app" && kind == "entEntityTemplate") outfits.Add(name);
                }
                else if (shape && length == 18 && d[start] == 'r') solid |= TextAt(d, start, end) == "rendRenderMeshBlob";
                else if (shape && length == 12 && d[start] == 'i') shadow |= TextAt(d, start, end) == "isShadowMesh";
            }
            foreach (var name in outfits) found.Users.Add(new KeyValuePair<ulong, ulong>(Key(name), key));
            if (shape && (solid || kind == "MorphTargetMesh") && !shadow) found.Shapes.Add(new KeyValuePair<ulong, string>(key, picture));
            if (kind != "appearanceAppearanceResource") return;
            var own = new byte[size];
            Buffer.BlockCopy(d, 0, own, 0, size);
            var document = new Document(own);
            for (int i = 0; i < document.Kinds.Length; i++)
            {
                if (document.Kinds[i] != "appearanceAppearanceDefinition") continue;
                var outfit = document.Read(i);
                int piece = outfit.Whole("compiledData");
                if (piece > 0 && !Regex.IsMatch(outfit.Text("name"), "naked|nude|topless", RegexOptions.IgnoreCase)) found.Outfits.Add(new Outfit { File = key, Name = outfit.Text("name"), Piece = piece });
            }
        }

        // ---- Reading models ----

        public ModelData Load(ModelEntry entry)
        {
            var words = entry.Item.Split(' ');
            ulong key = Convert.ToUInt64(words[1], 16);
            var builder = new Builder(this, words[0] == "outfit" ? 1024 : 2048);
            try
            {
                if (words[0] == "outfit") builder.Outfit(key, int.Parse(words[2]));
                else builder.Shape(key, "", ulong.MaxValue, Matrix3D.Identity, false);
            }
            catch (Exception e)
            {
                if (!Damaged(e)) throw;
                throw new ModelException("This model's file is damaged, or is a kind that Model Converter doesn't know.");
            }
            builder.Finish();
            if (builder.Model.FaceCount == 0) throw new ModelException("There is nothing to show in this one: the game only uses it for effects or shadows.");
            return builder.Model;
        }

        class Look { public string Name = "", ImageName; public BitmapSource Image; public Color Color = Color.FromRgb(0xB4, 0xB8, 0xB6); public bool Transparent, Hidden; public double RepeatU = 1, RepeatV = 1; }
        class Surface { public Link Picture; public readonly Dictionary<string, float[]> Dyes = new Dictionary<string, float[]>(); }
        readonly ConcurrentDictionary<ulong, Surface> surfaces = new ConcurrentDictionary<ulong, Surface>();
        readonly ConcurrentDictionary<string, Picture> small = new ConcurrentDictionary<string, Picture>();

        class Material { public string Template = ""; public readonly Dictionary<string, object> Values = new Dictionary<string, object>(); }

        class Builder
        {
            readonly Cyberpunk game;
            readonly int limit;
            public readonly ModelData Model = new ModelData();
            readonly Dictionary<string, Look> looks = new Dictionary<string, Look>();
            readonly Dictionary<ulong, Material> materials = new Dictionary<ulong, Material>();
            readonly Dictionary<Look, Material> wanted = new Dictionary<Look, Material>();
            readonly Dictionary<Look, Part> parts = new Dictionary<Look, Part>();

            public Builder(Cyberpunk game, int limit) { this.game = game; this.limit = limit; }

            readonly Dictionary<ulong, KeyValuePair<Document, int>> inside = new Dictionary<ulong, KeyValuePair<Document, int>>();

            Document Open(ulong key) { var d = game.Read(key, 0); return d == null ? null : new Document(d) { Key = key }; }

            // A file on its own, or one packed into the model being read.
            Document Open(ulong key, out int which)
            {
                KeyValuePair<Document, int> packed;
                which = 0;
                if (!inside.TryGetValue(key, out packed)) return Open(key);
                which = packed.Value;
                return packed.Key;
            }

            // ---- Shapes ----

            static int Size(string type)
            {
                switch (type)
                {
                    case "PT_Short4N": case "PT_Short4": case "PT_UShort4N": case "PT_UShort4": case "PT_Float16_4": case "PT_Float2": case "PT_UInt2": return 8;
                    case "PT_Float3": case "PT_UInt3": return 12;
                    case "PT_Float4": case "PT_UInt4": return 16;
                    default: return 4;
                }
            }

            static double Half(byte[] d, int at)
            {
                int v = BitConverter.ToUInt16(d, at), power = v >> 10 & 31, rest = v & 1023;
                double size = power == 0 ? rest * Math.Pow(2, -24) : power == 31 ? 0 : (1 + rest / 1024.0) * Math.Pow(2, power - 15);
                return (v & 0x8000) != 0 ? -size : size;
            }

            public void Shape(ulong key, string style, ulong shown, Matrix3D place, bool part)
            {
                var document = Open(key);
                if (document == null) { Model.Missing++; return; }
                var about = document;
                if (document.Kinds[0] == "MorphTargetMesh")   // a shape that can bend; its colours are with the plain one
                {
                    var plain = document.Read(0).Link("baseMesh");
                    about = (plain == null ? null : Open(plain.Key)) ?? document;
                }
                foreach (var file in about.Inside) inside[file.Key] = new KeyValuePair<Document, int>(about, file.Value);
                int at = Array.IndexOf(document.Kinds, "rendRenderMeshBlob");
                if (at < 0) return;
                var blob = document.Read(at);
                var head = blob.Sub("header");
                var data = game.Read(key, blob.Whole("renderBuffer"));
                var chunks = head.Nodes("renderChunkInfos").ToList();
                var kinds = Styles(about, style, chunks.Count);
                Func<string, double[]> four = n => { var v = head.Sub(n); return new[] { v.Number("X"), v.Number("Y"), v.Number("Z") }; };
                double[] scale = four("quantizationScale"), offset = four("quantizationOffset");
                int faces = head.Whole("indexBufferOffset");

                // The most detailed version that can be seen.
                Func<Node, bool> seen = c => c["renderMask"] == null || c.Text("renderMask").Contains("InScene");
                bool any = chunks.Any(seen);
                if (!any && part) return;
                // A few have more points than their faces can count to, so the most detailed version is garbled: use the next.
                if (chunks.Any(Overfull) && chunks.Any(c => seen(c) && !Overfull(c)))
                {
                    int broken = chunks.Where(Overfull).Aggregate(0, (sum, c) => sum | c.Whole("lodMask", 1));
                    if (chunks.Any(c => seen(c) && (c.Whole("lodMask", 1) & ~broken) != 0)) seen = c => (c["renderMask"] == null || c.Text("renderMask").Contains("InScene")) && (c.Whole("lodMask", 1) & ~broken) != 0;
                }
                int best = 0;
                for (int bit = 1; bit < 256 && best == 0; bit <<= 1) if (chunks.Any(c => (!any || seen(c)) && (c.Whole("lodMask", 1) & bit) != 0)) best = bit;
                for (int i = 0; i < chunks.Count; i++)
                {
                    var c = chunks[i];
                    if ((any && !seen(c)) || (c.Whole("lodMask", 1) & best) == 0 || (i < 64 && (shown >> i & 1) == 0)) continue;
                    var look = i < kinds.Length ? kinds[i] : null;
                    if (look == null) look = Plain(about.Kinds[0]);
                    if (!look.Hidden) Chunk(c, data, scale, offset, faces, look, place);
                }
            }

            static bool Overfull(Node chunk)
            {
                var vertices = chunk.Sub("chunkVertices");
                var starts = vertices.List("byteOffsets").Select(o => Convert.ToInt64(o)).ToArray();
                var strides = vertices.Sub("vertexLayout").List("slotStrides").Select(o => Convert.ToInt64(o)).ToArray();
                return starts.Length > 1 && strides.Length > 0 && strides[0] > 0 && chunk.Whole("numVertices") < 65536 && starts[1] - starts[0] >= (chunk.Whole("numVertices") + 65536L) * strides[0];
            }

            void Chunk(Node chunk, byte[] d, double[] scale, double[] offset, int faces, Look look, Matrix3D place)
            {
                var vertices = chunk.Sub("chunkVertices");
                var layout = vertices.Sub("vertexLayout");
                var starts = vertices.List("byteOffsets").Select(o => Convert.ToInt32(o)).ToArray();
                var strides = layout.List("slotStrides").Select(o => Convert.ToInt32(o)).ToArray();
                int count = chunk.Whole("numVertices"), corners = chunk.Whole("numIndices");
                int points = -1, pointStep = 0, uvs = -1, uvStep = 0, normals = -1, normalStep = 0;
                string pointKind = "";
                var used = new int[16];
                foreach (var e in layout.Nodes("elements"))
                {
                    string type = e.Text("type"), use = e.Text("usage");
                    int stream = e.Whole("streamIndex");
                    if (use == "PS_Invalid" || type == "PT_Invalid" || stream < 0 || stream >= starts.Length || stream >= strides.Length || e.Text("streamType") == "ST_PerInstance") continue;
                    int start = starts[stream] + used[stream];
                    used[stream] += Size(type);
                    if (e.Whole("usageIndex") != 0) continue;
                    if (use == "PS_Position") { points = start; pointStep = strides[stream]; pointKind = type; }
                    else if (use == "PS_TexCoord" && type == "PT_Float16_2") { uvs = start; uvStep = strides[stream]; }
                    else if (use == "PS_Normal" && type == "PT_Dec4") { normals = start; normalStep = strides[stream]; }
                }
                bool wide = pointKind == "PT_Float3" || pointKind == "PT_Float4";
                if (points < 0 || pointStep == 0 || (!wide && pointKind != "PT_Short4N") || count <= 0 || corners < 3) return;
                bool turned = place.Determinant < 0;

                var part = PartFor(look);
                int first = part.Points.Count;
                var ps = new Point3D[count];
                var ns = new Vector3D[count];
                var ts = new Point[count];
                for (int i = 0; i < count; i++)
                {
                    int p = points + i * pointStep;
                    var v = new Point3D();
                    if (wide) v = new Point3D(BitConverter.ToSingle(d, p), BitConverter.ToSingle(d, p + 4), BitConverter.ToSingle(d, p + 8));
                    else v = new Point3D(BitConverter.ToInt16(d, p) / 32767.0 * scale[0] + offset[0], BitConverter.ToInt16(d, p + 2) / 32767.0 * scale[1] + offset[1], BitConverter.ToInt16(d, p + 4) / 32767.0 * scale[2] + offset[2]);
                    v = place.Transform(v);
                    ps[i] = new Point3D(v.X, v.Z, -v.Y);   // Z is up in the game
                    if (uvs >= 0) ts[i] = new Point(Half(d, uvs + i * uvStep), Half(d, uvs + i * uvStep + 2));
                    if (normals < 0) continue;
                    uint n = BitConverter.ToUInt32(d, normals + i * normalStep);
                    var w = place.Transform(new Vector3D((n & 1023) / 511.5 - 1, (n >> 10 & 1023) / 511.5 - 1, (n >> 20 & 1023) / 511.5 - 1));
                    if (w.Length > 0) w.Normalize();
                    ns[i] = new Vector3D(w.X, w.Z, -w.Y);
                }
                int at = checked(faces + chunk.Sub("chunkIndices").Whole("teOffset"));
                if (corners > (d.Length - at) / 2) throw new InvalidDataException();
                var list = new List<int[]>(corners / 3);
                for (int i = 0; i + 2 < corners; i += 3)
                {
                    int a = BitConverter.ToUInt16(d, at + 2 * i), b = BitConverter.ToUInt16(d, at + 2 * i + 2), c = BitConverter.ToUInt16(d, at + 2 * i + 4);
                    if (a >= count || b >= count || c >= count) throw new InvalidDataException();
                    if (a == b || b == c || a == c) continue;
                    if (normals < 0) { var flat = Vector3D.CrossProduct(ps[c] - ps[a], ps[b] - ps[a]); ns[a] += flat; ns[b] += flat; ns[c] += flat; }
                    list.Add(turned ? new[] { first + a, first + b, first + c } : new[] { first + a, first + c, first + b });
                }
                if (normals < 0) for (int i = 0; i < count; i++) if (ns[i].Length > 0) ns[i].Normalize();
                part.Points.AddRange(ps);
                part.Normals.AddRange(ns);
                part.Uvs.AddRange(ts);
                part.Faces.AddRange(list);
            }

            Part PartFor(Look look)
            {
                Part part;
                if (parts.TryGetValue(look, out part)) return part;
                string name = look.Name;
                for (int i = 2; Model.Parts.Any(p => p.Material == name); i++) name = look.Name + "_" + i;
                part = new Part { Material = name };
                Model.Parts.Add(part);
                return parts[look] = part;
            }

            // ---- Materials ----

            // Which material each piece has, in one of the model's styles.
            Look[] Styles(Document document, string style, int count)
            {
                var result = new Look[count];
                var mesh = document.Read(0);
                var entries = mesh.Nodes("materialEntries").ToList();
                var styles = mesh.List("appearances").Select(a => document.Read(Convert.ToInt32(a))).ToList();
                if (styles.Count == 0) return result;
                var chosen = styles.FirstOrDefault(s => s.Text("name") == style && style != "");
                if (chosen != null) return Dress(document, mesh, entries, styles, chosen, count);
                // The usual style, unless it's an empty one that is there to be replaced.
                chosen = styles.FirstOrDefault(s => s.Text("name") == "default") ?? styles[0];
                foreach (var one in new[] { chosen }.Concat(styles.Where(s => s != chosen).Take(6)))
                {
                    var looks = Dress(document, mesh, entries, styles, one, count);
                    if (one == chosen) result = looks;
                    if (looks.Any(l => l != null && !l.Hidden && wanted.ContainsKey(l) && Picture(wanted[l], Coloured) != null)) return looks;
                }
                return result;
            }

            Look[] Dress(Document document, Node mesh, List<Node> entries, List<Node> styles, Node chosen, int count)
            {
                var result = new Look[count];
                var names = chosen.List("chunkMaterials").Select(n => n as string ?? "").ToList();
                if (names.Count == 0)   // made from the first style, with only the name changed
                {
                    var pattern = styles.FirstOrDefault(s => s.List("chunkMaterials").Count > 0);
                    if (pattern != null) names = pattern.List("chunkMaterials").Select(n => Regex.Replace(n as string ?? "", "^[^@]*@", chosen.Text("name") + "@")).ToList();
                }
                var done = new Dictionary<string, Look>();
                for (int i = 0; i < count && i < names.Count; i++)
                {
                    if (done.TryGetValue(names[i], out result[i])) continue;
                    try { result[i] = Find(document, mesh, entries, names[i]); }
                    catch (Exception e) { if (!Damaged(e)) throw; }
                    done[names[i]] = result[i];
                }
                return result;
            }

            Look Find(Document document, Node mesh, List<Node> entries, string name)
            {
                var entry = entries.FirstOrDefault(e => e.Text("name") == name);
                int sign = name.IndexOf('@');
                string word = "";
                if (entry == null && sign >= 0)
                {
                    word = name.Substring(0, sign);
                    entry = entries.FirstOrDefault(e => e.Text("name") == name.Substring(sign)) ?? entries.FirstOrDefault(e => e.Text("name").EndsWith(name.Substring(sign)));
                }
                if (entry == null) return null;
                int index = entry.Whole("index");
                var material = new Material();
                if (entry.Whole("isLocalInstance") != 0)
                {
                    var ready = mesh.List("preloadLocalMaterialInstances");
                    var stored = mesh.Sub("localMaterialBuffer");
                    var places = stored.Nodes("rawDataHeaders").ToList();
                    if (index < places.Count)
                    {
                        var all = game.Read(document.Key, stored.Whole("rawData"));
                        int at = places[index].Whole("offset"), size = places[index].Whole("size");
                        if (all == null || at < 0 || size < 0 || at > all.Length - size) throw new InvalidDataException();
                        var one = new byte[size];
                        Buffer.BlockCopy(all, at, one, 0, size);
                        Merge(new Document(one), 0, material, 0);
                    }
                    else if (index < ready.Count) Merge(document, Convert.ToInt32(ready[index]), material, 0);
                    else return null;
                }
                else
                {
                    var outside = mesh.List("externalMaterials").Concat(mesh.List("preloadExternalMaterials")).ToList();
                    var link = index < outside.Count ? outside[index] as Link : null;
                    if (link == null) return null;
                    material = Load(link, 0);
                }
                if (word != "") material.Values["style"] = word;
                return Wanted(name, material);
            }

            Material Load(Link link, int depth)
            {
                Material known;
                if (materials.TryGetValue(link.Key, out known)) return known;
                var material = materials[link.Key] = new Material();
                if (Regex.IsMatch(link.Path, @"\.(mt|remt)$", RegexOptions.IgnoreCase)) material.Template = link.Path.ToLowerInvariant();
                else
                {
                    int which;
                    var document = Open(link.Key, out which);
                    if (document != null && document.Kinds[which] == "CMaterialInstance") Merge(document, which, material, depth);
                    else if (document != null) material.Template = link.Path.ToLowerInvariant();
                }
                return material;
            }

            // A material is another one with some settings changed.
            void Merge(Document document, int which, Material into, int depth)
            {
                if (depth > 12 || document.Kinds[which] != "CMaterialInstance") throw new InvalidDataException();
                int end;
                var link = document.Read(which, out end).Link("baseMaterial");
                if (link != null)
                {
                    var from = Load(link, depth + 1);
                    into.Template = from.Template;
                    foreach (var v in from.Values) into.Values[v.Key] = v.Value;
                }
                document.Settings(which, end, into.Values);
            }

            Look Plain(string name)
            {
                Look look;
                if (!looks.TryGetValue("", out look)) looks[""] = look = new Look { Name = "plain" };
                return look;
            }

            // The same settings give the same look, so pieces that share them are kept together. The pictures are made at the end, side by side.
            Look Wanted(string name, Material material)
            {
                string same = material.Template + "|" + string.Join("|", material.Values.OrderBy(v => v.Key, StringComparer.Ordinal).Select(v => v.Key + "=" + Written(v.Value)));
                Look look;
                if (looks.TryGetValue(same, out look)) return look;
                looks[same] = look = new Look { Name = Regex.Replace(name, @"[^\w\-]+", "_").Trim('_') };
                if (look.Name == "") look.Name = "material";
                look.Hidden = Unseen(material);
                wanted[look] = material;
                return look;
            }

            static string Written(object value)
            {
                var link = value as Link;
                var node = value as Node;
                return link != null ? link.Key.ToString("x") : node != null ? string.Join(",", node.Names.Select(n => n + Written(node[n]))) : Convert.ToString(value);
            }

            public void Finish()
            {
                Parallel.ForEach(wanted.Where(w => parts.ContainsKey(w.Key)), new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, Math.Min(8, Environment.ProcessorCount - 1)) }, w =>
                {
                    try { Paint(w.Value, w.Key); }
                    catch (Exception e) { if (!Damaged(e) && !(e is IOException)) throw; }
                });
                foreach (var pair in parts)
                {
                    var look = pair.Key;
                    pair.Value.Image = look.Image;
                    pair.Value.ImageName = look.Image == null ? null : look.ImageName;
                    pair.Value.Color = look.Color;
                    pair.Value.Transparent = look.Transparent;
                    if (look.RepeatU != 1 || look.RepeatV != 1) for (int i = 0; i < pair.Value.Uvs.Count; i++) pair.Value.Uvs[i] = new Point(pair.Value.Uvs[i].X * look.RepeatU, pair.Value.Uvs[i].Y * look.RepeatV);
                }
                Model.Parts.RemoveAll(p => p.Faces.Count == 0);
            }

            // ---- Painting ----

            static readonly Regex Blank = new Regex(@"^engine\\textures\\|\\placeholder\\|\\materials\\defaults?\\|\\default\\(black|white|grey)", RegexOptions.IgnoreCase);

            static readonly string[] Coloured = { "MultilayerSetup", "BaseColor", "DiffuseTexture", "DiffuseMap", "Albedo", "Diffuse", "BaseTexture", "Color", "Emissive", "EmissiveMask", "ParalaxTexture", "Strand_Alpha", "DetailColor", "MaskTexture" };

            static Link Picture(Material m, params string[] names)
            {
                foreach (var n in names)
                {
                    object v;
                    var link = m.Values.TryGetValue(n, out v) ? v as Link : null;
                    if (link != null && link.Key != 0 && !Blank.IsMatch(link.Path)) return link;
                }
                return null;
            }

            static double Number(Material m, string name, double other) { object v; return m.Values.TryGetValue(name, out v) && v is double ? (double)v : other; }

            // A colour setting, as red, green, blue and alpha from 0 to 1 as they'd be on screen.
            static double[] Tint(Material m, string name)
            {
                object v;
                var node = m.Values.TryGetValue(name, out v) ? v as Node : null;
                if (node == null) return null;
                if (node.Kind == "Color") return new[] { node.Number("Red") / 255, node.Number("Green") / 255, node.Number("Blue") / 255, node.Number("Alpha") / 255 };
                return new[] { node.Number("X"), node.Number("Y"), node.Number("Z"), node.Number("W") };
            }

            static byte Byte(double v) { return (byte)(Math.Max(0, Math.Min(1, v)) * 255 + 0.5); }

            // Things that only shade, bump or bend what is under them.
            static bool Unseen(Material m)
            {
                string t = m.Template;
                if (t.Contains("eye_shadow") || t.Contains("shadow_") || t.EndsWith("invisible.mt")) return true;
                if (!t.Contains("decal")) return false;
                return Picture(m, "DiffuseTexture", "BaseColor", "Diffuse", "Emissive", "EmissiveMask") == null || Number(m, "DiffuseAlpha", 1) < 0.02;
            }

            void Paint(Material m, Look look)
            {
                string t = m.Template;
                var setup = Picture(m, "MultilayerSetup");
                var mask = Picture(m, "MultilayerMask");
                if (setup != null)
                {
                    var baked = Bake(setup, mask);
                    if (baked != null)
                    {
                        look.Image = Images.Make(baked.Width, baked.Height, baked.Pixels);
                        look.ImageName = Stem(setup.Path, setup.Key);
                        return;
                    }
                }
                if (t.Contains("glass") && !t.Contains("proxy"))
                {
                    var tint = Tint(m, "TintColor") ?? new[] { 0.8, 0.85, 0.87, 1 };
                    double dark = t.Contains("vehicle") ? 0.3 : 1;   // car windows are smoky
                    look.Color = Color.FromArgb((byte)(dark < 1 ? 130 : 90), Byte(tint[0] * dark), Byte(tint[1] * dark), Byte(tint[2] * dark));
                    look.Transparent = true;
                    return;
                }
                if (m.Values.ContainsKey("Strand_Alpha")) { Hair(m, look); return; }
                if (t.Contains("window_")) { look.Color = Color.FromRgb(0x3A, 0x44, 0x50); return; }   // the rooms behind are only a trick of the light

                bool decal = t.Contains("decal");
                var link = Picture(m, "BaseColor", "DiffuseTexture", "DiffuseMap", "Albedo", "Diffuse", "BaseTexture", "Color", "Emissive", "EmissiveMask", "ParalaxTexture");
                var scale = Tint(m, "BaseColorScale") ?? Tint(m, "DiffuseColor") ?? new double[] { 1, 1, 1, 1 };
                if (link == null)
                {
                    object value;
                    var stock = m.Values.TryGetValue("BaseColor", out value) ? value as Link : null;
                    bool black = stock != null && Regex.IsMatch(stock.Path, @"\\\w*black\.xbm$", RegexOptions.IgnoreCase);
                    var glow = Tint(m, "EmissiveColor") ?? Tint(m, "EmissiveColor1") ?? Tint(m, "MainColor") ?? Tint(m, "Color");
                    if (glow != null && glow.Take(3).Sum() < 0.05) glow = null;
                    var plain = (stock == null ? glow : null) ?? Tint(m, "BaseColorScale") ?? Tint(m, "DiffuseColor") ?? glow;
                    if (black && (glow == null || Number(m, "EmissiveEV", 1) <= 0)) look.Color = Color.FromRgb(0x18, 0x18, 0x18);
                    else if (black) look.Color = Color.FromRgb(Byte(glow[0]), Byte(glow[1]), Byte(glow[2]));
                    else if (plain != null) look.Color = Color.FromRgb(Byte(plain[0]), Byte(plain[1]), Byte(plain[2]));
                    if ((link = Picture(m, "DetailColor")) == null) return;
                    // A grating: one square of it, repeated.
                    look.RepeatU = Math.Max(0.01, Number(m, "DetailU", 1));
                    look.RepeatV = Math.Max(0.01, Number(m, "DetailV", 1));
                    scale = new[] { look.Color.R / 255.0, look.Color.G / 255.0, look.Color.B / 255.0, 1 };
                }
                bool hasAlpha;
                var picture = Texture(link, limit, out hasAlpha);
                if (picture == null) return;
                look.ImageName = Stem(link.Path, link.Key);
                var p = picture.Pixels;
                bool cut = hasAlpha && (decal || m.Values.ContainsKey("AlphaThreshold") || Regex.IsMatch(t, "speedtree|fence|foliage|hair|alpha|transparent"));
                var gradient = Picture(m, "GradientMap");
                if (gradient != null)   // a grey picture that says how far along a row of colours to look
                {
                    bool unused;
                    var row = Texture(gradient, 1024, out unused);
                    if (row != null)
                        for (int i = 0; i < p.Length; i += 4)
                        {
                            if (decal && !hasAlpha) p[i + 3] = p[i + 2];   // it also says where the colour shows
                            int from = p[i + 2] * (row.Width - 1) / 255 * 4;
                            p[i] = row.Pixels[from]; p[i + 1] = row.Pixels[from + 1]; p[i + 2] = row.Pixels[from + 2];
                        }
                    look.ImageName += "_" + Stem(gradient.Path, gradient.Key);
                }
                var where = decal ? Picture(m, "MaskTexture") : null;
                if (where != null)
                {
                    bool unused;
                    var shown = Texture(where, limit, out unused);
                    if (shown != null)
                        for (int i = 0; i < p.Length / 4; i++)
                            p[4 * i + 3] = shown.Pixels[(i / picture.Width * shown.Height / picture.Height * shown.Width + i % picture.Width * shown.Width / picture.Width) * 4 + 2];
                    look.ImageName += "_" + Stem(where.Path, where.Key);
                }
                cut |= decal && (gradient != null || where != null);
                double strength = decal ? Number(m, "DiffuseAlpha", 1) : 1;
                bool tinted = scale.Take(3).Any(s => Math.Abs(s - 1) > 0.01);
                if (tinted || strength < 0.99)
                {
                    for (int i = 0; i < p.Length; i += 4)
                    {
                        if (tinted) { p[i] = Byte(p[i] / 255.0 * scale[2]); p[i + 1] = Byte(p[i + 1] / 255.0 * scale[1]); p[i + 2] = Byte(p[i + 2] / 255.0 * scale[0]); }
                        p[i + 3] = Byte(p[i + 3] / 255.0 * strength);
                    }
                    look.ImageName += "_" + (string.Join(",", scale) + strength).Aggregate(17u, (h, c) => h * 31 + c).ToString("x8");
                }
                bool clear = false;
                for (int i = 3; i < p.Length; i += 4) if (!cut) p[i] = 255; else if (p[i] < 250) clear = true;
                look.Transparent = clear;
                look.Image = Images.Make(picture.Width, picture.Height, p);
            }

            static string Stem(string path, ulong key) { return path == "" ? key.ToString("x16") : Path.GetFileNameWithoutExtension(path.Replace('\\', '/')); }

            // Hair cards: one picture says where the strands are, another how far along each strand is, and a list of colours runs from root to tip.
            void Hair(Material m, Look look)
            {
                bool unused;
                var cards = Picture(m, "Strand_Alpha");
                var along = Picture(m, "Strand_Gradient");
                object value;
                var profile = m.Values.TryGetValue("HairProfile", out value) ? value as Link : null;
                if (m.Values.TryGetValue("style", out value) && value is string) profile = Named(profile, (string)value) ?? profile;
                var colours = profile == null ? null : Colours(profile);
                if (colours == null) colours = new[] { new double[] { 0, 0.25, 0.18, 0.13 } };
                look.Color = Color.FromRgb(Byte(colours[0][1]), Byte(colours[0][2]), Byte(colours[0][3]));
                var alpha = cards == null ? null : Texture(cards, limit, out unused);
                if (alpha == null) return;
                var grey = along == null ? null : Texture(along, limit, out unused);
                var p = alpha.Pixels;
                for (int i = 0; i < p.Length; i += 4)
                {
                    double v = 0.5;
                    if (grey != null)
                    {
                        int x = i / 4 % alpha.Width * grey.Width / alpha.Width, y = i / 4 / alpha.Width * grey.Height / alpha.Height;
                        v = grey.Pixels[(y * grey.Width + x) * 4 + 2] / 255.0;
                    }
                    var c = Along(colours, v);
                    p[i + 3] = p[i + 2];
                    p[i] = Byte(c[2]); p[i + 1] = Byte(c[1]); p[i + 2] = Byte(c[0]);
                }
                look.Transparent = true;
                look.Image = Images.Make(alpha.Width, alpha.Height, p);
                look.ImageName = Stem(cards.Path, cards.Key) + "_" + Stem(profile == null ? "" : profile.Path, profile == null ? 0 : profile.Key);
            }

            // The hair colour with this name, in the folder where they all are.
            Link Named(Link near, string name)
            {
                foreach (var folder in new[] { near == null || near.Path == "" ? null : near.Path.Substring(0, near.Path.LastIndexOf('\\') + 1), @"base\characters\common\hair\textures\hair_profiles\" })
                {
                    var link = folder == null ? null : new Link(folder + name + ".hp");
                    if (link != null && game.items.ContainsKey(link.Key)) return link;
                }
                return null;
            }

            double[][] Colours(Link profile)
            {
                var document = Open(profile.Key);
                if (document == null) return null;
                var row = document.Read(0).Nodes("gradientEntriesRootToTip").Select(e => { var c = e.Sub("color"); return new[] { e.Number("value"), c.Number("Red") / 255, c.Number("Green") / 255, c.Number("Blue") / 255 }; }).OrderBy(e => e[0]).ToArray();
                return row.Length == 0 ? null : row;
            }

            static double[] Along(double[][] row, double v)
            {
                int i = 0;
                while (i < row.Length - 1 && row[i + 1][0] < v) i++;
                double[] a = row[i], b = row[Math.Min(i + 1, row.Length - 1)];
                double t = b[0] > a[0] ? Math.Max(0, Math.Min(1, (v - a[0]) / (b[0] - a[0]))) : 0;
                return new[] { a[1] + (b[1] - a[1]) * t, a[2] + (b[2] - a[2]) * t, a[3] + (b[3] - a[3]) * t };
            }

            // ---- Pictures ----

            Picture Texture(Link link, int most, out bool hasAlpha)
            {
                hasAlpha = false;
                int which;
                var document = Open(link.Key, out which);
                if (document == null || document.Kinds[which] != "CBitmapTexture") return null;
                var about = document.Read(which);
                int at = about.Sub("renderTextureResource").Whole("renderResourceBlobPC", -1);
                if (at < 0) return null;
                var blob = document.Read(at);
                var head = blob.Sub("header");
                var setup = about.Sub("setup");
                int width = head.Sub("sizeInfo").Whole("width"), height = head.Sub("sizeInfo").Whole("height"), level = 0;
                var levels = head.Nodes("mipMapInfo").ToList();
                if (width < 1 || height < 1 || width > 16384 || height > 16384 || levels.Count == 0) return null;
                while (Math.Max(width, height) > most && level + 1 < Math.Min(levels.Count, Math.Max(1, head.Sub("textureInfo").Whole("mipCount", 1))))
                {
                    level++;
                    width = Math.Max(1, width / 2);
                    height = Math.Max(1, height / 2);
                }
                var d = game.Read(document.Key, blob.Whole("textureData"));
                int start = levels[level].Sub("placement").Whole("offset"), pitch = levels[level].Sub("layout").Whole("rowPitch");
                int across = (width + 3) / 4, down = (height + 3) / 4;
                string kind = setup.Text("compression"), raw = setup.Text("rawFormat");
                var picture = new Picture { Width = width, Height = height, Pixels = new byte[width * height * 4] };
                Action<int> need = size => { if (start < 0 || size > d.Length - start) throw new InvalidDataException(); };
                hasAlpha = kind.StartsWith("TCM_DXTAlpha") || kind == "TCM_QualityColor" || (kind == "" && raw != "TRF_Grayscale" && raw != "TRF_R8G8");
                switch (kind)
                {
                    case "TCM_DXTNoAlpha": need(across * down * 8); Dds.Blocks(d, start, width, height, "DXT1", picture.Pixels); break;
                    case "TCM_DXTAlpha": case "TCM_DXTAlphaLinear": need(across * down * 16); Dds.Blocks(d, start, width, height, "DXT5", picture.Pixels); break;
                    case "TCM_QualityColor": need(across * down * 16); Bc7.Decode(d, start, width, height, picture.Pixels); break;
                    case "TCM_QualityR": need(across * down * 8); Bc7.Grey(d, start, width, height, 8, false, picture.Pixels); break;
                    case "TCM_QualityRG": case "TCM_Normalmap": need(across * down * 16); Bc7.Grey(d, start, width, height, 16, false, picture.Pixels); break;
                    case "": case "TCM_None":
                        int size2 = raw == "TRF_Grayscale" || raw == "TRF_AlphaGrayscale" ? 1 : raw == "TRF_R8G8" ? 2 : raw == "TRF_DeepColor" || raw == "TRF_HDRHalf" ? 8 : raw == "TRF_HDRFloat" ? 16 : 4;
                        if (raw == "TRF_HDRFloatGrayscale") return null;
                        if (pitch < width * size2) pitch = width * size2;
                        need(checked(pitch * (height - 1) + width * size2));
                        for (int y = 0; y < height; y++)
                            for (int x = 0; x < width; x++)
                                for (int c = 0; c < 4; c++)
                                {
                                    int from = start + y * pitch + x * size2;
                                    byte v = size2 == 1 ? (c == 3 ? (byte)255 : d[from]) : size2 == 2 ? (c == 3 ? (byte)255 : c == 2 ? (byte)0 : d[from + c]) : size2 == 4 ? d[from + c]
                                        : raw == "TRF_DeepColor" ? d[from + 2 * c + 1] : Byte(size2 == 8 ? Half(d, from + 2 * c) : BitConverter.ToSingle(d, from + 4 * c));
                                    picture.Pixels[(y * width + x) * 4 + (c == 3 ? 3 : 2 - c)] = v;
                                }
                        break;
                    default: return null;
                }
                while (Math.Max(picture.Width, picture.Height) > most) picture = picture.Halve();
                return picture;
            }

            // ---- Layered paint ----

            // Most things are painted in up to 20 layers: each is a small repeating surface in a chosen colour, with a mask
            // that says where it shows. The game mixes them as it draws; here they are mixed into one picture.
            Picture Bake(Link setup, Link mask)
            {
                int which;
                var document = Open(setup.Key, out which);
                if (document == null || document.Kinds[which] != "Multilayer_Setup") return null;
                var layers = document.Read(which).Nodes("layers").ToList();
                var masks = mask == null ? null : Masks.Open(game, Open(mask.Key, out which), which);
                int width = 512, height = 512, count = Math.Min(layers.Count, masks == null ? 1 : masks.Count);
                if (count == 0) return null;
                if (masks != null)
                {
                    width = masks.Width; height = masks.Height;
                    while (Math.Max(width, height) < 512) { width *= 2; height *= 2; }
                    while (Math.Max(width, height) > 1024) { width = Math.Max(1, width / 2); height = Math.Max(1, height / 2); }
                }
                var mixed = new float[width * height * 3];
                for (int n = 0; n < count; n++)
                {
                    var layer = layers[n];
                    double opacity = layer.Number("opacity", 1);
                    var link = layer.Link("material");
                    if (link == null || (opacity <= 0 && n > 0)) continue;
                    var shown = n == 0 || masks == null ? null : masks.Layer(n, width, height);
                    if (n > 0 && shown == null) continue;
                    var about = SurfaceOf(link.Key);
                    if (about == null) continue;
                    float[] rgb;
                    if (!about.Dyes.TryGetValue(layer.Text("colorScale"), out rgb)) rgb = new[] { 1f, 1f, 1f };
                    double tile = Math.Max(0.01, layer.Number("matTile", 1)) , shiftX = layer.Number("offsetU"), shiftY = layer.Number("offsetV");
                    int most = 4;
                    while (most < 1024 && most * tile < Math.Max(width, height) * 1.4) most *= 2;
                    var texture = about.Picture == null ? null : Repeating(about.Picture, most);
                    int tw = texture == null ? 1 : texture.Width, th = texture == null ? 1 : texture.Height;
                    var pixels = texture == null ? new byte[] { 255, 255, 255, 255 } : texture.Pixels;
                    Parallel.For(0, height, y =>
                    {
                        double v = (y + 0.5) / height * tile + shiftY;
                        int row = Math.Min(th - 1, (int)((v - Math.Floor(v)) * th)) * tw;
                        for (int x = 0; x < width; x++)
                        {
                            float a = shown == null ? 1 : shown[y * width + x] / 255f;
                            if (n > 0) a *= (float)opacity;
                            if (a <= 0) continue;
                            double u = (x + 0.5) / width * tile + shiftX;
                            int from = (row + Math.Min(tw - 1, (int)((u - Math.Floor(u)) * tw))) * 4, to = (y * width + x) * 3;
                            for (int c = 0; c < 3; c++) mixed[to + c] += (Light[pixels[from + 2 - c]] * rgb[c] - mixed[to + c]) * a;
                        }
                    });
                }
                var result = new Picture { Width = width, Height = height, Pixels = new byte[width * height * 4] };
                Parallel.For(0, height, y =>
                {
                    for (int i = y * width; i < (y + 1) * width; i++)
                    {
                        for (int c = 0; c < 3; c++) result.Pixels[i * 4 + 2 - c] = Screen[(int)(Math.Max(0, Math.Min(1, mixed[i * 3 + c])) * 4095 + 0.5f)];
                        result.Pixels[i * 4 + 3] = 255;
                    }
                });
                return result;
            }

            Surface SurfaceOf(ulong key)
            {
                Surface known;
                if (game.surfaces.TryGetValue(key, out known)) return known;
                int which;
                var document = Open(key, out which);
                if (document != null)
                {
                    var about = document.Read(which);
                    known = new Surface { Picture = about.Link("colorTexture") };
                    foreach (var dye in about.Sub("overrides").Nodes("colorScale"))
                    {
                        var rgb = dye.List("v").OfType<double>().Select(v => (float)v).ToArray();
                        if (rgb.Length == 3) known.Dyes[dye.Text("n")] = rgb;
                    }
                }
                return game.surfaces[key] = known;
            }

            // The same few hundred surfaces are on nearly everything, so small copies of them are kept.
            Picture Repeating(Link link, int most)
            {
                Picture known;
                string name = link.Key + " " + most;
                if (game.small.TryGetValue(name, out known)) return known;
                bool unused;
                known = Texture(link, most, out unused);
                if (most > 256) return known;
                if (game.small.Count > 600) game.small.Clear();
                return game.small[name] = known;
            }

            // Between how bright a colour looks on screen and how much light it really gives. Paint mixes correctly only as light.
            static readonly float[] Light = Enumerable.Range(0, 256).Select(i => i / 255.0).Select(v => (float)(v <= 0.04045 ? v / 12.92 : Math.Pow((v + 0.055) / 1.055, 2.4))).ToArray();
            static readonly byte[] Screen = Enumerable.Range(0, 4096).Select(i => i / 4095.0).Select(v => Byte(v <= 0.0031308 ? v * 12.92 : 1.055 * Math.Pow(v, 1 / 2.4) - 0.055)).ToArray();

            // ---- Whole cars and people ----

            class Skeleton { public string[] Bones; public Matrix3D[] Places; }

            class Kit
            {
                public readonly List<Node> Things = new List<Node>();
                public readonly Dictionary<Node, Package> From = new Dictionary<Node, Package>();
                public readonly Dictionary<string, Node> Named = new Dictionary<string, Node>();

                public void Add(Package package)
                {
                    for (int i = 0; i < package.Kinds.Length; i++)
                    {
                        Node thing;
                        try { thing = package.Read(i); }
                        catch (Exception e) { if (!Damaged(e)) throw; continue; }
                        Things.Add(thing);
                        From[thing] = package;
                        string name = thing.Text("name");
                        if (name != "" && !Named.ContainsKey(name)) Named[name] = thing;
                    }
                }
            }

            static readonly Regex Skipped = new Regex(@"shadow|proxy|fx_cutout|_occluder", RegexOptions.IgnoreCase);

            // An outfit is a list of shapes, each with a style, and where it goes.
            public void Outfit(ulong key, int piece)
            {
                var kit = new Kit();
                kit.Add(new Package(game.Read(key, piece)));
                var shapes = kit.Things.Where(t => (t.Link("mesh") ?? t.Link("morphResource") ?? t.Link("graphicsMesh")) != null).ToList();
                ulong wearer;
                if (game.users.TryGetValue(key, out wearer) && game.items[wearer].End - game.items[wearer].First > 1)
                    try { kit.Add(new Package(game.Read(wearer, 1))); }
                    catch (Exception e) { if (!Damaged(e)) throw; }
                foreach (var thing in shapes)
                {
                    if (thing.Kind.Contains("Proxy") || Skipped.IsMatch(thing.Text("name")) || thing.Whole("isEnabled", 1) == 0) continue;
                    var link = thing.Link("mesh") ?? thing.Link("morphResource") ?? thing.Link("graphicsMesh");
                    ulong shown = thing["chunkMask"] is ulong ? (ulong)thing["chunkMask"] : ulong.MaxValue;
                    try { Shape(link.Key, thing.Text("meshAppearance"), shown, Place(kit, thing, 0), true); }
                    catch (Exception e) { if (!Damaged(e)) throw; Model.Missing++; }
                }
            }

            static double Fixed(Node place, string axis) { var v = place[axis] as Node; return v != null ? v.Number("Bits") / 131072 : 0; }

            static Matrix3D Turned(Node turn, double x, double y, double z)
            {
                var matrix = Matrix3D.Identity;
                var q = new Quaternion(turn.Number("i"), turn.Number("j"), turn.Number("k"), turn.Number("r", 1));
                if (q.X != 0 || q.Y != 0 || q.Z != 0) { q.Normalize(); matrix.Rotate(q); }
                matrix.Translate(new Vector3D(x, y, z));
                return matrix;
            }

            Matrix3D Place(Kit kit, Node thing, int depth)
            {
                if (depth > 12) return Matrix3D.Identity;
                var own = Matrix3D.Identity;
                var local = thing["localTransform"] as Node;
                if (local != null) own = Turned(local.Sub("Orientation"), Fixed(local.Sub("Position"), "x"), Fixed(local.Sub("Position"), "y"), Fixed(local.Sub("Position"), "z"));
                var scale = thing["visualScale"] as Node;
                if (scale != null && scale.Number("X", 1) > 0)
                {
                    var sized = Matrix3D.Identity;
                    sized.Scale(new Vector3D(scale.Number("X", 1), scale.Number("Y", 1), scale.Number("Z", 1)));
                    own = sized * own;
                }
                int link = thing.Whole("parentTransform", -1);
                if (link < 0) return own;
                var binding = kit.From[thing].Read(link);
                string slot = binding.Text("slotName");
                Node holder;
                if (!kit.Named.TryGetValue(binding.Text("bindName"), out holder) || holder == thing) return own;
                var place = own;
                if (slot != "" && slot != "None")
                {
                    var found = holder.Nodes("slots").FirstOrDefault(s => s.Text("slotName") == slot);
                    string bone = found == null ? slot : found.Text("boneName");
                    if (found != null) { var p = found.Sub("relativePosition"); place = place * Turned(found.Sub("relativeRotation"), p.Number("X"), p.Number("Y"), p.Number("Z")); }
                    place = place * Bone(kit, holder, bone, 0);
                }
                return place * Place(kit, holder, depth + 1);
            }

            // Where a bone is, in the skeleton of this thing or of what it's attached to.
            Matrix3D Bone(Kit kit, Node thing, string bone, int depth)
            {
                if (bone == "" || bone == "None" || depth > 6) return Matrix3D.Identity;
                var rig = thing.Link("rig");
                if (rig != null)
                {
                    var skeleton = Rig(rig);
                    int at = skeleton == null ? -1 : Array.IndexOf(skeleton.Bones, bone);
                    if (at >= 0) return skeleton.Places[at];
                }
                int link = thing.Whole("parentTransform", -1);
                if (link < 0) return Matrix3D.Identity;
                Node holder;
                return kit.Named.TryGetValue(kit.From[thing].Read(link).Text("bindName"), out holder) && holder != thing ? Bone(kit, holder, bone, depth + 1) : Matrix3D.Identity;
            }

            readonly Dictionary<ulong, Skeleton> rigs = new Dictionary<ulong, Skeleton>();

            Skeleton Rig(Link link)
            {
                Skeleton known;
                if (rigs.TryGetValue(link.Key, out known)) return known;
                rigs[link.Key] = null;
                var document = Open(link.Key);
                if (document == null) return null;
                int end;
                var names = document.Read(0, out end).List("boneNames").Select(n => n as string ?? "").ToArray();
                // After its named values: every bone's parent, then every bone's place in its parent.
                var d = document.Rest(0, end);
                if (d.Length < names.Length * 50) return null;
                var places = new Matrix3D[names.Length];
                for (int i = 0; i < names.Length; i++)
                {
                    int parent = BitConverter.ToInt16(d, 2 * i), at = 2 * names.Length + 48 * i;
                    Func<int, double> f = n => BitConverter.ToSingle(d, at + 4 * n);
                    var turn = new Quaternion(f(4), f(5), f(6), f(7));
                    var m = Matrix3D.Identity;
                    m.Scale(new Vector3D(f(8), f(9), f(10)));
                    if (turn.X != 0 || turn.Y != 0 || turn.Z != 0) { turn.Normalize(); m.Rotate(turn); }
                    m.Translate(new Vector3D(f(0), f(1), f(2)));
                    places[i] = parent >= 0 && parent < i ? m * places[parent] : m;
                }
                return rigs[link.Key] = new Skeleton { Bones = names, Places = places };
            }
        }

        // Where each layer of paint shows. Every layer's mask is cut into squares; squares that are empty are left out,
        // and the rest are packed into one picture. Smooth squares are kept in a second, smaller version.
        class Masks
        {
            public int Width, Height, Count;
            int lowWidth, lowHeight, tile, atlasWidth, atlasHeight;
            byte[] atlas;
            uint[] squares;

            public static Masks Open(Cyberpunk game, Document document, int which)
            {
                if (document == null || document.Kinds[which] != "Multilayer_Mask") return null;
                int at = document.Read(which).Sub("renderResourceBlob").Whole("renderResourceBlobPC", -1);
                if (at < 0) return null;
                ulong key = document.Key;
                var blob = document.Read(at);
                var head = blob.Sub("header");
                var m = new Masks
                {
                    Width = head.Whole("maskWidth"), Height = head.Whole("maskHeight"), Count = head.Whole("numLayers"), lowWidth = head.Whole("maskWidthLow"), lowHeight = head.Whole("maskHeightLow"),
                    tile = head.Whole("maskTileSize"), atlasWidth = head.Whole("atlasWidth"), atlasHeight = head.Whole("atlasHeight")
                };
                if (new[] { m.Width, m.Height, m.lowWidth, m.lowHeight, m.atlasWidth, m.atlasHeight }.Any(n => n < 1 || n > 32768) || m.tile < 1 || m.Count < 1 || m.Count > 32) throw new InvalidDataException();
                byte[] packed = game.Read(key, blob.Whole("atlasData")), list = game.Read(key, blob.Whole("tilesData"));
                if (packed == null || packed.Length < (long)((m.atlasWidth + 3) / 4) * ((m.atlasHeight + 3) / 4) * 8 || (long)m.Width * m.Height > 1 << 26) throw new InvalidDataException();
                var pixels = new byte[checked(m.atlasWidth * m.atlasHeight * 4)];
                Bc7.Grey(packed, 0, m.atlasWidth, m.atlasHeight, 8, false, pixels);
                m.atlas = new byte[m.atlasWidth * m.atlasHeight];
                for (int i = 0; i < m.atlas.Length; i++) m.atlas[i] = pixels[4 * i];
                m.squares = new uint[list.Length / 4];
                Buffer.BlockCopy(list, 0, m.squares, 0, m.squares.Length * 4);
                return m;
            }

            // One layer's mask at the size wanted, or null if it's empty.
            public byte[] Layer(int layer, int width, int height)
            {
                if (layer >= Count) return null;
                int across = (Width + tile - 1) / tile, down = (Height + tile - 1) / tile, lowAcross = (lowWidth + tile - 1) / tile, lowDown = (lowHeight + tile - 1) / tile;
                var full = Places(layer, 0, across * down);
                var low = Places(layer, across * down, lowAcross * lowDown);
                if (full == null && low == null) return null;
                byte[] small = null;
                if (low != null)
                {
                    small = new byte[lowWidth * lowHeight];
                    for (int y = 0; y < lowHeight; y++)
                        for (int x = 0; x < lowWidth; x++) small[y * lowWidth + x] = Pixel(low[y / tile * lowAcross + x / tile], x % tile, y % tile);
                }
                var result = new byte[width * height];
                if (full != null && width > Width)   // enlarged: blend between its pixels, so they don't show as squares
                {
                    Func<int, int, double> at = (x, y) =>
                    {
                        uint place = full[y / tile * across + x / tile];
                        return place != Nowhere ? Pixel(place, x % tile, y % tile) : small == null ? 0 : small[(int)((long)y * lowHeight / Height) * lowWidth + (int)((long)x * lowWidth / Width)];
                    };
                    Parallel.For(0, height, y =>
                    {
                        double fy = Math.Max(0, Math.Min(Height - 1, (y + 0.5) * Height / height - 0.5));
                        int y0 = (int)fy, y1 = Math.Min(Height - 1, y0 + 1);
                        for (int x = 0; x < width; x++)
                        {
                            double fx = Math.Max(0, Math.Min(Width - 1, (x + 0.5) * Width / width - 0.5));
                            int x0 = (int)fx, x1 = Math.Min(Width - 1, x0 + 1);
                            double a = at(x0, y0) * (1 - fx + x0) + at(x1, y0) * (fx - x0), b = at(x0, y1) * (1 - fx + x0) + at(x1, y1) * (fx - x0);
                            result[y * width + x] = (byte)(a * (1 - fy + y0) + b * (fy - y0) + 0.5);
                        }
                    });
                    return result;
                }
                Parallel.For(0, height, y =>
                {
                    int fromY = (int)((2L * y + 1) * Height / (2 * height));
                    // The small version is smoothed as it's enlarged.
                    double fy = Math.Max(0, Math.Min(lowHeight - 1, (y + 0.5) * lowHeight / height - 0.5));
                    int y0 = (int)fy, y1 = Math.Min(lowHeight - 1, y0 + 1);
                    for (int x = 0; x < width; x++)
                    {
                        int fromX = (int)((2L * x + 1) * Width / (2 * width));
                        uint place = full == null ? Nowhere : full[fromY / tile * across + fromX / tile];
                        if (place != Nowhere) { result[y * width + x] = Pixel(place, fromX % tile, fromY % tile); continue; }
                        if (small == null) continue;
                        double fx = Math.Max(0, Math.Min(lowWidth - 1, (x + 0.5) * lowWidth / width - 0.5));
                        int x0 = (int)fx, x1 = Math.Min(lowWidth - 1, x0 + 1);
                        double a = small[y0 * lowWidth + x0] * (1 - fx + x0) + small[y0 * lowWidth + x1] * (fx - x0), b = small[y1 * lowWidth + x0] * (1 - fx + x0) + small[y1 * lowWidth + x1] * (fx - x0);
                        result[y * width + x] = (byte)(a * (1 - fy + y0) + b * (fy - y0) + 0.5);
                    }
                });
                return result;
            }

            const uint Nowhere = uint.MaxValue;

            byte Pixel(uint place, int x, int y)
            {
                if (place == Nowhere) return 0;
                int left = (int)(place & 1023) * (tile + 2) + 1, top = (int)(place >> 10 & 1023) * (tile + 2) + 1;
                return atlas[(top + (y >> (int)(place >> 24 & 15))) * atlasWidth + left + (x >> (int)(place >> 20 & 15))];
            }

            // Where each square of a layer is in the packed picture; null if it has none.
            uint[] Places(int layer, int first, int count)
            {
                uint[] places = null;
                for (int i = 0; i < count; i++)
                {
                    uint list = squares[2 * (first + i)], has = squares[2 * (first + i) + 1];   // where its layers are listed, and which layers it has
                    if ((has >> layer & 1) == 0) continue;
                    if (places == null) places = Enumerable.Repeat(Nowhere, count).ToArray();
                    int before = 0;
                    for (int l = 0; l < layer; l++) before += (int)(has >> l & 1);
                    places[i] = squares[checked((int)list + before)];
                }
                return places;
            }
        }
    }
}
