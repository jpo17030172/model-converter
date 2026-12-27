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
using System.Windows.Media.Media3D;

namespace ModelConverter
{
    // Battlefield 6 and Battlefield 2042. The data is in .cas files, like Battlefield 1's, but there are no .cat files: the .toc files say
    // where everything is. "layout.toc" gives each group of .cas files its number.
    public class Battlefield6
    {
        struct Key : IEquatable<Key>
        {
            public ulong A, B;
            public Key(byte[] d, int at) { A = BitConverter.ToUInt64(d, at); B = BitConverter.ToUInt64(d, at + 8); }
            public bool Equals(Key o) { return A == o.A && B == o.B; }
            public override bool Equals(object o) { return o is Key && Equals((Key)o); }
            public override int GetHashCode() { return (int)(A ^ B >> 32); }
        }

        struct Place { public uint Group, At; public int File, Size; }
        class Resource { public Place Place; public string Name; public uint Type; public int Main; }   // "Main" is how long its first part is
        struct Block { public int Store, At; }

        const uint ShapeType = 0x49B156D4, PictureType = 0x6BDE20BA, LookType = 0x73312045;
        const int Head = 556;   // a signature that some lists start with

        readonly Dictionary<uint, List<string>> groups = new Dictionary<uint, List<string>>();
        readonly Dictionary<string, Resource> shapes = new Dictionary<string, Resource>(), pictures = new Dictionary<string, Resource>();
        readonly Dictionary<ulong, Place> settings = new Dictionary<ulong, Place>();   // the hash of a name -> its settings
        readonly Dictionary<Key, Place> chunks = new Dictionary<Key, Place>();
        Resource[] looks = new Resource[0];
        bool older;   // Battlefield 2042: the same files, with some things in other places and materials with readable names

        Task index;
        readonly Dictionary<Key, string> pictureIds = new Dictionary<Key, string>();
        readonly Dictionary<ulong, Block> materials = new Dictionary<ulong, Block>();
        readonly Dictionary<string, Place> shaders = new Dictionary<string, Place>();
        readonly Dictionary<Key, Place> shaderIds = new Dictionary<Key, Place>();
        readonly Dictionary<Key, Look> shaderLooks = new Dictionary<Key, Look>();

        static bool Damaged(Exception e) { return e is InvalidDataException || e is EndOfStreamException || e is IndexOutOfRangeException || e is ArgumentException || e is OverflowException || e is KeyNotFoundException || e is InvalidCastException; }
        static bool Unreadable(Exception e) { return Damaged(e) || e is IOException || e is UnauthorizedAccessException; }

        public static bool IsHere(string root)
        {
            string data = Path.Combine(root, "Data");
            try { return File.Exists(Path.Combine(data, "layout.toc")) && !Directory.EnumerateFiles(data, "*.cat", SearchOption.AllDirectories).Any(); }
            catch (Exception e) { if (!Unreadable(e)) throw; return false; }
        }

        // ---- Reading pieces ----

        static int Big(byte[] d, int p) { return d[p] << 24 | d[p + 1] << 16 | d[p + 2] << 8 | d[p + 3]; }
        static int Small(byte[] d, int p) { return d[p] << 8 | d[p + 1]; }

        // Keeps the files it has read from open, as pieces are often close together.
        class Reader : IDisposable
        {
            readonly Battlefield6 game;
            readonly Dictionary<ulong, FileStream> open = new Dictionary<ulong, FileStream>();
            public readonly Dictionary<int, byte[]> Stores = new Dictionary<int, byte[]>();
            public Reader(Battlefield6 game) { this.game = game; }
            public void Dispose() { foreach (var s in open.Values) s.Dispose(); }

            FileStream At(Place place)
            {
                ulong id = (ulong)place.Group << 32 | (uint)place.File;
                FileStream stream;
                if (!open.TryGetValue(id, out stream))
                {
                    if (open.Count > 40) { Dispose(); open.Clear(); }
                    List<string> folders;
                    string file = game.groups.TryGetValue(place.Group, out folders) ? folders.Select(f => f + "\\cas_" + place.File.ToString("00") + ".cas").FirstOrDefault(File.Exists) : null;
                    if (file == null) throw new InvalidDataException();   // a part of the game that isn't installed
                    open[id] = stream = WarThunder.OpenShared(file);
                }
                if (place.Size < 0 || place.At + (long)place.Size > stream.Length) throw new InvalidDataException();
                stream.Position = place.At;
                return stream;
            }

            public byte[] Raw(Place place) { return WarThunder.ReadBytes(At(place), place.Size); }

            // Unpacks blocks until "enough" is content with what there is so far.
            public byte[] Read(Place place, Func<byte[], int, bool> enough = null)
            {
                var stream = At(place);
                var all = new MemoryStream();
                for (int left = place.Size; left > 0; )
                {
                    var head = WarThunder.ReadBytes(stream, 8);
                    int size = Big(head, 0) & 0xFFFFFF, kind = Small(head, 4), packed = Small(head, 6) | (kind & 15) << 16;
                    if (packed > left - 8) throw new InvalidDataException();
                    var d = WarThunder.ReadBytes(stream, packed);
                    left -= 8 + packed;
                    kind = kind >> 8 & 127;
                    if (kind == 0x11 || kind == 0x15 || kind == 0x19) d = Oodle.Unpack(d, 0, packed, size);
                    else if (kind != 0 || packed < size) throw new InvalidDataException();
                    all.Write(d, 0, size);
                    if (enough != null && enough(all.GetBuffer(), (int)all.Length)) break;
                }
                return all.ToArray();
            }
        }

        // ---- Lists ----

