using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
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
    // Trainz Railroad Simulator 2022 and Trainz A New Era. Everything is in .tzarc packages. Each thing in the game ("asset") has a folder in one, with its settings
    // (config.chump), shapes (.trainzmesh, the older .im, and .srt trees) and pictures (.texture). The settings say which shapes make up the
    // thing and where they go, so a wagon gets its doors, hoses and bogies. A New Era has a package for each thing, not squeezed, and some plain folders.
    // Trainz Simulator 12 keeps the same things in ten .ja archives.
    partial class Trainz
    {
        static InvalidDataException Bad() { return new InvalidDataException(); }

        static bool Damaged(Exception e)
        {
            return e is IOException || e is InvalidDataException || e is ArgumentException || e is IndexOutOfRangeException || e is OverflowException || e is UnauthorizedAccessException
                || e is KeyNotFoundException || e is NullReferenceException || e is InvalidOperationException || e is FormatException;
        }

        // ---- Packages ----

        // The contents are one long run of files, squeezed in blocks of 65,000 bytes.
        class Pack
        {
            const int Block = 65000;
            public readonly Dictionary<string, long[]> Files = new Dictionary<string, long[]>(StringComparer.OrdinalIgnoreCase);
            public readonly VFile File;
            readonly string disk; readonly long[] starts; readonly long length; FileStream held;
            readonly Dictionary<int, byte[]> recent = new Dictionary<int, byte[]>(); readonly Queue<int> order = new Queue<int>();

            public Pack(VFile file, CancellationToken cancel)
            {
                File = file; disk = file.DiskPath;
                held = Open(); string under = ""; long at = 0;
                try
                {
                    var stream = held; var head = new byte[20]; Fill(stream, head, 12); if (head[0] == 'A' && head[1] == 'R' && head[2] == 'C' && head[3] == 'H') { Old = true; Index(stream, cancel); return; } if (head[0] != 'T' || head[1] != 'Z' || head[2] != 'a' || head[3] != 'c') throw Bad();
                    if (Big(head, 4) == 1) { length = stream.Length; at = 8; under = "content/" + Path.GetFileNameWithoutExtension(disk) + "/"; }
                    else
                    {
                    if (Big(head, 4) != 2) throw Bad(); stream.Position = 0; Fill(stream, head, 20); length = BitConverter.ToInt64(head, 8); long count = BitConverter.ToUInt32(head, 16); if (length < 8 || count < 1 || count * 3 > stream.Length) throw Bad();
                    var sizes = new byte[count * 2]; Fill(stream, sizes, sizes.Length); starts = new long[count + 1]; starts[0] = 20 + sizes.Length;
                    for (int i = 0; i < count; i++) starts[i + 1] = starts[i] + BitConverter.ToUInt16(sizes, 2 * i) + 1;
                    }
                    List(at, under, cancel);
                }
                catch { Rest(); throw; }
            }

            // Trainz Simulator 12. The list of files is at the end: 296 bytes each, with the place, the packed size, the name and the real size.
            public readonly bool Old;
            void Index(Stream stream, CancellationToken cancel)
            {
                var head = new byte[44]; stream.Position = 0; Fill(stream, head, 44); long count = BitConverter.ToUInt32(head, 20), at = BitConverter.ToUInt32(head, 24); if (at + 8 + 296 * count > stream.Length || count > 1000000) throw Bad();
                stream.Position = at; Fill(stream, head, 8); if (Encoding.ASCII.GetString(head, 0, 4) != "IDX ") throw Bad(); var row = new byte[296 * 256]; int have = 0, p = 0;
                for (long i = 0; i < count; i++, p += 296)
                {
                    if (p == have) { cancel.ThrowIfCancellationRequested(); have = (int)Math.Min(256, count - i) * 296; Fill(stream, row, have); p = 0; }
                    long place = BitConverter.ToUInt32(row, p), packed = BitConverter.ToUInt32(row, p + 4), size = BitConverter.ToUInt32(row, p + 268); int n = 0; while (n < 260 && row[p + 8 + n] != 0) n++;
                    string name = Encoding.GetEncoding(1252).GetString(row, p + 8, n).Replace('\\', '/'); int cut = name.IndexOf('/'); if (!name.StartsWith("hash-", StringComparison.OrdinalIgnoreCase) || cut < 0 || name.IndexOfAny(Path.GetInvalidPathChars()) >= 0 || place + packed > stream.Length) continue;
                    Files["content" + name.Substring(cut)] = new[] { place, size, packed };
                }
                // The oldest shapes (.pm) are the same inside as the later ones (.im).
                foreach (string name in Files.Keys.Where(k => k.EndsWith(".pm", StringComparison.OrdinalIgnoreCase)).ToList()) { string later = name.Substring(0, name.Length - 2) + "im"; if (!Files.ContainsKey(later)) Files[later] = Files[name]; }
            }

            byte[] Unpacked(long[] f)
            {
                if (f[2] > 512 << 20) throw Bad(); var d = new byte[f[2]];
                lock (recent) { var stream = held ?? Open(); try { stream.Position = f[0]; Fill(stream, d, d.Length); } finally { if (stream != held) stream.Dispose(); } }
                if (d.Length < 12 || d[0] != 'C' || d[1] != 'F' || d[2] != 'I' || d[3] != 'L' || BitConverter.ToInt32(d, 8) != f[1]) return d;
                // Pieces of up to 16 KB: the size, whose highest bit says that the piece isn't squeezed, and then the piece.
                var o = new byte[f[1]]; int p = 12, at = 0; var left = new byte[256]; var right = new byte[256]; var plain = new bool[256]; var stack = new byte[600];
                while (p + 2 <= d.Length && at < o.Length)
                {
                    int n = d[p] | d[p + 1] << 8; bool stored = n > 32767; n &= 32767; p += 2; int end = p + n; if (end > d.Length) throw Bad();
                    if (stored) { if (n > o.Length - at) throw Bad(); Buffer.BlockCopy(d, p, o, at, n); at += n; p = end; continue; }
                    // Bytes that the piece doesn't use stand for pairs of others, and those for pairs again.
                    while (p < end)
                    {
                        for (int c = 0; c < 256; c++) plain[c] = true;
                        for (int c = 0; c < 256; )
                        {
                            int k = d[p++]; if (k > 127) { c += k - 127; continue; }
                            for (k++; k > 0; k--, c++) { if (c > 255) throw Bad(); left[c] = d[p++]; if (left[c] != c) { right[c] = d[p++]; plain[c] = false; } }
                        }
                        int stop = (d[p] << 8 | d[p + 1]) + p + 2; p += 2; if (stop > end) throw Bad();
                        for (; p < stop; p++)
                        {
                            int deep = 1; stack[0] = d[p];
                            while (deep > 0) { byte c = stack[--deep]; if (plain[c]) o[at++] = c; else { if (deep > 590) throw Bad(); stack[deep++] = right[c]; stack[deep++] = left[c]; } }
                        }
                    }
                }
                if (at != o.Length) throw Bad(); return o;
            }

            // A plain folder of files.
            public Pack(VFile file, string folder)
            {
                File = file; disk = folder; string under = "content/" + Path.GetFileName(folder) + "/"; Loose = true;
                foreach (var f in new DirectoryInfo(folder).EnumerateFiles("*", SearchOption.AllDirectories)) Files[under + f.FullName.Substring(folder.Length + 1).Replace('\\', '/')] = new[] { 0, f.Length };
            }
            public readonly bool Loose;

            // The package stays open while the list is made.
            public void Rest() { if (held != null) held.Dispose(); held = null; }

            void List(long at, string under, CancellationToken cancel)
            {
                var top = Read(at, 4); int files = Big(top, 0); if (files < 0 || files > 5000000) throw Bad();
                var names = new List<KeyValuePair<string, long>>(); at += 4; var part = new byte[0]; int p = 0;
                for (int i = 0; i < files; i++)
                {
                    if (p + 270 > part.Length) { cancel.ThrowIfCancellationRequested(); at += p; part = Read(at, (int)Math.Min(starts == null ? 1 << 14 : 1 << 20, length - at)); p = 0; }
                    int n = part[p]; string name = Encoding.UTF8.GetString(part, p + 1, n); long size = (long)(uint)Big(part, p + 1 + n) << 32 | (uint)Big(part, p + 5 + n); p += 9 + n;
                    if (size < 0 || size > length) throw Bad(); names.Add(new KeyValuePair<string, long>(name, size));
                }
                at += p + 4;
                foreach (var f in names) { if (at + f.Value > length) break; if (f.Key.IndexOfAny(Path.GetInvalidPathChars()) < 0) Files[under + f.Key] = new[] { at, f.Value }; at += f.Value; }
            }

            FileStream Open() { return new FileStream(disk, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete); }
            static void Fill(Stream s, byte[] d, int n) { int got = 0; while (got < n) { int r = s.Read(d, got, n - got); if (r <= 0) throw Bad(); got += r; } }

            public byte[] Read(string name)
            {
                long[] f; if (!Files.TryGetValue(name, out f)) throw new FileNotFoundException(); if (f[1] > 512 << 20) throw Bad(); if (f.Length > 2) return Unpacked(f);
                if (Loose) return System.IO.File.ReadAllBytes(Path.Combine(disk, name.Substring(name.IndexOf('/', 8) + 1).Replace('/', '\\'))); return Read(f[0], (int)f[1]);
            }

            // An encrypted file is a 2, a check number and the real size, and then whole blocks of 4,096 bytes.
            public bool Sealed(string name)
            {
                var f = Files[name]; if (Loose || f.Length > 2 || f[1] < 4108 || (f[1] - 12) % 4096 != 0) return false; var d = Read(f[0], 4); return d[0] == 2 && d[1] == 0 && d[2] == 0 && d[3] == 0;
            }

            byte[] Read(long at, int size)
            {
                if (size < 0 || at < 0 || at + size > length) throw Bad(); var result = new byte[size]; int done = 0;
                lock (recent)
                {
                    var stream = held; if (starts == null) { if (stream == null) stream = Open(); try { stream.Position = at; Fill(stream, result, size); } finally { if (stream != held) stream.Dispose(); } return result; }
                    try
                    {
                        while (done < size)
                        {
                            int block = (int)((at + done) / Block), from = (int)((at + done) % Block); byte[] d; if (block < 0 || block + 1 >= starts.Length) throw Bad();
                            if (!recent.TryGetValue(block, out d))
                            {
                                if (stream == null) stream = Open();
                                var packed = new byte[starts[block + 1] - starts[block]]; stream.Position = starts[block]; Fill(stream, packed, packed.Length);
                                d = new byte[(int)Math.Min(Block, length - (long)block * Block)];
                                using (var inflate = new DeflateStream(new MemoryStream(packed, 2, packed.Length - 2), CompressionMode.Decompress)) Fill(inflate, d, d.Length);
                                recent[block] = d; order.Enqueue(block); if (order.Count > 64) recent.Remove(order.Dequeue());
                            }
                            int n = Math.Min(size - done, d.Length - from); if (n <= 0) throw Bad(); Buffer.BlockCopy(d, from, result, done, n); done += n;
                        }
                    }
                    finally { if (stream != held) stream.Dispose(); }
                }
                return result;
            }
        }

        static int Big(byte[] d, int p) { return d[p] << 24 | d[p + 1] << 16 | d[p + 2] << 8 | d[p + 3]; }
        static float BigSingle(byte[] d, int p) { return BitConverter.ToSingle(new[] { d[p + 3], d[p + 2], d[p + 1], d[p] }, 0); }

        // ---- Settings ----

        // Named values: a group of more settings, numbers, words, or the number of another asset ("kuid").
        class Settings
        {
            public readonly List<KeyValuePair<string, object>> All = new List<KeyValuePair<string, object>>();
            public object this[string name] { get { foreach (var x in All) if (x.Key.Equals(name, StringComparison.OrdinalIgnoreCase)) return x.Value; return null; } }
            public Settings Group(string name) { return this[name] as Settings; }
            public string Text(string name) { return this[name] as string ?? ""; }
            public double[] Numbers(string name) { return this[name] as double[]; }
            public double Number(string name, double other)
            {
                var v = this[name]; var many = v as double[]; if (many != null && many.Length > 0) return many[0];
                double x; return v is string && double.TryParse((string)v, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out x) ? x : other;
            }

            public static Settings Read(byte[] d) { if (d.Length < 16 || d[0] != 'A' || d[1] != 'C' || d[2] != 'S' || d[3] != '$') throw Bad(); return Read(d, 16, d.Length, 0); }

            static Settings Read(byte[] d, int p, int end, int depth)
            {
                var s = new Settings(); if (depth > 30) throw Bad();
                while (p + 6 <= end)
                {
                    int size = BitConverter.ToInt32(d, p); p += 4; if (size < 2 || size > end - p) throw Bad();
                    int next = p + size, n = d[p]; if (n + 2 > size) throw Bad(); string name = Encoding.UTF8.GetString(d, p + 1, Math.Max(0, n - 1)); int kind = d[p + 1 + n], at = p + 2 + n, left = next - at; object v = null;
                    if (kind == 0) v = Read(d, at, next, depth + 1);
                    else if (kind == 1) v = Enumerable.Range(0, left / 4).Select(i => (double)BitConverter.ToInt32(d, at + 4 * i)).ToArray();
                    else if (kind == 2) v = Enumerable.Range(0, left / 4).Select(i => (double)BitConverter.ToSingle(d, at + 4 * i)).ToArray();
                    else if (kind == 3) v = Words(d, at, left);
                    else if (kind == 13 && left >= 8) v = BitConverter.ToUInt64(d, at);
                    s.All.Add(new KeyValuePair<string, object>(name, v)); p = next;
                }
                return s;
            }

            static readonly Encoding Strict = new UTF8Encoding(false, true);
            static string Words(byte[] d, int at, int n)
            {
                while (n > 0 && d[at + n - 1] == 0) n--;
                try { return Strict.GetString(d, at, n); } catch (ArgumentException) { return Encoding.GetEncoding(1252).GetString(d, at, n); }
            }
        }

        // The number of an asset without its version, so that a newer version is found as well.
        static ulong Plain(ulong kuid) { return kuid & ~(0xFEUL << 24); }
        static int Version(ulong kuid) { return (int)(kuid >> 25 & 0x7F); }
        static string Label(ulong kuid) { int user = (int)(uint)kuid; if (user >= 0) user &= 0x1FFFFFF; return user + " " + (int)(kuid >> 32); }

        class Asset
        {
            public Pack Pack; public string Root; public Settings Config; public ulong Kuid;
            public readonly List<string> Files = new List<string>();   // below Root
            public Dictionary<string, string> Named;   // by file name alone
            public string Kind { get { return Config.Text("kind").ToLowerInvariant(); } }
            public bool Has(string path) { return Pack.Files.ContainsKey(Root + path); }
            public byte[] Read(string path) { return Pack.Read(Root + path); }
            public bool Locked;   // the maker or the game encrypted its shapes and pictures: these are left alone
        }

        public int Locked;   // models left out for that
        readonly Dictionary<ulong, Asset> assets = new Dictionary<ulong, Asset>();
        readonly Dictionary<string, Asset> byRoot = new Dictionary<string, Asset>();

        // ---- Finding models ----

        static bool IsShape(string path) { return path.EndsWith(".trainzmesh", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".im", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".srt", StringComparison.OrdinalIgnoreCase); }
        // Coarser versions for far away, versions with snow, and shadows.
        static readonly Regex Lesser = new Regex(@"lod_?-?[1-9]|_low\b|shadow|_shad\b|(^|/)shad|nightmode|night\b|invisible|_snow|_winter|collision|selection_?box|night-?base|corona|coupling_?plane|inviso|dummy", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        public List<ModelEntry> Scan(string root, List<Source> sources, CancellationToken cancel)
        {
            var entries = new List<ModelEntry>(); string folder = new[] { Path.Combine(root, "resources", "builtin"), Path.Combine(root, "builtin"), root }.FirstOrDefault(f => Directory.Exists(f) && Packages(f).Any());
            if (folder == null) return entries; var home = Source.Folder(root); sources.Add(home);
            var paths = Packages(folder).ToList(); var lists = new List<Asset>[paths.Count];
            Action<int> open = index =>
            {
                string path = paths[index]; Pack pack = null; var mine = new List<Asset>();
                try
                {
                    bool loose = path.EndsWith(".chump", StringComparison.OrdinalIgnoreCase); string near = path.Substring(root.TrimEnd('\\', '/').Length).TrimStart('\\').Replace('\\', '/'); VFile file; lock (home) { home.Add(near); file = home.Files[near]; }
                    pack = loose ? new Pack(file, Path.GetDirectoryName(path)) : new Pack(file, cancel); var here = new Dictionary<string, Asset>(StringComparer.OrdinalIgnoreCase);
                    foreach (string name in pack.Files.Keys)
                    {
                        if (!name.StartsWith("content/", StringComparison.OrdinalIgnoreCase)) continue; int cut = name.IndexOf('/', 8); if (cut < 0) continue;
                        string at = name.Substring(0, cut + 1); Asset a; if (!here.TryGetValue(at, out a)) here[at] = a = new Asset { Pack = pack, Root = at }; a.Files.Add(name.Substring(cut + 1));
                    }
                    foreach (var a in here.Values.OrderBy(a => pack.Files[a.Root + a.Files[0]][0]))
                    {
                        cancel.ThrowIfCancellationRequested(); if (!a.Has("config.chump")) continue;
                        try { a.Config = Settings.Read(a.Read("config.chump")); } catch (Exception e) { if (!Damaged(e)) throw; continue; }
                        a.Kuid = a.Config["kuid"] is ulong ? (ulong)a.Config["kuid"] : 0; if (a.Kuid == 0) continue; mine.Add(a);
                        string shape = a.Files.FirstOrDefault(IsShape); if (shape != null) a.Locked = pack.Sealed(a.Root + shape);
                    }
                }
                catch (Exception e) { if (!Damaged(e)) throw; }
                finally { if (pack != null) pack.Rest(); }
                lists[index] = mine;
            };
            // Thousands of small packages go quicker several at a time.
            if (paths.Count < 50) for (int i = 0; i < paths.Count; i++) { cancel.ThrowIfCancellationRequested(); open(i); }
            else
                try { System.Threading.Tasks.Parallel.For(0, paths.Count, new System.Threading.Tasks.ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = cancel }, open); }
                catch (AggregateException e) { cancel.ThrowIfCancellationRequested(); System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(e.InnerExceptions[0]).Throw(); }
            foreach (var a in lists.SelectMany(l => l)) { Asset other; if (assets.TryGetValue(Plain(a.Kuid), out other) && Version(other.Kuid) >= Version(a.Kuid)) continue; assets[Plain(a.Kuid)] = a; }
            var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            Action<Asset, string, string, string> add = (a, item, place, name) =>
            {
                string own = name; if (!taken.Add(place + "/" + name)) { name = own + " (" + Label(a.Kuid) + ")"; for (int i = 2; !taken.Add(place + "/" + name); i++) name = own + " (" + Label(a.Kuid) + ", " + i + ")"; }
                entries.Add(new ModelEntry { File = a.Pack.File, Item = a.Root + "|" + item, Name = name, Folder = place });
            };
            foreach (var a in assets.Values.OrderBy(a => a.Root, StringComparer.OrdinalIgnoreCase))
            {
                byRoot[a.Root] = a; var shapes = a.Files.Where(IsShape).ToList(); string name = Tidy(a.Config.Text("username")), place = Place(a); if (name == "" && a.Pack.Old) { name = a.Config.Text("asset-filename").Replace('\\', '/'); name = Tidy(name.Substring(name.LastIndexOf('/') + 1)); } if (name == "") name = Label(a.Kuid); if (place == null || Useless.IsMatch(name) || a.Pack.Old && Regex.IsMatch(name, @"\bbikini\b|girl\d*b$", RegexOptions.IgnoreCase)) continue;
                bool library = a.Kind == "mesh" || a.Kind == "library"; var table = Pieces(a);
                if (a.Locked || table.Count > 0 && (table.All(p => p.Owner.Locked) || table.Any(p => p.Owner.Locked && p.Name.Equals("default", StringComparison.OrdinalIgnoreCase)))) { if (table.Count > 0 || shapes.Count > 0) Locked += library ? Math.Max(1, shapes.Count(f => !Lesser.IsMatch(f))) : 1; continue; }
                if (!library) { if (table.Count > 0) add(a, "", place, name); continue; }
                // A library is a collection of separate shapes for other things to use.
                var single = shapes.Where(f => !Lesser.IsMatch(f) && a.Pack.Files[a.Root + f][1] > 200).ToList(); single.RemoveAll(f => SnowTwin(f, a));
                if (single.Count == 0 && table.Count > 0) add(a, "", place, name);
                else if (single.Count == 1) add(a, single[0], place, name);
                else foreach (string f in single) add(a, f, place + "/" + name, Regex.Replace(Path.GetFileNameWithoutExtension(f), "_?lod_?0n?$", "", RegexOptions.IgnoreCase));
            }
            return entries;
        }

        // The packages themselves, or those in the "content" folder of each library.
        static IEnumerable<string> Packages(string folder)
        {
            var own = Directory.GetFiles(folder, "*.tzarc"); if (own.Length == 0) own = Directory.GetFiles(folder, "*.ja"); if (own.Length > 0) return own.OrderBy(f => f, StringComparer.OrdinalIgnoreCase);
            return Directory.GetDirectories(folder).Select(d => Path.Combine(d, "content")).Where(Directory.Exists)
                .SelectMany(d => Directory.GetFiles(d, "*.tzarc").Concat(Directory.GetDirectories(d).Select(x => Path.Combine(x, "config.chump")).Where(File.Exists))).OrderBy(f => f, StringComparer.OrdinalIgnoreCase);
        }

        // "stones1alod0ns" is "stones1alod0n" with snow.
        static bool SnowTwin(string file, Asset a)
        {
            string ext = Path.GetExtension(file), stem = file.Substring(0, file.Length - ext.Length);
            return stem.EndsWith("s", StringComparison.OrdinalIgnoreCase) && a.Has(stem.Substring(0, stem.Length - 1) + ext);
        }

        static readonly Regex Useless = new Regex(@"\binvisible\b|^null\b|\bdummy\b|\btrigger\b|\bbeach girl", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        static string Tidy(string name) { name = Regex.Replace(name, @"[\x00-\x1F]+", " ").Replace('/', '-').Replace('\\', '-').Replace('|', '-'); return Regex.Replace(name, " +", " ").Trim(); }

        // The game sorts its content with two-letter codes.
        static string Place(Asset a)
        {
            string code = a.Config.Text("category-class").Trim().ToUpperInvariant(), kind = a.Kind; char c = code == "" ? ' ' : code[0];
            switch (kind)
            {
                case "traincar": return "Trains/" + (c == 'A' ? "Locomotives" : c == 'P' ? "Carriages" : c == 'X' ? "Wagons" : "Other");
                case "bogey": return "Trains/Bogies";
                case "pantograph": return a.Pack.Old ? "Trains/Pantographs" : null;
                case "interior": return "Trains/Cabs";
                case "product": return "Goods";
                case "mesh": case "library": return "Collections";
                case "industry": return "Industries";
                case "mosignal": case "mospeedboard": return "Track and signals/Signals and signs";
                case "mojunction": case "mocrossing": case "fixedtrack": case "turntable": case "interlocking-tower": return "Track and signals/Junctions and crossings";
                case "bridge": return "Track and signals/Bridges and tunnels";
                case "track": return c == 'T' ? "Track and signals/Track" : c == 'S' && code == "SV" ? "Trees and plants/Rows" : "Fences, roads and more";
                case "scenery": case "buildable": break;
                default: return null;
            }
            string name = a.Config.Text("username"); if (Regex.IsMatch(name, @"ground cover|clutter|\bgrass", RegexOptions.IgnoreCase)) return "Trees and plants/Ground cover";
            if (c == 'H' && Regex.IsMatch(name, @"house|building|factory|warehouse|\bshop|station", RegexOptions.IgnoreCase)) return "Buildings";
            if (Regex.IsMatch(name, @"_Traffic$|^Carz |\b(truck|van|fork ?lift|tractor|bulldozer|excavator|digger|bus)\b", RegexOptions.IgnoreCase)) return "Vehicles";
            if (name.StartsWith("RS ")) return "Track and signals/Signals and signs";
            if (Regex.IsMatch(name, @"^Rp ?[A-Za-z]| Pose \d")) return "People and animals";
            if (c != 'B' && c != 'I' && Regex.IsMatch(name, @"\b(plants?|flowers?|fern|shrub|bush|tree|stump|spruce|pine|birch|willow|oak|maple)\b", RegexOptions.IgnoreCase)) return "Trees and plants";
            if (c != 'B' && Regex.IsMatch(name, @"\b(rocks?|stones?|cliff|boulders?)\b", RegexOptions.IgnoreCase)) return "Rocks";
            switch (c)
            {
                case 'B': return "Buildings";
                case 'F': return "Trees and plants";
                case 'G': case 'E': return "Trees and plants/Ground cover";
                case 'O': return "People and animals";
                case 'V': return "Vehicles";
                case 'W': case 'T': case 'M': return "Track and signals/Signals and signs";
                case 'I': return "Industries";
                default: return "Scenery";
            }
        }

        // ---- What a thing is made of ----

        class Piece { public string Name, File, At, Parent; public Asset Owner; public double[] Position, Turn; public double Scale = 1; public bool Moves; }

        // A file's name without folder and ending. A damaged file can have letters in it that Windows doesn't take.
        static string Stem(string path) { path = path.Substring(path.LastIndexOfAny(new[] { '/', '\\' }) + 1); int dot = path.LastIndexOf('.'); return dot < 0 ? path : path.Substring(0, dot); }

        static bool On(Settings s, string name, bool other) { return s.Number(name, other ? 1 : 0) != 0; }

        List<Piece> Pieces(Asset a)
        {
            var table = a.Config.Group("mesh-table"); var found = new List<Piece>(); var spare = new List<Piece>();
            if (table != null)
            {
                var groups = table.All.Where(x => x.Value is Settings).Select(x => new KeyValuePair<string, Settings>(x.Key, (Settings)x.Value)).ToList();
                Func<Settings, double[]> seasons = s => s.Numbers("mesh-season"); var all = groups.Select(g => seasons(g.Value)).Where(s => s != null && s.Length > 0).SelectMany(s => s).ToList(); double season = all.Count > 0 ? all.Min() : 0;
                double finest = groups.Select(g => g.Value.Number("lod-level", 0)).DefaultIfEmpty(0).Min();
                foreach (var g in groups)
                {
                    var s = g.Value; var when = seasons(s); if (s["night-mesh-base"] != null || g.Key.IndexOf("shadow", StringComparison.OrdinalIgnoreCase) >= 0 || s.Number("lod-level", finest) != finest || when != null && when.Length > 0 && !when.Contains(season)) continue;
                    // Snow lying on a roof is a part of its own. The game only shows it in winter.
                    if (groups.Count > 1 && Regex.IsMatch(g.Key + "|" + Stem(s.Text("mesh")), @"(^|[|_\-\s])snow(?!.?pl)", RegexOptions.IgnoreCase)) continue;
                    var owner = a; if (s["mesh-asset"] is ulong && !assets.TryGetValue(Plain((ulong)s["mesh-asset"]), out owner)) continue;
                    string file = Shape(owner, s.Text("mesh")); if (file == null || file.IndexOf("shadow", StringComparison.OrdinalIgnoreCase) >= 0) continue;
                    var piece = new Piece { Name = g.Key, File = file, Owner = owner, At = s.Text("att"), Parent = s.Text("att-parent"), Position = s.Numbers("position"), Turn = s.Numbers("orientation"), Moves = s.Text("anim") != "" };
                    // Trees and stones vary in size: this is the middle one.
                    var sizes = s.Numbers("mesh-scale"); if (sizes != null && sizes.Length > 0 && sizes.Average() > .001 && sizes.Average() < 1000) piece.Scale = sizes.Average();
                    if (On(s, "auto-create", false) && s.Number("opacity", 1) > 0) found.Add(piece); else spare.Add(piece);
                }
                if (found.Count == 0 && spare.Count > 0) found.Add(spare.FirstOrDefault(p => p.Name.Equals("default", StringComparison.OrdinalIgnoreCase)) ?? spare[0]);
            }
            if (found.Count == 0)
            {
                string named = a.Config.Text("asset-filename"), file = named == "" ? null : Shape(a, named) ?? Shape(a, named + "_body/" + named + "_body") ?? Shape(a, named + "/" + named);
                if (file == null) file = a.Files.Where(f => IsShape(f) && !Lesser.IsMatch(f)).OrderByDescending(f => a.Pack.Files[a.Root + f][1]).FirstOrDefault();
                if (file != null) found.Add(new Piece { Name = "default", File = file, Owner = a, At = "", Parent = "" });
            }
            return found;
        }

        static readonly Regex Steps = new Regex("mesh\\s*\\(\\s*\"?([0-9.]+)\"?\\s*\\)\\s*\\{[^}]*?name\\s*=\\s*\"([^\"]+)\"", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        // The settings name a shape, or a list of finer and coarser ones (.lm).
        static string Shape(Asset a, string name)
        {
            name = Clean(name); if (name == "") return null;
            if (name.EndsWith(".lm", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".lm.txt", StringComparison.OrdinalIgnoreCase))
            {
                string list = name.EndsWith(".txt", StringComparison.OrdinalIgnoreCase) ? name : name + ".txt"; if (!a.Has(list)) return null; string words;
                try { words = Encoding.UTF8.GetString(a.Read(list)); } catch (Exception e) { if (!Damaged(e)) throw; return null; }
                string near = list.Contains("/") ? list.Substring(0, list.LastIndexOf('/') + 1) : "";
                foreach (var m in Steps.Matches(words).Cast<Match>().OrderByDescending(m => { double x; return double.TryParse(m.Groups[1].Value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out x) ? x : 0; }))
                { string file = Exact(a, Clean(near + m.Groups[2].Value)) ?? Exact(a, Clean(m.Groups[2].Value)); if (file != null) return file; }
                return null;
            }
            return Exact(a, name);
        }

        static string Exact(Asset a, string name)
        {
            if (IsShape(name) && a.Has(name)) return name; string stem = Regex.Replace(name, @"\.(im|pm|trainzmesh|srt|fbx|spm)$", "", RegexOptions.IgnoreCase);
            foreach (string ext in new[] { ".trainzmesh", ".im", ".srt" }) if (a.Has(stem + ext)) return stem + ext; return null;
        }

        static string Clean(string path)
        {
            var parts = new List<string>(); foreach (string p in path.Replace('\\', '/').Split('/')) if (p == "..") { if (parts.Count > 0) parts.RemoveAt(parts.Count - 1); } else if (p.Trim() != "" && p != ".") parts.Add(p.Trim());
            return string.Join("/", parts);
        }

        // ---- Shapes ----

        class Mount { public string Name; public Matrix3D Place; }
        class Slice
        {
            public string Name, Shader, Picture; public Color? Plain; public Matrix3D Place = Matrix3D.Identity;
            public Point3D[] Points; public Vector3D[] Normals; public Point[] Uvs; public int[] Faces;
        }
        class Form { public readonly List<Slice> Slices = new List<Slice>(); public readonly List<Mount> Mounts = new List<Mount>(); }

        static Form Read(Asset a, string file)
        {
            var d = a.Read(file); if (d.Length < 8) throw Bad(); string mark = Encoding.ASCII.GetString(d, 0, 4);
            return mark == "tzMF" ? New(d) : mark == "JIRF" ? Old(d) : mark == "SRT " ? (d.Length > 100 && d[5] == '5' ? OldTree(d) : Tree(d)) : null;
        }

        static Matrix3D Matrix(double x, double y, double z, double w, double px, double py, double pz)
        {
            var q = new Quaternion(x, y, z, w); var m = Matrix3D.Identity; double n = x * x + y * y + z * z + w * w; if (n > 1e-9 && n < 1e9) { q.Normalize(); m.Rotate(q); } m.OffsetX = px; m.OffsetY = py; m.OffsetZ = pz; return m;
        }

        // The newer shapes. Headings have their biggest byte first, points and faces their smallest.
        static Form New(byte[] d)
        {
            var form = new Form(); int p = 52; if (Big(d, 4) != 2) throw Bad(); int bones = Big(d, 12), slices = Big(d, 16), mounts = Big(d, 20); if (bones < 0 || slices < 0 || mounts < 0 || bones + (long)slices + mounts > 100000) throw Bad();
            Func<string> tag = () => { int n = d[p]; string s = Encoding.UTF8.GetString(d, p + 1, n); p += 1 + n; return s; };
            Func<string> words = () => { int n = BitConverter.ToInt32(d, p); if (n < 0 || n > d.Length - p - 4) throw Bad(); string s = Encoding.UTF8.GetString(d, p + 4, n).TrimEnd('\0'); p += 4 + n; return s; };
            for (int i = 0; i < bones; i++) { tag(); tag(); p += 28; }
            for (int i = 0; i < slices; i++)
            {
                p += 17; string layout = words(); int points = Big(d, p), corners = Big(d, p + 4), stride = Big(d, p + 8); p += 12; if (points < 0 || corners < 0 || stride < 12 || stride > 512) throw Bad();
                int at = p, wide = points > 65536 ? 4 : 2; long faces = at + (long)points * stride; if (faces + (long)corners * wide > d.Length) throw Bad(); p = (int)faces + corners * wide;
                string shader = words(), name = words(); p += 5; double[] tint = { BigSingle(d, p), BigSingle(d, p + 4), BigSingle(d, p + 8) }; p += 16;
                var slice = new Slice { Name = name, Shader = shader }; int pictures = Big(d, p); p += 4;
                for (int k = 0; k < pictures; k++) { string use = words(), file = words(); if (use == "txAlbedo" || use == "texture0") slice.Picture = file; else if (use == "texReflect" && slice.Picture == null) slice.Picture = file; }
                int numbers = Big(d, p); p += 4;
                for (int k = 0; k < numbers; k++) { words(); int kind = BitConverter.ToInt32(d, p), many = d[p + 4] << 8 | d[p + 5]; p += 6 + many * (kind == 7 ? 16 : kind == 6 ? 12 : kind == 5 ? 8 : 4); }
                if (slice.Picture == null) slice.Plain = Tone(tint);
                // The layout is written as "P3f" for a place of three numbers, "N3f", "T02f" and so on.
                int normal = -1, uv = -1, o = 0;
                foreach (Match m in Regex.Matches(layout.Length > 3 ? layout.Substring(3) : "", @"([A-Z][a-z]?)(\d*)(\d)([fBCh])|C0(\d)C")) { string k = m.Groups[1].Value; if (k == "N") normal = o; else if (k == "T" && uv < 0) uv = o; o += k == "" ? 4 : m.Groups[4].Value == "f" ? 4 * int.Parse(m.Groups[3].Value) : 4; }
                if (o != stride) { normal = stride >= 24 ? 12 : -1; uv = stride >= 32 ? stride - 8 : -1; }
                slice.Points = new Point3D[points]; slice.Normals = new Vector3D[points]; slice.Uvs = new Point[points];
                for (int v = 0; v < points; v++)
                {
                    int q = at + v * stride; slice.Points[v] = new Point3D(BitConverter.ToSingle(d, q), BitConverter.ToSingle(d, q + 4), BitConverter.ToSingle(d, q + 8));
                    if (normal >= 0) slice.Normals[v] = new Vector3D(BitConverter.ToSingle(d, q + normal), BitConverter.ToSingle(d, q + normal + 4), BitConverter.ToSingle(d, q + normal + 8));
                    if (uv >= 0) slice.Uvs[v] = new Point(BitConverter.ToSingle(d, q + uv), BitConverter.ToSingle(d, q + uv + 4));
                }
                slice.Faces = new int[corners]; for (int k = 0; k < corners; k++) slice.Faces[k] = wide == 2 ? BitConverter.ToUInt16(d, (int)faces + 2 * k) : BitConverter.ToInt32(d, (int)faces + 4 * k);
                form.Slices.Add(slice);
            }
            for (int i = 0; i < mounts; i++)
            {
                string name = tag(); var f = Enumerable.Range(0, 7).Select(k => (double)BigSingle(d, p + 4 * k)).ToArray(); p += 28; tag(); p += 6;
                form.Mounts.Add(new Mount { Name = name, Place = Matrix(f[3], f[4], f[5], f[6], f[0], f[1], f[2]) });
            }
            return form;
        }

        static Color Tone(double[] c) { Func<double, byte> level = x => (byte)(x >= 0 && x <= 1 ? 40 + 200 * Math.Sqrt(x) : 180); return Color.FromRgb(level(c[0]), level(c[1]), level(c[2])); }

        // The older shapes ("indexed mesh"): named blocks inside each other.
        static Form Old(byte[] d)
        {
            var form = new Form(); var bones = new Dictionary<string, Matrix3D>(StringComparer.OrdinalIgnoreCase); var hung = new List<KeyValuePair<Slice, string>>(); int end = Math.Max(12, (int)Math.Min(d.Length, 8L + Math.Max(0, BitConverter.ToInt32(d, 4))));   // some have filling after the end
            Func<int, int> size = p => { int n = BitConverter.ToInt32(d, p + 4); if (n < 4 || n > end - p - 8) throw Bad(); return n; };
            Func<int, string> mark = p => Encoding.ASCII.GetString(d, p, 4);
            Func<int, int, string> words = (p, n) => { if (n < 0 || n > end - p) throw Bad(); return Encoding.GetEncoding(1252).GetString(d, p, n).TrimEnd('\0'); };
            // Some have words with two bytes for each letter: their length has a mark in it.
            Func<int, string[]> text = p => { int n = BitConverter.ToInt32(d, p); bool wide = n > 0 && (n & 0x40000000) != 0; if (wide) n &= 0x3FFFFFFF; if (n < 0 || n > end - p - 4) throw Bad(); return new[] { wide ? Encoding.Unicode.GetString(d, p + 4, n).TrimEnd('\0') : words(p + 4, n), (4 + n).ToString() }; };
            for (int p = 12; p + 12 <= end; p += 8 + size(p))
            {
                string what = mark(p); int stop = p + 8 + size(p);
                if (what == "ATCH")
                    for (int q = p + 16, left = BitConverter.ToInt32(d, p + 12); left > 0 && q + 52 <= stop; left--)
                    {
                        var own = text(q); string name = own[0]; q += int.Parse(own[1]); var f = Enumerable.Range(0, 12).Select(k => (double)BitConverter.ToSingle(d, q + 4 * k)).ToArray(); q += 48;
                        form.Mounts.Add(new Mount { Name = name, Place = new Matrix3D(f[0], f[1], f[2], 0, f[3], f[4], f[5], 0, f[6], f[7], f[8], 0, f[9], f[10], f[11], 1) });
                    }
                else if (what == "SKEL") Bones(d, p + 12, stop, Matrix3D.Identity, bones, 0);
                else if (what == "CHNK")
                {
                    var slice = new Slice(); string bone = "";
                    for (int q = p + 16; q + 12 <= stop; q += 8 + size(q))
                    {
                        string kind = mark(q); int version = BitConverter.ToInt32(d, q + 8), r = q + 12;
                        if (kind == "MATL")
                        {
                            var own = text(r); slice.Name = own[0]; r += int.Parse(own[1]) + 12; slice.Shader = Regex.Match(slice.Name, @"m\.(\w+)[^.]*$").Groups[1].Value.ToLowerInvariant();
                            double[] tone = { BitConverter.ToSingle(d, r + 12), BitConverter.ToSingle(d, r + 16), BitConverter.ToSingle(d, r + 20) }; r += 52; int pictures = BitConverter.ToInt32(d, r); r += 4; int best = 99;
                            for (int k = 0; k < pictures && r + 8 <= q + 8 + size(q); k++)
                            {
                                int use = BitConverter.ToInt32(d, r); var link = text(r + 4); string file = link[0]; r += 8 + int.Parse(link[1]);
                                if (use == 1) { slice.Picture = file; best = 1; } else if (use < best && use != 8) { slice.Picture = file; best = use; }
                            }
                            if (slice.Picture == null) slice.Plain = Tone(tone);
                        }
                        else if (kind == "GEOM")
                        {
                            r += version >= 201 ? 8 : 4; int points = BitConverter.ToInt32(d, r + 4), corners = BitConverter.ToInt32(d, r + 12); r += 20 + (version >= 200 ? 4 : 0); if (version >= 102) { var own = text(r); bone = own[0]; r += int.Parse(own[1]); }
                            if (points < 0 || corners < 0 || r + 32L * points + 2L * corners > q + 8 + size(q)) throw Bad(); int faces = r + 20 * points, normal = faces + 2 * corners;
                            slice.Points = new Point3D[points]; slice.Normals = new Vector3D[points]; slice.Uvs = new Point[points]; slice.Faces = new int[corners];
                            for (int v = 0; v < points; v++)
                            {
                                int a = r + 20 * v, b = normal + 12 * v; slice.Points[v] = new Point3D(BitConverter.ToSingle(d, a), BitConverter.ToSingle(d, a + 4), BitConverter.ToSingle(d, a + 8)); slice.Uvs[v] = new Point(BitConverter.ToSingle(d, a + 12), BitConverter.ToSingle(d, a + 16));
                                slice.Normals[v] = new Vector3D(BitConverter.ToSingle(d, b), BitConverter.ToSingle(d, b + 4), BitConverter.ToSingle(d, b + 8));
                            }
                            for (int k = 0; k < corners; k++) slice.Faces[k] = BitConverter.ToUInt16(d, faces + 2 * k);
                        }
                    }
                    if (slice.Points != null) { form.Slices.Add(slice); if (bone != "") hung.Add(new KeyValuePair<Slice, string>(slice, bone)); }
                }
            }
            foreach (var h in hung) { Matrix3D m; if (bones.TryGetValue(h.Value, out m)) h.Key.Place = m; }
            return form;
        }

        static void Bones(byte[] d, int p, int stop, Matrix3D parent, Dictionary<string, Matrix3D> bones, int depth)
        {
            if (depth > 60) throw Bad();
            while (p + 12 <= stop)
            {
                int n = BitConverter.ToInt32(d, p + 4); if (n < 4 || n > stop - p - 8) throw Bad(); int next = p + 8 + n;
                if (Encoding.ASCII.GetString(d, p, 4) == "BONE")
                {
                    int m = BitConverter.ToInt32(d, p + 12); if (m < 0 || m > n - 40) throw Bad(); string name = Encoding.GetEncoding(1252).GetString(d, p + 16, m).TrimEnd('\0'); int q = p + 16 + m; var f = Enumerable.Range(0, 7).Select(k => (double)BitConverter.ToSingle(d, q + 4 * k)).ToArray();
                    var place = Matrix(f[3], f[4], f[5], f[6], f[0], f[1], f[2]) * parent; bones[name] = place; Bones(d, q + 32, next, place, bones, depth + 1);
                }
                p = next;
            }
        }

        // ---- Reading models ----

        public ModelData Load(ModelEntry entry)
        {
            var model = new ModelData(); int cut = entry.Item.IndexOf('|'); Asset a; if (cut < 0 || !byRoot.TryGetValue(entry.Item.Substring(0, cut), out a)) throw new ModelException("This model isn't in the game any more."); string single = entry.Item.Substring(cut + 1);
            var work = new Work { Model = model };
            var pieces = single != "" ? new List<Piece> { new Piece { Name = "default", File = single, Owner = a, At = "", Parent = "", Scale = FeetTree(a, single) ? .3048 : 1 } } : Pieces(a); int broken = 0;
            Assemble(work, a, pieces, Matrix3D.Identity, ref broken, 0);
            model.Parts.RemoveAll(p => p.Faces.Count == 0);
            if (model.FaceCount == 0) throw new ModelException(broken > 0 ? "This model's file is damaged, or is a kind that Model Converter doesn't know." : "There is nothing to show in this one: the game only uses it for effects, shadows or bumping into.");
            return model;
        }

        class Work
        {
            public ModelData Model; public readonly Dictionary<string, Part> Parts = new Dictionary<string, Part>(); public readonly Dictionary<string, BitmapSource> Images = new Dictionary<string, BitmapSource>(StringComparer.OrdinalIgnoreCase);
        }

        void Assemble(Work work, Asset a, List<Piece> pieces, Matrix3D place, ref int broken, int depth)
        {
            var forms = new Dictionary<string, Form>(StringComparer.OrdinalIgnoreCase); var places = new Dictionary<string, Matrix3D>(StringComparer.OrdinalIgnoreCase);
            foreach (var p in pieces)
            {
                if (p.Owner.Locked) { work.Model.Missing++; continue; }
                try { var form = Read(p.Owner, p.File); if (form != null) forms[p.Name] = form; }
                catch (Exception e) { if (!Damaged(e)) throw; broken++; work.Model.Missing++; }
            }
            Func<Piece, int, Matrix3D> where = null;
            where = (p, deep) =>
            {
                Matrix3D m; if (places.TryGetValue(p.Name, out m)) return m; if (deep > 20) return Matrix3D.Identity; m = Matrix3D.Identity; m.Scale(new Vector3D(p.Scale, p.Scale, p.Scale));
                if (p.Turn != null && p.Turn.Length >= 3) for (int i = 0; i < 3; i++) m.Rotate(new Quaternion(i == 0 ? new Vector3D(1, 0, 0) : i == 1 ? new Vector3D(0, 1, 0) : new Vector3D(0, 0, 1), p.Turn[i] * 180 / Math.PI));
                if (p.Position != null && p.Position.Length >= 3) m.Translate(new Vector3D(p.Position[0], p.Position[1], p.Position[2]));
                if (p.At != "" || p.Parent != "")
                {
                    var parent = pieces.FirstOrDefault(x => x != p && x.Name.Equals(p.Parent == "" ? "default" : p.Parent, StringComparison.OrdinalIgnoreCase)); Mount mount = null;
                    if (parent != null && p.At != "") mount = Find(forms, parent.Name, p.At);
                    if (mount == null && p.At != "") { var other = pieces.FirstOrDefault(x => x != p && Find(forms, x.Name, p.At) != null); if (other != null) { parent = other; mount = Find(forms, other.Name, p.At); } }
                    if (mount != null) m = m * mount.Place; if (parent != null) m = m * where(parent, deep + 1);
                }
                return places[p.Name] = m;
            };
            // An empty wagon's load waits far below the ground until the wagon is filled.
            Func<Slice, Matrix3D, double> top = (s, m) => s.Points.Length == 0 ? double.MinValue : s.Points.Max(q => m.Transform(q).Z);
            bool above = pieces.Any(p => { Form form; return forms.TryGetValue(p.Name, out form) && form.Slices.Any(s => top(s, s.Place * where(p, 0)) > 0); });
            foreach (var p in pieces)
            {
                Form form; if (!forms.TryGetValue(p.Name, out form)) continue;
                foreach (var s in form.Slices) { var m = s.Place * where(p, 0); if (above && (p.Moves || a.Kind == "traincar") && top(s, m) < -5) continue; Add(work, p.Owner, p.File, s, m * place); }
            }

            // The wheels of a wagon are things of their own.
            if (depth > 2) return; var listed = a.Config.Group("bogeys"); var sets = new List<KeyValuePair<int, KeyValuePair<ulong, bool>>>();
            if (a.Kind == "traincar")
            {
                if (listed != null) foreach (var x in listed.All) { int n; var s = x.Value as Settings; if (s != null && s["bogey"] is ulong && int.TryParse(x.Key, out n)) sets.Add(new KeyValuePair<int, KeyValuePair<ulong, bool>>(n, new KeyValuePair<ulong, bool>((ulong)s["bogey"], On(s, "reversed", false)))); }
                if (sets.Count == 0 && a.Config["bogey"] is ulong)
                    for (int i = 0; i < 12; i++)
                    {
                        var own = i == 0 ? null : a.Config["bogey-" + i]; if (pieces.All(p => Find(forms, p.Name, "a.bog" + i) == null)) continue;
                        sets.Add(new KeyValuePair<int, KeyValuePair<ulong, bool>>(i, new KeyValuePair<ulong, bool>(own is ulong ? (ulong)own : (ulong)a.Config["bogey"], false)));
                    }
            }
            Pantographs(work, a, pieces, forms, where, place, depth);
            foreach (var s in sets)
            {
                var on = pieces.FirstOrDefault(p => Find(forms, p.Name, "a.bog" + s.Key) != null); Asset bogey; if (on == null || !assets.TryGetValue(Plain(s.Value.Key), out bogey) || bogey == a) continue;
                var m = Matrix3D.Identity; if (s.Value.Value) m.Rotate(new Quaternion(new Vector3D(0, 0, 1), 180)); int bad = 0;
                Assemble(work, bogey, Pieces(bogey), m * Find(forms, on.Name, "a.bog" + s.Key).Place * where(on, 0) * place, ref bad, depth + 1);
            }
        }

        // Trainz Simulator 12 has the pantographs of electric locomotives apart as well.
        void Pantographs(Work work, Asset a, List<Piece> pieces, Dictionary<string, Form> forms, Func<Piece, int, Matrix3D> where, Matrix3D place, int depth)
        {
            Asset top; if (!a.Pack.Old || a.Kind != "traincar" || !(a.Config["pantograph"] is ulong) || !assets.TryGetValue(Plain((ulong)a.Config["pantograph"]), out top) || top == a) return;
            for (int i = 0; i < 8; i++) { string at = "a.pant" + i; var on = pieces.FirstOrDefault(p => Find(forms, p.Name, at) != null); int bad = 0; if (on != null) Assemble(work, top, Pieces(top), Find(forms, on.Name, at).Place * where(on, 0) * place, ref bad, depth + 1); }
        }

        static Mount Find(Dictionary<string, Form> forms, string piece, string name) { Form f; return forms.TryGetValue(piece, out f) ? f.Mounts.FirstOrDefault(m => m.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) : null; }

        static readonly Regex Unseen = new Regex(@"shadow|invisible|inviso|collision|^null$|corona|selection_?box", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        void Add(Work work, Asset a, string file, Slice s, Matrix3D place)
        {
            if (Unseen.IsMatch(s.Name ?? "") || s.Picture == null && s.Points.Length <= 4 && Regex.IsMatch(s.Name ?? "", @"^\W*plane\d*(\W|$)", RegexOptions.IgnoreCase)) return;   // the last is a shadow under a car
            string key = a.Root + "|" + s.Name + "|" + s.Picture; Part part;
            if (!work.Parts.TryGetValue(key, out part))
            {
                work.Parts[key] = part = Paint(work, a, file, s); string name = part.Material; int again = 2; while (work.Model.Parts.Any(p => p.Material == name)) name = part.Material + "_" + again++; part.Material = name; work.Model.Parts.Add(part);
            }
            // The game's Z is up and its Y goes forward.
            var moved = new int[s.Points.Length]; bool flip = place.Determinant < 0; Vector3D none = new Vector3D(0, 1, 0);
            for (int i = 0; i + 2 < s.Faces.Length; i += 3)
            {
                int x = s.Faces[i], y = s.Faces[i + 1], z = s.Faces[i + 2]; if (x == y || y == z || x == z || x < 0 || y < 0 || z < 0 || x >= moved.Length || y >= moved.Length || z >= moved.Length) continue;
                bool good = true;
                foreach (int v in new[] { x, y, z })
                {
                    if (moved[v] == 0)
                    {
                        var p = place.Transform(s.Points[v]); if (!(Math.Abs(p.X) < 1e5 && Math.Abs(p.Y) < 1e5 && Math.Abs(p.Z) < 1e5)) { moved[v] = -1; good = false; continue; }
                        var n = place.Transform(s.Normals[v]); if (n.LengthSquared > 1e-12 && n.LengthSquared < 1e12) { n.Normalize(); n = new Vector3D(n.X, n.Z, -n.Y); } else n = none;
                        var uv = s.Uvs[v]; if (!(Math.Abs(uv.X) < 1e5)) uv.X = 0; if (!(Math.Abs(uv.Y) < 1e5)) uv.Y = 0;
                        part.Points.Add(new Point3D(p.X, p.Z, -p.Y)); part.Normals.Add(n); part.Uvs.Add(uv); moved[v] = part.Points.Count;
                    }
                    else if (moved[v] < 0) good = false;
                }
                if (good) part.Faces.Add(flip ? new[] { moved[x] - 1, moved[z] - 1, moved[y] - 1 } : new[] { moved[x] - 1, moved[y] - 1, moved[z] - 1 });
            }
        }

        // ---- Pictures ----

        static string Picture(Asset a, string near, string link)
        {
            link = link.Replace('\\', '/').Trim(); string name = link.Substring(link.LastIndexOf('/') + 1); if (name == "" || name[0] == '$') return null; string stem = Regex.Replace(name, @"\.[A-Za-z0-9]+$", ""); if (!name.Contains(".")) stem = name;
            string folder = near.Contains("/") ? near.Substring(0, near.LastIndexOf('/') + 1) : "";
            foreach (string f in new[] { folder + name, folder + stem + ".texture", folder + stem + "-" + stem + ".texture", folder + stem + ".tga", name, stem + ".texture" }) if (a.Has(f)) return f;
            lock (a) if (a.Named == null) { var all = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase); foreach (string f in a.Files) { string own = f.Substring(f.LastIndexOf('/') + 1); if (!all.ContainsKey(own)) all[own] = f; } a.Named = all; }
            string found; foreach (string f in new[] { name, stem + ".texture", stem + "-" + stem + ".texture", stem + ".tga" }) if (a.Named.TryGetValue(f, out found)) return found; return null;
        }

        static readonly Regex Shiny = new Regex(@"^(gloss|reflect|envmask|tbumpenvmask|tbumpenv|bumpenv|bumpgloss|ts12bumpgloss|tbumpgloss|ts12bumpenv|pbrmetal|pbrmetaldetail)$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        static Part Paint(Work work, Asset a, string near, Slice s)
        {
            string file = s.Picture == null ? null : Picture(a, near, s.Picture), shader = s.Shader ?? "", name = file != null ? Path.GetFileNameWithoutExtension(file) : Regex.Replace(Regex.Replace(s.Name ?? "", @"[._*]?m\.\w+$", ""), @"\*[0-9A-F]{6,8}\*|\*", " ").Trim(); if (name == "") name = "Material";
            bool cut = shader == "pbrmetalmasked" || shader == "pbrcamerafacingmasked" || shader == "clutter" || shader.StartsWith("leafcard") || shader == "foliage" || shader == "tree", soft = shader == "glass" || shader.EndsWith("Blend") || shader.EndsWith(".blend"), solid = !cut && !soft && Shiny.IsMatch(shader);
            var part = new Part { Material = name };
            if (file != null)
            {
                string key = a.Root + file + "|" + (cut ? "c" : soft ? "s" : solid ? "" : "?"); BitmapSource image; if (!work.Images.TryGetValue(key, out image)) work.Images[key] = image = Draw(a, file, cut, soft, solid);
                part.Image = image; if (image != null) { part.ImageName = name; part.Transparent = soft || !solid && Images.HasTransparency(image); }
            }
            if (part.Image == null) { if (shader == "glass") { part.Color = Color.FromArgb(0x5A, 0xBC, 0xCB, 0xCE); part.Transparent = true; } else part.Color = s.Plain ?? Color.FromRgb(0xB4, 0xB8, 0xB6); }
            return part;
        }

        static BitmapSource Draw(Asset a, string file, bool cut, bool soft, bool solid)
        {
            try
            {
                var d = a.Read(file); Picture made; int mode;
                if (d.Length > 40 && d[0] == 'F' && d[1] == 'T' && d[2] == '2' && d[3] == 'E')
                {
                    int w = BitConverter.ToInt32(d, 8), h = BitConverter.ToInt32(d, 12), levels = d[17]; mode = d[18]; int sizes = d[4] < 8 ? 32 : 36; string format = Encoding.ASCII.GetString(d, sizes - 8, 4); if (w < 1 || h < 1 || w > 16384 || h > 16384 || levels < 1) return null;
                    string kind = format == "1txd" ? "DXT1" : format == "3txd" ? "DXT3" : format == "5txd" ? "DXT5" : null; long at = d.Length; int level = 0; at -= BitConverter.ToInt32(d, sizes);   // the smallest size comes first, the largest last
                    while (level + 1 < levels && Math.Max(w, h) > 2048) { at -= BitConverter.ToInt32(d, sizes + 4 * ++level); w = Math.Max(1, w / 2); h = Math.Max(1, h / 2); }
                    int size = kind == null ? 4 * w * h : (w + 3) / 4 * ((h + 3) / 4) * (kind == "DXT1" ? 8 : 16); if (at < sizes + 4 * levels || size > d.Length - at || Math.Max(w, h) > 8192) return null;
                    made = new Picture { Width = w, Height = h, Pixels = new byte[4 * w * h] }; if (kind != null) Dds.Blocks(d, (int)at, w, h, kind, made.Pixels); else if (BitConverter.ToInt32(d, sizes + 4 * level) == size) Buffer.BlockCopy(d, (int)at, made.Pixels, 0, size); else return null;
                }
                else if (d.Length > 116 && d[0] == 'J' && d[1] == 'I' && d[8] == 'M' && d[10] == 'T') { made = Wrapped(d, out mode); if (made == null) return null; }
                else { made = Tga(d); mode = 3; if (made == null) return null; }
                while (Math.Max(made.Width, made.Height) > 2048) made = made.Halve();
                var x = made.Pixels; if (!cut && !soft && !solid) { cut = mode == 2; soft = mode == 3; }
                if (!soft) for (int i = 3; i < x.Length; i += 4) x[i] = !cut || x[i] > 100 ? (byte)255 : (byte)0;
                return Images.Make(made.Width, made.Height, x);
            }
            catch (Exception e) { if (!Damaged(e)) throw; return null; }
        }

        // The pictures of Trainz Simulator 12: a heading, and then every size of the picture from small to large.
        static Picture Wrapped(byte[] d, out int mode)
        {
            int kind = 0, w = 0, h = 0, at = 0, size = 0, bw = 0, bh = 0, levels = 0, seen = 0; mode = 1;
            for (int p = 12; p + 8 <= d.Length; )
            {
                int n = BitConverter.ToInt32(d, p + 4); if (n < 0 || n > d.Length - p - 8) break; string what = Encoding.ASCII.GetString(d, p, 4);
                if (what == "INFO" && n >= 28) { levels = BitConverter.ToInt32(d, p + 16); kind = BitConverter.ToInt32(d, p + 24); w = BitConverter.ToInt32(d, p + 28); h = BitConverter.ToInt32(d, p + 32); if (w < 1 || h < 1 || w > 16384 || h > 16384 || levels < 1 || levels > 20) return null; int see = n >= 60 ? BitConverter.ToInt32(d, p + 64) : 0; mode = see == 1 ? 3 : see == 2 ? 2 : 1; }
                else if (what == "MMAP" && levels > 0 && seen < levels) { int down = levels - 1 - seen++, mw = Math.Max(1, w >> down), mh = Math.Max(1, h >> down); if (Math.Max(mw, mh) <= 2048) { at = p + 8; size = n; bw = mw; bh = mh; } }
                p += 8 + n;
            }
            if (bw == 0) return null; string format = kind == 10 ? "DXT1" : kind == 11 ? "DXT3" : kind == 12 ? "DXT5" : null; int need = format == null ? 4 * bw * bh : (bw + 3) / 4 * ((bh + 3) / 4) * (kind == 10 ? 8 : 16); if (size < need || format == null && kind != 1 && kind != 3) return null;
            var made = new Picture { Width = bw, Height = bh, Pixels = new byte[4 * bw * bh] }; if (format != null) Dds.Blocks(d, at, bw, bh, format, made.Pixels); else Buffer.BlockCopy(d, at, made.Pixels, 0, need); return made;
        }

        static Picture Tga(byte[] d)
        {
            if (d.Length < 18 || d[1] != 0) return null; int kind = d[2], w = d[12] | d[13] << 8, h = d[14] | d[15] << 8, deep = d[16] / 8, p = 18 + d[0]; if ((kind != 2 && kind != 10 && kind != 3) || w < 1 || h < 1 || w > 8192 || h > 8192 || deep != 1 && deep != 3 && deep != 4) return null;
            var made = new Picture { Width = w, Height = h, Pixels = new byte[4 * w * h] }; var x = made.Pixels; bool down = (d[17] & 0x20) != 0; int run = 0; bool same = false;
            for (int i = 0; i < w * h; i++)
            {
                if (kind == 10) { if (run == 0) { run = (d[p] & 127) + 1; same = d[p++] > 127; } else if (same) p -= deep; run--; }
                int row = i / w, o = 4 * ((down ? row : h - 1 - row) * w + i % w); x[o] = d[p]; x[o + 1] = d[p + (deep > 1 ? 1 : 0)]; x[o + 2] = d[p + (deep > 1 ? 2 : 0)]; x[o + 3] = deep == 4 ? d[p + 3] : (byte)255; p += deep;
            }
            return made;
        }

        // ---- Trees ----

        // Trees of version 5 are in feet. The settings of an asset make them smaller, but nothing does when a tree is looked at by itself.
        static bool FeetTree(Asset a, string file)
        {
            if (!file.EndsWith(".srt", StringComparison.OrdinalIgnoreCase)) return false;
            try { var d = a.Read(file); return d.Length > 5 && d[0] == 'S' && d[5] == '5'; } catch (Exception e) { if (!Damaged(e)) throw; return false; }
        }

        // SpeedTree 5. First the materials, 1,640 bytes each, then how many points each kind of part has (branches, fronds, leaf meshes, leaf cards), every kind from
        // fine to coarse, and then one long run of numbers, one of small numbers and one of corners, in the same order. Pictures are measured from the bottom.
        static Form OldTree(byte[] d)
        {
            Func<int, int> whole = q => { int n = BitConverter.ToInt32(d, q); if (n < 0 || n > 10000000) throw Bad(); return n; };
            long start = 0xE8 + 284L * whole(0x4C); if (start + 4 > d.Length) throw Bad(); int p = (int)start, count = whole(p); p += 4; if (count < 1 || count > 200 || p + 1640L * count > d.Length) throw Bad(); var names = new string[count];
            for (int i = 0; i < count; i++) { string name = Encoding.GetEncoding(1252).GetString(d, p + 1640 * i, 256).Split('\0')[0]; names[i] = name == "" ? null : name; } p += 1640 * count;
            var parts = new List<int[]>[4]; int[] numbers = { 8, 10, 8, 21 }, small = { 15, 15, 15, 42 }; long floats = 0, bytes = 0, corners = 0; Func<int> next = () => { int n = whole(p); p += 4; return n; };
            for (int kind = 0; kind < 4; kind++)
            {
                parts[kind] = new List<int[]>(); int versions = next(); if (versions > 20) throw Bad();
                for (int i = 0; i < versions; i++)
                {
                    int points = next(), detail = 0; if (points == 0) { parts[kind].Add(new int[2]); continue; } if (kind < 3) detail = next(); p += 4; int draws = kind < 3 ? next() : points; if (draws > 100) throw Bad();
                    var row = new int[2 + 2 * draws]; for (int k = 2; k < row.Length; k++) row[k] = next(); if (kind == 3) { points = 0; for (int k = 3; k < row.Length; k += 2) points += row[k]; } else for (int k = 3; k < row.Length; k += 2) corners += 3L * row[k];
                    row[0] = points; row[1] = numbers[kind] + (detail != 0 ? 2 : 0); parts[kind].Add(row); floats += (long)points * row[1]; bytes += (long)points * small[kind];
                }
            }
            // The flat pictures for far away come next, and then the sizes of the three runs.
            p += 108; for (int i = 0; ; i++, p += 4) { if (i > 40 || p + 20 > d.Length) throw Bad(); long a = BitConverter.ToUInt32(d, p), b = BitConverter.ToUInt32(d, p + 4), e = BitConverter.ToUInt32(d, p + 8), g = BitConverter.ToUInt32(d, p + 12); if (e == bytes && g == corners && a >= floats && p + 20 + 4 * a + 4 * b + e + 2 * g == d.Length) { floats = a + b; break; } }
            int at = p + 20, tiny = (int)(at + 4 * floats), index = (int)(tiny + bytes); var form = new Form(); Func<int, double> f = q => BitConverter.ToSingle(d, q);
            for (int kind = 0; kind < 4; kind++)
                for (int version = 0; version < parts[kind].Count; version++)
                {
                    var row = parts[kind][version]; int points = row[0]; if (points == 0) continue;
                    if (version == 0 && kind < 3)
                    {
                        var place = new Point3D[points]; var normals = new Vector3D[points]; var uvs = new Point[points];
                        for (int v = 0; v < points; v++)
                        {
                            place[v] = new Point3D(f(at + 12 * v), f(at + 12 * v + 4), f(at + 12 * v + 8)); normals[v] = new Vector3D(d[tiny + 3 * v] / 127.5 - 1, d[tiny + 3 * v + 1] / 127.5 - 1, d[tiny + 3 * v + 2] / 127.5 - 1); uvs[v] = new Point(f(at + 24 * points + 8 * v), 1 - f(at + 24 * points + 8 * v + 4));
                        }
                        int from = index;
                        for (int k = 2; k < row.Length; from += 6 * row[k + 1], k += 2)
                        {
                            if (row[k] >= count) throw Bad(); var faces = new int[3 * row[k + 1]]; for (int i = 0; i < faces.Length; i++) faces[i] = BitConverter.ToUInt16(d, from + 2 * i);
                            for (int i = 0; i < faces.Length; i += 3)
                            {
                                int x = faces[i], y = faces[i + 1], z = faces[i + 2]; if (x >= points || y >= points || z >= points) throw Bad();
                                if (Vector3D.DotProduct(Vector3D.CrossProduct(place[y] - place[x], place[z] - place[x]), normals[x] + normals[y] + normals[z]) < 0) { faces[i + 1] = z; faces[i + 2] = y; }
                            }
                            form.Slices.Add(new Slice { Name = "tree" + row[k], Shader = "tree", Picture = names[row[k]], Points = place, Normals = normals, Uvs = uvs, Faces = faces });
                        }
                    }
                    // A leaf card always turns to the viewer. Two crossed ones can be seen from all around. Each has a middle, a width and height, how far it is moved, and four corners in the picture.
                    if (version == 0 && kind == 3)
                    {
                        int leaf = 0;
                        for (int k = 2; k < row.Length; k += 2)
                        {
                            int n = row[k + 1]; if (row[k] >= count) throw Bad(); var slice = new Slice { Name = "tree" + row[k], Shader = "tree", Picture = names[row[k]], Points = new Point3D[8 * n], Normals = new Vector3D[8 * n], Uvs = new Point[8 * n], Faces = new int[12 * n] };
                            for (int i = 0; i < n; i++, leaf++)
                            {
                                int c = at + 12 * leaf, size = at + 12 * points + 8 * leaf, moved = at + 28 * points + 8 * leaf, uv = at + 36 * points + 32 * leaf; var middle = new Point3D(f(c), f(c + 4), f(c + 8)); var normal = new Vector3D(middle.X, middle.Y, Math.Abs(middle.X) + Math.Abs(middle.Y) + .01); normal.Normalize();
                                for (int v = 0; v < 8; v++)
                                {
                                    int corner = v & 3; double side = ((corner == 0 || corner == 3 ? .5 : -.5) + f(moved)) * f(size), up = ((corner < 2 ? .5 : -.5) + f(moved + 4)) * f(size + 4); int o = 8 * i + v;
                                    slice.Points[o] = middle + new Vector3D(v < 4 ? side : 0, v < 4 ? 0 : side, up); slice.Normals[o] = normal; slice.Uvs[o] = new Point(f(uv + 8 * corner), 1 - f(uv + 8 * corner + 4));
                                }
                                int[] order = { 0, 1, 2, 0, 2, 3, 4, 5, 6, 4, 6, 7 }; for (int v = 0; v < 12; v++) slice.Faces[12 * i + v] = 8 * i + order[v];
                            }
                            form.Slices.Add(slice);
                        }
                    }
                    at += 4 * points * row[1]; tiny += points * small[kind]; if (kind < 3) for (int k = 3; k < row.Length; k += 2) index += 6 * row[k];
                }
            return form;
        }

        // SpeedTree 6. After the names come the materials, each 680 bytes and one more for the flat far-away tree, then the versions from fine to coarse.
        static Form Tree(byte[] d)
        {
            const int Table = 1420, State = 680; if (Encoding.ASCII.GetString(d, 0, 10) != "SRT 06.0.0") throw Bad();
            int count = BitConverter.ToInt32(d, Table); if (count < 1 || count > 1000) throw Bad(); var names = new string[count]; int p = Table + 4 + 8 * count;
            for (int i = 0; i < count; i++) { int n = BitConverter.ToInt32(d, Table + 8 + 8 * i); if (n < 0 || n > d.Length - p) throw Bad(); names[i] = Encoding.UTF8.GetString(d, p, n).Split('\0')[0]; p += n; }
            byte[] mark = { 0, 0, 3, 0, 1, 2, 0, 0, 4, 8, 12, 0 }; int first = -1; for (int i = p; i + 700 < d.Length && first < 0; i++) { int k = 0; while (k < 12 && d[i + k] == mark[k]) k++; if (k == 12) first = i - 208; }
            if (first < p) throw Bad(); int states = BitConverter.ToInt32(d, first - 16); if (states < 1 || states > 2000) throw Bad();
            // Some hold every material again, for working out depth or shadows.
            int sets = 1 + (BitConverter.ToInt32(d, first - 12) != 0 ? 1 : 0) + (BitConverter.ToInt32(d, first - 8) != 0 ? 1 : 0);
            p = first + State * (states + 1) * sets; int versions = BitConverter.ToInt32(d, p); p += 4; if (versions < 1 || versions > 100) throw Bad(); int draws = 0, wanted = BitConverter.ToInt32(d, p); for (int i = 0; i < versions; i++) draws += Math.Max(0, BitConverter.ToInt32(d, p + 24 * i));
            p += 24 * versions; if (draws > 5000) throw Bad(); int data = p + 40 * draws; var form = new Form();
            for (int i = 0; i < Math.Min(wanted, draws); i++)
            {
                int q = p + 40 * i, state = BitConverter.ToInt32(d, q + 8), points = BitConverter.ToInt32(d, q + 12), corners = BitConverter.ToInt32(d, q + 24), wide = d[q + 28] != 0 ? 4 : 2; if (state < 0 || state >= states || points < 0 || corners < 0) throw Bad();
                int at = first + State * state, stride = d[at + 663], picture = BitConverter.ToInt32(d, at); long faces = data + (long)points * stride, next = faces + (corners * (long)wide + 3) / 4 * 4; if (stride < 32 || next > d.Length + 3) throw Bad();
                var slice = new Slice { Name = "tree" + state, Shader = "tree", Picture = picture > 0 && picture < count ? names[picture] : null, Points = new Point3D[points], Normals = new Vector3D[points], Uvs = new Point[points], Faces = new int[corners] };
                for (int v = 0; v < points; v++)
                {
                    int o = data + v * stride; Func<int, double> f = k => BitConverter.ToSingle(d, o + 4 * k);
                    slice.Points[v] = new Point3D(f(0), f(1), f(2)); slice.Normals[v] = new Vector3D(f(4), f(5), f(6)); slice.Uvs[v] = new Point(f(3), f(7));
                }
                for (int k = 0; k < corners; k++) slice.Faces[k] = wide == 2 ? BitConverter.ToUInt16(d, (int)faces + 2 * k) : BitConverter.ToInt32(d, (int)faces + 4 * k);
                // Leaves that always turn to the viewer have all their corners in one place, and how far each goes to the side and up. Two crossed cards can be seen from all around.
                if (stride == 104)
                {
                    var other = new Slice { Name = slice.Name, Shader = slice.Shader, Picture = slice.Picture, Points = new Point3D[points], Normals = slice.Normals, Uvs = slice.Uvs, Faces = slice.Faces };
                    for (int v = 0; v < points; v++)
                    {
                        int o = data + v * stride; double right = BitConverter.ToSingle(d, o + 84), up = BitConverter.ToSingle(d, o + 88); if (!(Math.Abs(right) < 1e3 && Math.Abs(up) < 1e3)) right = up = 0;
                        slice.Points[v] += new Vector3D(right, 0, up); other.Points[v] = slice.Points[v] + new Vector3D(-right, right, 0);
                    }
                    form.Slices.Add(other);
                }
                form.Slices.Add(slice); data = (int)next;
            }
            return form;
        }
    }
}
