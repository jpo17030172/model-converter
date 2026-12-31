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
    // Games made with Unreal Engine 4.27 that keep their files in .utoc (a list) and .ucas (the files) pairs, like Hogwarts Legacy.
    // Each file is a "package": a table of names, the things it needs from other packages, and its own objects. Objects start
    // with values that say their own name and kind; what a shape or a picture is made of follows them.
    public partial class Unreal
    {
        static bool Damaged(Exception e) { return Cyberpunk.Damaged(e); }

        // ---- Archives ----

        class Container
        {
            public string File;     // where the data is: the .ucas or the .pak
            public byte[] Entries;  // only in a .pak: where each file is, packed together
            public string[] PakMethods;
            public ulong[] Ids;
            public byte[] Kinds;
            public long[] At, Size;
            public int BlockSize;
            public bool New;        // from Unreal Engine 5
            public bool Late;       // from 5.4
            public bool Latest;     // from 5.6
            public long[] BlockAt;
            public int[] Packed, Unpacked;
            public byte[] Method;
            public readonly List<KeyValuePair<string, int>> Files = new List<KeyValuePair<string, int>>();
        }

        struct Place { public Container Container; public int Index; }

        readonly Dictionary<string, Place> files = new Dictionary<string, Place>(StringComparer.OrdinalIgnoreCase);
        readonly Dictionary<ulong, string> packages = new Dictionary<ulong, string>();   // a package's number -> its path
        readonly Dictionary<ulong, string> scripts = new Dictionary<ulong, string>();    // the engine's own things, by number
        public int Locked { get; private set; }

        static readonly byte[] Magic = Encoding.ASCII.GetBytes("-==--==--==--==-");

        Container Open(string file)
        {
            byte[] d;
            using (var stream = WarThunder.OpenShared(file))
            {
                if (stream.Length < 144 || stream.Length > 1 << 30) return null;
                d = WarThunder.ReadBytes(stream, (int)stream.Length);
            }
            if (!Magic.SequenceEqual(d.Take(16))) return null;
            int version = d[16], flags = d[80];
            if ((flags & 2) != 0) { Locked++; return null; }
            if (version != 3 && version != 5 && version != 6 && version != 8) return null;
            Func<int, int> num = p => BitConverter.ToInt32(d, p);
            int head = num(20), count = num(24), blocks = num(28), methods = num(36), nameSize = num(40), listSize = num(48);
            if (count < 0 || blocks < 0 || head + 22L * count + 12L * blocks + (long)methods * nameSize > d.Length || num(32) != 12 || num(52) > 1) throw new InvalidDataException();
            var c = new Container
            {
                File = Path.ChangeExtension(file, ".ucas"), Ids = new ulong[count], Kinds = new byte[count], At = new long[count], Size = new long[count], BlockSize = num(44), New = version >= 5, Late = version >= 6, Latest = version >= 8,
                BlockAt = new long[blocks], Packed = new int[blocks], Unpacked = new int[blocks], Method = new byte[blocks]
            };
            if (c.BlockSize < 1) throw new InvalidDataException();
            int at = head;
            for (int i = 0; i < count; i++, at += 12) { c.Ids[i] = BitConverter.ToUInt64(d, at); c.Kinds[i] = d[at + 11]; }
            for (int i = 0; i < count; i++)
                for (int k = 0; k < 5; k++, at++) { c.At[i] = c.At[i] << 8 | d[at]; c.Size[i] = c.Size[i] << 8 | d[at + 5]; if (k == 4) at += 5; }
            if (version >= 5)   // a quicker way for the game to find files
            {
                long skip = at + 4L * (uint)num(84) + 4L * (uint)num(96);
                if (skip + 12L * blocks > d.Length) throw new InvalidDataException();
                at = (int)skip;
            }
            for (int i = 0; i < blocks; i++, at += 12)
            {
                c.BlockAt[i] = (long)(BitConverter.ToUInt64(d, at) & 0xFFFFFFFFFF);
                c.Packed[i] = num(at + 5) & 0xFFFFFF;
                c.Unpacked[i] = num(at + 8) & 0xFFFFFF;
                c.Method[i] = d[at + 11];
            }
            for (int i = 0; i < methods; i++)
                if (!Encoding.ASCII.GetString(d, at + i * nameSize, nameSize).TrimEnd('\0').Equals("Oodle", StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException();
            at += methods * nameSize;
            if ((flags & 4) != 0) { int size = num(at); at += 4 + 2 * size + 20 * blocks; }   // signatures
            if ((flags & 8) != 0 && listSize > 0) List(d, at, c);
            return c;
        }

        // The names of the files: folders and files that each say which comes next and what is inside.
        static void List(byte[] d, int at, Container c)
        {
            Func<int> num = () => { at += 4; return BitConverter.ToInt32(d, at - 4); };
            Func<string> text = () =>
            {
                int n = num();
                if (n == 0) return "";
                int size = n < 0 ? checked(-2 * n) : n;
                at += size;
                return n < 0 ? Encoding.Unicode.GetString(d, at - size, size - 2) : Encoding.UTF8.GetString(d, at - size, size - 1);
            };
            string mount = text();
            int folderCount = num(), folderAt = at;
            at = checked(at + 16 * folderCount);
            int fileCount = num(), fileAt = at;
            at = checked(at + 12 * fileCount);
            int nameCount = num();
            if (nameCount < 0 || nameCount > d.Length) throw new InvalidDataException();
            var names = new string[nameCount];
            for (int i = 0; i < names.Length; i++) names[i] = text();
            if (folderCount == 0) return;
            var left = new Stack<KeyValuePair<int, string>>();
            left.Push(new KeyValuePair<int, string>(0, mount));
            int steps = 0;
            while (left.Count > 0)
            {
                var one = left.Pop();
                if (++steps > folderCount) throw new InvalidDataException();
                int p = folderAt + 16 * one.Key, name = BitConverter.ToInt32(d, p);
                string path = name == -1 ? one.Value : one.Value + names[name] + "/";
                for (int f = BitConverter.ToInt32(d, p + 12), n = 0; f != -1; f = BitConverter.ToInt32(d, fileAt + 12 * f + 4))
                {
                    if (++n > fileCount) throw new InvalidDataException();
                    c.Files.Add(new KeyValuePair<string, int>(path + names[BitConverter.ToInt32(d, fileAt + 12 * f)], BitConverter.ToInt32(d, fileAt + 12 * f + 8)));
                }
                for (int f = BitConverter.ToInt32(d, p + 4), n = 0; f != -1; f = BitConverter.ToInt32(d, folderAt + 16 * f + 8))
                {
                    if (++n > folderCount) throw new InvalidDataException();
                    left.Push(new KeyValuePair<int, string>(f, path));
                }
            }
        }

        static byte[] Read(Stream stream, Container c, int index, long from, long count)
        {
            if (from < 0 || count < 0 || from + count > c.Size[index] || count > 1 << 30) throw new InvalidDataException();
            var to = new byte[count];
            long start = c.At[index] + from;
            int block = (int)(start / c.BlockSize), skip = (int)(start % c.BlockSize);
            for (int done = 0; done < count; block++)
            {
                byte[] data;
                stream.Position = c.BlockAt[block];
                if (c.Method[block] == 0) data = WarThunder.ReadBytes(stream, c.Unpacked[block]);
                else { data = WarThunder.ReadBytes(stream, c.Packed[block]); data = Oodle.Unpack(data, 0, data.Length, c.Unpacked[block]); }
                int size = Math.Min(data.Length - skip, (int)count - done);
                if (size <= 0) throw new InvalidDataException();
                Buffer.BlockCopy(data, skip, to, done, size);
                done += size;
                skip = 0;
            }
            return to;
        }

        byte[] Read(string path, long from = 0, long count = -1)
        {
            Place place;
            if (!files.TryGetValue(path, out place)) return null;
            using (var stream = WarThunder.OpenShared(place.Container.File))
                return Read(stream, place, from, count);
        }

        // The older kind of archive, a .pak, ends with where its list of files is.
        Container OpenPak(string file)
        {
            using (var stream = WarThunder.OpenShared(file))
            {
                const int tail = 221;
                if (stream.Length < tail) return null;
                stream.Position = stream.Length - tail;
                var end = WarThunder.ReadBytes(stream, tail);
                if (BitConverter.ToUInt32(end, 17) != 0x5A6F12E1 || BitConverter.ToInt32(end, 21) != 11) return null;
                if (end[16] != 0) { Locked++; return null; }
                Func<long, long, byte[]> part = (at, size) =>
                {
                    if (at < 0 || size < 0 || size > 1 << 30 || at + size > stream.Length) throw new InvalidDataException();
                    stream.Position = at;
                    return WarThunder.ReadBytes(stream, (int)size);
                };
                var r = new Reader(part(BitConverter.ToInt64(end, 25), BitConverter.ToInt64(end, 33)), 0, null);
                var c = new Container { File = file, PakMethods = Enumerable.Range(0, 5)
                    .Select(i => Encoding.ASCII.GetString(end, 61 + 32 * i, 32).TrimEnd('\0')).ToArray() };
                string mount = r.Text();
                r.Skip(4 + 8);
                if (r.Flag()) r.Skip(36);
                if (!r.Flag()) throw new InvalidDataException();
                long listAt = r.Long(), listSize = r.Long();
                r.Skip(20);
                int size2 = r.Int(), from = r.At;
                r.Skip(size2);
                c.Entries = new byte[size2];
                Buffer.BlockCopy(r.Data, from, c.Entries, 0, size2);
                r = new Reader(part(listAt, listSize), 0, null);
                for (int folders = r.Int(); folders > 0; folders--)
                {
                    string folder = mount + r.Text().TrimStart('/');
                    for (int n = r.Int(); n > 0; n--) c.Files.Add(new KeyValuePair<string, int>(folder + r.Text(), r.Int()));
                }
                return c;
            }
        }

        static byte[] Read(Stream stream, Place place, long from = 0, long count = -1)
        {
            if (place.Container.Entries == null) return Read(stream, place.Container, place.Index, from, count < 0 ? place.Container.Size[place.Index] - from : count);
            return ReadPak(stream, place.Container, place.Index, from, count);
        }

        // ---- Packages ----

        static string[] Names(byte[] d, int at, int end)
        {
            var names = new List<string>();
            while (at < end)
            {
                int size = (d[at] & 0x7F) << 8 | d[at + 1];
                bool wide = (d[at] & 0x80) != 0;
                at += 2;
                if (wide) { at += at & 1; names.Add(Encoding.Unicode.GetString(d, at, 2 * size)); at += 2 * size; }
                else { names.Add(Encoding.UTF8.GetString(d, at, size)); at += size; }
            }
            return names.ToArray();
        }

        // The numbers of everything in the engine itself, which packages use to say what kind each object is.
        void ReadScripts(Container global)
        {
            byte[] names = null, objects = null;
            using (var stream = WarThunder.OpenShared(global.File))
                for (int i = 0; i < global.Ids.Length; i++)
                    if (global.Kinds[i] == 8) names = Read(stream, global, i, 0, global.Size[i]);
                    else if (global.New && global.Kinds[i] == 5) { ReadScripts5(Read(stream, global, i, 0, global.Size[i])); return; }
                    else if (global.Kinds[i] == 7) objects = Read(stream, global, i, 0, global.Size[i]);
            if (names == null || objects == null) throw new InvalidDataException();
            var table = Names(names, 0, names.Length);
            for (int i = 0, count = BitConverter.ToInt32(objects, 0), p = 4; i < count; i++, p += 32)
                scripts[BitConverter.ToUInt64(objects, p + 8)] = Name(table, BitConverter.ToInt32(objects, p), BitConverter.ToInt32(objects, p + 4));
        }

        static string Name(string[] names, int index, int number) { return names[index & 0x3FFFFFFF] + (number > 0 ? "_" + (number - 1) : ""); }

        class Thing { public string Name, Kind; public int At, Size; public ulong Id; }

        class Package
        {
            public string Path;
            public byte[] Data;
            public string[] Names;
            public ulong[] Imports, Needs;
            public Thing[] Things;
            public string[] Homes;     // only from a .pak: the package that each import is in
            public string[] Places;    // the same, for those from Unreal Engine 5
            public long BulkAt;
            public bool New;           // from Unreal Engine 5
            public bool Late;          // from 5.4
            public bool Latest;        // from 5.6
            public Bulk[] Bulks;
            public ulong[] Hashes;
        }

        const int Row = 72;

        // How much of the start of a package says what is in it.
        static int HeadSize(byte[] d) { return checked(BitConverter.ToInt32(d, 52) + BitConverter.ToInt32(d, 56)); }

        Package Parse(string path, byte[] d)
        {
            Func<int, int> num = p => BitConverter.ToInt32(d, p);
            int head = num(20), namesAt = num(24), namesSize = num(28), importsAt = num(40), thingsAt = num(44), stepsAt = num(48), needsAt = num(52), start = HeadSize(d);
            if (namesAt < 64 || importsAt < namesAt || thingsAt < importsAt || stepsAt < thingsAt || needsAt < stepsAt || start > d.Length) throw new InvalidDataException();
            var package = new Package { Path = path, Data = d, Names = Names(d, namesAt, checked(namesAt + namesSize)), Imports = new ulong[(thingsAt - importsAt) / 8], Things = new Thing[(stepsAt - thingsAt) / Row] };
            for (int i = 0; i < package.Imports.Length; i++) package.Imports[i] = BitConverter.ToUInt64(d, importsAt + 8 * i);
            for (int i = 0, p = thingsAt; i < package.Things.Length; i++, p += Row)
            {
                string kind;
                scripts.TryGetValue(BitConverter.ToUInt64(d, p + 32), out kind);
                package.Things[i] = new Thing { Name = Name(package.Names, num(p + 16), num(p + 20)), Kind = kind ?? "", Size = checked((int)BitConverter.ToInt64(d, p + 8)), Id = BitConverter.ToUInt64(d, p + 56) };
            }
            // The objects aren't stored in the order they are listed, but in the order they are to be read.
            for (int i = 0, p = needsAt - 16 * package.Things.Length, at = start; i < 2 * package.Things.Length; i++, p += 8)
                if (num(p + 4) == 1) { package.Things[num(p)].At = at; at = checked(at + package.Things[num(p)].Size); }
            package.Needs = new ulong[Math.Min(num(needsAt), 100000)];
            for (int i = 0, p = needsAt + 4; i < package.Needs.Length; i++, p += 12 + 8 * num(p + 8)) package.Needs[i] = BitConverter.ToUInt64(d, p);
            return package;
        }

        // The package format of a .pak: names are written out, and the objects follow in a file of their own.
        static Package ParseOld(string path, byte[] d, byte[] more)
        {
            var r = new Reader(d, 0, null);
            if (r.Int() != unchecked((int)0x9E2A83C1)) throw new InvalidDataException();
            int version = r.Int();
            if (version == -8) return ParsePlain5(path, d, more);
            if (version != -7) throw new InvalidDataException();
            r.Skip(12);
            r.Skip(20L * r.Int());
            r.Int(); r.Text();
            if ((r.Int() & 0x2000) != 0) throw new InvalidDataException();   // values without names
            int nameCount = r.Int(), namesAt = r.Int();
            r.Skip(8);
            int thingCount = r.Int(), thingsAt = r.Int(), importCount = r.Int(), importsAt = r.Int(), needsAt = r.Int();
            r.Skip(16 + 16);
            r.Skip(8L * r.Int());
            for (int i = 0; i < 2; i++) { r.Skip(10); r.Text(); }
            r.Skip(4 + 4 + 4);
            for (int i = r.Int(); i > 0; i--) r.Text();
            r.Int();
            var package = new Package { Path = path, Data = d, BulkAt = r.Long() };
            if (nameCount < 0 || nameCount > d.Length || importCount < 0 || importCount > d.Length || thingCount < 0 || thingCount > d.Length || importsAt < 0 || thingsAt < 0) throw new InvalidDataException();
            var names = package.Names = new string[nameCount];
            r.At = 0; r.Skip(namesAt);
            for (int i = 0; i < nameCount; i++) { names[i] = r.Text(); r.Int(); }
            Func<int, int> num = p => BitConverter.ToInt32(d, p);
            var kinds = new string[importCount];
            package.Homes = new string[importCount];
            for (int i = 0; i < importCount; i++)
            {
                kinds[i] = Name(names, num(importsAt + 28 * i + 20), num(importsAt + 28 * i + 24));
                int top = i;
                for (int steps = 0, up; (up = num(importsAt + 28 * top + 16)) < 0 && steps < 20; steps++) top = -up - 1;
                package.Homes[i] = Name(names, num(importsAt + 28 * top + 20), num(importsAt + 28 * top + 24));
            }
            package.Things = new Thing[thingCount];
            int row = thingCount == 0 ? 0 : (needsAt - thingsAt) / thingCount;
            for (int i = 0, p = thingsAt; i < thingCount; i++, p += row)
            {
                int kind = num(p);
                package.Things[i] = new Thing { Name = Name(names, num(p + 16), num(p + 20)), Kind = kind < 0 ? kinds[-kind - 1] : "", Size = checked((int)BitConverter.ToInt64(d, p + 28)), At = checked((int)BitConverter.ToInt64(d, p + 36)) };
            }
            if (more != null)
            {
                package.Data = new byte[checked(d.Length + more.Length)];
                Buffer.BlockCopy(d, 0, package.Data, 0, d.Length);
                Buffer.BlockCopy(more, 0, package.Data, d.Length, more.Length);
            }
            return package;
        }

        // Inside a package, others are called by a short path: "/Game/" is the game's own folder, and each add-on has one with its name.
        static readonly Regex Inside = new Regex(@"^(?:\.\./)*(?:(?<engine>Engine)|(?<game>[^/]+)|.*/(?<other>[^/]+))/Content/(?<rest>.*)\.uasset$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        readonly Dictionary<string, string> called = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        static string Called(string path)
        {
            var m = Inside.Match(path);
            return !m.Success ? null : "/" + (m.Groups["engine"].Success ? "Engine" : m.Groups["game"].Success ? "Game" : m.Groups["other"].Value) + "/" + m.Groups["rest"].Value;
        }

        static string Beside(string path) { return path.Substring(0, path.LastIndexOf('.')) + ".uexp"; }

        readonly ConcurrentDictionary<string, Package> known = new ConcurrentDictionary<string, Package>(StringComparer.OrdinalIgnoreCase);
        int held;

        Package Load(string path)
        {
            Package package;
            if (known.TryGetValue(path, out package)) return package;
            var d = Read(path);
            if (d == null) return null;
            package = files[path].Container.Entries != null ? ParseOld(path, d, Read(Beside(path))) : files[path].Container.New ? Parse5(path, d, files[path].Container.Late, files[path].Container.Latest) : Parse(path, d);
            d = package.Data;
            if (d.Length < 1 << 19)
            {
                if (Interlocked.Add(ref held, d.Length) > 1 << 28) { known.Clear(); held = 0; }
                known[path] = package;
            }
            return package;
        }

        // Which package a link leads to. A link to something in the engine itself has no package.
        readonly ConcurrentDictionary<ulong, string> homes = new ConcurrentDictionary<ulong, string>();

        string Follow(Package package, object link)
        {
            int index = link is Link ? ((Link)link).Index : 0;
            if (index > 0 && index <= package.Things.Length) return package.Path;
            if (package.New) return Follow5(package, link);
            if (package.Homes != null)
            {
                string there;
                return index < 0 && -index <= package.Homes.Length && called.TryGetValue(package.Homes[-index - 1], out there) ? there : null;
            }
            if (index >= 0 || -index > package.Imports.Length) return null;
            ulong id = package.Imports[-index - 1];
            string home;
            if (homes.TryGetValue(id, out home)) return home;
            if (id == ulong.MaxValue || scripts.ContainsKey(id)) return null;
            foreach (var need in package.Needs)
            {
                string path;
                if (!packages.TryGetValue(need, out path)) continue;
                try
                {
                    var other = Load(path);
                    foreach (var thing in other.Things) if (thing.Id != ulong.MaxValue) homes[thing.Id] = path;
                }
                catch (Exception e) { if (!Damaged(e)) throw; continue; }
                if (homes.TryGetValue(id, out home)) return home;
            }
            return null;
        }

        // ---- Values ----

        class Link { public int Index; }

        class Values
        {
            readonly Dictionary<string, object> values = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
            public object this[string name] { get { object v; return values.TryGetValue(name, out v) ? v : null; } set { values[name] = value; } }
            public IEnumerable<KeyValuePair<string, object>> Pairs(string name) { return List(name).OfType<KeyValuePair<string, object>>(); }
            public double Number(string name, double other = 0) { var v = this[name]; return v is double ? (double)v : other; }
            public string Text(string name) { return this[name] as string ?? ""; }
            public Values Sub(string name) { return this[name] as Values ?? new Values(); }
            public List<object> List(string name) { return this[name] as List<object> ?? new List<object>(); }
        }

        class Reader
        {
            readonly byte[] d;
            readonly string[] names;
            public int At;
            public byte[] Data { get { return d; } }

            public Reader(byte[] data, int at, string[] names) { d = data; At = at; this.names = names; }

            public int Int() { At += 4; return BitConverter.ToInt32(d, At - 4); }
            public long Long() { At += 8; return BitConverter.ToInt64(d, At - 8); }
            public float Float() { At += 4; return BitConverter.ToSingle(d, At - 4); }
            public int Short() { At += 2; return BitConverter.ToUInt16(d, At - 2); }
            public byte Byte() { return d[At++]; }
            public string Name() { At += 8; return Unreal.Name(names, BitConverter.ToInt32(d, At - 8), BitConverter.ToInt32(d, At - 4)); }

            // Yes or no takes four bytes. Anything else means something before it was read wrongly.
            public bool Flag()
            {
                int v = Int();
                if (v != 0 && v != 1) throw new InvalidDataException();
                return v == 1;
            }

            public void Skip(long count) { if (count < 0 || count > d.Length - At) throw new InvalidDataException(); At += (int)count; }

            public string Text()
            {
                int n = Int();
                if (n == 0) return "";
                int size = n < 0 ? checked(-2 * n) : n;
                Skip(size);
                return n < 0 ? Encoding.Unicode.GetString(d, At - size, size - 2) : Encoding.UTF8.GetString(d, At - size, size - 1);
            }

            // A list of same-sized items, passed over; gives where it starts.
            public int Block(out int size, out int count)
            {
                size = Int();
                count = Int();
                if (size < 0 || count < 0) throw new InvalidDataException();
                Skip((long)size * count);
                return At - size * count;
            }

            static readonly Regex Raw = new Regex("^(PerPlatform|SkeletalMeshSampling|SoftObjectPath|SoftClassPath|FontCharacter|ExpressionInput|.*MaterialInput|RichCurveKey|FrameNumber|MovieScene.*)");

            public Values Object()
            {
                var values = new Values();
                while (true)
                {
                    string name = Name();
                    if (name == "None") return values;
                    string type = Name(), inside = null;
                    int size = Int(), index = Int();
                    bool yes = false;
                    string to = null;
                    if (type == "StructProperty") { inside = Name(); At += 16; }
                    else if (type == "BoolProperty") yes = Byte() != 0;
                    else if (type == "ByteProperty" || type == "EnumProperty" || type == "ArrayProperty" || type == "SetProperty") inside = Name();
                    else if (type == "MapProperty") { inside = Name(); to = Name(); }
                    if (Byte() != 0) At += 16;
                    int end = checked(At + size);
                    if (size < 0 || end > d.Length) throw new InvalidDataException();
                    object value = null;
                    if (type == "BoolProperty") value = yes ? 1.0 : 0.0;
                    else if (type != "StructProperty" || !Raw.IsMatch(inside))
                        try { value = type == "MapProperty" ? Map(name, inside, to, end) : Value(type, inside, size, end); }
                        catch (Exception e) { if (!Damaged(e)) throw; }
                    if (value != null) values[index == 0 ? name : name + "#" + index] = value;
                    At = end;
                }
            }

            // Pairs of values. What kind of object they hold isn't said, but colours are known by the name.
            object Map(string name, string from, string to, int end)
            {
                if (Int() != 0) return null;
                var pairs = new List<object>();
                for (int count = Int(), i = 0; i < count && At < end; i++)
                {
                    object key = Value(from, null, 4, end);
                    object value = Value(to, name.StartsWith("Vector") ? "LinearColor" : "", 4, end);
                    if (key == null) return null;
                    pairs.Add(new KeyValuePair<string, object>(key as string ?? "", value));
                }
                return pairs;
            }

            object Value(string type, string inside, int size, int end)
            {
                switch (type)
                {
                    case "IntProperty": return (double)Int();
                    case "UInt32Property": return (double)(uint)Int();
                    case "FloatProperty": return (double)Float();
                    case "ObjectProperty": return new Link { Index = Int() };
                    case "NameProperty": case "EnumProperty": return Name();
                    case "ByteProperty": if (size == 1) return (double)Byte(); return Name();
                    case "StrProperty": return Text();
                    case "SoftObjectProperty": string link = Name(); Text(); return link;
                    case "StructProperty": return Struct(inside);
                    case "ArrayProperty":
                        int count = Int();
                        if (count < 0 || count > end - At) throw new InvalidDataException();
                        var list = new List<object>();
                        if (inside == "StructProperty")
                        {
                            At += 24;   // the name, kind and size again
                            string kind = Name();
                            At += 17;
                            if (Raw.IsMatch(kind)) return null;
                            for (int i = 0; i < count; i++) list.Add(Struct(kind));
                        }
                        else if (Regex.IsMatch(inside, "^(Int|UInt32|Float|Object|Name|Enum|Str)Property$")) for (int i = 0; i < count; i++) list.Add(Value(inside, null, 4, end));
                        else return null;
                        return list;
                    default: return null;
                }
            }

            object Struct(string kind)
            {
                int count;
                switch (kind)
                {
                    case "Vector": case "Rotator": count = 3; break;
                    case "Vector2D": count = 2; break;
                    case "Quat": case "Vector4": case "LinearColor": case "Plane": count = 4; break;
                    case "Color": At += 4; return new[] { d[At - 2] / 255.0, d[At - 3] / 255.0, d[At - 4] / 255.0, d[At - 1] / 255.0 };
                    case "Guid": At += 16; return "";
                    case "IntPoint": At += 8; return "";
                    case "IntVector": At += 12; return "";
                    case "Box": At += 25; return "";
                    default: return Object();
                }
                var v = new double[count];
                for (int i = 0; i < count; i++) v[i] = Float();
                return v;
            }
        }

        // An object's values, leaving the reader at what follows them.
        static Values Start(Package package, Thing thing, out Reader reader)
        {
            if (package.New) return Start5(package, thing, out reader);
            reader = new Reader(package.Data, thing.At, package.Names);
            var values = reader.Object();
            if (reader.Flag()) reader.Skip(16);
            return values;
        }

        // Data that is usually kept in a file of its own beside the package.
        class Bulk
        {
            public int Flags;
            public long Size, At;

            public Bulk() { }

            public static Bulk Of(Package package, Reader r) { return package.New ? package.Bulks[r.Int()] : new Bulk(r); }

            public Bulk(Reader r)
            {
                Flags = r.Int();
                if ((Flags & 0x2000) != 0) { r.Long(); Size = r.Long(); }
                else { r.Int(); Size = r.Int(); }
                At = r.Long();
            }

            public bool Here { get { return (Flags & 0x1900) == 0 && (Flags & 0x41) != 1; } }
        }

        byte[] Read(Package package, Bulk bulk)
        {
            if ((bulk.Flags & 0x1900) == 0)   // at the end of the package itself
            {
                long at = bulk.At + ((bulk.Flags & 0x10000) != 0 ? 0 : package.BulkAt);
                if (at < 0 || bulk.Size < 0 || at + bulk.Size > package.Data.Length) return null;
                var d = new byte[bulk.Size];
                Buffer.BlockCopy(package.Data, (int)at, d, 0, d.Length);
                return d;
            }
            string ending = (bulk.Flags & 0x800) != 0 ? ".uptnl" : (bulk.Flags & 0x1000) != 0 ? ".m.ubulk" : ".ubulk";
            return Read(package.Path.Substring(0, package.Path.LastIndexOf('.')) + ending, bulk.At, bulk.Size);
        }

        // ---- Finding models ----

        // Files whose names say that they are something else.
        static readonly Regex Passed = new Regex(@"/Animations?/|/(T|MI|M|MM|MF|MPM|MPMI|anim|UI|DA|BP|ABP|ABL|CIN|Amb3D|NS|PS|SDA|IDA|ADA|DT|CQT|WBP|WWise|A|AS|BS|PHYS|SKEL)_[^/]*$|_(PHYS|PhysicsAsset|Skeleton|Skel|anm|mrg|cloth)\.uasset$|/Localization/|/WwiseAudio/", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        static readonly Regex Hidden = new Regex(@"/Collisions?/|_Collision[_.]|_COL\.uasset$|naked|nude|topless|_Body_(All|Breast|Chest|Hip|Stomach)\.uasset$|_SupportMesh\.uasset$|_nrw_body\d*\.uasset$|/MetaHumans/Common/Controls/|/Fernbus/Content/Vehicles/(.*/)?([^/]*_)?(Col|Collision|Empty)_|_JustForCollision|^\.\./\.\./\.\./Engine/", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        static readonly Regex Plain = new Regex(@"^(Meshes|Mesh|StaticMesh|Static_Mesh|StaticMeshes|SkeletalMesh|SkeletalMeshes|Static|Geo|Geometry)$", RegexOptions.IgnoreCase);

        // Hogwarts Legacy says in these which head, hair and clothes make up each person, and in what colours.
        static readonly Regex Dressed = new Regex(@"/Data/(CC|GearAppearances)/.*/DA_[^/]*$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        public static string Paks(string root)
        {
            try { return new[] { root }.Concat(Steam.Folders(root)).SelectMany(f => new[] { Path.Combine(f, "Paks"), Path.Combine(f, @"Content\Paks") }).FirstOrDefault(f => Directory.Exists(f) && Directory.EnumerateFiles(f, "*.utoc").Concat(Directory.EnumerateFiles(f, "*.pak")).Any()); }
            catch (IOException) { return null; }
        }

        public List<ModelEntry> Scan(string root, List<Source> sources, CancellationToken cancel, IEnumerable<string> pakFiles = null)
        {
            var home = Source.Folder(root);
            sources.Add(home);
            var entries = new List<ModelEntry>();
            string folder = pakFiles == null ? Paks(root) : null;
            if (folder == null && pakFiles == null) return entries;
            var containers = new List<Container>();
            // Patches come last, as their files replace earlier ones.
            foreach (var file in (folder == null ? new string[0] : Directory.GetFiles(folder, "*.utoc")).OrderBy(f => f.EndsWith("_P.utoc", StringComparison.OrdinalIgnoreCase)).ThenBy(f => f, StringComparer.OrdinalIgnoreCase))
            {
                cancel.ThrowIfCancellationRequested();
                try
                {
                    var c = Open(file);
                    if (c == null) continue;
                    if (Path.GetFileName(file).Equals("global.utoc", StringComparison.OrdinalIgnoreCase)) ReadScripts(c);
                    else containers.Add(c);
                }
                catch (Exception e) { if (!Damaged(e) && !(e is IOException) && !(e is UnauthorizedAccessException)) throw; }
            }
            // With .utoc files there, the .pak files beside them have no models.
            if (containers.Count == 0 && Locked == 0)
                foreach (var file in (pakFiles ?? Directory.GetFiles(folder, "*.pak", SearchOption.AllDirectories).OrderBy(f => f, StringComparer.OrdinalIgnoreCase)).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(f => f.EndsWith("_P.pak", StringComparison.OrdinalIgnoreCase)))
                {
                    cancel.ThrowIfCancellationRequested();
                    try { var c = OpenPak(file); if (c != null) containers.Add(c); }
                    catch (Exception e) { if (!Damaged(e) && !(e is IOException) && !(e is UnauthorizedAccessException)) throw; }
                }
            foreach (var c in containers)
                foreach (var file in c.Files)
                {
                    if (file.Key.IndexOfAny(Path.GetInvalidPathChars()) >= 0) continue;   // damaged
                    if (c.Entries != null)
                    {
                        if (file.Value < 0 || file.Value >= c.Entries.Length) continue;
                        files[file.Key] = new Place { Container = c, Index = file.Value };
                        if (!file.Key.EndsWith(".uasset", StringComparison.OrdinalIgnoreCase)) continue;
                        string name = Called(file.Key);
                        if (name != null) called[name] = file.Key;
                        continue;
                    }
                    if (file.Value < 0 || file.Value >= c.Ids.Length) continue;
                    files[file.Key] = new Place { Container = c, Index = file.Value };
                    if (file.Key.EndsWith(".uasset", StringComparison.OrdinalIgnoreCase)) packages[c.Ids[file.Value]] = file.Key;
                    if (!c.New || !file.Key.EndsWith(".uasset", StringComparison.OrdinalIgnoreCase)) continue;
                    string named = Called(file.Key);
                    if (named != null) called[named] = file.Key;
                }
            if (pakFiles != null) { mounted = true; Mounts(cancel); }
            voidtrain = pakFiles == null && files.Keys.Any(k => k.StartsWith("../../../VoidTrain/Content/Ansora/", StringComparison.OrdinalIgnoreCase));
            trepang = pakFiles == null && files.Keys.Any(k => k.StartsWith("../../../CPPFPS/Content/", StringComparison.OrdinalIgnoreCase));
            garage = pakFiles == null && files.Keys.Any(k => k.StartsWith("../../../UndergroundGarage/Content/", StringComparison.OrdinalIgnoreCase));
            foreach (var c in containers.Where(c => c.New))
                try { ReadNeeds(c); }
                catch (Exception e) { if (!Damaged(e) && !(e is IOException) && !(e is UnauthorizedAccessException)) throw; }

            var kinds = new HashSet<ulong>(scripts.Where(s => s.Value == "StaticMesh" || s.Value == "SkeletalMesh" || s.Value == "CustomizableCharacterDefinition" || s.Value == "GearAppearanceItemDefinition").Select(s => s.Key));
            var paths = Find(kinds, cancel); HashSet<string> routes = null;
            // Far-away pictures of whole trains, shapes that only stop things, and what the makers and others tried things out with.
            if (voidtrain) paths.RemoveAll(p => Regex.IsMatch(p, @"/S_Imp_[^/]*$|/C_S_[^/]*$|/Content/(ImpostorBaker|ChameleonDemo|StandardAssets|CinematicLUTsKit1|Temp|BallisticsVFX/DemoMap|Ansora/Test)/|Placeholder|/For_delete/|/Content/(AdvancedMagicFX13|Impacts|M5VFXRPG2|RSEffects|WarpsPack|AuroraBorealis)/|/Environment/Sky/|/Ansora/VFX/(.*/)?((SM|MS|ME)_(?!762x39|Station|Arch|Debris|Depot|IceRock|Pieces)|Blobe|Cast_Mesh|wave_|test_|exploding_|S_VFX|S_Depot_Tunnel_Mask|S_StartingRoom_Portal_Plane)[^/]*$", RegexOptions.IgnoreCase));
            if (trepang) paths.RemoveAll(p => Regex.IsMatch(p, @"DFMesh\.uasset$|_DF\.uasset$|/(rig_CEO|SM_CEO_Dead)\.uasset$|Collision(s|Mesh)?\.uasset$|_Sky_Sphere\.uasset$", RegexOptions.IgnoreCase));   // only for shadows, for bumping into, the sky, and someone undressed
            if (garage) { paths.RemoveAll(p => Spare.IsMatch(p)); paths.AddRange(files.Keys.Where(k => Linked.IsMatch(k))); Families(); }
            if (pakFiles != null)
            {
                paths.RemoveAll(p => TrainSimWorldFormat.Useless.IsMatch(p));
                routes = new HashSet<string>(paths.Select(p => Regex.Match(p, "/Plugins/DLC/([^/]+)/Content/Scenery/", RegexOptions.IgnoreCase)).Where(m => m.Success).Select(m => m.Groups[1].Value), StringComparer.OrdinalIgnoreCase);
            }
            foreach (var path in paths)
            {
                string file = files[path].Container.File;
                file = file.Substring(root.Length).TrimStart('\\').Replace('\\', '/');
                if (file.EndsWith(".ucas", StringComparison.OrdinalIgnoreCase)) file = Path.ChangeExtension(file, ".utoc");
                if (!home.Files.ContainsKey(file)) home.Add(file);
                var parts = Regex.Replace(path, @"^(\.\./)*", "").Split('/').ToList();
                string name = Path.GetFileNameWithoutExtension(parts.Last());
                parts.RemoveAt(parts.Count - 1);
                if (parts.Count > 1 && parts[1] == "Content") parts.RemoveRange(0, 2);
                string kept = string.Join("/", parts.Where(p => !Plain.IsMatch(p)));
                if (routes != null) kept = TrainSimWorldFormat.Place(kept, routes);
                else if (files[path].Container.Entries != null)
                {
                    kept = Regex.Replace(Regex.Replace(kept, "(^|/)(_game_|ModAssets)(?=/|$)", "").TrimStart('/'), "^[^/]+/Plugins/(?=[^/]+/Content(/|$))", "");
                    kept = Regex.Replace(Regex.Replace(kept, "^([^/]+)/Content(?=/|$)", "$1"), "^(BUS|MAP|TRAM)_", m => m.Value == "BUS_" ? "Buses/" : m.Value == "MAP_" ? "Maps/" : "Trams/");
                    if (kept == "") kept = "Other";
                }
                if (garage)
                {
                    var map = Linked.Match(path);
                    if (map.Success) { name = Family(map.Groups[1].Value); kept = files.Keys.Any(k => k.IndexOf("/NewCars_Reimport/" + map.Groups[1].Value + "/", StringComparison.OrdinalIgnoreCase) > 0) ? "Whole cars" : "Whole engines"; }
                    else kept = Regex.Replace(Regex.Replace(Regex.Replace(kept, "^UndergroundGarage/Models/New(Cars|Engines)_Reimport/(st\\d\\d)(?:_Replace)?(/Shop)*", m => (m.Groups[1].Value.StartsWith("C", StringComparison.OrdinalIgnoreCase) ? "Car parts/" : "Engine parts/") + Family(m.Groups[2].Value), RegexOptions.IgnoreCase), "^UndergroundGarage/Models/Utilities_Reimport", "Car parts/All cars"), "^UndergroundGarage/", "");
                }
                if (Dressed.IsMatch(path))
                {
                    name = Regex.Replace(name, "^DA_(GA_)?", "");
                    kept = path.Contains("/CC/") ? "Whole characters/" + Regex.Replace(kept, "^Data/CC/", "") : "Whole outfits/" + parts.Last();
                }
                entries.Add(new ModelEntry { File = home.Files[file], Item = path, Name = name, Folder = kept });
            }
            foreach (var same in entries.GroupBy(e => e.Folder + "/" + e.Name, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1).ToList())
            {
                int number = 0;
                foreach (var entry in same.OrderBy(e => e.Item, StringComparer.Ordinal)) if (++number > 1) entry.Name += " (" + number + ")";
            }
            return entries;
        }

        // Trepang2 keeps some models with only the engine's grid on them: a car gets its paint where a blueprint or a map puts it down.
        bool trepang;
        bool voidtrain;   // does the same
        bool garage;      // Underground Garage
        readonly System.Collections.Concurrent.ConcurrentDictionary<string, double[]> squares = new System.Collections.Concurrent.ConcurrentDictionary<string, double[]>();   // its pictures made of several squares side by side, each as wide as 1 on the shape
        readonly Dictionary<string, List<string>>[] placers = new Dictionary<string, List<string>>[2];   // which blueprints, and which maps, put a model down
        readonly object placing = new object();
        readonly ConcurrentDictionary<string, string[]> given = new ConcurrentDictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);
        static readonly Regex Idle = new Regex(@"/(T|TX|MI|M|MM|MF|SM|S|SK|A|AM|ABP|BS|PHYS|SKEL|NS|P|PS|SW|W|WBP|DA|DT|Curve)_[^/]*$|/Animations?/|/Textures?/|/Sounds?/|/Audio/|/Localization/", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        Dictionary<string, List<string>> FindPlacers(bool maps)
        {
            var list = files.Where(f => maps ? f.Key.EndsWith(".umap", StringComparison.OrdinalIgnoreCase) : f.Key.EndsWith(".uasset", StringComparison.OrdinalIgnoreCase) && !Idle.IsMatch(f.Key) && !f.Key.Contains("/Engine/")).ToArray();
            var found = new ConcurrentBag<KeyValuePair<string, string>>();
            Parallel.ForEach(list, new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, Math.Min(8, Environment.ProcessorCount - 1)) }, one =>
            {
                try
                {
                    var head = ParseOld(one.Key, Read(one.Key), null);
                    if (!head.Things.Any(t => t.Kind.EndsWith("MeshComponent"))) return;
                    foreach (var home in head.Homes.Where(h => h.StartsWith("/Game/")).Distinct()) found.Add(new KeyValuePair<string, string>(home, one.Key));
                }
                catch (Exception e) { if (!Damaged(e) && !(e is IOException) && !(e is UnauthorizedAccessException)) throw; }
            });
            return found.GroupBy(f => f.Key, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.Select(f => f.Value).OrderBy(f => f.Length).ThenBy(f => f, StringComparer.Ordinal).ToList(), StringComparer.OrdinalIgnoreCase);
        }

        // The material that a slot of a model gets where the game uses it, or null.
        string Placed(Package package, int slot, string slotName)
        {
            var all = given.GetOrAdd(package.Path, path =>
            {
                string home = Called(path);
                if (home == null) return new string[0];
                // A blueprint of the thing itself says more than a map full of them, and is quicker to look through.
                foreach (var place in new[] { 0, 1 }.SelectMany(kind =>
                {
                    List<string> by;
                    lock (placing) if (placers[kind] == null) placers[kind] = FindPlacers(kind == 1);
                    return placers[kind].TryGetValue(home, out by) ? by.Take(kind == 0 ? 8 : 3) : new string[0];
                }))
                {
                    var seen = new List<string[]>();
                    try
                    {
                        var other = Load(place);
                        if (other == null) continue;
                        foreach (var thing in other.Things.Where(t => t.Kind.EndsWith("MeshComponent")))
                        {
                            Values values;
                            try { values = new Reader(other.Data, thing.At, other.Names).Object(); }
                            catch (Exception e) { if (!Damaged(e)) throw; continue; }
                            var mesh = values["StaticMesh"] ?? values["SkeletalMesh"];
                            if (mesh == null || !path.Equals(Follow(other, mesh), StringComparison.OrdinalIgnoreCase)) continue;
                            var own = values.List("OverrideMaterials").Select(v => Follow(other, v)).Select(v => v == null || v.Contains("/WorldGridMaterial.") || v == place ? null : v).ToArray();
                            if (own.Any(v => v != null)) seen.Add(own);
                        }
                    }
                    catch (Exception e) { if (!Damaged(e) && !(e is IOException) && !(e is UnauthorizedAccessException)) throw; }
                    if (seen.Count > 0) return seen.GroupBy(v => string.Join("|", v)).OrderByDescending(v => v.Count()).ThenBy(v => v.Key, StringComparer.Ordinal).First().First();
                }
                return new string[0];
            });
            if (slot < all.Length && all[slot] != null) return all[slot];
            if (!Regex.IsMatch(slotName ?? "", "^(M|MI|MM|Mat)_", RegexOptions.IgnoreCase)) return null;
            string end = "/" + slotName + ".uasset";
            return files.Keys.Where(k => k.EndsWith(end, StringComparison.OrdinalIgnoreCase)).OrderBy(k => k, StringComparer.Ordinal).FirstOrDefault();
        }

        // Some add-ons of Train Sim World go by another name than their folder: GWRHST is /GWR_HST/. Each package says its own name.
        bool mounted;
        void Mounts(CancellationToken cancel)
        {
            var groups = called.Where(c => !c.Key.StartsWith("/Game/", StringComparison.OrdinalIgnoreCase) && !c.Key.StartsWith("/Engine/", StringComparison.OrdinalIgnoreCase)).GroupBy(c => c.Key.Substring(0, c.Key.IndexOf('/', 1) + 1), StringComparer.OrdinalIgnoreCase).ToList();
            foreach (var group in groups)
            {
                cancel.ThrowIfCancellationRequested(); string mount = null; int tries = 0;
                foreach (var one in group.OrderBy(c => c.Key, StringComparer.Ordinal))
                {
                    if (++tries > 5) break;
                    try
                    {
                        string rest = one.Key.Substring(group.Key.Length - 1), own = ParseOld(one.Value, Read(one.Value), null).Names.FirstOrDefault(n => n.Length > rest.Length + 1 && n[0] == '/' && n.EndsWith(rest, StringComparison.OrdinalIgnoreCase) && n.IndexOf('/', 1) == n.Length - rest.Length);
                        if (own != null) { mount = own.Substring(0, own.Length - rest.Length + 1); break; }
                    }
                    catch (Exception e) { if (!Damaged(e) && !(e is IOException) && !(e is UnauthorizedAccessException) && !(e is NullReferenceException) && !(e is ArgumentException)) throw; }
                }
                if (mount == null || mount.Equals(group.Key, StringComparison.OrdinalIgnoreCase)) continue;
                foreach (var one in group.ToList()) { string name = mount + one.Key.Substring(group.Key.Length); if (!called.ContainsKey(name)) called[name] = one.Value; }
            }
        }

        // Looks at the start of each package, which says what kinds of object it holds.
        List<string> Find(HashSet<ulong> kinds, CancellationToken cancel)
        {
            var list = files.Where(f => f.Key.EndsWith(".uasset", StringComparison.OrdinalIgnoreCase) && (Dressed.IsMatch(f.Key) || !Passed.IsMatch(f.Key) || (f.Value.Container.Entries != null && f.Key.Contains("/SM_")) || (f.Value.Container.New && Regex.IsMatch(f.Key, "/S[MK]_[^/]*$", RegexOptions.IgnoreCase) && !f.Key.EndsWith("_Skeleton.uasset"))) && !Hidden.IsMatch(f.Key))
                .OrderBy(f => f.Value.Container.File, StringComparer.OrdinalIgnoreCase).ThenBy(f => f.Value.Container.Entries != null ? f.Value.Index : f.Value.Container.At[f.Value.Index]).ToArray();
            var found = new ConcurrentBag<string>();
            int step = 100, next = 0;
            var options = new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, Math.Min(16, Environment.ProcessorCount - 2)), CancellationToken = cancel };
            Parallel.For(0, options.MaxDegreeOfParallelism, options, worker =>
            {
                var open = new Dictionary<string, FileStream>();
                try
                {
                    for (int from; (from = Interlocked.Add(ref next, step) - step) < list.Length;)
                    {
                        cancel.ThrowIfCancellationRequested();
                        for (int i = from; i < Math.Min(list.Length, from + step); i++)
                            try
                            {
                                var place = list[i].Value;
                                FileStream stream;
                                if (!open.TryGetValue(place.Container.File, out stream)) open[place.Container.File] = stream = WarThunder.OpenShared(place.Container.File);
                                if (place.Container.Entries != null)
                                {
                                    var head = ParseOld(list[i].Key, Read(stream, place), null); if (head.Things.Any(t => t.Kind == "StaticMesh" || t.Kind == "SkeletalMesh") && !(mounted && TrainSimWorldFormat.Unpainted(list[i].Key, head.Names))) found.Add(list[i].Key);
                                    continue;
                                }
                                long size = place.Container.Size[place.Index];
                                var d = Read(stream, place.Container, place.Index, 0, Math.Min(size, place.Container.BlockSize));
                                bool newer = place.Container.New;
                                int row = BitConverter.ToInt32(d, newer ? 32 : 44), end = BitConverter.ToInt32(d, newer ? 36 : 48);
                                if (end > d.Length) d = Read(stream, place.Container, place.Index, 0, end);
                                for (; row + Row <= end; row += Row)
                                    if (kinds.Contains(BitConverter.ToUInt64(d, row + 32))) { found.Add(list[i].Key); break; }
                            }
                            catch (Exception e) { if (!Damaged(e) && !(e is IOException) && !(e is UnauthorizedAccessException)) throw; }
                    }
                }
                finally { foreach (var stream in open.Values) stream.Dispose(); }
            });
            return found.ToList();
        }

        // ---- Reading models ----

        public ModelData Load(ModelEntry entry, bool exportMaps = false)
        {
            var model = new ModelData();
            try { new Builder(this, model, exportMaps).Read(entry.Item); }
            catch (Exception e)
            {
                if (!Damaged(e)) throw;
                throw new ModelException("This model's file is damaged, or is a kind that Model Converter doesn't know.");
            }
            if (model.FaceCount == 0) throw new ModelException("There is nothing to show in this one: the game only uses it for effects, shadows or bumping into.");
            return model;
        }

        Dictionary<string, string> liveries;

        class Piece { public int Slot, First, Faces; }

        class Look { public Material Layers; public Func<int, Color> Dyed; public Picture Sheet; public double[] Repeat; public string Name, ImageName; public BitmapSource Image; public Color Color = Color.FromRgb(0xB4, 0xB8, 0xB6); public bool Transparent, Hidden; public readonly List<MaterialTexture> Maps = new List<MaterialTexture>(); }

        // A material: another one with some settings changed.
        class Material
        {
            public string Name, Master = "", Blend = "";
            public bool Old;   // from a .pak, or from Unreal Engine 5
            public bool New;   // from Unreal Engine 5
            public bool Latest;   // from 5.6
            public bool Trepang, Voidtrain, Garage;
            public SortedDictionary<int, Material> Layers = new SortedDictionary<int, Material>();   // what it's made of, from the bottom up
            public readonly List<string> Others = new List<string>();   // pictures that aren't settings
            public readonly Dictionary<string, string> Pictures = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            public readonly Dictionary<string, double[]> Colours = new Dictionary<string, double[]>(StringComparer.OrdinalIgnoreCase);
            public readonly Dictionary<string, double> Numbers = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            public readonly Dictionary<string, bool> Switches = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
            public readonly HashSet<string> Chosen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);   // the settings that were changed from what they first were
        }

        partial class Builder
        {
            int limit = 2048;
            string livery;    // the paint of the bus that is being read
            Values dyes;      // changes to the materials of what is being read
            Package dyer;
            readonly Unreal game;
            readonly ModelData model;
            readonly bool exportMaps;

            public Builder(Unreal game, ModelData model, bool exportMaps = false) { this.game = game; this.model = model; this.exportMaps = exportMaps; }

            public void Read(string path)
            {
                var package = game.Load(path);
                var thing = package == null ? null : package.Things.FirstOrDefault(t => t.Kind == "StaticMesh") ?? package.Things.FirstOrDefault(t => t.Kind == "SkeletalMesh");
                if (thing == null && package != null && Dressed.IsMatch(path)) { Dress(package); return; }
                if (thing == null && package != null && game.garage && Linked.IsMatch(path)) { Assemble(package); return; }
                if (thing == null) throw new InvalidDataException();
                if (thing.Kind == "StaticMesh") Solid(package, thing); else Skinned(package, thing);
            }

            // ---- People ----

            class Garment { public string Slot, Path; public Package Package; public Values Values, Changes; public Package From; }

            // A person or an outfit: a list of pieces, each with its own colours.
            void Dress(Package package)
            {
                limit = 1024;
                Reader r;
                var about = Start(package, package.Things.First(t => t.Kind == "CustomizableCharacterDefinition" || t.Kind == "GearAppearanceItemDefinition"), out r);
                var pairs = about.Pairs("CharacterItems").Concat(about.Pairs("OutfitItems"));
                var first = about.Pairs("Outfits").Select(o => o.Value).OfType<Values>().FirstOrDefault();
                if (first != null) pairs = pairs.Concat(first.Pairs("OutfitItems"));
                var worn = new List<Garment>();
                foreach (var pair in pairs)
                {
                    var item = pair.Value as Values;
                    string path = item == null ? null : game.Follow(package, item["CharacterPiece"]);
                    var piece = path == null ? null : game.Load(path);
                    var thing = piece == null ? null : piece.Things.FirstOrDefault(t => t.Kind == "CharacterPiece");
                    if (thing == null) continue;
                    worn.RemoveAll(w => w.Slot == pair.Key);
                    worn.Add(new Garment { Slot = pair.Key, Path = path, Package = piece, Values = Start(piece, thing, out r), Changes = item["MaterialParams"] as Values ?? item, From = package });
                }
                var pieces = new List<KeyValuePair<List<Part>, Dictionary<string, Matrix3D>>>();
                foreach (var one in worn)
                {
                    object mesh = one.Values["DefaultMesh"];
                    // Some pieces have another shape for under a robe or a hat, or none at all.
                    foreach (var other in one.Values.List("MeshOverrides").OfType<Values>())
                    {
                        var rules = other.List("Rules").OfType<Values>().ToList();
                        if (rules.Count == 0 || !rules.All(rule => Fits(rule, worn))) continue;
                        mesh = other["Mesh"];
                        break;
                    }
                    string path = game.Follow(one.Package, mesh);
                    if (path == null || path.IndexOf("neckstump", StringComparison.OrdinalIgnoreCase) >= 0) continue;   // only there for when a head is swapped
                    dyes = one.Changes;
                    dyer = one.From;
                    try
                    {
                        var shape = game.Load(path);
                        var thing = shape.Things.FirstOrDefault(t => t.Kind == "SkeletalMesh");
                        var before = new HashSet<Part>(model.Parts);
                        stands = new Dictionary<string, Matrix3D>();
                        if (thing != null) Skinned(shape, thing);
                        pieces.Add(new KeyValuePair<List<Part>, Dictionary<string, Matrix3D>>(model.Parts.Where(p => !before.Contains(p)).ToList(), stands));
                    }
                    catch (Exception e) { if (!Damaged(e)) throw; model.Missing++; }
                }
                // Hair, glasses and the like can be made around their own middle: they are put where the bone they hang on is in the body.
                var body = pieces.OrderByDescending(p => p.Value.Count).Select(p => p.Value).FirstOrDefault();
                foreach (var piece in pieces)
                {
                    if (piece.Value == body) continue;
                    string bone = piece.Value.Keys.FirstOrDefault(b => b.Equals("head", StringComparison.OrdinalIgnoreCase) && body.ContainsKey(b)) ?? piece.Value.Keys.LastOrDefault(body.ContainsKey);
                    if (bone == null) continue;
                    var from = piece.Value[bone];
                    var move = new Vector3D(body[bone].OffsetX - from.OffsetX, body[bone].OffsetY - from.OffsetY, body[bone].OffsetZ - from.OffsetZ);
                    if (move.Length < 0.3) continue;   // a different build, not a different place
                    foreach (var part in piece.Key) for (int i = 0; i < part.Points.Count; i++) part.Points[i] += move;   // they are already the right way up
                }
            }

            Dictionary<string, Matrix3D> stands;   // where the bones of the piece being read are

            void Stand(Reader r, string[] bones, int[] over, int poses)
            {
                var all = new Matrix3D[bones.Length];
                for (int i = 0; i < poses; i++)
                {
                    // The same swap of Y and Z as for the points turns a rotation the other way round.
                    double x = r.Float(), y = r.Float(), z = r.Float(), w = r.Float();
                    double tx = r.Float(), ty = r.Float(), tz = r.Float(), sx = r.Float(), sy = r.Float(), sz = r.Float();
                    if (i >= bones.Length) continue;
                    var m = Matrix3D.Identity;
                    m.Scale(new Vector3D(sx, sz, sy));
                    var turn = new Quaternion(-x, -z, -y, w);
                    if (turn.X != 0 || turn.Y != 0 || turn.Z != 0) { turn.Normalize(); m.Rotate(turn); }
                    m.Translate(new Vector3D(tx / 100, tz / 100, ty / 100));
                    all[i] = over[i] >= 0 && over[i] < i ? m * all[over[i]] : m;
                    stands[bones[i]] = all[i];
                }
            }

            static bool Fits(Values rule, List<Garment> worn)
            {
                string kind = rule.Text("RuleType").Replace(" ", ""), slot = kind == "RobeType" || kind == "Robe" ? "Robe" : kind == "HatType" || kind == "Hat" ? "Hat" : null;
                var other = slot == null ? null : worn.FirstOrDefault(w => w.Slot == slot);
                if (other == null) return false;
                bool same;
                if (kind.EndsWith("Type"))
                {
                    string has = other.Values.Text(kind), wanted = rule.Text(kind);
                    same = has == wanted || (has == "" && wanted.EndsWith("_A"));
                }
                else same = rule.Text("CharacterPiece").Split('/', '.').Last() == Path.GetFileNameWithoutExtension(other.Path);
                return same != rule.Text("Comparison").Contains("NOT");
            }

            // ---- Shapes ----

            void Solid(Package package, Thing thing)
            {
                Reader r;
                var values = Start(package, thing, out r);
                r.Skip(2);
                if (!r.Flag()) throw new InvalidDataException();
                r.Skip(8 + 16);
                r.Skip(4L * r.Int());   // sockets
                int levels = r.Int(), start = r.At;
                for (int level = 0; level < levels; level++)
                {
                    r.Skip(2);
                    var pieces = new Piece[Count(r.Int(), 4096)];
                    for (int i = 0; i < pieces.Length; i++)
                    {
                        pieces[i] = new Piece { Slot = r.Int(), First = r.Int(), Faces = r.Int() };
                        r.Skip(8);
                        for (int k = 0; k < (package.New ? 5 : 4); k++) r.Flag();
                    }
                    if (package.Latest) r.Skip(56);   // how large it is
                    r.Float();
                    bool gone = r.Flag(), here = r.Flag();
                    if (gone) continue;   // this version isn't in the game's files
                    var data = r;
                    if (!here)
                    {
                        var bulk = Bulk.Of(package, r);
                        var d = bulk.Size == 0 ? null : game.Read(package, bulk);
                        if (d == null) { r.Skip(88 + 12); continue; }
                        data = new Reader(d, 0, package.Names);
                    }
                    if (package.Latest && data.Flag()) throw new InvalidDataException();
                    data.Skip(2);
                    var points = new Points(data);
                    data.Skip(2);
                    int size, count;
                    int colours = data.Int(), colourCount = data.Int();
                    int paint = -1;
                    if (colourCount > 0) { paint = data.Block(out size, out count); if (size != 4 || count < points.Count) paint = -1; }
                    bool wide = data.Flag();
                    int at = data.Block(out size, out count);
                    var links = values.List("StaticMaterials").OfType<Values>().Select(m => new KeyValuePair<object, string>(m["MaterialInterface"], m.Text("MaterialSlotName"))).ToList();
                    if (package.New && here && Finer(package, thing, r, start, levels, pieces, links)) return;
                    Add(package, points, pieces, data.Data, at, size * count / (wide ? 4 : 2), wide ? 4 : 2, links, paint);
                    return;
                }
            }

            // Newer games have a finer version after the plain ones. False when there is none, or it can't be read.
            bool Finer(Package package, Thing thing, Reader r, int start, int levels, Piece[] pieces, List<KeyValuePair<object, string>> links)
            {
                Fine fine;
                try
                {
                    r = new Reader(package.Data, start, package.Names);
                    for (int level = 0; level < levels; level++)
                    {
                        r.Byte();
                        int left = r.Byte(), size, count, sections = Count(r.Int(), 4096);
                        r.Skip(40L * sections + 4);
                        bool gone = r.Flag(), here = r.Flag();
                        if (gone) continue;
                        if (!here) { r.Skip(4 + 88 + 12); continue; }
                        r.Skip(2 + 8);
                        r.Block(out size, out count);
                        r.Skip(2 + 16);
                        r.Block(out size, out count);
                        r.Block(out size, out count);
                        r.Skip(2 + 4);
                        if (r.Int() > 0) r.Block(out size, out count);
                        for (int i = 0; i < ((left & 4) != 0 ? 2 : 4); i++) { r.Flag(); r.Block(out size, out count); r.Flag(); }
                        if ((left & 8) == 0) r.Block(out size, out count);
                        for (int i = 0; i <= sections; i++) { r.Skip(4L * r.Int()); r.Skip(4L * r.Int()); r.Float(); }
                        r.Skip(12);
                    }
                    fine = Fine.Read(game, package, r);
                }
                catch (Exception e) { if (!Damaged(e)) throw; return false; }
                if (fine == null || fine.Count <= pieces.Sum(p => p.Faces)) return false;
                var corners = new List<int>();
                var finer = new List<Piece>();
                foreach (var one in fine.Faces)
                {
                    finer.Add(new Piece { Slot = one.Key, First = corners.Count, Faces = one.Value.Count / 3 });
                    corners.AddRange(one.Value);
                }
                var d = new byte[4 * corners.Count];
                Buffer.BlockCopy(corners.ToArray(), 0, d, 0, d.Length);
                Add(package, new Points(fine), finer, d, 0, corners.Count, 4, links);
                return true;
            }

            static int Count(int n, int most) { if (n < 0 || n > most) throw new InvalidDataException(); return n; }

            void Skinned(Package package, Thing thing)
            {
                Reader r;
                var values = Start(package, thing, out r);
                r.Skip(2 + (package.New ? 56 : 28));
                var links = new List<KeyValuePair<object, string>>();
                for (int i = Count(r.Int(), 4096); i > 0; i--) { object link = new Link { Index = r.Int() }; links.Add(new KeyValuePair<object, string>(link, r.Name())); r.Skip(package.Latest ? 32 : 28); }
                var bones = new string[Count(r.Int(), 65536)];
                var over = new int[bones.Length];
                for (int i = 0; i < bones.Length; i++) { bones[i] = r.Name(); over[i] = r.Int(); }
                int poses = Count(r.Int(), 65536);
                if (stands == null) r.Skip((package.New ? 80L : 40L) * poses); else Stand(r, bones, over, poses);
                r.Skip(12L * r.Int());
                if (!r.Flag()) throw new InvalidDataException();
                int levels = r.Int();
                var about = values.List("LODInfo").OfType<Values>().ToList();
                for (int level = 0; level < levels; level++)
                {
                    r.Skip(2);
                    bool gone = r.Flag(), here = r.Flag();
                    r.Skip(2L * r.Int());
                    if (gone) continue;
                    var swaps = level < about.Count ? about[level].List("LODMaterialMap") : new List<object>();
                    var pieces = new List<Piece>();
                    for (int i = 0, n = Count(r.Int(), 4096); i < n; i++)
                    {
                        r.Byte();
                        bool fewer = (r.Byte() & 1) != 0 && package.Latest;
                        var piece = new Piece { Slot = r.Short(), First = r.Int(), Faces = r.Int() };
                        r.Flag(); r.Byte(); r.Flag(); if (package.Homes == null) r.Flag(); r.Int();
                        if (package.New) for (int k = r.Int(); k > 0; k--) r.Skip(64L * r.Int());
                        else r.Skip(64L * r.Int());   // cloth
                        r.Skip(2L * r.Int());
                        r.Skip(4 + 4 + 2 + 20);
                        if (!fewer) { r.Skip(4L * r.Int()); r.Skip(8L * r.Int()); }
                        if (i < swaps.Count && swaps[i] is double && (double)swaps[i] >= 0) piece.Slot = (int)(double)swaps[i];
                        if (!r.Flag()) pieces.Add(piece);
                    }
                    r.Skip(2L * r.Int());
                    r.Int();
                    var data = r;
                    if (!here)
                    {
                        var bulk = Bulk.Of(package, r);
                        var d = game.Read(package, bulk);
                        if (d == null) throw new InvalidDataException();
                        data = new Reader(d, 0, package.Names);
                    }
                    data.Skip(2);
                    int step = data.Byte(), size, count;
                    int at = data.Block(out size, out count);
                    Add(package, new Points(data), pieces, data.Data, at, size * count / step, step, links);
                    return;
                }
            }

            // Where the points, normals and picture positions are.
            class Points
            {
                readonly byte[] d;
                readonly int at, count, turns, turnSize, maps, mapSize, mapCount;
                public int Count { get { return count; } }
                readonly Fine fine;

                public bool Painted { get { return fine != null && fine.Paints.Count > 0; } }
                public int Paint(int i) { return fine.Paints[i]; }

                public Points(Fine fine) { this.fine = fine; count = fine.Places.Count; }

                public Points(Reader r)
                {
                    int size, n;
                    d = r.Data;
                    r.Skip(8);
                    at = r.Block(out size, out count);
                    if (size != 12) throw new InvalidDataException();
                    r.Skip(2);
                    mapCount = r.Int();
                    r.Int();
                    r.Flag(); r.Flag();
                    turns = r.Block(out turnSize, out n);
                    turnSize /= turnSize == 8 || turnSize == 16 ? 1 : int.MaxValue;
                    if (n < count) turnSize = 0;
                    maps = r.Block(out mapSize, out n);
                    if (mapCount < 1 || n < (long)count * mapCount) mapSize = 0;
                }

                // Unreal measures in centimetres, with Z up and Y to the other side.
                public Point3D Point(int i)
                {
                    if (fine != null) return fine.Places[i];
                    int p = at + 12 * i;
                    return new Point3D(BitConverter.ToSingle(d, p) / 100, BitConverter.ToSingle(d, p + 8) / 100, BitConverter.ToSingle(d, p + 4) / 100);
                }

                public Vector3D Normal(int i)
                {
                    if (fine != null) return fine.Turns[i];
                    if (turnSize == 0) return new Vector3D();
                    int p = turns + turnSize * i + turnSize / 2;
                    var v = turnSize == 8 ? new Vector3D((sbyte)d[p], (sbyte)d[p + 2], (sbyte)d[p + 1]) : new Vector3D(BitConverter.ToInt16(d, p), BitConverter.ToInt16(d, p + 4), BitConverter.ToInt16(d, p + 2));
                    if (v.Length > 0) v.Normalize();
                    return v;
                }

                public Point Uv(int i, int map = 0)
                {
                    if (fine != null) return fine.Uvs[i];
                    if (mapSize == 0) return new Point();
                    int p = maps + (i * mapCount + Math.Min(map, mapCount - 1)) * mapSize;
                    return mapSize == 4 ? new Point(Half(d, p), Half(d, p + 2)) : new Point(BitConverter.ToSingle(d, p), BitConverter.ToSingle(d, p + 4));
                }
            }

            internal static double Half(byte[] d, int at)
            {
                int v = BitConverter.ToUInt16(d, at), power = v >> 10 & 31, rest = v & 1023;
                double size = power == 0 ? rest * Math.Pow(2, -24) : power == 31 ? 0 : (1 + rest / 1024.0) * Math.Pow(2, power - 15);
                return (v & 0x8000) != 0 ? -size : size;
            }

            void Add(Package package, Points points, IEnumerable<Piece> pieces, byte[] d, int at, int corners, int step, List<KeyValuePair<object, string>> links, int paint = -1)
            {
                var looks = new Dictionary<string, Look>();
                if (package.New) pieces = pieces.Where(p => p.Slot < 0 || p.Slot >= links.Count || !Regex.IsMatch(links[p.Slot].Value ?? "", "Eyes?_?(\\w+_)?AO|^AO$")).ToList();   // the shadow round the eyes
                var wanted = new List<KeyValuePair<Look, string>>();
                var parts = new Dictionary<Look, Part>();
                var places = new Dictionary<Look, Dictionary<int, int>>();
                var squares = new Dictionary<Look, List<int>>();
                foreach (var piece in pieces)
                {
                    if (piece.Faces == 0) continue;
                    if (piece.First < 0 || piece.Faces < 0 || piece.First + 3L * piece.Faces > corners) throw new InvalidDataException();
                    string path = piece.Slot >= 0 && piece.Slot < links.Count ? game.Follow(package, links[piece.Slot].Key) ?? (package.New ? game.Material5(links[piece.Slot].Value) : null) : null;
                    if ((game.trepang || game.voidtrain || game.garage) && piece.Slot >= 0 && piece.Slot < links.Count && (path == null || path.Contains("/WorldGridMaterial."))) path = game.Placed(package, piece.Slot, links[piece.Slot].Value) ?? path;
                    string key = path ?? "slot " + piece.Slot;
                    Look look;
                    if (!looks.TryGetValue(key, out look))
                    {
                        string name = path != null ? Path.GetFileNameWithoutExtension(path) : piece.Slot >= 0 && piece.Slot < links.Count ? links[piece.Slot].Value : "plain";
                        looks[key] = look = new Look { Name = Regex.Replace(name, @"[^\w\-]+", "_") };
                        if (path != null) wanted.Add(new KeyValuePair<Look, string>(look, path));
                        if (game.trepang && (path == null || path.Contains("/WorldGridMaterial.")) && Regex.IsMatch(Path.GetFileName(package.Path) + " " + (piece.Slot >= 0 && piece.Slot < links.Count ? links[piece.Slot].Value : ""), "glass", RegexOptions.IgnoreCase)) { look.Color = Color.FromArgb(90, 0x9C, 0xB0, 0xB4); look.Transparent = true; }
                        parts[look] = new Part { Material = look.Name };
                        for (int i = 2; model.Parts.Any(p => p.Material == parts[look].Material); i++) parts[look].Material = look.Name + "_" + i;
                        model.Parts.Add(parts[look]);
                        places[look] = new Dictionary<int, int>();
                        squares[look] = new List<int>();
                    }
                    var part = parts[look];
                    var placed = places[look];
                    var square = squares[look];
                    Func<int, int> corner = i =>
                    {
                        int v = step == 2 ? BitConverter.ToUInt16(d, at + 2 * i) : BitConverter.ToInt32(d, at + 4 * i), n;
                        if (v < 0 || v >= points.Count) throw new InvalidDataException();
                        if (placed.TryGetValue(v, out n)) return n;
                        part.Points.Add(points.Point(v));
                        part.Normals.Add(points.Normal(v));
                        part.Uvs.Add(points.Uv(v));
                        if (package.Late) { if (paint >= 0 || points.Painted) square.Add(paint >= 0 ? BitConverter.ToInt32(d, paint + 4 * v) & 0xFFFFFF : points.Paint(v)); }
                        else if (paint >= 0) square.Add(Square(d[paint + 4 * v + 2]) + 8 * Square(d[paint + 4 * v + 1]));
                        return placed[v] = part.Points.Count - 1;
                    };
                    for (int i = piece.First; i < piece.First + 3 * piece.Faces; i += 3)
                    {
                        int a = corner(i), b = corner(i + 1), c = corner(i + 2);
                        if (a != b && b != c && a != c) part.Faces.Add(new[] { a, b, c });
                    }
                }
                livery = package.Latest ? Livery(package.Path) : null;
                Parallel.ForEach(wanted, new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, Math.Min(8, Environment.ProcessorCount - 1)) }, w =>
                {
                    try
                    {
                        if (package.Homes != null && Regex.IsMatch(package.Path, "/Skin/(Fem|M)ale/_Shared/")) { w.Key.Color = Color.FromRgb(0xD2, 0xA0, 0x84); return; }
                        string own = package.Homes != null && w.Value.Contains("ModularNpc_Debug") ? Own(package) : null;
                        if (own == null)
                        {
                            Paint(w.Value, w.Key);
                            if (exportMaps && !w.Key.Hidden) MoreTextures(w.Value, w.Key);
                            return;
                        }
                        bool alpha;
                        var picture = game.Texture(own, limit, out alpha);
                        if (picture == null) return;
                        for (int i = 3; i < picture.Pixels.Length; i += 4) picture.Pixels[i] = 255;
                        if (own.Contains("/Hair/"))
                        {
                            // The red of the picture beside it is the outline of the hairs. The game colours hair as it runs; brown stands in for that.
                            string beside = own.Substring(0, own.Length - "_D.uasset".Length), outline = new[] { beside + "_ARM.uasset", Regex.Replace(beside, @"_\d+$", "") + "_ARM.uasset" }.FirstOrDefault(game.files.ContainsKey);
                            bool unused;
                            var shape = outline == null ? null : game.Texture(outline, limit, out unused);
                            for (int i = 0; i < picture.Pixels.Length; i += 4)
                            {
                                if (shape != null) picture.Pixels[i + 3] = (byte)Math.Min(255, shape.Pixels[Same(picture, shape, i / 4) + 2] * 3 / 2);
                                Brown(picture.Pixels, i);
                            }
                            w.Key.Transparent = shape != null;
                        }
                        // The eyelashes are in one corner of the face picture, on a black backing that the game leaves out.
                        if (Regex.IsMatch(own, "/T_[^/]*_Head[^/]*_D\\.uasset$"))
                            for (int y = picture.Height / 2; y < picture.Height * 5 / 8; y++)
                                for (int x = picture.Width * 7 / 8; x < picture.Width; x++)
                                    if (picture.Pixels[(y * picture.Width + x) * 4 + 2] < 28) { picture.Pixels[(y * picture.Width + x) * 4 + 3] = 0; w.Key.Transparent = true; }
                        w.Key.ImageName = Path.GetFileNameWithoutExtension(own);
                        w.Key.Image = Images.Make(picture.Width, picture.Height, picture.Pixels);
                    }
                    catch (Exception e) { if (!Damaged(e) && !(e is IOException)) throw; }
                });
                foreach (var pair in parts)
                {
                    pair.Value.Image = pair.Key.Image;
                    pair.Value.ImageName = pair.Key.Image == null ? null : pair.Key.ImageName;
                    pair.Value.TextureMaps.AddRange(pair.Key.Maps);
                    pair.Value.Color = pair.Key.Color;
                    pair.Value.Transparent = pair.Key.Transparent;
                    var turn = pair.Key.Repeat; double[] squared;
                    if (pair.Key.ImageName != null && game.squares.TryGetValue(pair.Key.ImageName, out squared)) turn = squared;
                    if (turn != null && pair.Key.Image != null) for (int i = 0; i < pair.Value.Uvs.Count; i++) { var uv = pair.Value.Uvs[i]; pair.Value.Uvs[i] = new Point(uv.X * turn[0] + turn[2], uv.Y * turn[1] + turn[3]); }
                    if (pair.Key.Hidden) model.Parts.Remove(pair.Value);
                    if (pair.Key.Dyed != null && !pair.Key.Hidden) Shades(pair.Value, pair.Key, squares[pair.Key]);
                    if (pair.Key.Layers != null) Layered(pair.Value, pair.Key, squares[pair.Key]);
                    if (pair.Key.Sheet != null) Split(pair.Value, pair.Key, squares[pair.Key]);
                }
                model.Parts.RemoveAll(p => p.Faces.Count == 0);
            }

            static int Square(int colour) { return Math.Min(7, (int)Math.Round(colour / 25.3)); }

            // Buildings in Fernbus Simulator have up to four pictures: the colour painted on each point says which one goes there.
            void Layered(Part whole, Look look, List<int> paints)
            {
                var m = look.Layers;
                var names = new[] { "Black", "Red", "Green", "Blue" };
                Func<int, int[], int> where = (shift, face) => face.Sum(v => paints[v] >> shift & 255);
                var groups = whole.Faces.GroupBy(f => paints.Count != whole.Points.Count ? 0 : where(0, f) > 382 ? 3 : where(8, f) > 382 ? 2 : where(16, f) > 382 ? 1 : 0).OrderBy(g => g.Key).ToList();
                model.Parts.Remove(whole);
                foreach (var group in groups)
                {
                    string layer = names[group.Key] + " Channel Base";
                    var tint = Colour(m, layer + " Color") ?? new[] { 1.0, 1, 1, 1 };
                    var part = new Part { Material = groups.Count == 1 ? whole.Material : whole.Material + "_" + names[group.Key], Color = Shown(tint) };
                    string path = Picture(m, layer);
                    bool unused;
                    Picture picture = null;
                    try { picture = path == null || Filler.IsMatch(path) ? null : game.Texture(path, limit, out unused); }
                    catch (Exception e) { if (!Damaged(e) && !(e is IOException)) throw; }
                    if (picture != null)
                    {
                        var p = picture.Pixels;
                        var rows = tint.Take(3).Select(v => Enumerable.Range(0, 256).Select(i => Byte(Screen(Light(i / 255.0) * v))).ToArray()).ToArray();
                        for (int i = 0; i < p.Length; i += 4) { p[i] = rows[2][p[i]]; p[i + 1] = rows[1][p[i + 1]]; p[i + 2] = rows[0][p[i + 2]]; p[i + 3] = 255; }
                        part.Image = Images.Make(picture.Width, picture.Height, p);
                        part.ImageName = Path.GetFileNameWithoutExtension(path) + (tint.Take(3).Any(v => Math.Abs(v - 1) > 0.02) ? Number(tint) : "");
                    }
                    var moved = new Dictionary<int, int>();
                    foreach (var face in group)
                        part.Faces.Add(face.Select(v =>
                        {
                            int n;
                            if (moved.TryGetValue(v, out n)) return n;
                            part.Points.Add(whole.Points[v]); part.Normals.Add(whole.Normals[v]); part.Uvs.Add(whole.Uvs[v]);
                            return moved[v] = part.Points.Count - 1;
                        }).ToArray());
                    model.Parts.Add(part);
                }
            }

            // Vehicles in Firefighting Simulator are painted point by point, in a few plain colours: each becomes a part of its own.
            void Shades(Part whole, Look look, List<int> paints)
            {
                if (paints.Count != whole.Points.Count) { whole.Color = look.Dyed(0xFFFFFF); return; }
                var shades = paints.Distinct().ToDictionary(p => p, look.Dyed);
                var most = whole.Faces.GroupBy(f => shades[paints[f[0]]]).OrderByDescending(g => g.Count()).Select(g => g.Key).ToList();
                var kept = new List<Color>();
                Func<Color, Color, int> far = (a, b) => Math.Abs(a.R - b.R) + Math.Abs(a.G - b.G) + Math.Abs(a.B - b.B);
                foreach (var one in most) if (kept.Count < 12 && kept.All(k => far(k, one) > 24)) kept.Add(one);
                var near = most.ToDictionary(c => c, c => kept.OrderBy(k => far(k, c)).First());
                if (kept.Count == 1 && whole.Image == null) { whole.Color = kept[0]; return; }
                model.Parts.Remove(whole);
                foreach (var group in whole.Faces.GroupBy(f => near[shades[paints[f[0]]]]).OrderByDescending(g => g.Count()))
                {
                    var c = group.Key;
                    string name = c.R.ToString("X2") + c.G.ToString("X2") + c.B.ToString("X2");
                    var part = new Part { Material = whole.Material + "_" + name, Color = c, Transparent = whole.Transparent };
                    if (whole.Image != null)
                    {
                        part.Image = Tinted(whole.Image, c);
                        part.ImageName = whole.ImageName + "_" + name;
                    }
                    var moved = new Dictionary<int, int>();
                    foreach (var face in group)
                        part.Faces.Add(face.Select(v =>
                        {
                            int n;
                            if (moved.TryGetValue(v, out n)) return n;
                            part.Points.Add(whole.Points[v]); part.Normals.Add(whole.Normals[v]); part.Uvs.Add(whole.Uvs[v]);
                            return moved[v] = part.Points.Count - 1;
                        }).ToArray());
                    model.Parts.Add(part);
                }
            }

            static BitmapSource Tinted(BitmapSource image, Color by)
            {
                var p = new byte[image.PixelWidth * image.PixelHeight * 4];
                new FormatConvertedBitmap(image, PixelFormats.Bgra32, null, 0).CopyPixels(p, image.PixelWidth * 4, 0);
                var rows = new[] { by.B, by.G, by.R }.Select(c => Enumerable.Range(0, 256).Select(i => Byte(Screen(Light(i / 255.0) * Light(c / 255.0)))).ToArray()).ToArray();
                for (int i = 0; i < p.Length; i += 4) for (int c = 0; c < 3; c++) p[i + c] = rows[c][p[i + c]];
                return Images.Make(image.PixelWidth, image.PixelHeight, p);
            }

            // Bus Simulator 21 and Tram Simulator keep 64 surfaces in one picture, and the colour of each point says which of them to repeat there.
            void Split(Part whole, Look look, List<int> squares)
            {
                model.Parts.Remove(whole);
                int size = look.Sheet.Width / 8;
                if (squares.Count != whole.Points.Count || size < 1 || look.Sheet.Height != look.Sheet.Width)
                {
                    whole.Image = null; whole.ImageName = null; whole.Color = Color.FromRgb(0xB4, 0xB8, 0xB6);
                    model.Parts.Add(whole);
                    return;
                }
                foreach (var group in whole.Faces.GroupBy(f => squares[f[0]]).OrderBy(g => g.Key))
                {
                    var p = new byte[size * size * 4];
                    for (int y = 0; y < size; y++) Buffer.BlockCopy(look.Sheet.Pixels, ((group.Key / 8 * size + y) * look.Sheet.Width + group.Key % 8 * size) * 4, p, y * size * 4, size * 4);
                    bool clear = false;
                    for (int i = 3; i < p.Length && !clear; i += 4) clear = p[i] < 250;
                    var part = new Part { Material = whole.Material + "_" + (group.Key + 1), Image = Images.Make(size, size, p), ImageName = look.ImageName + "_" + (group.Key + 1), Color = whole.Color, Transparent = clear };
                    var moved = new Dictionary<int, int>();
                    foreach (var face in group)
                        part.Faces.Add(face.Select(v =>
                        {
                            int n;
                            if (moved.TryGetValue(v, out n)) return n;
                            part.Points.Add(whole.Points[v]); part.Normals.Add(whole.Normals[v]); part.Uvs.Add(whole.Uvs[v]);
                            return moved[v] = part.Points.Count - 1;
                        }).ToArray());
                    model.Parts.Add(part);
                }
            }

            // People in Police Simulator are given their pictures while the game runs. The right one is named by the piece, or is beside it.
            string Own(Package package)
            {
                var skin = new Regex(@"/T_(?!ModularNpc)[^/]*_D\.uasset$", RegexOptions.IgnoreCase);
                foreach (var home in package.Homes) { string path; if (game.called.TryGetValue(home, out path) && skin.IsMatch(path)) return path; }
                string folder = package.Path.Substring(0, package.Path.LastIndexOf('/') + 1), up = folder.Substring(0, folder.TrimEnd('/').LastIndexOf('/') + 1);
                return Path.GetFileName(package.Path).Contains("Head") || !game.files.Keys.Any(k => k.StartsWith(up) && k.LastIndexOf('/') == up.Length - 1 && skin.IsMatch(k))
                    ? game.files.Keys.Where(k => k.StartsWith(folder) && skin.IsMatch(k)).OrderBy(k => k.Length).ThenBy(k => k, StringComparer.Ordinal).FirstOrDefault()
                    : game.files.Keys.First(k => k.StartsWith(up) && k.LastIndexOf('/') == up.Length - 1 && skin.IsMatch(k));
            }

            // ---- Materials ----

            Material Open(string path, int depth)
            {
                var package = path == null || depth > 12 ? null : game.Load(path);
                var thing = package == null ? null : package.Things.Where(t => t.Kind.StartsWith("Material")).OrderByDescending(t => t.Kind == "Material" || t.Kind.StartsWith("MaterialInstance")).ThenByDescending(t => t.Size).FirstOrDefault();
                if (thing == null) return null;
                Reader unused;
                var values = package.New ? Start5(package, thing, out unused) : new Reader(package.Data, thing.At, package.Names).Object();
                Material m;
                if (thing.Kind == "Material")
                {
                    m = new Material { Master = thing.Name, Blend = values.Text("BlendMode") };
                    var stock = values.Sub("CachedExpressionData").Sub("Parameters");
                    m.New = package.New; m.Latest = package.Latest;
                    m.Old = package.Homes != null || package.New; m.Trepang = game.trepang; m.Voidtrain = game.voidtrain; m.Garage = game.garage;
                    m.Others.AddRange(values.Sub("CachedExpressionData").List("ReferencedTextures").Select(v => game.Follow(package, v)).Where(v => v != null));
                    Defaults(stock, "RuntimeEntries", "ScalarValues", (n, v) => { var to = Of(m, n); if (to != null && v is double) to.Numbers[n.Text("Name")] = (double)v; });
                    Defaults(stock, "RuntimeEntries#1", "VectorValues", (n, v) => { var to = Of(m, n); if (to != null && v is double[]) to.Colours[n.Text("Name")] = (double[])v; });
                    Defaults(stock, "RuntimeEntries#2", "TextureValues", (n, v) => { var to = Of(m, n); if (to != null) to.Pictures[n.Text("Name")] = game.Follow(package, v) ?? ""; });
                }
                else
                {
                    var parent = values["Parent"];
                    m = (parent == null ? null : Open(game.Follow(package, parent), depth + 1)) ?? new Material();
                    var stock = values.Sub("CachedExpressionData").Sub("Parameters");
                    if (stock.List("TextureValues").Count > 0) m.Layers.Clear();
                    Defaults(stock, "RuntimeEntries", "ScalarValues", (n, v) => { var to = Of(m, n); if (to != null && to != m && v is double) to.Numbers[n.Text("Name")] = (double)v; });
                    Defaults(stock, "RuntimeEntries#1", "VectorValues", (n, v) => { var to = Of(m, n); if (to != null && to != m && v is double[]) to.Colours[n.Text("Name")] = (double[])v; });
                    Defaults(stock, "RuntimeEntries#2", "TextureValues", (n, v) => { var to = Of(m, n); if (to != null && to != m) to.Pictures[n.Text("Name")] = game.Follow(package, v) ?? ""; });
                    foreach (var v in values.List("ScalarParameterValues").OfType<Values>()) { var to = Of(m, v.Sub("ParameterInfo")); if (to != null) to.Numbers[Named(v)] = v.Number("ParameterValue"); }
                    foreach (var v in values.List("VectorParameterValues").OfType<Values>()) { var to = Of(m, v.Sub("ParameterInfo")); if (to != null && v["ParameterValue"] is double[]) { to.Colours[Named(v)] = (double[])v["ParameterValue"]; to.Chosen.Add(Named(v)); } }
                    foreach (var v in values.List("TextureParameterValues").OfType<Values>()) { var to = Of(m, v.Sub("ParameterInfo")); if (to != null) { to.Pictures[Named(v)] = game.Follow(package, v["ParameterValue"]) ?? ""; to.Chosen.Add(Named(v)); } }
                    foreach (var v in values.List("Switches").OfType<Values>()) if (Of(m, v.Sub("ParameterInfo")) == m) m.Switches[Named(v)] = v.Number("Value") != 0;
                    var over = values.Sub("BasePropertyOverrides");
                    if (over["BlendMode"] != null) m.Blend = over.Text("BlendMode");
                }
                m.Name = Path.GetFileNameWithoutExtension(path);
                if (depth == 0 && m.Layers.Count > 0) Lowest(m);
                return m;
            }

            // The material itself, or the layer that a setting is for.
            static Material Of(Material m, Values info)
            {
                if (!(info["Layer"] is double)) return m;
                int layer = (int)info.Number("Layer");
                if (layer < 0) return null;
                Material one;
                if (!m.Layers.TryGetValue(layer, out one)) m.Layers[layer] = one = new Material();
                return one;
            }

            // How layers are mixed is painted on in the game's places, so a shape gets the lowest one that has a picture.
            static void Lowest(Material m)
            {
                foreach (var layer in m.Layers.Values)
                {
                    string path = new[] { "Albedo", "VT Albedo", "BaseColor", "Base Color", "Diffuse" }.Select(n => Picture(layer, n)).FirstOrDefault(v => v != null && !Blank.IsMatch(v));
                    if (path == null) continue;
                    foreach (var v in layer.Numbers) m.Numbers[v.Key] = v.Value;
                    foreach (var v in layer.Colours) m.Colours[v.Key] = v.Value;
                    foreach (var v in layer.Pictures) m.Pictures[v.Key] = v.Value;
                    m.Chosen.Clear();
                    m.Chosen.UnionWith(layer.Chosen);
                    m.Pictures["Albedo"] = path;
                    m.Chosen.Add("Albedo");
                    var tint = Colour(layer, "Albedo Tint");
                    if (tint != null) { m.Colours["Color Tint"] = tint; m.Chosen.Add("Color Tint"); }
                    return;
                }
            }

            static string Named(Values v) { return v.Sub("ParameterInfo").Text("Name"); }

            static void Defaults(Values stock, string entry, string list, Action<Values, object> each)
            {
                var names = stock.Sub(entry).List("ParameterInfos");
                var values = stock.List(list);
                for (int i = 0; i < Math.Min(names.Count, values.Count); i++) if (names[i] is Values) each((Values)names[i], values[i]);
            }

            // Stand-ins that say nothing about how the thing looks.
            static readonly Regex Blank = new Regex(@"/Engine/|/BaseTextures/|/T_(Default(?!Mat_\d)|Blank)|/T_Fill_|/Default|/(vt|t)_PlaceHolder|/T_(White|Black)\.|/gridv2\.", RegexOptions.IgnoreCase);
            static readonly Regex Leftover = new Regex(@"/Engine/|/BaseTextures/|/T_(Default|Blank)|/T_Fill_|/Default|MasterTextures_DoNotModify|BubblyFoam|/VFX/", RegexOptions.IgnoreCase);
            static readonly string[] Usual = { "skin diffuse", "diffuse color map", "eye ball diffuse", "albedo_base", "object diffuse", "statue diffuse", "diffuse with alpha", "d_with alpha texture",  "diffuse map", "base_color", "base color", "basecolor", "base color map", "diffuse", "difuse", "diffusetexture", "diffuse texture", "albedo", "color map", "color", "diffuse a", "diffuse map a", "base diffuse", "colormap", "bc" };
            static readonly Regex Likely = new Regex(@"dif+use|albedo|colou?r|_d$|^d$", RegexOptions.IgnoreCase);
            static readonly Regex Unlikely = new Regex(@"detail|moss|snow|swatch|mask|tint|noise|grass|ramp|lut|normal|mro|sro|rough|distort|emiss|curve|gradient|puddle|dirt|dust|decay|wet|gore|burnt", RegexOptions.IgnoreCase);
            static readonly Regex Ending = new Regex(@"_(d|diffuse|dif|bc|basecolor|albedo|color|c|ca)(_png)?\.uasset$", RegexOptions.IgnoreCase);

            // Fernbus Simulator's materials share pictures of snow, rain and dirt that lie over the real one, and fillers that stand for nothing.
            static readonly Regex OverPicture = new Regex(@"snow|rain(?!bow)|drops_|MuddySand|universal_\d|T_Linear_Color|T_Base\.|T_Color\.|T_Normal\.|4x4|gr[ae]y_?scale|grunge|noise|glow_?ma|Imperfections|Debug_|T_Infil1|dirt|moss|dust|crack|default(?!_D\.)|DebugNumber|FlipBook|BlendFunc|cube_?map|T_mask|T_White|T_Black|/White\.|/Black\.|UV_test|variation|DecalLeaves|curtain_", RegexOptions.IgnoreCase);
            static readonly Regex OverSetting = new Regex(@"snow|rain|moss|dirt|dust|socket|puddle|water|detail|strip|crack|wet|night|emis|tint|mask|light|curtain|normal|channel|subsurface|fresnel|glass|frame|roughness|metal(?!lic color)", RegexOptions.IgnoreCase);
            static readonly Regex Broad = new Regex(@"_(d|diffuse|diff|dif|bc|bcr|base_?colou?r|albedo|alb|colou?r|c|ca)(_\d+)?(_png)?\.uasset$|/(ALB|DIFF?)_", RegexOptions.IgnoreCase);
            static readonly string[] Own5 = { "basetexture", "base textur", "base texture", "alb", "base", "diff", "facade texture", "building tex", "interior texture", "texture" };

            static readonly Regex Filler = new Regex(@"/Engine/|/(T_Base|T_Color|T_Normal|T_Linear_Color|T_Black\w*|T_White\w*|T_GrayScale\w*|T_4x4|T_Alpha_4x4|Black|White|Clear|DefaultTexture|DefaultDiffuse)\.", RegexOptions.IgnoreCase);

            static bool Laid(Material m, Regex over, string what)
            {
                foreach (Match one in over.Matches(what)) if ((m.Name + m.Master).IndexOf(one.Value.Trim('/', '.', '_'), StringComparison.OrdinalIgnoreCase) < 0) return true;
                return false;
            }

            static IEnumerable<string> Words(string name) { return Regex.Matches(name, "[A-Z]?[a-z]{2,}|[A-Z]{2,}|[0-9]+").Cast<Match>().Select(v => v.Value.ToLowerInvariant().TrimStart('0')).Where(v => v != "" && v != "inst" && v != "uasset").Distinct(); }

            static KeyValuePair<string, string> Colour5(Material m)
            {
                var some = m.Pictures.Where(p => p.Value != "" && !Laid(m, OverPicture, Path.GetFileName(p.Value).Insert(0, "/")) && !Laid(m, OverSetting, p.Key) && !Other.IsMatch(p.Value.Replace("_M.uasset", ".uasset"))).OrderBy(p => p.Key, StringComparer.Ordinal).ToList();
                foreach (bool chosen in new[] { true, false })
                {
                    var now = some.Where(p => m.Chosen.Contains(p.Key) == chosen).ToList();
                    foreach (var name in Usual.Concat(Own5))
                    {
                        var one = m.Pictures.FirstOrDefault(p => p.Key.Equals(name, StringComparison.OrdinalIgnoreCase) && m.Chosen.Contains(p.Key) == chosen && p.Value != "" && !Filler.IsMatch(p.Value));
                        if (one.Value != null) return one;
                    }
                    foreach (var test in new Func<KeyValuePair<string, string>, bool>[] { p => Likely.IsMatch(p.Key) && Broad.IsMatch(p.Value), p => Broad.IsMatch(p.Value), p => Likely.IsMatch(p.Key) })
                    {
                        var one = now.FirstOrDefault(test);
                        if (one.Value != null) return one;
                    }
                }
                if (m.Blend == "BLEND_Masked" && m.Pictures.Any(p => m.Chosen.Contains(p.Key) && p.Value != "" && p.Key.IndexOf("mask", StringComparison.OrdinalIgnoreCase) >= 0 && !Filler.IsMatch(p.Value))) return new KeyValuePair<string, string>("", null);
                // Pictures that aren't settings: the one named like the material, or with a picture of its bumps beside it.
                var words = new HashSet<string>(Words(m.Name).Concat(Words(m.Master)));
                var rest = m.Others.Where(o => !o.Contains("/Engine/") && !Laid(m, OverPicture, Path.GetFileName(o).Insert(0, "/")) && !Other.IsMatch(o) && !Regex.IsMatch(o, "_(normal|orm|roughness|rough|metallic|occlusion\\w*|ambient|rsa|nrm|e|id|o|h|height|opacity|alpha|mero|norm|height\\d*|mask|masks)\\.uasset$|(?<!M-)normal|mask_|_N_", RegexOptions.IgnoreCase)).Distinct().ToList();
                var best = rest.Select(o =>
                {
                    string name = Path.GetFileNameWithoutExtension(o), bare = Regex.Replace(name, "_(D|BC|BaseColor|Base_Color|Albedo|DIFF?)$", "", RegexOptions.IgnoreCase);
                    return new { Path = o, Score = 2 * Words(name).Count(words.Contains) + (Broad.IsMatch(o) ? 3 : 0) + (m.Others.Any(b => b != o && Path.GetFileName(b).StartsWith(bare + "_", StringComparison.OrdinalIgnoreCase)) ? 2 : 0) };
                }).OrderByDescending(o => Words(Path.GetFileNameWithoutExtension(o.Path)).Any(words.Contains)).ThenByDescending(o => o.Score).FirstOrDefault();
                bool named = best != null && Words(Path.GetFileNameWithoutExtension(best.Path)).Any(words.Contains);
                return new KeyValuePair<string, string>("", best != null && (named || (m.Others.Count <= 8 && (best.Score > 0 || rest.Count == 1))) ? best.Path : null);
            }

            // Buses are kept with a map of where the player's own colours go. The paint the game gives each of them first is in another folder, named after the bus.
            string Livery(string path)
            {
                const string inside = "/Repaints/FBS/Default/";
                var own = Regex.Match(path, "/Vehicles/([^/]+)/(?:.*/)?([^/]+)\\.uasset$");
                if (!own.Success) return null;
                if (game.liveries == null)
                    game.liveries = game.files.Keys.Where(f => f.Contains(inside) && f.EndsWith(".uasset", StringComparison.OrdinalIgnoreCase) && !Regex.IsMatch(f, "RepaintInfo|Windows", RegexOptions.IgnoreCase))
                        .GroupBy(f => Regex.Match(f, "/Vehicles/([^/]+)/").Groups[1].Value).Where(f => f.Key != "" && f.Count() == 1).ToDictionary(f => f.Key, f => f.First());
                string found;
                if (game.liveries.TryGetValue(own.Groups[1].Value, out found)) return found;
                Func<string, List<string>> numbers = v => Regex.Matches(v, "[0-9]+").Cast<Match>().Select(n => n.Value).ToList();
                var has = numbers(own.Groups[2].Value);
                string start = own.Groups[1].Value.Substring(0, Math.Min(3, own.Groups[1].Value.Length));
                return game.liveries.Where(l => l.Key.StartsWith(start) && numbers(l.Key).Any(n => n.Length > 1) && numbers(l.Key).Where(n => n.Length > 1).All(has.Contains)).OrderByDescending(l => numbers(l.Key).Count).ThenBy(l => l.Key.Length).Select(l => l.Value).FirstOrDefault();
            }

            // Clothes in Trepang2: two pictures say with their four channels where each of eight colours goes.
            void Clothes(Material m, Picture picture, Look look)
            {
                var p = picture.Pixels; string used = "";
                for (int n = 0; n < 8; n++)
                {
                    var tint = Colour(m, "Color_Tint_0" + (n + 1)); string path = Picture(m, n < 4 ? "Color Mask 01" : "Color Mask 02");
                    if (path == null || tint == null || tint.Take(3).All(v => Math.Abs(v - 1) < 0.02)) continue;
                    bool alpha; var mask = game.Texture(path, 1024, out alpha);
                    if (mask == null) continue;
                    int channel = n % 4 == 3 ? 3 : 2 - n % 4;
                    if (channel == 3) { bool says = false; for (int i = 3; i < mask.Pixels.Length && !says; i += 4) says = mask.Pixels[i] < 5; if (!alpha || !says) continue; }
                    var rows = Enumerable.Range(0, 3).Select(c => Enumerable.Range(0, 256).Select(i => Byte(Screen(Light(i / 255.0) * tint[2 - c]))).ToArray()).ToArray();
                    for (int i = 0; i < p.Length; i += 4)
                    {
                        int much = mask.Pixels[Same(picture, mask, i / 4) + channel];
                        if (much > 0) for (int c = 0; c < 3; c++) p[i + c] = (byte)(p[i + c] + (rows[c][p[i + c]] - p[i + c]) * much / 255);
                    }
                    used += n + string.Join(",", tint);
                }
                if (used != "") look.ImageName += "_" + used.Aggregate(17u, (h, c) => h * 31 + c).ToString("x8");
            }

            // Furniture in Trepang2: a grey picture of the grain, and three colours that go from its light places to its dark ones.
            bool Grain(Material m, Look look)
            {
                bool unused; string path = Picture(m, "Mask");
                var to = new[] { "Albedo_Color_1", "Albedo_Color_2", "Albedo_Color_3" }.Select(n => Colour(m, n)).ToArray();
                var picture = path == null || to.Any(c => c == null) ? null : game.Texture(path, limit, out unused);
                if (picture == null) return false;
                double bright = m.Numbers.ContainsKey("Global_Brightness") ? m.Numbers["Global_Brightness"] : 1;
                var rows = Enumerable.Range(0, 3).Select(c => Enumerable.Range(0, 256).Select(v => { double x = (255 - v) / 127.5; int from = x < 1 ? 0 : 1; x -= from; return Byte(Screen(bright * (to[from][c] * (1 - x) + to[from + 1][c] * x))); }).ToArray()).ToArray();
                var p = picture.Pixels;
                for (int i = 0; i < p.Length; i += 4) { int v = p[i + 1]; p[i] = rows[2][v]; p[i + 1] = rows[1][v]; p[i + 2] = rows[0][v]; p[i + 3] = 255; }
                look.Image = Images.Make(picture.Width, picture.Height, p);
                look.ImageName = m.Name + "_" + Path.GetFileNameWithoutExtension(path);
                return true;
            }

            // What a material without a picture looks like.
            void Plain5(Material m, Look look, bool through)
            {
                string key = m.Colours.Keys.Where(k => Regex.IsMatch(k, "colou?r", RegexOptions.IgnoreCase) && !Laid(m, OverSetting, k)).OrderByDescending(m.Chosen.Contains).ThenByDescending(k => Regex.IsMatch(k, "base|wall|main", RegexOptions.IgnoreCase)).ThenBy(k => k, StringComparer.Ordinal).FirstOrDefault() ?? (m.Colours.ContainsKey("Param") && m.Pictures.Count == 0 ? "Param" : null);
                if (key != null) look.Color = Shown(m.Colours[key], through ? (byte)120 : (byte)255);
                else if (Regex.IsMatch(m.Name, "black|rubber|tires?|frit", RegexOptions.IgnoreCase)) look.Color = Color.FromArgb(through ? (byte)120 : (byte)255, 0x1E, 0x1E, 0x20);
                else if (through) look.Color = Color.FromArgb(120, look.Color.R, look.Color.G, look.Color.B);
                look.Transparent = through;
                if (m.Blend != "BLEND_Masked") return;
                // Railings and nets: only a picture of where there is something.
                string where = m.Pictures.Where(p => p.Value != "" && m.Chosen.Contains(p.Key) && Regex.IsMatch(p.Key, "mask|opacity|alpha", RegexOptions.IgnoreCase) && !Laid(m, OverPicture, "/" + Path.GetFileName(p.Value))).Select(p => p.Value).FirstOrDefault();
                bool packed;
                var shape = where == null ? null : game.Texture(where, limit, out packed);
                if (shape == null) return;
                var d = shape.Pixels;
                bool inside = false;
                for (int i = 3; i < d.Length && !inside; i += 4) inside = d[i] < 250;
                for (int i = 0; i < d.Length; i += 4) { if (!inside) d[i + 3] = d[i + 2]; d[i] = look.Color.B; d[i + 1] = look.Color.G; d[i + 2] = look.Color.R; }
                look.Transparent = true;
                look.Image = Images.Make(shape.Width, shape.Height, d);
                look.ImageName = Path.GetFileNameWithoutExtension(where) + Number(new double[] { look.Color.R, look.Color.G, look.Color.B });
            }

            // Underground Garage paints its cars and engines with plain colours, over which it lays dirt, rust and scratches as they wear.
            static readonly Regex Wear = new Regex(@"/T_Basic_|/RT_|/DefaultTexture|/T_Dirt\d?_|/T_Rustcar_|/T_ScratchesCar_|/T_Flakes_|dissolve|/T_Placeholder_|/T_Maska_|/T_(napisy|Rust|Ground_Soil)_", RegexOptions.IgnoreCase);

            bool Garaged(Material m, Look look, bool through)
            {
                foreach (var name in m.Pictures.Where(p => Wear.IsMatch(p.Value)).Select(p => p.Key).ToList()) if (name != "AlphaMap") m.Pictures.Remove(name);
                m.Others.RemoveAll(o => Wear.IsMatch(o));
                double[] color = null; byte solid = 255; string shape; double across, down;
                if (m.Numbers.TryGetValue("U Tilling", out across) && m.Numbers.TryGetValue("V Tilling", out down) && across > 0 && down > 0) look.Repeat = new[] { across, down, 0, 0 };
                if (m.Master == "M_Glass" && m.Chosen.Contains("Diffuse_Color")) { color = Colour(m, "Diffuse_Color"); solid = 150; }
                else if (m.Master == "M_LightsNeon") color = Colour(m, "Color Emission");
                else if (m.Master == "M_Lights") color = Colour(m, m.Chosen.Contains("Color Front") ? "Color Front" : "Color");
                else if (m.Master == "M_napis" || m.Master == "M_MaskedElements") color = Colour(m, "Body Color");
                else if (m.Colours.ContainsKey("StartColor"))
                {
                    if (m.Pictures.TryGetValue("BaseMap", out shape) && !Regex.IsMatch(shape, @"_[RMN]\.uasset$", RegexOptions.IgnoreCase)) return false;
                    color = Colour(m, "StartColor");
                }
                if (color == null) return false;
                look.Color = Shown(color, solid); look.Transparent = through || solid < 255;
                // Grilles: a picture of where there is something, repeated many times.
                bool alpha; if (!m.Pictures.TryGetValue("AlphaMap", out shape) || !m.Chosen.Contains("AlphaMap") || Wear.IsMatch(shape)) return true;
                var holes = game.Texture(shape, 512, out alpha); if (holes == null) return true;
                var d = holes.Pixels;
                for (int i = 0; i < d.Length; i += 4) { d[i + 3] = d[i + 2]; d[i] = look.Color.B; d[i + 1] = look.Color.G; d[i + 2] = look.Color.R; }
                look.Transparent = true; look.Image = Images.Make(holes.Width, holes.Height, d);
                look.ImageName = Path.GetFileNameWithoutExtension(shape) + Number(new double[] { look.Color.R, look.Color.G, look.Color.B });
                return true;
            }

            // Train Sim World fills in for missing pictures with a chart of colours. Wheels say nothing themselves and take their picture from
            // the material they are named after. Running numbers are put together by the game, so there is nothing to show for them.
            bool Chart(ref Material m, string path)
            {
                Func<string, bool> chart = v => v != null && v.Contains("/T_ColourSpectrum_");
                m.Others.RemoveAll(v => chart(v)); string held;
                if (m.Pictures.TryGetValue("Decal Diffuse+Mask", out held) && chart(held)) return false;
                if (!m.Pictures.TryGetValue("BaseTrain Diffuse", out held) || !chart(held) || m.Chosen.Contains("BaseTrain Diffuse")) return true;
                int slash = path.LastIndexOf('/') + 1; string folder = path.Substring(0, slash), name = Path.GetFileNameWithoutExtension(path);
                for (int cut; (cut = name.LastIndexOf('_')) > 3;)
                {
                    name = name.Substring(0, cut); string near = folder + name + ".uasset", own; if (!game.files.ContainsKey(near)) continue;
                    var other = Open(near, 0); if (other != null && other.Pictures.TryGetValue("BaseTrain Diffuse", out own) && !chart(own) && other.Chosen.Contains("BaseTrain Diffuse")) { m = other; m.Others.RemoveAll(v => chart(v)); return true; }
                }
                m.Pictures.Remove("BaseTrain Diffuse"); return true;
            }

            // Trepang2 has its own names for the picture with the colours; some of its materials have it built in.
            static readonly string[] OwnTrepang = { "ALB", "ALB_TXTR", "[Layer 1] Albedo+Alpha", "Color AlphaTintMask" }, TintsTrepang = { "Reg_TINT", "ALBEDO TINT", "Base Tint", "[Layer 1] Tint+Roughness", "Color Multi" };
            static readonly Regex BuiltIn = new Regex(@"_(ALB\d*|A|BC|BSM|D|Color|BaseColor|Albedo)\.uasset$", RegexOptions.IgnoreCase), Overlay = new Regex("DAM_|damage|leak|mud|(?<!steel)dirt|rust|moss|detail|noise|cloud|fill|scratch|grunge|mask", RegexOptions.IgnoreCase);

            static KeyValuePair<string, string> Colour(Material m)
            {
                if (!m.Trepang && !m.Voidtrain && !m.Garage) return Usually(m);
                if (m.Voidtrain && m.Pictures.ContainsKey("SkinTone Mask"))   // make-up has names of its own, the skin under it has not
                {
                    string skin = m.Others.FirstOrDefault(o => Regex.IsMatch(o, @"Head[^/]*_D\.uasset$", RegexOptions.IgnoreCase) && !Regex.IsMatch(o, "_Unperf|_Old_", RegexOptions.IgnoreCase));
                    if (skin != null) return new KeyValuePair<string, string>("", skin);
                }
                if (m.Trepang) foreach (var name in OwnTrepang) { string path = Picture(m, name); if (path != null && !Blank.IsMatch(path)) return new KeyValuePair<string, string>(name, path); }
                var one = Usually(m);
                if (one.Value != null) return one;
                one = m.Pictures.Where(p => p.Key.StartsWith("MaterialExpression") && p.Value != "" && !Blank.IsMatch(p.Value) && !Other.IsMatch(p.Value) && !Regex.IsMatch(p.Value, "_(norm|spec|normal|nmp|rmn|rhn|rough\\w*|metal\\w*|mask)\\.uasset$", RegexOptions.IgnoreCase)).OrderBy(p => p.Key, StringComparer.Ordinal).FirstOrDefault();
                if (one.Value != null) return one;
                var words = Words(m.Name + "_" + m.Master).Where(w => w.Length > 3).ToList();
                return new KeyValuePair<string, string>("", m.Others.Where(o => BuiltIn.IsMatch(o) && !Overlay.IsMatch(Path.GetFileName(o)) && !Blank.IsMatch(o)).OrderByDescending(o => words.Any(w => Path.GetFileName(o).ToLowerInvariant().Contains(w))).FirstOrDefault());
            }

            static KeyValuePair<string, string> Usually(Material m)
            {
                if (m.Latest) return Colour5(m);
                string decal = Picture(m, "Decal Diffuse+Mask"); if (decal != null && m.Chosen.Contains("Decal Diffuse+Mask") && !Blank.IsMatch(decal)) return new KeyValuePair<string, string>("Decal Diffuse+Mask", decal);
                // Firefighting Simulator says with a switch which of two pictures is used.
                foreach (var name in new[] { "NRO_Base_Color", "Base Asphalt CA" })
                {
                    string own;
                    if (m.New && m.Chosen.Contains(name) && !Off(m, "NRO") && (own = Picture(m, name)) != null && !Blank.IsMatch(own)) return new KeyValuePair<string, string>(name, own);
                }
                // The material's own choices first, then what it was made from.
                foreach (var pass in new Func<KeyValuePair<string, string>, bool>[] { p => m.Chosen.Contains(p.Key) && !Blank.IsMatch(p.Value), p => !m.Chosen.Contains(p.Key) && !Leftover.IsMatch(p.Value), p => m.Chosen.Contains(p.Key), p => !p.Value.Contains("/VFX/") })
                {
                    var some = m.Pictures.Where(p => p.Value != "" && pass(p)).OrderBy(p => p.Key, StringComparer.Ordinal).ToList();
                    foreach (var name in m.New ? Usual.Concat(new[] { "base", "diff" }) : m.Old ? Usual.Concat(new[] { "base" }) : Usual)
                    {
                        var one = some.FirstOrDefault(p => p.Key.Equals(name, StringComparison.OrdinalIgnoreCase));
                        if (one.Value != null) return one;
                    }
                    foreach (var test in new Func<KeyValuePair<string, string>, bool>[] {
                        p => Likely.IsMatch(p.Key) && !Unlikely.IsMatch(p.Key) && Ending.IsMatch(p.Value), p => Likely.IsMatch(p.Key) && !Unlikely.IsMatch(p.Key),
                        p => Ending.IsMatch(p.Value) && !Unlikely.IsMatch(p.Key), p => Ending.IsMatch(p.Value) })
                    {
                        var one = some.FirstOrDefault(test);
                        if (one.Value != null) return one;
                    }
                }
                var rest = m.Old ? m.Others.Where(o => !Leftover.IsMatch(o) && !Unlikely.IsMatch(Path.GetFileName(o)) && !Other.IsMatch(o)).ToList() : new List<string>();
                return new KeyValuePair<string, string>("", m.Others.FirstOrDefault(o => Ending.IsMatch(o) && !Leftover.IsMatch(o)) ?? (rest.Count == 1 ? rest[0] : null));
            }

            static bool On(Material m, string name) { bool v; return m.Switches.TryGetValue(name, out v) && v; }

            static bool Off(Material m, string name) { bool v; return m.Switches.TryGetValue(name, out v) && !v; }

            static readonly Regex Other = new Regex(@"_(n|nrm|nm|m|orm|arm|rma|aoro|msk|r|ao)(_png)?\.uasset$|/TC_|cube", RegexOptions.IgnoreCase);
            static readonly string[] Tints = { "Skin Base Color Tint", "Diffuse Tint", "Base Color Tint", "BaseColor Tint", "Color Tint" }, OldTints = { "Tint", "Multiply Color", "basecolor_mult", "Tint Color", "TintColor", "BaseColorTint", "Color", "Color Tint/Mult(A) M1" };
            static readonly string[] Plains = { "Base Color", "BaseColor", "Base_Color", "Diffuse Color", "DiffuseColor", "Color", "Colour" }, OldPlains = { "PrimaryColor", "BaseColor_Colorization", "Base", "Albedo", "ColorParam", "Paint Color", "Tint", "Multiply Color", "Color Tint/Mult(A) M1" };

            // How the picture is repeated over the shape: the older games say so in the material.
            static double[] Repeat(Material m)
            {
                Func<double, string[], double> of = (other, names) => { foreach (var name in names) { double v; if (m.Numbers.TryGetValue(name, out v)) return v; } return other; };
                var both = Colour(m, "TilingUV") ?? new[] { 1.0, 1 };
                double all = of(1, new[] { "Tiling", "UV Scale", "UVScale", "UV Tiling" });
                var r = new[] { of(both[0], new[] { "U Scale", "Scale X", "TilingU", "Tiling U", "Tiling X" }) * all, of(both[1], new[] { "V Scale", "Scale Y", "TilingV", "Tiling V", "Tiling Y" }) * all, of(0, new[] { "U Offset", "Offset X" }), of(0, new[] { "V Offset", "Offset Y" }) };
                return r[0] == 0 || r[1] == 0 || (r[0] == 1 && r[1] == 1 && r[2] == 0 && r[3] == 0) ? null : r;
            }

            static byte Byte(double v) { return (byte)(Math.Max(0, Math.Min(1, v)) * 255 + 0.5); }

            // Between light and how it's written in a picture.
            static double Screen(double v) { v = Math.Max(0, Math.Min(1, v)); return v <= 0.0031308 ? v * 12.92 : 1.055 * Math.Pow(v, 1 / 2.4) - 0.055; }

            static double Light(double v) { return v <= 0.04045 ? v / 12.92 : Math.Pow((v + 0.055) / 1.055, 2.4); }

            static Color Shown(double[] c, byte alpha = 255) { return Color.FromArgb(alpha, Byte(Screen(c[0])), Byte(Screen(c[1])), Byte(Screen(c[2]))); }

            static string Picture(Material m, string name) { string path; return m.Pictures.TryGetValue(name, out path) && path != "" ? path : null; }

            static double[] Colour(Material m, params string[] names)
            {
                double[] c;
                foreach (var name in names) if (m.Colours.TryGetValue(name, out c)) return c;
                return null;
            }

            // Train Sim World material parameters identify separate texture roles as well
            // as game-specific masks. Preserve the latter without inventing shader behaviour.
            readonly ConcurrentDictionary<string, Lazy<BitmapSource>> extraPictures =
                new ConcurrentDictionary<string, Lazy<BitmapSource>>(StringComparer.OrdinalIgnoreCase);

            BitmapSource ExtraPicture(string path, bool normal)
            {
                return extraPictures.GetOrAdd(path + (normal ? "|normal" : "|raw"), key =>
                    new Lazy<BitmapSource>(() =>
                    {
                        try
                        {
                            bool alpha;
                            var p = game.Texture(path, limit, out alpha, normal);
                            return p == null ? null : Images.Make(p.Width, p.Height, p.Pixels);
                        }
                        catch (Exception e) { if (!Damaged(e) && !(e is IOException)) throw; return null; }
                    })).Value;
            }

            BitmapSource ExtraChannel(string path, BitmapSource image, int channel)
            {
                return extraPictures.GetOrAdd(path + "|channel" + channel, key =>
                    new Lazy<BitmapSource>(() =>
                    {
                        var p = Images.Pixels(image);
                        for (int i = 0; i < p.Length; i += 4)
                        {
                            p[i] = p[i + 1] = p[i + 2] = p[i + channel];
                            p[i + 3] = 255;
                        }
                        return Images.Make(image.PixelWidth, image.PixelHeight, p);
                    })).Value;
            }

            void MoreTextures(string path, Look look)
            {
                var m = Open(path, 0);
                if (m == null) return;
                string colour = Colour(m).Value;
                var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var primary = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var item in m.Pictures.Where(p => !string.IsNullOrEmpty(p.Value) && !Blank.IsMatch(p.Value) && !(m.Latest && Laid(m, OverPicture, "/" + Path.GetFileName(p.Value))))
                    .OrderByDescending(p => m.Chosen.Contains(p.Key))
                    .ThenByDescending(p => p.Key.StartsWith("BaseTrain", StringComparison.OrdinalIgnoreCase)).ThenBy(p => p.Key, StringComparer.OrdinalIgnoreCase))
                {
                    if (look.Image != null && item.Value == colour) continue;
                    string label = item.Key, role = "source:" + label;
                    bool detail = Regex.IsMatch(label, "detail|mask|rain|grime|snow|adjust|blend", RegexOptions.IgnoreCase);
                    bool normal = !Regex.IsMatch(label, "mask", RegexOptions.IgnoreCase) && Regex.IsMatch(label, "normal", RegexOptions.IgnoreCase);
                    bool packed = Regex.IsMatch(label, "MetalnessRoughnessAO|MRAO", RegexOptions.IgnoreCase) && !detail;
                    if (normal && !detail) role = "normal";
                    else if (!detail && !packed && Regex.IsMatch(label, "^(Metallic|Metalness)( Map| Texture)?$", RegexOptions.IgnoreCase)) role = "metallic";
                    else if (!detail && !packed && Regex.IsMatch(label, "^Roughness( Map| Texture)?$", RegexOptions.IgnoreCase)) role = "roughness";
                    else if (!detail && !packed && Regex.IsMatch(label, "^(AO|Ambient Occlusion)( Map| Texture)?$", RegexOptions.IgnoreCase)) role = "ao";
                    else if (!detail && Regex.IsMatch(label, "^(Emissive|Emissive Color|Emission)( Map| Texture)?$", RegexOptions.IgnoreCase)) role = "emissive";
                    if (!role.StartsWith("source:") && primary.Contains(role)) role = "source:" + label;
                    if (!used.Add(role + "|" + item.Value)) continue;
                    var image = ExtraPicture(item.Value, normal);
                    if (image == null) { Interlocked.Increment(ref model.MissingTextures); continue; }
                    string name = Path.GetFileNameWithoutExtension(item.Value);
                    look.Maps.Add(new MaterialTexture { Role = role, Name = name, Image = image });
                    if (!role.StartsWith("source:")) primary.Add(role);
                    if (packed)
                    {
                        // TSW's explicitly named MRAO maps store metallic, roughness and AO in RGB.
                        // Retain the original packed texture in addition to the separate channels.
                        int channel = 2;
                        foreach (string separate in new[] { "metallic", "roughness", "ao" })
                        {
                            if (primary.Add(separate)) look.Maps.Add(new MaterialTexture
                            { Role = separate, Name = name + "_" + separate, Image = ExtraChannel(item.Value, image, channel) });
                            channel--;
                        }
                    }
                }
            }

            void Paint(string path, Look look)
            {
                var m = Open(path, 0);
                if (m == null) return;
                if (!Chart(ref m, path)) { look.Hidden = true; return; }
                string changed = "";
                if (dyes != null)
                {
                    foreach (var v in dyes.Pairs("VectorOverrides")) if (v.Value is double[] && m.Colours.ContainsKey(v.Key)) { m.Colours[v.Key] = (double[])v.Value; m.Chosen.Add(v.Key); changed += v.Key + string.Join(",", (double[])v.Value); }
                    foreach (var v in dyes.Pairs("ScalarOverrides")) if (v.Value is double) m.Numbers[v.Key] = (double)v.Value;
                    foreach (var v in dyes.Pairs("TextureOverrides")) { string to = game.Follow(dyer, v.Value); if (to != null && m.Pictures.ContainsKey(v.Key)) { m.Pictures[v.Key] = to; m.Chosen.Add(v.Key); changed += v.Key + to; } }
                }
                if (changed != "") changed = "_" + changed.Aggregate(17u, (h, c) => h * 31 + c).ToString("x8");
                if (Regex.IsMatch(m.Master, "Collision|Invisible|EyeShadow|Eye_Occlusion|Occluder|SunBlocker", RegexOptions.IgnoreCase)) { look.Hidden = true; return; }
                if (Picture(m, "DAO Mask") != null) { Hair(m, look, changed); return; }
                if (Picture(m, "ID") != null && m.Pictures.ContainsKey("Swatch_Diffuse[1]") && Cloth(m, look, changed)) return;
                if (m.New && Special(m, look)) return;
                if (m.Master.Contains("Eyelash")) { Lashes(m, look); return; }
                if (m.Old)
                {
                    look.Repeat = Repeat(m);
                    if (Regex.IsMatch(m.Master, "car_?paint", RegexOptions.IgnoreCase) && Colour(m, "PrimaryColor") != null) { look.Color = Shown(Colour(m, "PrimaryColor")); return; }
                    if (Regex.IsMatch(m.Master, "rubber", RegexOptions.IgnoreCase) && Colour(m).Value == null) { look.Color = Color.FromRgb(0x24, 0x24, 0x26); return; }
                    if (m.Blend != "BLEND_Translucent" && Regex.IsMatch(m.Master, "Opaq(ue)?_?Glass|Interior_?Cubemap|^WindowMaster|BusMirror|CenterMirror", RegexOptions.IgnoreCase)) { look.Color = Color.FromRgb(0x3A, 0x48, 0x52); return; }
                }
                bool through = m.Blend == "BLEND_Translucent", glow = m.Blend == "BLEND_Additive";
                if (On(m, "Use simple color instead of base color texture") && Colour(m, "SimpleBaseColor") != null)
                {
                    var one = Colour(m, "SimpleBaseColor");
                    var times = On(m, "Color Tint Switch") ? Colour(m, "Color") : null;
                    look.Color = Shown(times == null ? one : new[] { one[0] * times[0], one[1] * times[1], one[2] * times[2], 1 }, through ? (byte)120 : (byte)255);
                    look.Transparent = through;
                    return;
                }
                if (m.Garage && m.Master == "M_Only_Decalable") { look.Hidden = true; return; }   // where stickers can go
                if (m.Garage && Garaged(m, look, through)) return;
                if (through && Regex.IsMatch(m.Master, "Glass", RegexOptions.IgnoreCase) || (through && m.New && m.Colours.ContainsKey("ColorGlass")))
                {
                    look.Color = Shown(Colour(m, "Color Glass", "ColorGlass", "Glass Color", "Color", "Tint", "ColorMul") ?? new[] { 0.5, 0.6, 0.62, 1 }, 90);
                    look.Transparent = true;
                    return;
                }
                if (m.Trepang && Regex.IsMatch(m.Name + " " + m.Master, "NoDraw|M_Hide\\b", RegexOptions.IgnoreCase)) { look.Hidden = true; return; }
                if (m.Trepang && m.Master == "M_Master_Generic" && Grain(m, look)) return;
                var colour = Colour(m);
                if (m.Voidtrain && Colour(m, "Hair Main Color") != null && Tinted(m, look)) return;
                if (m.Voidtrain && m.Master == "MM_Characters_Rofleemo_Eye" && Iris(m, look)) return;
                if (m.Voidtrain && m.Blend == "BLEND_AlphaComposite" && m.Colours.ContainsKey("Color Body")) { look.Color = Shown(Colour(m, "Color Body"), 200); look.Transparent = true; return; }
                if (m.Voidtrain && Regex.IsMatch(m.Master, "Eyeballs_0", RegexOptions.IgnoreCase) && glow) { look.Hidden = true; return; }   // the shine in front of the eyes
                if (m.Voidtrain && colour.Value == null) foreach (var k in m.Colours.Keys.Where(k => Regex.IsMatch(k, "dissolve|reflection|speed|rim|SSS|corner|border", RegexOptions.IgnoreCase)).ToList()) m.Colours.Remove(k);
                if ((m.Trepang || m.Voidtrain || m.Garage) && colour.Value == null) { Plain5(m, look, through || glow || Regex.IsMatch(m.Name, "glass(?!es)|_lens", RegexOptions.IgnoreCase)); return; }
                if (m.Latest && livery != null && Regex.IsMatch(m.Master, "^M_(Exterior|Bus_Lack|Bus_Laquer)$")) colour = new KeyValuePair<string, string>("", livery);
                if (m.Latest && m.Pictures.ContainsKey("Black Channel Base")) { look.Layers = m; return; }
                if (m.Latest && colour.Value == null) { Plain5(m, look, through || glow || Regex.IsMatch(m.Name, "glass(?!es)|_lens", RegexOptions.IgnoreCase)); return; }
                double[] plain = null;
                foreach (var name in m.Old ? Plains.Concat(OldPlains) : Plains) if (plain == null && (m.Chosen.Contains(name) || (m.Old && colour.Value == null))) m.Colours.TryGetValue(name, out plain);
                if (plain != null && !m.Latest && (colour.Value == null || Blank.IsMatch(colour.Value))) { look.Color = Shown(plain, through ? (byte)120 : (byte)255); look.Transparent = through; return; }
                if (colour.Value == null || (!m.Latest && Blank.IsMatch(colour.Value) && (m.New || Regex.IsMatch(m.Master, "River|Water|Lake|Ocean", RegexOptions.IgnoreCase))))
                {
                    if (Regex.IsMatch(m.Master, "River|Water|Lake|Ocean", RegexOptions.IgnoreCase)) look.Color = Color.FromRgb(0x4C, 0x6A, 0x70);
                    if (colour.Value == null && Regex.IsMatch(Path.GetFileNameWithoutExtension(path), "glass(?!es)|_lens", RegexOptions.IgnoreCase)) through = true;
                    if (through || glow) { look.Color = Color.FromArgb(120, look.Color.R, look.Color.G, look.Color.B); look.Transparent = true; }
                    return;
                }
                bool alpha;
                bool sheet = m.Old && Regex.IsMatch(colour.Value, @"/T_Mega(Atlas|AtlasBus|)_(BC|Albedo)\.uasset$");
                var picture = game.Texture(colour.Value, sheet ? 4096 : limit, out alpha);
                if (picture == null) return;
                if (sheet) look.Sheet = picture;
                var p = picture.Pixels;
                look.ImageName = Path.GetFileNameWithoutExtension(colour.Value);
                var paint = colour.Key == "Color AlphaTintMask" ? Colour(m, "ColorTintValue") : null;   // only where the picture says so
                if (paint != null) for (int i = 0; i < p.Length; i += 4) for (int c = 0; c < 3; c++) p[i + c] = (byte)(p[i + c] + (Byte(Screen(Light(p[i + c] / 255.0) * paint[2 - c])) - p[i + c]) * p[i + 3] / 255);
                if (paint != null) { look.ImageName += "_" + string.Join(",", paint).Aggregate(17u, (h, c) => h * 31 + c).ToString("x8"); alpha = false; }
                bool cut = m.Blend == "BLEND_Masked" || through, clear = false;
                if (!cut || !alpha) for (int i = 3; i < p.Length; i += 4) p[i] = 255;
                if (m.Blend == "BLEND_Masked")   // where it's cut away is often said by another picture
                {
                    var where = m.Pictures.Where(v => v.Value != "" && (!m.New || m.Chosen.Contains(v.Key)) && !Blank.IsMatch(v.Value) && Regex.IsMatch(v.Key, "^((s|m)roa|srao|opacity|alpha|.*opacity mask)( map| mask| texture)?$", RegexOptions.IgnoreCase)).OrderBy(v => v.Key).Select(v => v.Value).FirstOrDefault()
                        ?? (m.Old ? (m.New ? m.Pictures.Where(v => m.Chosen.Contains(v.Key)).Select(v => v.Value) : m.Pictures.Values.Concat(m.Others)).FirstOrDefault(v => Regex.IsMatch(v, @"_(opacity|alpha|o|opacitymask)(_png)?\.uasset$", RegexOptions.IgnoreCase)) : null);
                    bool packed = false;
                    var mask = where == null ? null : game.Texture(where, limit, out packed);
                    if (mask != null)
                    {
                        if (m.Old && packed) { packed = false; for (int i = 3; i < mask.Pixels.Length && !packed; i += 4) packed = mask.Pixels[i] < 250; }
                        for (int i = 0; i < p.Length / 4; i++) p[4 * i + 3] = mask.Pixels[Same(picture, mask, i) + (packed ? 3 : 2)];
                        look.ImageName += "_" + Path.GetFileNameWithoutExtension(where);
                    }
                }
                if (m.Old && m.Master.Contains("NPC_MF_hair")) for (int i = 0; i < p.Length; i += 4) Brown(p, i);
                if (glow) for (int i = 0; i < p.Length; i += 4) p[i + 3] = Math.Max(p[i], Math.Max(p[i + 1], p[i + 2]));
                else if (through && !alpha) for (int i = 0; i < p.Length; i += 4) p[i + 3] = 150;
                int seen = 0;
                for (int i = 3; i < p.Length; i += 4) { if (p[i] < 250) clear = true; if (p[i] > 25) seen++; }
                if (clear && seen < p.Length / 4 / 200) { for (int i = 3; i < p.Length; i += 4) p[i] = 255; clear = false; }   // it means something else here
                look.Transparent = clear;

                bool untinted = m.Pictures.ContainsKey("NRO_Base_Color") && !On(m, "Color Tint Switch");
                if (colour.Key == "NRO_Base_Color" && colour.Value.EndsWith("_Mask.uasset", StringComparison.OrdinalIgnoreCase))
                    for (int i = 0; i < p.Length; i += 4) for (int c = 0; c < 3; c++) p[i + c] = (byte)(150 + p[i + c] * 105 / 255);   // only the grain of the wood: the colour is the tint
                var tint = (m.Trepang ? TintsTrepang.Select(n => Colour(m, n)).FirstOrDefault(v => v != null) : m.Garage ? Colour(m, "StartColor", "BaseColor_Tint", "Albedo Tint") : null) ?? (m.Old ? Tints.Concat(OldTints) : Tints).Where(n => m.Chosen.Contains(n) && !(untinted && n == "Color")).Select(n => Colour(m, n)).FirstOrDefault();
                if (tint != null && tint.Take(3).Any(v => Math.Abs(v - 1) > 0.02) && tint.Take(3).Sum() > 0.03)
                {
                    var rows = tint.Take(3).Select(v => Enumerable.Range(0, 256).Select(i => Byte(Screen(Light(i / 255.0) * v))).ToArray()).ToArray();
                    for (int i = 0; i < p.Length; i += 4) { p[i] = rows[2][p[i]]; p[i + 1] = rows[1][p[i + 1]]; p[i + 2] = rows[0][p[i + 2]]; }
                    look.ImageName += "_" + string.Join(",", tint).Aggregate(17u, (h, c) => h * 31 + c).ToString("x8");
                }
                if (m.Trepang && m.Master == "BaseCharMat") Clothes(m, picture, look);
                if (colour.Key == "Skin Diffuse") Face(m, picture, look);
                else if (colour.Key == "Eye Ball Diffuse") Eye(m, picture, look);
                else if (Picture(m, "TVOA Mask") != null) Fur(m, picture, look);
                look.Image = Images.Make(picture.Width, picture.Height, p);
            }

            // The fire trucks and other vehicles: switches say where the colour comes from.
            void Vehicle(Material m, Look look)
            {
                Func<string, bool> on = name => On(m, name);
                bool simple = on("Use simple color instead of base color texture"), unused;
                var plain = Colour(m, "SimpleBaseColor") ?? new[] { 0.3, 0.3, 0.3, 1 };
                look.Color = simple ? Shown(plain) : Color.FromRgb(0xA0, 0xA0, 0xA0);
                if (m.Name.Contains("Mirror")) { look.Color = Color.FromRgb(0x9A, 0xA4, 0xAC); return; }
                if (on("Use Car Paint Parameters?"))
                {
                    // Red, green and blue say which of the three paints a place has.
                    var paints = new[] { "Primary BaseColor", "Secondary BaseColor", "Tertiary BaseColor" }.Select(n => Colour(m, n) ?? plain).ToArray();
                    look.Color = Shown(paints[0]);
                    if (on("Use Vertex Color Mask?")) look.Dyed = p => { int r = p >> 16, g = p >> 8 & 255, b = p & 255; return Shown(paints[b > r && b > g ? 2 : g > r ? 1 : 0]); };
                    return;
                }
                string path = Picture(m, "NRO_Base_Color");
                var picture = simple || path == null || !m.Chosen.Contains("NRO_Base_Color") || Blank.IsMatch(path) ? null : game.Texture(path, limit, out unused);
                if (picture != null)
                {
                    for (int i = 3; i < picture.Pixels.Length; i += 4) picture.Pixels[i] = 255;
                    look.Image = Images.Make(picture.Width, picture.Height, picture.Pixels);
                    look.ImageName = Path.GetFileNameWithoutExtension(path);
                    var times = Colour(m, "NRO_Base_Tilling");
                    if (times != null && times[0] != 0 && times[1] != 0) look.Repeat = new[] { times[0], times[1], 0, 0 };
                }
                if (on("Use Vertex Color for BaseColor?")) look.Dyed = p => Color.FromRgb((byte)(p >> 16), (byte)(p >> 8), (byte)p);
            }

            // Clothes that are dyed in up to three colours: green in the mask is where the second is, blue where the third is.
            void Fabric(Material m, Look look)
            {
                bool unused;
                var dye = new[] { Colour(m, "diffuse_color_1") ?? new[] { 0.5, 0.5, 0.5, 1 }, Colour(m, "diffuse_color_2"), Colour(m, "C_color") };
                if (m.Chosen.Contains("Atlas_PackedColor") && !m.Chosen.Contains("diffuse_color_1"))
                {
                    var atlas = Picture(m, "Atlas_PackedColor") == null ? null : game.Texture(Picture(m, "Atlas_PackedColor"), 16, out unused);
                    if (atlas != null) dye[0] = new[] { Light(atlas.Pixels[2] / 255.0), Light(atlas.Pixels[1] / 255.0), Light(atlas.Pixels[0] / 255.0), 1 };
                }
                look.Color = Shown(dye[0]);
                string where = Picture(m, "Masks");
                var picture = where == null || !m.Chosen.Contains("Masks") || Blank.IsMatch(where) ? null : game.Texture(where, limit, out unused);
                if (picture == null) return;
                var p = picture.Pixels;
                for (int i = 0; i < p.Length; i += 4)
                {
                    double second = dye[1] == null ? 0 : p[i + 1] / 255.0, third = dye[2] == null ? 0 : p[i] / 255.0;
                    for (int c = 0; c < 3; c++)
                    {
                        double v = dye[0][2 - c];
                        if (second > 0) v += (dye[1][2 - c] - v) * second;
                        if (third > 0) v += (dye[2][2 - c] - v) * third;
                        p[i + c] = Byte(Screen(v));
                    }
                    p[i + 3] = 255;
                }
                look.Image = Images.Make(picture.Width, picture.Height, p);
                look.ImageName = Path.GetFileNameWithoutExtension(where) + Number(dye.Where(d => d != null).SelectMany(d => d.Take(3)));
            }

            // Hair whose colour is only given as how much of each natural dye it has.
            void Strands(Material m, Look look)
            {
                bool unused;
                double much, red, white;
                m.Numbers.TryGetValue("hairMelanin", out much); m.Numbers.TryGetValue("hairRedness", out red); m.Numbers.TryGetValue("WhiteAmount", out white);
                double melanin = -Math.Log(Math.Max(1 - much, 0.0001)), dark = melanin * (1 - red), light = melanin * red;
                double[] ofDark = { 0.506, 0.841, 1.653 }, ofLight = { 0.343, 0.733, 1.924 };
                white = Math.Max(0, Math.Min(1, white));
                var colour = Enumerable.Range(0, 3).Select(c => { double v = Math.Exp(-5.888 * Math.Sqrt(Math.Max(0, dark * ofDark[c] + light * ofLight[c]))); return Math.Max(0.004, v + (0.8 - v) * white); }).ToArray();
                look.Color = Shown(colour);
                string path = Picture(m, "OpacityTexture");
                var shape = game.Texture(path, limit, out unused);
                if (shape == null) return;
                var p = shape.Pixels;
                for (int i = 0; i < p.Length; i += 4) { p[i + 3] = (byte)Math.Min(255, p[i + 2] * 3 / 2); p[i] = look.Color.B; p[i + 1] = look.Color.G; p[i + 2] = look.Color.R; }
                look.Transparent = true;
                look.Image = Images.Make(shape.Width, shape.Height, p);
                look.ImageName = Path.GetFileNameWithoutExtension(path) + Number(colour);
            }

            // Hair, eyelashes and eyes in the newer games.
            bool Special(Material m, Look look)
            {
                bool unused;
                if (Regex.IsMatch(m.Master, "Eyes?_?AO|TearLine|EyeOcclusion|lacrimal|DistanceLight", RegexOptions.IgnoreCase)) { look.Hidden = true; return true; }
                string strands = Picture(m, "ROID");
                if (strands != null)
                {
                    // Red is how far along the hair, green is where there is any.
                    double[] root = Colour(m, "RootColor") ?? new[] { 0.05, 0.03, 0.02, 1 }, tip = Colour(m, "TipColor") ?? root;
                    look.Color = Shown(root);
                    var shape = game.Texture(strands, limit, out unused);
                    if (shape == null) return true;
                    var rows = Enumerable.Range(0, 3).Select(c => Enumerable.Range(0, 256).Select(i => Byte(Screen(root[c] + (tip[c] - root[c]) * i / 255))).ToArray()).ToArray();
                    var p = shape.Pixels;
                    for (int i = 0; i < p.Length; i += 4)
                    {
                        int along = p[i + 2];
                        p[i + 3] = (byte)Math.Min(255, p[i + 1] * 3 / 2);
                        p[i] = rows[2][along]; p[i + 1] = rows[1][along]; p[i + 2] = rows[0][along];
                    }
                    look.Transparent = true;
                    look.Image = Images.Make(shape.Width, shape.Height, p);
                    look.ImageName = Path.GetFileNameWithoutExtension(strands) + Number(root.Concat(tip));
                    return true;
                }
                if (m.Master == "M_Vehicles" && !m.Chosen.Contains("Base Color")) { Vehicle(m, look); return true; }
                if (m.Master == "M_CarPaint" && Colour(m, "Base Color") != null)
                {
                    bool any;
                    look.Color = Shown(Colour(m, "Base Color"));
                    string shades = Picture(m, "VehicleColorAtlas") ?? Picture(m, "VehicleColor");
                    var picked = shades != null && m.Switches.TryGetValue("Use Random Color", out any) && any ? game.Texture(shades, 64, out unused) : null;
                    if (picked != null) look.Color = Color.FromRgb(picked.Pixels[2], picked.Pixels[1], picked.Pixels[0]);
                    return true;
                }
                if (m.Colours.ContainsKey("diffuse_color_2") && m.Pictures.ContainsKey("Atlas_PackedColor") && !m.Chosen.Contains("BaseColor")) { Fabric(m, look); return true; }
                if (Picture(m, "OpacityTexture") != null && m.Numbers.ContainsKey("hairMelanin")) { Strands(m, look); return true; }
                if (m.Master.Contains("Teeth") && Colour(m).Value == null)
                {
                    string path = m.Others.FirstOrDefault(o => o.IndexOf("teeth_color", StringComparison.OrdinalIgnoreCase) >= 0);
                    var picture = path == null ? null : game.Texture(path, limit, out unused);
                    look.Color = Color.FromRgb(0xC8, 0xB8, 0xA6);
                    if (picture == null) return true;
                    for (int i = 3; i < picture.Pixels.Length; i += 4) picture.Pixels[i] = 255;
                    look.Image = Images.Make(picture.Width, picture.Height, picture.Pixels);
                    look.ImageName = Path.GetFileNameWithoutExtension(path);
                    return true;
                }
                if (m.Master.Contains("Eyelash"))
                {
                    string path = m.Others.FirstOrDefault(o => o.IndexOf("eyelash", StringComparison.OrdinalIgnoreCase) >= 0);
                    look.Color = Color.FromRgb(0x14, 0x10, 0x0E);
                    var shape = path == null ? null : game.Texture(path, 1024, out unused);
                    if (shape == null) return true;
                    var p = shape.Pixels;
                    for (int i = 0; i < p.Length; i += 4) { p[i] = look.Color.B; p[i + 1] = look.Color.G; p[i + 2] = look.Color.R; }
                    look.Transparent = true;
                    look.Image = Images.Make(shape.Width, shape.Height, p);
                    look.ImageName = Path.GetFileNameWithoutExtension(path) + "_dark";
                    return true;
                }
                if (Picture(m, "ScleraBaseColor") != null && Picture(m, "IrisMasks") != null)
                {
                    // The iris picture has no colours: two are picked from a chart. Green is how bright a place is, blue how far out it is.
                    string chart = m.Others.FirstOrDefault(o => o.IndexOf("iris_color_picker", StringComparison.OrdinalIgnoreCase) >= 0);
                    Picture ball = game.Texture(Picture(m, "ScleraBaseColor"), 512, out unused), mask = game.Texture(Picture(m, "IrisMasks"), 512, out unused), colours = chart == null ? null : game.Texture(chart, 256, out unused);
                    if (ball == null || mask == null) return false;
                    Func<int, double[]> pick = n =>
                    {
                        double u, v;
                        if (colours == null || !m.Numbers.TryGetValue("IrisColor" + n + "U", out u) || !m.Numbers.TryGetValue("IrisColor" + n + "V", out v)) return new[] { 40.0, 60, 85 };
                        int from = ((int)(Math.Max(0, Math.Min(1, v)) * (colours.Height - 1)) * colours.Width + (int)(Math.Max(0, Math.Min(1, u)) * (colours.Width - 1))) * 4;
                        return new double[] { colours.Pixels[from], colours.Pixels[from + 1], colours.Pixels[from + 2] };
                    };
                    double[] outer = pick(1), inner = pick(2);
                    for (int y = 0; y < ball.Height; y++)
                        for (int x = 0; x < ball.Width; x++)
                        {
                            double u = ((x + 0.5) / ball.Width - 0.5) / 0.174, v = ((y + 0.5) / ball.Height - 0.5) / 0.174, far = Math.Sqrt(u * u + v * v) / 0.92;
                            int to = (y * ball.Width + x) * 4;
                            ball.Pixels[to + 3] = 255;
                            if (far >= 1) continue;
                            int from = ((int)((v + 1) / 2 * (mask.Height - 1)) * mask.Width + (int)((u + 1) / 2 * (mask.Width - 1))) * 4;
                            double light = mask.Pixels[from + 1] / 255.0 * 1.5, away = mask.Pixels[from] / 255.0, much = Math.Min(1, (1 - far) * 10);
                            for (int c = 0; c < 3; c++) ball.Pixels[to + c] = (byte)Math.Min(255, ball.Pixels[to + c] * (1 - much) + (inner[c] + (outer[c] - inner[c]) * away) * light * much);
                        }
                    look.Image = Images.Make(ball.Width, ball.Height, ball.Pixels);
                    look.ImageName = Path.GetFileNameWithoutExtension(Picture(m, "IrisMasks")) + Number(outer.Concat(inner));
                    return true;
                }
                if (m.Master.Contains("Cartilage")) { look.Color = Color.FromRgb(0xC4, 0x8E, 0x80); return true; }
                string white = Picture(m, "ScleraColor"), iris = Picture(m, "IrisColor");
                if (white == null || iris == null) return false;
                Picture whole = game.Texture(white, 1024, out unused), ring = game.Texture(iris, 512, out unused);
                if (whole == null || ring == null) return false;
                double radius, scale;
                if (!m.Numbers.TryGetValue("Iris UV Radius", out radius) || radius <= 0) radius = 0.15;
                if (!m.Numbers.TryGetValue("ScaleByCenter", out scale) || scale <= 0) scale = 1;
                radius *= scale;
                for (int y = 0; y < whole.Height; y++)
                    for (int x = 0; x < whole.Width; x++)
                    {
                        double u = ((x + 0.5) / whole.Width - 0.5) / radius, v = ((y + 0.5) / whole.Height - 0.5) / radius, far = Math.Sqrt(u * u + v * v);
                        if (far >= 1) continue;
                        int from = ((int)((v + 1) / 2 * (ring.Height - 1)) * ring.Width + (int)((u + 1) / 2 * (ring.Width - 1))) * 4, to = (y * whole.Width + x) * 4;
                        double much = Math.Min(1, (1 - far) * 12);
                        for (int c = 0; c < 3; c++) whole.Pixels[to + c] = (byte)(whole.Pixels[to + c] * (1 - much) + ring.Pixels[from + c] * much);
                    }
                for (int i = 3; i < whole.Pixels.Length; i += 4) whole.Pixels[i] = 255;
                look.Image = Images.Make(whole.Width, whole.Height, whole.Pixels);
                look.ImageName = Path.GetFileNameWithoutExtension(iris) + Number(new[] { radius });
                return true;
            }

            static string Number(IEnumerable<double> values) { return "_" + string.Join(",", values).Aggregate(17u, (h, c) => h * 31 + c).ToString("x8"); }

            static void Mix(byte[] p, int i, double[] colour, double amount)
            {
                for (int c = 0; c < 3; c++) p[i + 2 - c] = Byte(p[i + 2 - c] / 255.0 * (1 - amount) + Screen(colour[c]) * amount);
            }

            // Brows and the shadow of the hair are painted onto the skin in each person's own colours.
            void Face(Material m, Picture skin, Look look)
            {
                bool unused;
                foreach (var one in new[] { new[] { "Eyebrows MSK", "Brow Color A", "Brow Color B" }, new[] { "HairCap MSK", "Hair Color A", "Hair Color B" }, new[] { "BeardCap MSK", "Hair Color A", "Hair Color B" } })
                {
                    string path = Picture(m, one[0]);
                    double[] a = Colour(m, one[1]), b = Colour(m, one[2]);
                    if (path == null || a == null || b == null || Blank.IsMatch(path)) continue;
                    var mask = game.Texture(path, limit, out unused);
                    if (mask == null) continue;
                    var middle = a.Zip(b, (x, y) => (x + y) / 2).ToArray();
                    for (int i = 0; i < skin.Pixels.Length; i += 4)
                    {
                        int v = mask.Pixels[Same(skin, mask, i / 4) + 1];
                        if (v > 4) Mix(skin.Pixels, i, middle, v / 255.0 * 0.85);
                    }
                    look.ImageName += "_" + Path.GetFileNameWithoutExtension(path) + Number(middle);
                }
            }

            // The iris is a ring in two colours, put in the middle of the white.
            void Eye(Material m, Picture white, Look look)
            {
                bool unused;
                string path = Picture(m, "Iris Pattern");
                double[] a = Colour(m, "Iris Color A"), b = Colour(m, "Iris Color B");
                var ring = path == null || a == null || b == null ? null : game.Texture(path, 512, out unused);
                if (ring == null) return;
                const double size = 0.155;
                for (int y = 0; y < white.Height; y++)
                    for (int x = 0; x < white.Width; x++)
                    {
                        double u = ((x + 0.5) / white.Width - 0.5) / size, v = ((y + 0.5) / white.Height - 0.5) / size, far = Math.Sqrt(u * u + v * v);
                        if (far >= 1) continue;
                        int from = ((int)((v + 1) / 2 * (ring.Height - 1)) * ring.Width + (int)((u + 1) / 2 * (ring.Width - 1))) * 4;
                        double light = ring.Pixels[from + 2] / 255.0, inner = ring.Pixels[from + 1] / 255.0, outer = ring.Pixels[from] / 255.0, sum = inner + outer;
                        var c = Enumerable.Range(0, 3).Select(n => sum < 0.02 ? 0.002 : (a[n] * inner + b[n] * outer) / sum * light * 2 * Math.Min(1, sum)).ToArray();
                        Mix(white.Pixels, (y * white.Width + x) * 4, c, Math.Min(1, (1 - far) * 12));
                    }
                look.ImageName += Number(a.Concat(b));
            }

            // Cards of fur: the strands are in one picture, and the animal's own colours in another that is laid out differently, so its average is used.
            void Fur(Material m, Picture strands, Look look)
            {
                bool packed, unused;
                var shape = game.Texture(Picture(m, "TVOA Mask"), limit, out packed);
                var p = strands.Pixels;
                if (shape != null && packed) for (int i = 0; i < p.Length; i += 4) p[i + 3] = shape.Pixels[Same(strands, shape, i / 4) + 3];
                look.Transparent = true;
                string body = Picture(m, "Diffuse_Multiply");
                var fur = body == null ? null : game.Texture(body, 64, out unused);
                if (fur == null) return;
                var mean = Enumerable.Range(0, 3).Select(c => Enumerable.Range(0, fur.Pixels.Length / 4).Average(i => fur.Pixels[4 * i + c] / 255.0)).ToArray();
                for (int i = 0; i < p.Length; i++) if (i % 4 != 3) p[i] = Byte(p[i] / 255.0 * mean[i % 4]);
                look.ImageName += "_" + Path.GetFileNameWithoutExtension(body);
            }

            // Voidtrain colours its hair, which is grey in the pictures. The outline of lashes is in the green of another picture.
            bool Tinted(Material m, Look look)
            {
                bool unused; var c = Colour(m, "Hair Main Color"); look.Color = Shown(c);
                string path = m.Others.FirstOrDefault(o => Regex.IsMatch(o, @"/T_(Head_EL_\d+_M|Char_Hairs_EyeL_\d+_M2)\.uasset$", RegexOptions.IgnoreCase)); bool lashes = path != null;
                if (path == null) path = Colour(m).Value;
                var shape = path == null ? null : game.Texture(path, limit, out unused);
                if (shape == null) return false;
                var p = shape.Pixels;
                for (int i = 0; i < p.Length; i += 4)
                {
                    int most = lashes ? 255 : Math.Max(p[i], Math.Max(p[i + 1], p[i + 2]));
                    p[i + 3] = lashes ? p[i + 1] : (byte)255;
                    p[i] = (byte)(look.Color.B * most / 255); p[i + 1] = (byte)(look.Color.G * most / 255); p[i + 2] = (byte)(look.Color.R * most / 255);
                }
                look.Transparent = lashes;
                look.Image = Images.Make(shape.Width, shape.Height, p);
                look.ImageName = Path.GetFileNameWithoutExtension(path) + Number(c);
                return true;
            }

            // The eyes of its small creatures: the white, then the iris and the pupil, each where a picture of its own says.
            bool Iris(Material m, Look look)
            {
                bool unused; Func<string, string> of = end => m.Others.FirstOrDefault(o => o.EndsWith("Eye_" + end + ".uasset", StringComparison.OrdinalIgnoreCase));
                string path = of("D"); var eye = path == null ? null : game.Texture(path, limit, out unused);
                if (eye == null) return false;
                foreach (var ring in new[] { new KeyValuePair<string, string>("M1", "Mask 1 Color Tint"), new KeyValuePair<string, string>("M2", "Mask 2 Color") })
                {
                    var where = of(ring.Key) == null ? null : game.Texture(of(ring.Key), limit, out unused); var c = Colour(m, ring.Value);
                    if (where == null || c == null) continue;
                    var to = Shown(c);
                    for (int i = 0; i < eye.Pixels.Length; i += 4)
                    {
                        int much = where.Pixels[Same(eye, where, i / 4) + 2];
                        eye.Pixels[i] = (byte)((eye.Pixels[i] * (255 - much) + to.B * much) / 255); eye.Pixels[i + 1] = (byte)((eye.Pixels[i + 1] * (255 - much) + to.G * much) / 255); eye.Pixels[i + 2] = (byte)((eye.Pixels[i + 2] * (255 - much) + to.R * much) / 255);
                    }
                }
                for (int i = 3; i < eye.Pixels.Length; i += 4) eye.Pixels[i] = 255;
                look.Image = Images.Make(eye.Width, eye.Height, eye.Pixels);
                look.ImageName = m.Name + "_" + Path.GetFileNameWithoutExtension(path);
                return true;
            }

            void Lashes(Material m, Look look)
            {
                bool unused;
                var c = Colour(m, "Base Color") ?? new double[] { 0, 0, 0, 1 };
                look.Color = Shown(c);
                string path = m.Pictures.Values.FirstOrDefault(v => Regex.IsMatch(v, @"lash\w*\.uasset$", RegexOptions.IgnoreCase));
                var shape = path == null ? null : game.Texture(path, 512, out unused);
                if (shape == null) return;
                var p = shape.Pixels;
                for (int i = 0; i < p.Length; i += 4) { p[i + 3] = p[i + 2]; p[i] = look.Color.B; p[i + 1] = look.Color.G; p[i + 2] = look.Color.R; }
                look.Transparent = true;
                look.Image = Images.Make(shape.Width, shape.Height, p);
                look.ImageName = Path.GetFileNameWithoutExtension(path) + Number(c);
            }

            // The place in one picture that lies where pixel "i" does in another.
            // Grey hair that the game would colour as it runs.
            static void Brown(byte[] p, int i)
            {
                if (Math.Abs(p[i] - p[i + 2]) > 12) return;
                p[i] = (byte)(p[i] * 0.27); p[i + 1] = (byte)(p[i + 1] * 0.37); p[i + 2] = (byte)(p[i + 2] * 0.52);
            }

            static int Same(Picture from, Picture to, int i)
            {
                return ((int)((long)(i / from.Width) * to.Height / from.Height) * to.Width + (int)((long)(i % from.Width) * to.Width / from.Width)) * 4;
            }

            // Hair cards: one picture says where the strands are, another how far along each strand is, and there is a colour for each end.
            void Hair(Material m, Look look, string changed)
            {
                double[] root = Colour(m, "RootColor") ?? new[] { 0.05, 0.03, 0.02, 1 }, tip = Colour(m, "TipColor") ?? root;
                look.Color = Shown(root);
                bool unused;
                string cards = Picture(m, "DAO Mask"), along = Picture(m, "THV Mask");
                var shape = game.Texture(cards, limit, out unused);
                if (shape == null) return;
                var ends = along == null ? null : game.Texture(along, limit, out unused);
                var rows = Enumerable.Range(0, 3).Select(c => Enumerable.Range(0, 256).Select(i => Byte(Screen(root[c] + (tip[c] - root[c]) * i / 255))).ToArray()).ToArray();
                var p = shape.Pixels;
                for (int i = 0; i < p.Length; i += 4)
                {
                    int v = ends == null ? 128 : ends.Pixels[Same(shape, ends, i / 4) + 2];
                    p[i + 3] = p[i + 1];
                    p[i] = rows[2][v]; p[i + 1] = rows[1][v]; p[i + 2] = rows[0][v];
                }
                look.Transparent = true;
                look.Image = Images.Make(shape.Width, shape.Height, p);
                look.ImageName = Path.GetFileNameWithoutExtension(cards) + "_" + string.Join(",", root.Concat(tip)).Aggregate(17u, (h, c) => h * 31 + c).ToString("x8");
            }

            class Dye { public Picture Cloth; public double[] Low, High, Turn, Shift; }

            // Clothes are painted in up to 15 numbered areas, each a kind of cloth in two colours. One picture gives the
            // numbers of the two areas nearest each spot, and another how far it is from one to the other.
            bool Cloth(Material m, Look look, string changed)
            {
                bool unused;
                string from = Picture(m, "Base_Color") ?? Picture(m, "Base Color");
                var numbers = game.Texture(Picture(m, "ID"), 4096, out unused);
                var shade = from == null || Blank.IsMatch(from) ? null : game.Texture(from, limit, out unused);
                if (numbers == null) return false;
                string mixing = Picture(m, "ID_Blend");
                var blend = mixing == null || Blank.IsMatch(mixing) ? null : game.Texture(mixing, 4096, out unused);
                var kinds = new Dye[16];
                for (int k = 1; k < 16; k++)
                {
                    string cloth = Picture(m, "Swatch_Diffuse[" + k + "]");
                    kinds[k] = new Dye
                    {
                        Low = Colour(m, "Color_Tint_Low[" + k + "]") ?? new[] { 0.5, 0.5, 0.5, 1 }, High = Colour(m, "Color_Tint_High[" + k + "]") ?? new[] { 0.5, 0.5, 0.5, 1 },
                        Turn = Colour(m, "UvRotationScale[" + k + "]") ?? new[] { 4.0, 0, 0, 4 }, Shift = Colour(m, "UvBias[" + k + "]") ?? new double[4], Cloth = cloth == null || Regex.IsMatch(cloth, "/T_(Default|Blank)") ? null : game.Swatch(cloth)
                    };
                }
                int width = shade == null ? 1024 : shade.Width, height = shade == null ? 1024 : shade.Height;
                var p = new byte[width * height * 4];
                Func<int, double, double, int, double> area = (k, u, v, c) =>
                {
                    var one = kinds[k];
                    if (one == null) return 0.5;
                    if (one.Cloth == null) return (one.Low[c] + one.High[c]) / 2;
                    double x = u * one.Turn[0] + v * one.Turn[1] + one.Shift[0], y = u * one.Turn[2] + v * one.Turn[3] + one.Shift[1];
                    int at = (Math.Min(one.Cloth.Height - 1, (int)((y - Math.Floor(y)) * one.Cloth.Height)) * one.Cloth.Width + Math.Min(one.Cloth.Width - 1, (int)((x - Math.Floor(x)) * one.Cloth.Width))) * 4;
                    double a = one.Cloth.Pixels[at + 3] / 255.0;
                    return Over(one.Cloth.Pixels[at + 2 - c] / 255.0, one.Low[c] + (one.High[c] - one.Low[c]) * a);
                };
                Parallel.For(0, height, y =>
                {
                    double v = (y + 0.5) / height;
                    for (int x = 0; x < width; x++)
                    {
                        double u = (x + 0.5) / width;
                        int which = numbers.Pixels[((int)(v * numbers.Height) * numbers.Width + (int)(u * numbers.Width)) * 4 + 2], a = which & 15, b = which >> 4, to = (y * width + x) * 4;
                        double part = blend == null || b == 0 ? 0 : blend.Pixels[((int)(v * blend.Height) * blend.Width + (int)(u * blend.Width)) * 4 + 2] / 255.0;
                        for (int c = 0; c < 3; c++)
                        {
                            double value = area(a, u, v, c);
                            if (part > 0) value += (area(b, u, v, c) - value) * part;
                            if (shade != null) value = Over(value, shade.Pixels[to + 2 - c] / 255.0);
                            p[to + 2 - c] = Byte(value);
                        }
                        p[to + 3] = 255;
                    }
                });
                look.Image = Images.Make(width, height, p);
                look.ImageName = Path.GetFileNameWithoutExtension(from ?? Picture(m, "ID")) + changed;
                return true;
            }

            // Lightens or darkens a colour by another in which half means no change.
            static double Over(double a, double b) { return a < 0.5 ? 2 * a * b : 1 - 2 * (1 - a) * (1 - b); }
        }

        // ---- Pictures ----

        // The same few hundred kinds of cloth are on everything, so small copies of them are kept.
        readonly ConcurrentDictionary<string, Picture> swatches = new ConcurrentDictionary<string, Picture>();

        Picture Swatch(string path)
        {
            Picture known;
            bool unused;
            if (!swatches.TryGetValue(path, out known)) swatches[path] = known = Texture(path, 256, out unused);
            return known;
        }

        Picture Texture(string path, int most, out bool hasAlpha, bool normal = false)
        {
            hasAlpha = false;
            var package = Load(path);
            var thing = package == null ? null : package.Things.FirstOrDefault(t => t.Kind == "Texture2D");
            if (thing == null) return null;
            Reader r;
            Start(package, thing, out r);
            r.Skip(4);
            if (!r.Flag()) return null;
            r.Name();
            r.Long();
            if (package.New) r.Skip(16);
            int width = r.Int(), height = r.Int();
            if (width < 1 || height < 1 || width > 16384 || height > 16384) return null;
            r.Int();
            string kind = r.Text();
            r.Int();
            int levels = r.Int();
            if (levels < 0 || levels > 20) throw new InvalidDataException();
            if (levels == 0 && package.New) return Tiled5(package, r, most, out hasAlpha);
            if (levels == 0 && package.Homes != null) return Tiled(package, r, kind, most, out hasAlpha, normal);
            for (int level = 0; level < levels; level++)
            {
                if (!package.New) r.Flag();
                var bulk = Bulk.Of(package, r);
                int start = r.At;
                if (bulk.Here) r.Skip(bulk.Size);
                width = r.Int(); height = r.Int(); r.Int();
                if (Math.Max(width, height) > most && level + 1 < levels) continue;
                var d = r.Data;
                if (!bulk.Here)
                {
                    d = Read(package, bulk);
                    start = 0;
                    if (d == null) continue;   // the largest version is an extra that may not be installed
                }
                return Decode(kind, d, start, width, height, out hasAlpha, normal);
            }
            return null;
        }

        // Some pictures in the .pak games are kept as small squares with a border round each, zipped one by one, for every size of the picture.
        Picture Tiled(Package package, Reader r, string kind, int most, out bool hasAlpha, bool normal = false)
        {
            hasAlpha = false;
            if (r.Int() != 1 || r.Int() != 1) return null;
            int layers = r.Int(), beside = r.Int(), below = r.Int();
            if (voidtrain && beside > 0 && below > 0 && beside * below > 1) squares[Path.GetFileNameWithoutExtension(package.Path)] = new[] { 1.0 / beside, 1.0 / below, 0, 0 };
            int tile = r.Int(), border = r.Int(), sizes = r.Int(), width = r.Int(), height = r.Int();
            if (layers < 1 || layers > 8 || tile < 8 || tile > 1024 || border < 0 || border > 64 || sizes < 1 || sizes > 20 || width < 1 || height < 1 || width > 16384 || height > 16384) throw new InvalidDataException();
            var lists = new int[3][];
            for (int i = 0; i < 3; i++)
            {
                int count = r.Int();
                if (count < 1 || count > (r.Data.Length - r.At) / 4) throw new InvalidDataException();
                lists[i] = new int[count];
                for (int j = 0; j < count; j++) lists[i][j] = r.Int();
            }
            for (int i = 0; i < layers; i++) { string name = r.Text(); if (i == 0) kind = name; }
            int chunks = r.Int();
            if (chunks < 1 || chunks >= lists[0].Length || lists[1].Length <= sizes) throw new InvalidDataException();
            var bulks = new Bulk[chunks]; var length = new int[chunks]; var packed = new int[chunks];
            for (int i = 0; i < chunks; i++)
            {
                length[i] = r.Int(); r.Skip(4);
                for (int j = 0; j < layers; j++) { int at = r.At; r.Skip(voidtrain ? 5 : 3); if (j == 0) packed[i] = r.Data[at]; }
                bulks[i] = new Bulk(r);
                if (bulks[i].Here) return null;
            }
            int size = 0;
            while (size + 1 < sizes && Math.Max(width >> size, height >> size) > most) size++;
            width = Math.Max(1, width >> size); height = Math.Max(1, height >> size);
            var whole = new Picture { Width = width, Height = height, Pixels = new byte[checked(width * height * 4)] };
            int across = (width + tile - 1) / tile, down = (height + tile - 1) / tile, side = tile + 2 * border, held = -1;
            byte[] data = null; Crunch crunch = null;
            for (int y = 0; y < down; y++)
                for (int x = 0; x < across; x++)
                {
                    long at = 0;
                    for (int bit = 0; bit < 12; bit++) at |= (long)(x >> bit & 1) << 2 * bit | (long)(y >> bit & 1) << 2 * bit + 1;
                    at += lists[1][size];
                    int chunk = 0;
                    while (chunk + 1 < chunks && lists[0][chunk + 1] <= at) chunk++;
                    if (at < 0 || at * layers >= lists[2].Length) throw new InvalidDataException();
                    if (packed[chunk] < 4 || packed[chunk] > 6) return null;
                    if (held != chunk) { data = Read(package, bulks[chunk]); held = chunk; if (data == null) return null; crunch = packed[chunk] == 6 ? new Crunch(data, 0) : null; }
                    int place = (int)at * layers, from = lists[2][place], to = place + 1 < lists[2].Length && (layers > 1 || at + 1 < lists[0][chunk + 1]) ? lists[2][place + 1] : length[chunk];
                    if (from < 0 || to <= from + 2 || to > data.Length) throw new InvalidDataException();
                    byte[] square;
                    if (crunch != null)
                    {
                        if (crunch.Width != side || crunch.Height != side || kind != (crunch.Format == 0 ? "PF_DXT1" : "PF_DXT5")) return null;
                        square = crunch.Blocks(data, from, to - from);
                    }
                    else if (packed[chunk] == 4) { square = new byte[to - from]; Buffer.BlockCopy(data, from, square, 0, square.Length); }
                    else
                        using (var zip = new System.IO.Compression.DeflateStream(new MemoryStream(data, from + 2, to - from - 2), System.IO.Compression.CompressionMode.Decompress))
                        {
                            square = new byte[side * side * 4];
                            int n, have = 0;
                            while (have < square.Length && (n = zip.Read(square, have, square.Length - have)) > 0) have += n;
                        }
                    var piece = Decode(kind, square, 0, side, side, out hasAlpha, normal);
                    if (piece == null) return null;
                    int wide = Math.Min(tile, width - x * tile), high = Math.Min(tile, height - y * tile);
                    for (int row = 0; row < high; row++) Buffer.BlockCopy(piece.Pixels, ((row + border) * side + border) * 4, whole.Pixels, ((y * tile + row) * width + x * tile) * 4, wide * 4);
                }
            return whole;
        }

        static Picture Decode(string kind, byte[] d, int start, int width, int height, out bool hasAlpha, bool normal = false)
        {
            hasAlpha = kind == "PF_DXT5" || kind == "PF_DXT3" || kind == "PF_BC7" || kind == "PF_B8G8R8A8" || kind == "PF_DXT1";
            var picture = new Picture { Width = width, Height = height, Pixels = new byte[checked(width * height * 4)] };
            var p = picture.Pixels;
            int blocks = ((width + 3) / 4) * ((height + 3) / 4);
            Action<long> need = size => { if (size > d.Length - start) throw new InvalidDataException(); };
            switch (kind)
            {
                case "PF_DXT1": need(8L * blocks); Dds.Blocks(d, start, width, height, "DXT1", p); break;
                case "PF_DXT3": need(16L * blocks); Dds.Blocks(d, start, width, height, "DXT3", p); break;
                case "PF_DXT5": need(16L * blocks); Dds.Blocks(d, start, width, height, "DXT5", p); break;
                case "PF_BC7": need(16L * blocks); Bc7.Decode(d, start, width, height, p); break;
                case "PF_BC4": need(8L * blocks); Bc7.Grey(d, start, width, height, 8, false, p); break;
                case "PF_BC5": need(16L * blocks); if (normal) Bc7.Normal(d, start, width, height, p); else Bc7.Grey(d, start, width, height, 16, false, p); break;
                case "PF_B8G8R8A8": need(p.Length); Buffer.BlockCopy(d, start, p, 0, p.Length); break;
                case "PF_G8": need(width * height); for (int i = 0; i < width * height; i++) { p[4 * i] = p[4 * i + 1] = p[4 * i + 2] = d[start + i]; p[4 * i + 3] = 255; } break;
                default: return null;
            }
            if (normal)
            {
                if (kind == "PF_BC4" || kind == "PF_G8") return null;
                // Unreal's DirectX tangent normals use the opposite green direction to Blender.
                for (int i = 0; i < p.Length; i += 4) { p[i + 1] = (byte)(255 - p[i + 1]); p[i + 3] = 255; }
                hasAlpha = false;
            }
            return picture;
        }
    }
}