        // Each group of .cas files has a number and a folder, which can be in "Data" or in an update.
        void ReadLayout(string root)
        {
            var roots = new List<string> { Path.Combine(root, "Data") };
            string updates = Path.Combine(root, "Update");
            if (Directory.Exists(updates)) roots.AddRange(Directory.GetDirectories(updates).OrderBy(f => f, StringComparer.OrdinalIgnoreCase).Select(f => Path.Combine(f, "Data")));
            var d = File.ReadAllBytes(Path.Combine(roots[0], "layout.toc"));
            var t = new Battlefield.Tagged(d, Signed(d) ? Head : 0);
            if (!t.Next(d.Length, false) || t.Kind != 2) return;
            int end = t.Length();
            end += t.P;
            while (t.Next(end, true))
            {
                if (t.Kind != 2 || !t.Is("installManifest")) { t.Skip(); continue; }
                int stop = t.Length();
                stop += t.P;
                while (t.Next(stop, true))
                {
                    if (t.Kind != 1 || !t.Is("installChunks")) { t.Skip(); continue; }
                    int last = t.Length();
                    last += t.P;
                    while (t.Next(last, false) && t.Kind == 2)
                    {
                        int to = t.Length();
                        to += t.P;
                        string folder = null;
                        uint number = 0;
                        while (t.Next(to, true))
                        {
                            if (t.Kind == 7 && t.Is("installBundle")) { folder = t.Text().Replace('/', '\\'); continue; }
                            if (t.Kind == 8 && t.Is("persistentIndex")) number = BitConverter.ToUInt32(d, t.P);
                            t.Skip();
                        }
                        t.P = to;
                        if (folder != null && !folder.Contains("..") && !Path.IsPathRooted(folder)) groups[number] = roots.Select(r => r + "\\" + folder).Where(Directory.Exists).ToList();
                    }
                    t.P = last;
                }
                t.P = stop;
            }
        }

        static bool Signed(byte[] d) { return d.Length > Head && d[0] == 0 && d[1] == 0xD1 && d[2] == 0xCE; }

        class Found
        {
            public readonly Dictionary<ulong, Resource> Resources = new Dictionary<ulong, Resource>();
            public readonly Dictionary<ulong, Place> Settings = new Dictionary<ulong, Place>();
            public readonly Dictionary<string, Place> Shaders = new Dictionary<string, Place>();
            public readonly Dictionary<Key, Place> Chunks = new Dictionary<Key, Place>(), PartChunks = new Dictionary<Key, Place>();
        }

        static ulong Hash(byte[] d, int at, ulong h = 14695981039346656037)
        {
            for (; d[at] != 0; at++) { int c = d[at]; if (c >= 'A' && c <= 'Z') c += 32; h = (h ^ (uint)c) * 1099511628211; }
            return h;
        }

        Found ReadList(string file, CancellationToken cancel)
        {
            var found = new Found();
            var d = File.ReadAllBytes(file);
            if (Signed(d)) { var body = new byte[d.Length - Head]; Buffer.BlockCopy(d, Head, body, 0, body.Length); d = body; }
            if (d.Length < 60 || Big(d, 0) != 60) return found;
            int bundles = Big(d, 4), count = Big(d, 8), ids = Big(d, 16), idCount = Big(d, 20), data = Big(d, 36);
            if (bundles < 0 || count < 0 || ids < 0 || idCount < 0 || data < 0 || bundles + 16L * count > d.Length || ids + 20L * idCount > d.Length) return found;
            for (int i = 0; i < idCount; i++)
            {
                int at = ids + 20 * i, p = checked(data + 4 * (Big(d, at + 16) & 0xFFFFFF));
                if (p + 16 > d.Length) continue;
                if (older) found.Chunks[new Key(Reversed(d, at), 0)] = new Place { Group = d[p + 2], File = d[p + 3], At = (uint)Big(d, p + 4), Size = Big(d, p + 8) };
                else found.Chunks[new Key(Reversed(d, at), 0)] = new Place { Group = (uint)Big(d, p + 2), File = Small(d, p + 6), At = (uint)Big(d, p + 8), Size = Big(d, p + 12) };
            }
            using (var reader = new Reader(this))
                for (int i = 0; i < count; i++)
                {
                    cancel.ThrowIfCancellationRequested();
                    try { ReadBundle(d, Big(d, bundles + 16 * i + 12), reader, found); }
                    catch (Exception e) { if (!Damaged(e)) throw; }
                }
            return found;
        }

        // Older lists mark the pieces that come with a new place by 1, newer ones by 0x80.
        static bool IsOlder(string file)
        {
            using (var stream = WarThunder.OpenShared(file))
            {
                int start = Signed(WarThunder.ReadBytes(stream, (int)Math.Min(stream.Length, Head + 1))) ? Head : 0;
                if (stream.Length < start + 60) return false;
                stream.Position = start;
                var head = WarThunder.ReadBytes(stream, 60);
                if (Big(head, 0) != 60 || Big(head, 8) < 1) return false;
                stream.Position = start + (long)Big(head, 4) + 12;
                int bundle = Big(WarThunder.ReadBytes(stream, 4), 0);
                stream.Position = start + (long)bundle + 8;
                stream.Position = start + (long)bundle + Big(WarThunder.ReadBytes(stream, 4), 0);
                return stream.ReadByte() == 1;
            }
        }

        // The ids in these lists are written backwards.
        static byte[] Reversed(byte[] d, int at) { var r = new byte[16]; for (int i = 0; i < 16; i++) r[i] = d[at + 15 - i]; return r; }

        void ReadBundle(byte[] d, int start, Reader reader, Found found)
        {
            int inside = Big(d, start), insideSize = Big(d, start + 4), flags = checked(start + Big(d, start + 8)), count = Big(d, start + 12), p = checked(start + Big(d, start + 16));
            if (count < 0 || flags + (long)count > d.Length) throw new InvalidDataException();
            var places = new Place[count];
            var now = new Place();
            for (int i = 0; i < count; i++)
            {
                if (older && d[flags + i] != 0) { now.Group = d[p + 2]; now.File = d[p + 3]; p += 4; }
                else if ((d[flags + i] & 0x80) != 0) { now.Group = (uint)Big(d, p + 2); now.File = Small(d, p + 6); p += 8; }
                now.At = (uint)Big(d, p);
                now.Size = Big(d, p + 4);
                p += 8;
                places[i] = now;
            }
            // What the pieces are: either here, or the first piece.
            byte[] b;
            int piece = 0, o = 0;
            if (inside != 0 || insideSize != 0) { b = d; o = checked(start + inside); }
            else b = reader.Raw(places[piece++]);
            o += 4;
            if (BitConverter.ToUInt32(b, o) != 0x9D798ED6) throw new InvalidDataException();
            int all = BitConverter.ToInt32(b, o + 4), ebx = BitConverter.ToInt32(b, o + 8), res = BitConverter.ToInt32(b, o + 12), parts = BitConverter.ToInt32(b, o + 16), texts = checked(o + BitConverter.ToInt32(b, o + 20));
            if (all < 0 || ebx < 0 || res < 0 || parts < 0 || (long)ebx + res + parts != all || piece + (long)all != count || o + 32 + 20L * all + 8L * ebx + 36L * res + 24L * parts > b.Length) throw new InvalidDataException();
            int list = o + 32 + 20 * all, types = list + 8 * (ebx + res), ids = types + 28 * res;
            for (int i = 0; i < ebx; i++, list += 8, piece++)
            {
                int at = checked(texts + BitConverter.ToInt32(b, list));
                found.Settings[Hash(b, at)] = places[piece];
                if (!older) continue;
                int end = Array.IndexOf(b, (byte)0, at), slash = end;
                while (slash > at && b[slash - 1] != (byte)'/') slash--;
                if (ShaderName.IsMatch(Encoding.ASCII.GetString(b, slash, end - slash))) found.Shaders[Encoding.ASCII.GetString(b, at, end - at)] = places[piece];
            }
            for (int i = 0; i < res; i++, list += 8, piece++)
            {
                uint type = BitConverter.ToUInt32(b, types + 4 * i);
                if (type != ShapeType && type != PictureType && type != LookType) continue;
                int at = checked(texts + BitConverter.ToInt32(b, list));
                ulong hash = Hash(b, at, type);
                Resource old;
                if (found.Resources.TryGetValue(hash, out old)) { old.Place = places[piece]; old.Main = BitConverter.ToInt32(b, types + 4 * res + 16 * i); continue; }
                found.Resources[hash] = new Resource { Type = type, Place = places[piece], Main = BitConverter.ToInt32(b, types + 4 * res + 16 * i), Name = Encoding.ASCII.GetString(b, at, Array.IndexOf(b, (byte)0, at) - at).ToLowerInvariant() };
            }
            // Some chunks here lack the largest sizes of a picture, so a whole one from the main list is better.
            for (int i = 0; i < parts; i++) found.PartChunks[new Key(b, ids + 24 * i)] = places[piece++];
        }

        static readonly Regex ShaderName = new Regex("^(ssp?|sp|fxms|fxss)_|preset|shader", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        static ParallelOptions Threads(CancellationToken cancel) { return new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, Math.Min(6, Environment.ProcessorCount - 1)), CancellationToken = cancel }; }

        public List<ModelEntry> Scan(string root, List<Source> sources, CancellationToken cancel, CancellationToken closed)
        {
            var home = Source.Folder(root);
            sources.Add(home);
            var entries = new List<ModelEntry>();
            try { ReadLayout(root); }
            catch (Exception e) { if (!Unreadable(e)) throw; }
            if (groups.Count == 0) return entries;
            Oodle.Beside = root.TrimEnd('\\');

            var files = new List<string>();
            foreach (var part in new[] { "Data", "Update" })   // updates replace some of it
                if (Directory.Exists(root + part)) files.AddRange(Directory.GetFiles(root + part, "*.toc", SearchOption.AllDirectories).Where(f => !Path.GetFileName(f).Equals("layout.toc", StringComparison.OrdinalIgnoreCase)).OrderBy(f => f, StringComparer.OrdinalIgnoreCase));
            foreach (var file in files)
                try { if (IsOlder(file)) { older = true; break; } }
                catch (Exception e) { if (!Unreadable(e)) throw; }
            var all = new Found[files.Count];
            Parallel.ForEach(Enumerable.Range(0, files.Count).OrderByDescending(i => new FileInfo(files[i]).Length), Threads(cancel), i =>
            {
                try { all[i] = ReadList(files[i], cancel); }
                catch (Exception e) { if (!Unreadable(e)) throw; }
            });
            var found = new Dictionary<string, Resource>();
            foreach (var f in all.Where(f => f != null))
            {
                foreach (var r in f.Resources.Values) (r.Type == ShapeType ? shapes : r.Type == PictureType ? pictures : found)[r.Name] = r;
                foreach (var s in f.Settings) settings[s.Key] = s.Value;
                foreach (var s in f.Shaders) shaders[s.Key] = s.Value;
                foreach (var c in f.Chunks) chunks[c.Key] = c.Value;
            }
            foreach (var f in all.Where(f => f != null)) foreach (var c in f.PartChunks) if (!chunks.ContainsKey(c.Key)) chunks[c.Key] = c.Value;
            looks = found.Values.ToArray();

            foreach (var shape in shapes.Values)
            {
                List<string> folders;
                if (!groups.TryGetValue(shape.Place.Group, out folders) || folders.Count == 0) continue;   // not installed
                string file = (folders[0].Substring(root.Length) + "\\cas_" + shape.Place.File.ToString("00") + ".cas").Replace('\\', '/');
                if (!home.Files.ContainsKey(file)) home.Add(file);
                string name = Regex.Replace(shape.Name, "_mesh$", "");
                int slash = name.LastIndexOf('/');
                entries.Add(new ModelEntry { File = home.Files[file], Item = shape.Name, Name = name.Substring(slash + 1), Folder = slash < 0 ? "" : name.Substring(0, slash) });
            }
            if (entries.Count > 0) index = Task.Run(() => FindLooks(closed), closed);
            return entries;
        }

        // Materials name their pictures by id, so the ids of all pictures are read first, and where each material is.
        void FindLooks(CancellationToken cancel)
        {
            var jobs = new List<KeyValuePair<string, Place>>();
            foreach (var name in pictures.Keys)
            {
                Place place;
                if (settings.TryGetValue(Hash(Encoding.ASCII.GetBytes(name + "\0"), 0), out place)) jobs.Add(new KeyValuePair<string, Place>(name, place));
            }
            for (int i = 0; i < looks.Length; i++) jobs.Add(new KeyValuePair<string, Place>("*" + i, looks[i].Place));
            foreach (var s in shaders) jobs.Add(new KeyValuePair<string, Place>("?" + s.Key, s.Value));
            var sorted = jobs.OrderBy(j => j.Value.Group).ThenBy(j => j.Value.File).ThenBy(j => j.Value.At).ToArray();
            Parallel.ForEach(System.Collections.Concurrent.Partitioner.Create(0, sorted.Length, 256), Threads(cancel), range =>
            {
                var ids = new Dictionary<Key, string>();
                using (var reader = new Reader(this))
                    for (int i = range.Item1; i < range.Item2; i++)
                    {
                        cancel.ThrowIfCancellationRequested();
                        try
                        {
                            string name = sorted[i].Key;
                            if (name[0] != '*')
                            {
                                var d = reader.Read(sorted[i].Value, (x, n) => n >= 48);
                                if (d.Length < 48 || BitConverter.ToUInt32(d, 0) != 0x46464952) continue;
                                if (name[0] == '?') lock (shaderIds) shaderIds[new Key(d, 32)] = sorted[i].Value;
                                else ids[new Key(d, 32)] = name;
                                continue;
                            }
                            int store = int.Parse(name.Substring(1));
                            List<KeyValuePair<ulong, int>> list = null;
                            reader.Read(sorted[i].Value, (x, n) => (list = Table(x, n)) != null);
                            if (list == null) continue;
                            lock (materials) foreach (var m in list) if (!materials.ContainsKey(m.Key)) materials[m.Key] = new Block { Store = store, At = m.Value };
                        }
                        catch (Exception e) { if (!Unreadable(e)) throw; }
                    }
                lock (pictureIds) foreach (var x in ids) pictureIds[x.Key] = x.Value;
            });
        }

        // The materials in a store: pairs of a hash and a place, up to where the first place is. Null if it goes on after "size".
        static List<KeyValuePair<ulong, int>> Table(byte[] d, int size)
        {
            var list = new List<KeyValuePair<ulong, int>>();
            if (size < 32) return null;
            long at = BitConverter.ToInt64(d, 0), end = long.MaxValue;
            if (at < 0 || at > size) throw new InvalidDataException();
            for (; at + 16 <= end; at += 16)
            {
                if (at + 16 > size) return null;
                long place = BitConverter.ToInt64(d, (int)at + 8);
                if (place <= 0 || place > int.MaxValue) break;
                list.Add(new KeyValuePair<ulong, int>(BitConverter.ToUInt64(d, (int)at), (int)place));
                end = Math.Min(end, place);
            }
            return list;
        }

        // ---- Shapes ----

        static double Half(byte[] d, int at) { return Battlefield.Half(d, at); }

        static int Offset(byte[] d, int at)
        {
            long v = BitConverter.ToInt64(d, at);
            if (v < 0 || v > d.Length) throw new InvalidDataException();
            return (int)v;
        }

        public ModelData Load(ModelEntry entry)
        {
            var model = new ModelData();
            try
            {
                using (var reader = new Reader(this))
                {
                    var whole = reader.Read(shapes[entry.Item].Place);
                    var d = older ? whole : new byte[Math.Max(0, whole.Length - 16)];   // in Battlefield 6, places count from after a short start
                    if (!older) Buffer.BlockCopy(whole, 16, d, 0, d.Length);
                    for (int level = 0; level < 6; level++)   // the most detailed first
                    {
                        int at = Offset(d, 32 + 8 * level);
                        if (at == 0) break;
                        int inside = BitConverter.ToInt32(d, at + Inside);
                        byte[] buffer = null;
                        Place place;
                        if (inside >= 0) buffer = InsideBuffer(d, at, inside, shapes[entry.Item].Main);
                        else if (chunks.TryGetValue(new Key(d, at + Inside - 16), out place)) try { buffer = reader.Read(place); } catch (InvalidDataException) { }   // perhaps not installed: a simpler level will do
                        if (buffer == null) continue;
                        AddShape(d, at, buffer, reader, entry.Item, model);
                        if (model.Parts.Count > 0) break;
                    }
                }
            }
            catch (Exception e)
            {
                if (e is FileNotFoundException || e is DirectoryNotFoundException) throw new ModelException("The game's files aren't there any more. Refresh the list.");
                if (!Damaged(e)) throw;
                throw new ModelException("This model's file is damaged or is a kind Model Converter doesn't know.");
            }
            if (model.Parts.Count == 0) throw new ModelException("This model has nothing to show. The game uses it for shadows or effects, or its data isn't installed.");
            return model;
        }

        // A few models keep the points of all their levels in the shape's own file: at its end in Battlefield 6, and after its first part in Battlefield 2042, whose bundles say how long that is.
        int Inside { get { return older ? 120 : 132; } }

        byte[] InsideBuffer(byte[] d, int level, int inside, int start)
        {
            int size = checked(BitConverter.ToInt32(d, level + 88) + BitConverter.ToInt32(d, level + 92));
            if (!older)
            {
                int all = 0;
                for (int i = 0; i < 6; i++)
                {
                    int at = Offset(d, 32 + 8 * i);
                    if (at == 0) break;
                    if (BitConverter.ToInt32(d, at + Inside) >= 0) all = Math.Max(all, checked(BitConverter.ToInt32(d, at + Inside) + BitConverter.ToInt32(d, at + 88) + BitConverter.ToInt32(d, at + 92)));
                }
                start = d.Length - checked(all + 15 & ~15);
            }
            if (size < 0 || start < 0 || start + (long)inside + size > d.Length) throw new InvalidDataException();
            var b = new byte[size];
            Buffer.BlockCopy(d, start + inside, b, 0, size);
            return b;
        }

        void AddShape(byte[] d, int level, byte[] b, Reader reader, string name, ModelData model)
        {
            int count = BitConverter.ToInt32(d, level + 8), sections = Offset(d, level + 12), points = BitConverter.ToInt32(d, level + 92);
            bool wide = BitConverter.ToInt32(d, level + 84) == 0x2E;
            if (count < 0 || count > 10000 || points < 0) throw new InvalidDataException();
            try { index.Wait(); }
            catch (AggregateException) { }   // the window was closed
            var opened = new Dictionary<string, Picture>();
            var known2042 = older ? NamedLooks(reader, name) : null;
            var unseen = new List<Part>();
            for (int g = 0; g < 3; g++)   // 0 solid, 1 see-through, 2 decal
                for (int i = 0, list = Offset(d, level + 24 + 12 * g); i < BitConverter.ToInt32(d, level + 20 + 12 * g); i++)
                {
                    if (d[list + i] >= count) throw new InvalidDataException();
                    int s = sections + (older ? 0xF0 : 0x170) * d[list + i], extra = older ? -16 : 0, faces = BitConverter.ToInt32(d, s + 32), first = BitConverter.ToInt32(d, s + 36), start = BitConverter.ToInt32(d, s + 40), size = BitConverter.ToInt32(d, s + 44);
                    if (d[s + 31] != 3 || faces == 0) continue;
                    if (faces < 0 || first < 0 || start < 0 || size < 0) throw new InvalidDataException();
                    // Each kind of value has its own list: all places, then all directions, and so on.
                    int[] pos = null, nor = null, uv = null;
                    int o = start;
                    for (int k = 0; k < Math.Min(16, (int)d[s + 0xC5 + extra]); k++)
                    {
                        int e = s + 0x64 + extra + 4 * k, wideness = d[s + 0xA4 + extra + 2 * k];
                        var here = new[] { d[e + 1], o, wideness };
                        if (d[e] == 1 && pos == null) pos = here;
                        else if (d[e] == 6 && nor == null) nor = here;
                        else if (d[e] == 33 && uv == null) uv = here;
                        o = checked(o + wideness * size);
                    }
                    if (pos == null || pos[0] != 3 && pos[0] != 7 && pos[0] != 8) continue;
                    int text = Offset(d, s + 8);
                    string label = Encoding.ASCII.GetString(d, text, Array.IndexOf(d, (byte)0, text) - text);
                    if (label == "") label = "Material";
                    if (model.Parts.Any(p => p.Material == label)) label += " " + (d[list + i] + 1);
                    var part = new Part { Material = label, Color = Color.FromRgb(0x9A, 0x98, 0x92) };
                    var known = new Dictionary<int, int>();
                    for (int f = 0; f < faces; f++)
                    {
                        var face = new int[3];
                        for (int k = 0; k < 3; k++)
                        {
                            int c = checked(points + (first + 3 * f + k) * (wide ? 4 : 2)), v = wide ? BitConverter.ToInt32(b, c) : BitConverter.ToUInt16(b, c);
                            if (v < 0 || v >= size) throw new InvalidDataException();
                            if (known.TryGetValue(v, out face[k])) continue;
                            known[v] = face[k] = part.Points.Count;
                            int at = pos[1] + v * pos[2];
                            var point = pos[0] == 3 ? new Point3D(BitConverter.ToSingle(b, at), BitConverter.ToSingle(b, at + 4), BitConverter.ToSingle(b, at + 8)) : new Point3D(Half(b, at), Half(b, at + 2), Half(b, at + 4));
                            if (!(Math.Abs(point.X) + Math.Abs(point.Y) + Math.Abs(point.Z) < 1e6)) throw new InvalidDataException();
                            var normal = new Vector3D(0, 1, 0);
                            if (nor != null && nor[0] == 8) { at = nor[1] + v * nor[2]; normal = new Vector3D(Half(b, at), Half(b, at + 2), Half(b, at + 4)); if (normal.LengthSquared > 0) normal.Normalize(); }
                            var place = new Point();
                            if (uv != null) { at = uv[1] + v * uv[2]; if (uv[0] == 6) place = new Point(Half(b, at), Half(b, at + 2)); else if (uv[0] == 2) place = new Point(BitConverter.ToSingle(b, at), BitConverter.ToSingle(b, at + 4)); }
                            part.Points.Add(point);
                            part.Normals.Add(normal);
                            part.Uvs.Add(place);
                        }
                        if (face[0] != face[1] && face[1] != face[2] && face[0] != face[2]) part.Faces.Add(face);
                    }
                    if (part.Faces.Count == 0) continue;
                    int own = BitConverter.ToUInt16(d, s + 28);
                    var look = !older ? MaterialLook(reader, BitConverter.ToUInt64(d, s + 0x130)) : own < known2042.Length ? known2042[own] : new Look();
                    if (Regex.IsMatch(look.Shader, "invisible|lightblocker")) unseen.Add(part);
                    // Bare heads name no picture: the game gives them one of the character's faces. The first will do.
                    var head = look.Pictures.Count > 0 ? Match.Empty : BareHead.Match(name);
                    if (head.Success)
                    {
                        string face = pictures.Keys.Where(k => k.StartsWith(head.Groups[1].Value, StringComparison.Ordinal) && FaceSkin.IsMatch(k)).OrderBy(k => k, StringComparer.Ordinal).FirstOrDefault();
                        if (face != null) look.Pictures[Usual[0]] = face;
                    }
                    Paint(part, look, g, reader, opened);
                    model.Parts.Add(part);
                }
            if (unseen.Count < model.Parts.Count) foreach (var part in unseen) model.Parts.Remove(part);
        }

        // ---- Materials and pictures ----

        // What the game says about one material. It gives only hashes of the settings' names; what they mean was worked out from their use.
        class Look
        {
            public readonly Dictionary<ulong, string> Pictures = new Dictionary<ulong, string>();
            public readonly Dictionary<ulong, double[]> Values = new Dictionary<ulong, double[]>();
            public string Shader = "";
        }

        // ---- Battlefield 2042's materials: each model's settings name them, with a shader that has the usual values ----

        static ulong Named(string name) { return Hash(Encoding.ASCII.GetBytes(name + "\0"), 0); }

        class Sheet
        {
            public readonly byte[] D;
            readonly HashSet<int> links = new HashSet<int>();
            readonly int ids;
            public readonly int First;   // where the first object is

            public Sheet(byte[] d)
            {
                D = d;
                if (BitConverter.ToUInt32(d, 0) != 0x46464952) throw new InvalidDataException();
                int p = 12;
                while (BitConverter.ToUInt32(d, p) != 0x58494645) { int n = BitConverter.ToInt32(d, p + 4); if (n < 0) throw new InvalidDataException(); p = checked(p + 8 + n + (n & 1)); }   // "EFIX"
                p += 24;
                Pass(ref p, 16);
                Pass(ref p, 4);
                p += 4;
                First = 32 + BitConverter.ToInt32(d, p + 4);
                Pass(ref p, 4);
                Pass(ref p, 4);
                Pass(ref p, 4);
                ids = p + 4;
                Pass(ref p, 32);
                for (int i = 0, n = BitConverter.ToInt32(d, p); i < n; i++) links.Add(32 + BitConverter.ToInt32(d, p + 4 + 4 * i));
            }

            void Pass(ref int p, int each) { int n = BitConverter.ToInt32(D, p); if (n < 0) throw new InvalidDataException(); p = checked(p + 4 + n * each); }
            public int To(int at) { return checked(at + BitConverter.ToInt32(D, at)); }
            public int Count(int list) { int n = BitConverter.ToInt32(D, list - 4); if (n < 0 || n > 1000) throw new InvalidDataException(); return n; }
            public string Text(int at) { at = To(at); return Encoding.ASCII.GetString(D, at, Array.IndexOf(D, (byte)0, at) - at); }
            public Key? Link(int at) { return links.Contains(at) ? new Key(D, ids + 32 * (BitConverter.ToInt32(D, at) >> 1) + 16) : (Key?)null; }
        }

        // Adds named pictures and values, over any that are there already.
        void AddNamed(Look look, Sheet s, int at)
        {
            int list = s.To(at);
            for (int i = 0, n = s.Count(list); i < n; i++)
            {
                var id = s.Link(list + 16 * i + 8);
                string picture;
                if (id != null && pictureIds.TryGetValue(id.Value, out picture)) look.Pictures[Named(s.Text(list + 16 * i))] = picture;
            }
            list = s.To(at + 8);
            for (int i = 0, n = s.Count(list); i < n; i++) look.Values[Named(s.Text(list + 32 * i + 16))] = Enumerable.Range(0, 3).Select(k => (double)BitConverter.ToSingle(s.D, list + 32 * i + 4 * k)).ToArray();
        }

        Look ShaderLook(Reader reader, Key? id, int depth)
        {
            var look = new Look();
            Place place;
            if (id == null || depth > 6 || !shaderIds.TryGetValue(id.Value, out place)) return look;
            lock (shaderLooks) { Look old; if (shaderLooks.TryGetValue(id.Value, out old)) return old; }
            try
            {
                var s = new Sheet(reader.Read(place));
                var parent = ShaderLook(reader, s.Link(s.First + 40), depth + 1);
                foreach (var x in parent.Pictures) look.Pictures[x.Key] = x.Value;
                foreach (var x in parent.Values) look.Values[x.Key] = x.Value;
                look.Shader = s.Text(s.First + 24).ToLowerInvariant();
                look.Shader = look.Shader.Substring(look.Shader.LastIndexOf('/') + 1);
                AddNamed(look, s, s.First + 48);
            }
            catch (Exception e) { if (!Damaged(e)) throw; }
            lock (shaderLooks) shaderLooks[id.Value] = look;
            return look;
        }

        Look[] NamedLooks(Reader reader, string shape)
        {
            Place place;
            if (!settings.TryGetValue(Named(shape), out place)) return new Look[0];
            try
            {
                var s = new Sheet(reader.Read(place));
                int list = s.To(s.First + 32);
                var all = new Look[s.Count(list)];
                for (int i = 0; i < all.Length; i++)
                {
                    var look = all[i] = new Look();
                    try
                    {
                        int at = s.To(list + 8 * i);
                        var usual = ShaderLook(reader, s.Link(at + 32), 0);
                        foreach (var x in usual.Pictures) look.Pictures[x.Key] = x.Value;
                        foreach (var x in usual.Values) look.Values[x.Key] = x.Value;
                        look.Shader = usual.Shader;
                        AddNamed(look, s, at + 40);
                    }
                    catch (Exception e) { if (!Damaged(e)) throw; }
                }
                return all;
            }
            catch (Exception e) { if (!Damaged(e)) throw; return new Look[0]; }
        }

        const ulong Tint = 0x1BE381EE0C3EBC4F, CarPaint = 0x77D32D2DAE64AFFE, HairTint = 0x4F3E94DBDABB949E, GlassTint = 0x63465C10D79BF2CA, Holes = 0xB0E1DE2E7CEDCB76, Tiles = 0x0736B259DD455E8C;
        static readonly ulong[] Usual = { 0xCD30EC9BBA036B02, 0xCD3659329C23DD3E, 0xCD2264D63F021496, 0x071F6E1CC0EB3E71, 0x658FEC6090B3DCD9, 0xF4E184358556B8E4, 0x505999615CDF7F63, 0x6FC7E0EC96518995, 0x0B384A7E1E7299CD };

        static readonly ulong[] UsualNamed = "_BaseColor _CS BaseColor BaseColorSmoothness Diffuse _CA _TilingBaseColor _BaseMaterial_CS _BaseColor2 DecalTexture_CA DecalVehicle_CA Texture_CA CS_Texture_01 FakeTerrainBlendBaseColor _Material01_CS MAT1_BaseColor _CU _BaseColorSignage _Trim_CS _TrimBaseColor AdsTexture DisplayTexture Background".Split(' ').Select(Named).ToArray();
        static readonly ulong[] GlassNamed = "Glass_Color BaseColor Color TintColor Glass_Transmittance Glass_Color_Top".Split(' ').Select(Named).ToArray(), PlainNamed = "TintColor BaseColor Color HairColor ScleraColor EmissiveColor AlphaColor".Split(' ').Select(Named).ToArray();
        static readonly ulong TintNamed = Named("TintColor"), OtherTint = Named("Tint"), LayerTint = Named("_BaseMaterial_Tint"), LayerNamed = Named("_BaseMaterial_CS"), HairNamed = Named("HairColor"), White = Named("ScleraColor"), IrisInside = Named("IrisColorCenter"), IrisOutside = Named("IrisColorOuter");
        static readonly ulong[] BumpsNamed = "_Normal _NMT Normal _BaseMaterial_NMA".Split(' ').Select(Named).ToArray(), HolesNamed = "_Opacity Alpha _Alpha Opacity".Split(' ').Select(Named).ToArray();
        // The shaders for eyes, lashes and hair have their pictures built in, so these aren't named anywhere.
        const string Eye = "common/shaders/textures/characterpreset/t_eye_mp_ca", Lashes = "characters/shared/textures/t_eyelashes_ca", Hair = "characters/shared/hair/planes_textures/straight_medium_dark_brown_ca";

        static int ValueSize(uint type)
        {
            switch (type)
            {
                case 0x14A0B1C1: case 0x34791132: case 0xA1C34F4A: case 0x56B8D054: case 0xF682B971: case 0xBB4B3D1C: return 4;
                case 0x39AB6941: return 8;
                case 0x25F81AF1: return 12;
                case 0xDEF2E1A5: return 16;
                default: return 0;
            }
        }

        Look MaterialLook(Reader reader, ulong hash)
        {
            var look = new Look();
            Block block;
            if (!materials.TryGetValue(hash, out block)) return look;
            try
            {
                byte[] d;
                if (!reader.Stores.TryGetValue(block.Store, out d)) reader.Stores[block.Store] = d = reader.Read(looks[block.Store].Place);
                int p = Offset(d, block.At), end = checked(p + Offset(d, block.At + 16));
                int count = BitConverter.ToInt32(d, p);
                p += 4;
                for (; count > 0 && p + 17 <= end; count--)
                {
                    ulong name = BitConverter.ToUInt64(d, p);
                    uint type = BitConverter.ToUInt32(d, p + 8);
                    p += 14;
                    if (type == 0xCC84D53D)
                    {
                        string picture;
                        if (pictureIds.TryGetValue(new Key(d, p + 3), out picture)) look.Pictures[name] = picture;
                        p += 35;
                        continue;
                    }
                    int size = ValueSize(type), several = Math.Max(1, BitConverter.ToInt32(d, p + 2));
                    p += 6;
                    if (several > 10000) break;
                    if (size == 0)   // an unknown kind: its size is where the next setting begins
                    {
                        size = new[] { 4, 8, 12, 16, 48, 64 }.FirstOrDefault(n => { int next = p + n + 16 * (several - 1); return next == end || next + 14 <= end && d[next + 12] == 1 && (d[next + 13] & 127) == 0; });
                        if (size == 0) break;
                    }
                    if (size >= 12 && size <= 16) look.Values[name] = new double[] { BitConverter.ToSingle(d, p), BitConverter.ToSingle(d, p + 4), BitConverter.ToSingle(d, p + 8) };
                    p = checked(p + size + 16 * (several - 1));
                }
            }
            catch (Exception e) { if (!Damaged(e)) throw; }
            return look;
        }

        static readonly Regex BareHead = new Regex(@"^(.*/face/)_base/\w+_face_base_\w+_mesh$", RegexOptions.Compiled), FaceSkin = new Regex(@"/face_\d+/textures/t_\w+_face_\d+_cs$", RegexOptions.Compiled);

        // Pictures that many materials share: tests, dirt and the like.
        static readonly Regex Shared = new Regex("/shaders/textures/|/ta_|mossdetail|blackbodyramps|vehicleprop_tile|brokenglass|noise|lens_?dirt", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        static readonly Regex View = new Regex("_[13]p$", RegexOptions.Compiled);   // for the player's own view, or for others'
        static readonly Regex Colour = new Regex("_(cs|ca|cas|c|co|cu|bc|d|cards|haircards|decals?)$|checkerboard", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        Picture Open(Reader reader, string name, Dictionary<string, Picture> opened)
        {
            Picture picture = null;
            if (opened.TryGetValue(name, out picture)) return picture;
            try { picture = ReadPicture(reader, pictures[name], 2048); }
            catch (Exception e) { if (!Damaged(e) && !(e is FileNotFoundException)) throw; }
            return opened[name] = picture;
        }

        // How much of a picture has more than "least" in its fourth channel.
        static double Solid(Picture picture, int least)
        {
            int count = 0;
            for (int i = 3; i < picture.Pixels.Length; i += 4) if (picture.Pixels[i] >= least) count++;
            return count / (picture.Pixels.Length / 4.0);
        }

        void Paint(Part part, Look look, int group, Reader reader, Dictionary<string, Picture> opened)
        {
            Func<ulong, string> own = id => { string n; return look.Pictures.TryGetValue(id, out n) && !Shared.IsMatch(n) ? n : null; };
            Func<ulong, double[]> value = id => { double[] v; return look.Values.TryGetValue(id, out v) && v.All(x => x >= 0 && x < 100) ? v : null; };
            bool glass = Regex.IsMatch(part.Material + " " + look.Shader, "glass|_lens", RegexOptions.IgnoreCase);
            string best = (older ? UsualNamed : Usual).Select(own).FirstOrDefault(n => n != null) ?? look.Pictures.Values.Where(n => !glass && !Shared.IsMatch(n) && Colour.IsMatch(View.Replace(n, ""))).OrderBy(n => n, StringComparer.Ordinal).FirstOrDefault();
            if (best == null && older)
            {
                best = look.Shader.Contains("preset_eyes") ? Eye : !look.Shader.Contains("preset_hair") ? null : Regex.IsMatch(part.Material, "lash", RegexOptions.IgnoreCase) ? Lashes : Hair;
                if (best != null && !pictures.ContainsKey(best)) best = null;
            }
            var picture = best == null ? null : Open(reader, best, opened);
            if (picture == null)
            {
                var only = older ? (glass ? GlassNamed : PlainNamed).Select(value).FirstOrDefault(v => v != null) : glass ? value(GlassTint) : look.Pictures.ContainsKey(Usual[0]) ? value(Tint) : look.Pictures.ContainsKey(Tiles) ? value(CarPaint) : null;
                if (only != null) part.Color = Color.FromRgb(Battlefield.Shade(only[0]), Battlefield.Shade(only[1]), Battlefield.Shade(only[2]));
                if (!glass && (group != 1 || only != null)) return;
                part.Transparent = true;
                part.Image = Images.Make(4, 4, Enumerable.Range(0, 64).Select(i => i % 4 == 3 ? (byte)70 : i % 4 == 0 ? part.Color.B : i % 4 == 1 ? part.Color.G : part.Color.R).ToArray());
                part.ImageName = "glass_" + part.Color.ToString().Substring(3).ToLowerInvariant();
                return;
            }

            string plain = View.Replace(best, ""), holes = older ? HolesNamed.Select(own).FirstOrDefault(n => n != null) : own(Holes);
            var mask = holes == null || group == 2 ? null : Open(reader, holes, opened);
            // In Battlefield 2042, the fourth channel of the surface picture says where there is something, or else where the tint goes.
            string bumps = older ? BumpsNamed.Select(own).FirstOrDefault(n => n != null) : null;
            if (bumps != null && !Regex.IsMatch(View.Replace(bumps, ""), "_nm[ta]$")) bumps = null;
            Picture tinted = null;
            int channel = 0;
            bool cutOwn = false;
            bool cut = older && mask == null && group != 2 && look.Shader.Contains("alpha") && best != Hair && best != Lashes && !Regex.IsMatch(plain, "_(ca|cas|tsma)$");
            
            if (cut)
            {
                // Some keep the holes in the colour picture instead: nothing there is the lowest value.
                channel = 3;
                mask = bumps == null ? null : Open(reader, bumps, opened);
                double solid = mask == null ? 0 : Solid(mask, 100);
                if (solid < 0.03) { mask = null; solid = Solid(picture, 8); cutOwn = solid > 0.03 && solid < 1; }
            }
            bool stencil = older && plain.EndsWith("_tsma", StringComparison.Ordinal), eye = older && best == Eye;
            bool through = !eye && (mask != null || cutOwn || stencil || older && (best == Lashes || best == Hair) || Regex.IsMatch(plain, "_(ca|cas|cards|haircards|decals?)$"));
            bool hair = best.EndsWith("_haircards", StringComparison.Ordinal);   // only the strands' outline is in the picture
            var tint = hair ? value(HairTint) ?? new[] { 0.05, 0.04, 0.03 } : value(!older ? Tint : best == own(LayerNamed) ? LayerTint : look.Values.ContainsKey(TintNamed) ? TintNamed : OtherTint);
            if (older && (best == Lashes || best == Hair)) { tint = value(HairNamed); hair = tint != null; }
            if (tint != null && tint.All(x => x > 0.99)) tint = null;
            if (older && tint != null && !hair && !stencil && !cut && bumps != null && bumps.Contains("_nmt")) tinted = Open(reader, bumps, opened);
            var iris = eye ? new[] { value(IrisInside), value(IrisOutside), value(White) } : null;
            if (iris != null && iris.Any(x => x == null)) iris = null;
            var by = tint == null ? null : new[] { Battlefield.Shade(tint[2]) / 255.0, Battlefield.Shade(tint[1]) / 255.0, Battlefield.Shade(tint[0]) / 255.0 };
            var pixels = (byte[])picture.Pixels.Clone();
            int w = picture.Width, h = picture.Height;
            bool seen = false;
            for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++)
                {
                    int i = (y * w + x) * 4, alpha = !through ? 255 : mask == null ? pixels[i + 3] : mask.Pixels[((long)y * mask.Height / h * mask.Width + (long)x * mask.Width / w) * 4 + channel];
                    if (stencil) pixels[i] = pixels[i + 1] = pixels[i + 2] = 255;
                    if (iris != null)
                    {
                        // The picture is grey: the iris is in the middle, and has a colour inside and one outside.
                        double away = Math.Sqrt((x + 0.5 - w / 2.0) * (x + 0.5 - w / 2.0) + (y + 0.5 - h / 2.0) * (y + 0.5 - h / 2.0)) / w, part2 = Math.Max(0, Math.Min(1, (away - 0.09) / 0.12)), light = Math.Pow(pixels[i + 1] / 90.0, 2.2);
                        for (int c = 0; c < 3; c++) pixels[i + c] = Battlefield.Shade((away > 0.215 ? iris[2][2 - c] * 1.6 : iris[0][2 - c] * (1 - part2) + iris[1][2 - c] * part2) * light);
                    }
                    if (by != null)
                    {
                        double much = tinted == null ? 1 : tinted.Pixels[((long)y * tinted.Height / h * tinted.Width + (long)x * tinted.Width / w) * 4 + 3] / 255.0;
                        for (int c = 0; c < 3; c++) pixels[i + c] = (byte)Math.Min(255, (hair ? 255 : pixels[i + c]) * (1 - much + much * by[c]));
                    }
                    if (cutOwn) alpha = alpha >= 8 ? 255 : 0;
                    if (through && group == 0) alpha = alpha >= 100 ? 255 : 0;
                    pixels[i + 3] = (byte)alpha;
                    seen |= alpha < 255;
                }
            part.Transparent = seen;
            part.Image = Images.Make(w, h, pixels);
            part.ImageName = Path.GetFileName(best) + (iris == null ? "" : "_" + Color.FromRgb(Battlefield.Shade(iris[0][0]), Battlefield.Shade(iris[0][1]), Battlefield.Shade(iris[0][2])).ToString().Substring(3).ToLowerInvariant() + Color.FromRgb(Battlefield.Shade(iris[1][0]), Battlefield.Shade(iris[1][1]), Battlefield.Shade(iris[1][2])).ToString().Substring(3).ToLowerInvariant()) + (cut && mask != null ? "_by_" + (Named(bumps) & 0xFFFF).ToString("x4") : "") + (seen ? group > 0 ? "_seethrough" : "_cut" : "") + (tint == null ? "" : "_" + Color.FromRgb(Battlefield.Shade(tint[0]), Battlefield.Shade(tint[1]), Battlefield.Shade(tint[2])).ToString().Substring(3).ToLowerInvariant());
        }

        Picture ReadPicture(Reader reader, Resource resource, int limit)
        {
            var d = reader.Read(resource.Place);
            int form = BitConverter.ToInt32(d, 8), kind = BitConverter.ToInt32(d, 12), width = BitConverter.ToUInt16(d, 22), height = BitConverter.ToUInt16(d, 24), sizes = d[30];
            if (width < 1 || height < 1 || width > 16384 || height > 16384 || sizes < 1 || sizes > 15 || form != 0) return null;
            Place place;
            int ids = older ? 36 : 40, list = ids + 16;
            if (!chunks.TryGetValue(new Key(d, ids), out place)) return null;
            var data = reader.Read(place);
            bool plain = kind == 18 || kind == 20;
            int each = kind >= 54 && kind <= 57 || kind == 62 ? 8 : 16;
            // The largest sizes can be left out: what is there is always the end of the list.
            long at = data.Length;
            for (int level = 0; level < sizes; level++) at -= BitConverter.ToUInt32(d, list + 4 * level);
            for (int level = 0; level < sizes; level++)
            {
                int w = Math.Max(1, width >> level), h = Math.Max(1, height >> level);
                long size = plain ? w * h * 4L : (w + 3) / 4 * ((h + 3) / 4) * (long)each;
                if (at >= 0 && at + size <= data.Length && (Math.Max(w, h) <= limit || level == sizes - 1))
                {
                    var picture = new Picture { Width = w, Height = h, Pixels = new byte[w * h * 4] };
                    int from = (int)at;
                    if (kind >= 54 && kind <= 57) Dds.Blocks(data, from, w, h, "DXT1", picture.Pixels);
                    else if (kind == 58 || kind == 59) Dds.Blocks(data, from, w, h, "DXT3", picture.Pixels);
                    else if (kind == 60 || kind == 61) Dds.Blocks(data, from, w, h, "DXT5", picture.Pixels);
                    else if (kind == 62) Bc7.Grey(data, from, w, h, 8, false, picture.Pixels);
                    else if (kind == 66 || kind == 67) Bc7.Decode(data, from, w, h, picture.Pixels);
                    else if (plain) for (int i = 0; i < w * h * 4; i += 4) { picture.Pixels[i] = data[from + i + 2]; picture.Pixels[i + 1] = data[from + i + 1]; picture.Pixels[i + 2] = data[from + i]; picture.Pixels[i + 3] = data[from + i + 3]; }
                    else return null;
                    while (Math.Max(picture.Width, picture.Height) > limit) picture = picture.Halve();
                    return picture;
                }
                at += BitConverter.ToUInt32(d, list + 4 * level);
            }
            return null;
        }
    }
}