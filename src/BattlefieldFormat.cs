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
using System.Windows.Media.Imaging;
using System.Windows.Media.Media3D;

namespace ModelConverter
{
    // Battlefield 1. The data is in .cas files; .cat files say where each piece is, by its fingerprint (SHA-1),
    // and .toc and .sb files give the fingerprints names. Updates are in "Patch", some as changes to the original piece.
    // Battlefield V is nearly the same, but has one big list in a .cas file, which "layout.toc" points to.
    // Star Wars Battlefront II has such a list too, and files that say which pictures go on each piece of a model.
    public class Battlefield
    {
        // A piece's fingerprint, or a 16-byte id.
        struct Key : IEquatable<Key>
        {
            public ulong A, B;
            public uint C;
            public Key(byte[] d, int at, bool id) { A = BitConverter.ToUInt64(d, at); B = BitConverter.ToUInt64(d, at + 8); C = id ? 0 : BitConverter.ToUInt32(d, at + 16); }
            public bool Equals(Key o) { return A == o.A && B == o.B && C == o.C; }
            public override bool Equals(object o) { return o is Key && Equals((Key)o); }
            public override int GetHashCode() { return (int)A; }   // already well mixed
        }

        struct Place { public int Folder, At, Size, File, Skipped; }
        class Change { public Key From, Changes; }
        class Resource { public Key Sha; public byte[] Data; public string Name; public int Main; }   // "Main" is how long its first part is
        struct Chunk { public Key Sha; }

        const uint ShapeType = 0x49B156D4, PictureType = 0x6BDE20BA, BlocksType = 0xD8F5DAAF;
        const string Blocks = "_mesh/blocks";   // follows a shape's name
        const string Looks = "/meshvariationdb_win32";
        bool five;   // Battlefield V, and Star Wars Battlefront II
        volatile bool star;   // Star Wars Battlefront II

        readonly List<string> folders = new List<string>();
        readonly Dictionary<Key, Place> places = new Dictionary<Key, Place>();
        readonly Dictionary<Key, Change> changes = new Dictionary<Key, Change>();
        readonly Dictionary<string, Resource> shapes = new Dictionary<string, Resource>(), pictures = new Dictionary<string, Resource>(), blocks = new Dictionary<string, Resource>();
        readonly Dictionary<ulong, Key> settings = new Dictionary<ulong, Key>();   // the hash of a name -> its settings
        // The settings before the game's updates: those left out many pictures' names.
        readonly Dictionary<ulong, Key> firstSettings = new Dictionary<ulong, Key>();
        readonly HashSet<ulong> lookFiles = new HashSet<ulong>();
        readonly HashSet<string> shaderNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        readonly Dictionary<Key, Key> wholeChunks = new Dictionary<Key, Key>();
        readonly Dictionary<Key, Chunk> chunks = new Dictionary<Key, Chunk>();

        Task index;
        readonly Dictionary<Key, string> pictureIds = new Dictionary<Key, string>(), shaderIds = new Dictionary<Key, string>(), pictureObjects = new Dictionary<Key, string>();
        readonly Dictionary<Key, List<KeyValuePair<string, Key>>> materialPictures = new Dictionary<Key, List<KeyValuePair<string, Key>>>();

        static bool Damaged(Exception e) { return e is InvalidDataException || e is EndOfStreamException || e is IndexOutOfRangeException || e is ArgumentException || e is OverflowException || e is KeyNotFoundException || e is InvalidCastException; }
        static bool Unreadable(Exception e) { return Damaged(e) || e is IOException || e is UnauthorizedAccessException; }

        // ---- Reading pieces ----

        // Keeps the files it has read from open, as pieces are often close together.
        class Reader : IDisposable
        {
            readonly Battlefield game;
            readonly Dictionary<long, FileStream> open = new Dictionary<long, FileStream>();
            public Reader(Battlefield game) { this.game = game; }
            public void Dispose() { foreach (var s in open.Values) s.Dispose(); }

            byte[] Raw(Key sha) { return ReadPlace(game.places[sha]); }

            public byte[] ReadPlace(Place place)
            {
                long id = (long)place.Folder << 32 | (uint)place.File;
                FileStream stream;
                if (!open.TryGetValue(id, out stream))
                {
                    if (open.Count > 40) { Dispose(); open.Clear(); }
                    open[id] = stream = WarThunder.OpenShared(Path.Combine(game.folders[place.Folder], "cas_" + place.File.ToString("00") + ".cas"));
                }
                if (place.Size < 0 || (uint)place.At + (long)place.Size > stream.Length) throw new InvalidDataException();
                stream.Position = (uint)place.At;
                return WarThunder.ReadBytes(stream, place.Size);
            }

            public byte[] Read(Resource r) { return r.Data != null ? Unpack(r.Data) : Read(r.Sha); }

            public byte[] Read(Key sha)
            {
                Change change;
                if (game.places.ContainsKey(sha) || !game.changes.TryGetValue(sha, out change)) return Unpack(Raw(sha));
                return Patched(Raw(change.From), Raw(change.Changes));
            }
        }

        static int Big(byte[] d, ref int p) { int v = d[p] << 24 | d[p + 1] << 16 | d[p + 2] << 8 | d[p + 3]; p += 4; return v; }
        static int Small(byte[] d, ref int p) { int v = d[p] << 8 | d[p + 1]; p += 2; return v; }

        // One block: its size, how it's packed, its packed size.
        static byte[] Block(byte[] d, ref int p)
        {
            int size = Big(d, ref p), kind = Small(d, ref p), packed = Small(d, ref p) | (kind & 15) << 16;
            if (size < 0 || size > 1 << 24 || packed > d.Length - p) throw new InvalidDataException();
            var block = new byte[size];
            if (kind >> 8 == 0) { if (packed != size) throw new InvalidDataException(); Buffer.BlockCopy(d, p, block, 0, size); }
            else if (kind >> 8 == 9) Lz4(d, p, packed, block);
            else if (kind >> 8 == 15) { block = Zstd.Unpack(d, p, packed); if (block.Length != size) throw new InvalidDataException(); }
            else throw new InvalidDataException();
            p += packed;
            return block;
        }

        static byte[] Unpack(byte[] d)
        {
            var all = new MemoryStream();
            for (int p = 0; p < d.Length; ) { var b = Block(d, ref p); all.Write(b, 0, b.Length); }
            return all.ToArray();
        }

        // An update: which blocks of the original stay, and what is put into or instead of the others.
        static byte[] Patched(byte[] from, byte[] by)
        {
            var all = new MemoryStream();
            int f = 0;
            for (int p = 0; p < by.Length; )
            {
                int order = Big(by, ref p), count = order & 0xFFFFFFF;
                switch ((uint)order >> 28)
                {
                    case 0: for (; count > 0; count--) { var b = Block(from, ref f); all.Write(b, 0, b.Length); } break;
                    case 1:
                    {
                        var old = Block(from, ref f);
                        int at = 0;
                        for (; count > 0; count--)
                        {
                            int to = Small(by, ref p), skip = Small(by, ref p);
                            all.Write(old, at, to - at);
                            var b = Block(by, ref p);
                            all.Write(b, 0, b.Length);
                            at = to + skip;
                        }
                        all.Write(old, at, old.Length - at);
                        break;
                    }
                    case 2:
                    {
                        var old = Block(from, ref f);
                        int size = Small(by, ref p) + 1, end = p + count, at = 0;
                        long start = all.Length;
                        while (p < end)
                        {
                            int to = Small(by, ref p), skip = by[p++], add = by[p++];
                            all.Write(old, at, to - at);
                            all.Write(by, p, add);
                            p += add;
                            at = to + skip;
                        }
                        all.Write(old, at, old.Length - at);
                        if (all.Length - start != size) throw new InvalidDataException();
                        break;
                    }
                    case 3: for (; count > 0; count--) { var b = Block(by, ref p); all.Write(b, 0, b.Length); } break;
                    case 4: for (; count > 0; count--) Block(from, ref f); break;
                    default: throw new InvalidDataException();
                }
            }
            while (f < from.Length) { var b = Block(from, ref f); all.Write(b, 0, b.Length); }
            return all.ToArray();
        }

        internal static void Lz4(byte[] d, int p, int count, byte[] to)
        {
            int end = p + count, o = 0;
            while (p < end)
            {
                int token = d[p++], n = token >> 4, more;
                if (n == 15) do { more = d[p++]; n = checked(n + more); } while (more == 255);
                if (n > end - p || n > to.Length - o) throw new InvalidDataException();
                Buffer.BlockCopy(d, p, to, o, n);
                p += n;
                o += n;
                if (p >= end) break;
                int back = d[p] | d[p + 1] << 8;
                p += 2;
                n = token & 15;
                if (n == 15) do { more = d[p++]; n = checked(n + more); } while (more == 255);
                n += 4;
                if (back == 0 || back > o || n > to.Length - o) throw new InvalidDataException();
                for (; n > 0; n--, o++) to[o] = to[o - back];
            }
            if (o != to.Length) throw new InvalidDataException();
        }

        // ---- Lists ----

        void ReadPlaces(string file)
        {
            var d = File.ReadAllBytes(file);
            const int head = 556;
            if (d.Length < head + 24 || Encoding.ASCII.GetString(d, head, 16) != "NyanNyanNyanNyan") return;
            int count = BitConverter.ToInt32(d, head + 16), updates = BitConverter.ToInt32(d, head + 20), p = head + 24, folder = folders.Count;
            if (count < 0 || updates < 0 || p + 36L * count + 60L * updates > d.Length) return;
            if (p + 16 + 36L * count + 60L * updates == d.Length) p += 16;   // Battlefield V has a longer start
            folders.Add(Path.GetDirectoryName(file));
            for (; count > 0; count--, p += 36)
            {
                // A picture can be there twice: whole, and without its largest sizes. The whole one is wanted.
                var key = new Key(d, p, false);
                int skipped = BitConverter.ToInt32(d, p + 28);
                Place other;
                if (places.TryGetValue(key, out other) && other.Skipped < skipped) continue;
                places[key] = new Place { Folder = folder, At = BitConverter.ToInt32(d, p + 20), Size = BitConverter.ToInt32(d, p + 24), File = BitConverter.ToInt32(d, p + 32), Skipped = skipped };
            }
            for (; updates > 0; updates--, p += 60)
                changes[new Key(d, p, false)] = new Change { From = new Key(d, p + 20, false), Changes = new Key(d, p + 40, false) };
        }

        // Walks the game's tagged lists: each value has a kind, a name (in objects) and, for some kinds, a length.
        internal class Tagged
        {
            public readonly byte[] D;
            public int P;
            public int Kind, Name, NameLength;
            public Tagged(byte[] d, int p) { D = d; P = p; }

            public int Length()
            {
                int v = 0;
                for (int shift = 0; shift < 35; shift += 7) { int b = D[P++]; v |= (b & 127) << shift; if (b < 128) { if (v < 0 || v > D.Length - P) break; return v; } }
                throw new InvalidDataException();
            }

            // Moves to the next value before "end"; false when there is none.
            public bool Next(int end, bool named)
            {
                if (P >= end || (Kind = D[P++] & 31) == 0) return false;
                if (!named) return true;
                Name = P;
                while (D[P] != 0) P++;
                NameLength = P++ - Name;
                return true;
            }

            public bool Is(string name)
            {
                if (NameLength != name.Length) return false;
                for (int i = 0; i < name.Length; i++) if (D[Name + i] != name[i]) return false;
                return true;
            }

            public void Skip()
            {
                switch (Kind)
                {
                    case 1: case 2: case 7: case 19: int n = Length(); P += n; break;
                    case 6: P++; break;
                    case 13: P += 2; break;
                    case 8: case 11: P += 4; break;
                    case 5: case 9: case 12: P += 8; break;
                    case 15: P += 16; break;
                    case 16: P += 20; break;
                    default: throw new InvalidDataException();
                }
            }

            public string Text() { int n = Length(); P += n; return Encoding.ASCII.GetString(D, P - n, Math.Max(0, n - 1)); }
        }

        class Found
        {
            public readonly List<KeyValuePair<uint, Resource>> Resources = new List<KeyValuePair<uint, Resource>>();
            public readonly Dictionary<ulong, Key> Settings = new Dictionary<ulong, Key>();
            public readonly HashSet<ulong> Looks = new HashSet<ulong>();
            public readonly HashSet<string> Shaders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            public readonly Dictionary<Key, Key> Whole = new Dictionary<Key, Key>();
            public readonly Dictionary<Key, Chunk> Chunks = new Dictionary<Key, Chunk>();
        }

        static ulong Hash(byte[] d, int at, int count)
        {
            ulong h = 14695981039346656037;
            for (int i = 0; i < count; i++) { int c = d[at + i]; if (c >= 'A' && c <= 'Z') c += 32; h = (h ^ (uint)c) * 1099511628211; }
            return h;
        }

        // "a/shaders/b" or "a/ss_b": what surfaces are made of.
        static bool IsShader(byte[] d, int at, int count)
        {
            for (int i = at, last = at; i < at + count; i++)
            {
                if (d[i] == (byte)'/') last = i + 1;
                int c = d[i] | 32;
                if (c != 's' || i + 3 >= at + count) continue;
                if (i == last && (d[i + 1] == '_' || ((d[i + 1] | 32) == 's' && (d[i + 2] == '_' || ((d[i + 2] | 32) == 'p' && d[i + 3] == '_'))))) return true;
                if (i + 5 < at + count && (d[i + 1] | 32) == 'h' && (d[i + 2] | 32) == 'a' && (d[i + 3] | 32) == 'd' && (d[i + 4] | 32) == 'e' && (d[i + 5] | 32) == 'r') return true;
            }
            return false;
        }

        static ulong Hash(string name) { var d = Encoding.ASCII.GetBytes(name); return Hash(d, 0, d.Length); }

        Found ReadBundles(string toc, CancellationToken cancel)
        {
            var found = new Found();
            var d = File.ReadAllBytes(toc);
            var t = new Tagged(d, d.Length > 556 && d[0] == 0 && d[1] == 0xD1 && d[2] == 0xCE ? 556 : 0);
            var where = new List<KeyValuePair<long, int>>();
            if (!t.Next(d.Length, false) || t.Kind != 2) return found;
            int end = t.Length();
            end += t.P;
            while (t.Next(end, true))
            {
                bool bundles = t.Is("bundles");
                if (t.Kind != 1 || (!bundles && !t.Is("chunks"))) { t.Skip(); continue; }
                int stop = t.Length();
                stop += t.P;
                while (t.Next(stop, false) && t.Kind == 2)
                {
                    int last = t.Length();
                    last += t.P;
                    long at = -1;
                    int size = 0;
                    bool original = false;
                    Key id = new Key(), sha = new Key();
                    while (t.Next(last, true))
                    {
                        if (t.Kind == 9 && t.Is("offset")) at = BitConverter.ToInt64(d, t.P);
                        else if (t.Kind == 8 && t.Is("size")) size = BitConverter.ToInt32(d, t.P);
                        else if (t.Kind == 6 && t.Is("base")) original = d[t.P] != 0;
                        else if (t.Kind == 15 && t.Is("id")) id = new Key(d, t.P, true);
                        else if (t.Kind == 16 && t.Is("sha1")) sha = new Key(d, t.P, false);
                        t.Skip();
                    }
                    t.P = last;
                    if (!bundles) found.Whole[id] = sha;
                    else if (!original && at >= 0 && size > 0) where.Add(new KeyValuePair<long, int>(at, size));
                }
                t.P = stop;
            }
            string sb = Path.ChangeExtension(toc, ".sb");
            if (where.Count == 0 || !File.Exists(sb)) return found;
            using (var stream = WarThunder.OpenShared(sb))
                foreach (var w in where)
                {
                    cancel.ThrowIfCancellationRequested();
                    if (w.Key > stream.Length - w.Value) continue;
                    stream.Position = w.Key;
                    try { ReadBundle(WarThunder.ReadBytes(stream, w.Value), found); }
                    catch (Exception e) { if (!Damaged(e)) throw; }
                }
            return found;
        }

        // ---- Battlefield V's list ----

        static int At(byte[] d, int p) { return Big(d, ref p); }

        // Reads the list of everything; null if the game has none.
        Found ReadManifest(string root, CancellationToken cancel)
        {
            string file = Path.Combine(root, "Data\\layout.toc");
            if (!File.Exists(file)) return null;
            var d = File.ReadAllBytes(file);
            var t = new Tagged(d, d.Length > 556 && d[0] == 0 && d[1] == 0xD1 && d[2] == 0xCE ? 556 : 0);
            if (!t.Next(d.Length, false) || t.Kind != 2) return null;
            int end = t.Length();
            end += t.P;
            var install = new List<string>();
            long list = -1, listAt = 0, listSize = 0;
            while (t.Next(end, true))
            {
                bool manifest = t.Is("manifest");
                if (t.Kind != 2 || !manifest && !t.Is("installManifest")) { t.Skip(); continue; }
                int stop = t.Length();
                stop += t.P;
                while (t.Next(stop, true))
                {
                    if (manifest)
                    {
                        long number = t.Kind == 8 ? BitConverter.ToUInt32(d, t.P) : t.Kind == 9 ? BitConverter.ToInt64(d, t.P) : 0;
                        if (t.Is("file")) list = number; else if (t.Is("offset")) listAt = number; else if (t.Is("size")) listSize = number;
                    }
                    if (manifest || t.Kind != 1 || !t.Is("installChunks")) { t.Skip(); continue; }
                    int last = t.Length();
                    last += t.P;
                    while (t.Next(last, false) && t.Kind == 2)
                    {
                        int to = t.Length();
                        to += t.P;
                        string folder = null;
                        while (t.Next(to, true)) if (t.Kind == 7 && t.Is("installBundle")) folder = t.Text().Replace('/', '\\'); else t.Skip();
                        t.P = to;
                        install.Add(folder == null || folder.Contains("..") || Path.IsPathRooted(folder) ? null : folder);
                    }
                    t.P = last;
                }
                t.P = stop;
            }
            if (list < 0) return null;

            var found = new Found();
            // A place: the folder's number and the file's in one, where in the file, and the size.
            var numbers = new Dictionary<uint, int>();
            Func<byte[], int, Place> placeOf = (b, p) =>
            {
                uint where = BitConverter.ToUInt32(b, p);
                int number, i = (int)(where >> 12);
                if (!numbers.TryGetValue(where >> 8, out number))
                {
                    string folder = i < install.Count && install[i] != null ? Path.Combine(root, (where >> 8 & 15) != 0 ? "Patch" : "Data", install[i]) : null;
                    number = folder == null ? -1 : folders.FindIndex(x => x.Equals(folder, StringComparison.OrdinalIgnoreCase));
                    numbers[where >> 8] = number;
                }
                long size = BitConverter.ToInt64(b, p + 8);
                return new Place { Folder = number, File = (int)(where & 255) + 1, At = BitConverter.ToInt32(b, p + 4), Size = size < 0 || size > int.MaxValue ? -1 : (int)size };
            };
            var head = new byte[16];
            BitConverter.GetBytes((uint)list).CopyTo(head, 0);
            BitConverter.GetBytes((uint)listAt).CopyTo(head, 4);
            BitConverter.GetBytes(listSize).CopyTo(head, 8);
            using (var reader = new Reader(this))
            {
                d = reader.ReadPlace(placeOf(head, 0));
                int files = BitConverter.ToInt32(d, 0), bundles = BitConverter.ToInt32(d, 4), whole = BitConverter.ToInt32(d, 8);
                if (files < 0 || bundles < 0 || whole < 0 || 12 + 16L * files + 20L * bundles + 20L * whole > d.Length) throw new InvalidDataException();
                int p = 12 + 16 * files;
                for (int i = 0; i < bundles; i++, p += 20)
                {
                    cancel.ThrowIfCancellationRequested();
                    int first = BitConverter.ToInt32(d, p + 4);
                    if (first < 0 || first >= files) continue;
                    var place = placeOf(d, 12 + 16 * first);
                    if (place.Folder < 0) continue;   // not installed
                    try { ReadBigBundle(reader.ReadPlace(place), found); }
                    catch (Exception e) { if (!Unreadable(e)) throw; }
                }
                // Pieces that are in no bundle have no fingerprint here, so they get one that can't be a real one's: its place in the list.
                for (int i = 0; i < whole; i++, p += 20)
                {
                    int n = BitConverter.ToInt32(d, p + 16);
                    if (n < 0 || n >= files) continue;
                    var place = placeOf(d, 12 + 16 * n);
                    if (place.Folder < 0) continue;
                    var key = new Key { A = (ulong)n, B = 0, C = 1 };
                    places[key] = place;
                    found.Whole[new Key(d, p, true)] = key;
                }
            }
            return found;
        }

        // A bundle in Battlefield V: numbers are written backwards, and all names are at the end.
        void ReadBigBundle(byte[] d, Found found)
        {
            const int head = 36;
            uint mark = (uint)At(d, 4);
            if (mark != 0x8C6E84DD && mark != 0x9D798ED5) throw new InvalidDataException();
            star = mark == 0x9D798ED5;
            int all = At(d, 8), ebx = At(d, 12), res = At(d, 16), parts = At(d, 20), texts = checked(4 + At(d, 24));
            if (all < 0 || ebx < 0 || res < 0 || parts < 0 || (long)ebx + res + parts != all || head + 20L * all + 8L * ebx + 36L * res + 24L * parts > d.Length) throw new InvalidDataException();
            int sha = head, list = head + 20 * all, types = list + 8 * (ebx + res), ids = types + 28 * res;
            for (int i = 0; i < ebx + res; i++, sha += 20, list += 8)
            {
                uint type = i < ebx ? 0 : (uint)At(d, types + 4 * (i - ebx));
                if (i >= ebx && type != ShapeType && type != PictureType && (type != BlocksType || !star)) continue;
                int at = checked(texts + At(d, list)), length = Array.IndexOf(d, (byte)0, at) - at;
                if (length <= 0) continue;
                var key = new Key(d, sha, false);
                if (type == BlocksType && (length < Blocks.Length || !Encoding.ASCII.GetString(d, at + length - Blocks.Length, Blocks.Length).Equals(Blocks, StringComparison.OrdinalIgnoreCase))) continue;
                if (i < ebx) AddSettings(d, at, length, key, found);
                else found.Resources.Add(new KeyValuePair<uint, Resource>(type, new Resource { Sha = key, Main = BitConverter.ToInt32(d, types + 4 * res + 16 * (i - ebx)), Name = Encoding.ASCII.GetString(d, at, length).ToLowerInvariant() }));
            }
            for (int i = 0; i < parts; i++, sha += 20)
            {
                // The first half of an id is numbers, so those are backwards too.
                int id = ids + 24 * i;
                Array.Reverse(d, id, 4);
                Array.Reverse(d, id + 4, 2);
                Array.Reverse(d, id + 6, 2);
                found.Chunks[new Key(d, id, true)] = new Chunk { Sha = new Key(d, sha, false) };
            }
        }

        static void AddSettings(byte[] d, int at, int length, Key sha, Found found)
        {
            ulong name = Hash(d, at, length);
            found.Settings[name] = sha;
            if (length > Looks.Length && (d[at + length - Looks.Length + 1] | 32) == 'm' && Encoding.ASCII.GetString(d, at + length - Looks.Length, Looks.Length).Equals(Looks, StringComparison.OrdinalIgnoreCase)) found.Looks.Add(name);
            else if (IsShader(d, at, length)) found.Shaders.Add(Encoding.ASCII.GetString(d, at, length));
        }

        void ReadBundle(byte[] d, Found found)
        {
            var t = new Tagged(d, 0);
            if (!t.Next(d.Length, false) || t.Kind != 2) return;
            int end = t.Length();
            end += t.P;
            while (t.Next(end, true))
            {
                bool ebx = t.Is("ebx"), res = t.Is("res"), chunk = t.Is("chunks");
                if (t.Kind != 1 || !(ebx || res || chunk)) { t.Skip(); continue; }
                int stop = t.Length();
                stop += t.P;
                while (t.Next(stop, false) && t.Kind == 2)
                {
                    int last = t.Length(), nameAt = 0, nameLength = 0, data = 0, dataLength = 0, main = 0;
                    last += t.P;
                    uint type = 0;
                    Key id = new Key(), sha = new Key();
                    while (t.Next(last, true))
                    {
                        if (t.Kind == 7 && t.Is("name")) { nameLength = t.Length() - 1; nameAt = t.P; t.P += nameLength + 1; continue; }
                        if (t.Kind == 19 && t.Is("resMeta")) { int n = t.Length(); if (n >= 4) main = BitConverter.ToInt32(d, t.P); t.P += n; continue; }
                        if (t.Kind == 19 && t.Is("idata")) { dataLength = t.Length(); data = t.P; t.P += dataLength; continue; }
                        if (t.Kind == 16 && t.Is("sha1")) sha = new Key(d, t.P, false);
                        else if (t.Kind == 15 && t.Is("id")) id = new Key(d, t.P, true);
                        else if (t.Kind == 8 && t.Is("resType")) type = BitConverter.ToUInt32(d, t.P);
                        t.Skip();
                    }
                    t.P = last;
                    if (chunk) { found.Chunks[id] = new Chunk { Sha = sha }; continue; }
                    if (nameLength <= 0) continue;
                    if (ebx) AddSettings(d, nameAt, nameLength, sha, found);
                    else if (type == ShapeType || type == PictureType)
                    {
                        var r = new Resource { Sha = sha, Main = main, Name = Encoding.ASCII.GetString(d, nameAt, nameLength).ToLowerInvariant() };
                        if (data > 0 && !places.ContainsKey(sha)) { r.Data = new byte[dataLength]; Buffer.BlockCopy(d, data, r.Data, 0, dataLength); }
                        found.Resources.Add(new KeyValuePair<uint, Resource>(type, r));
                    }
                }
                t.P = stop;
            }
        }

        static ParallelOptions Threads(CancellationToken cancel) { return new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, Math.Min(6, Environment.ProcessorCount - 1)), CancellationToken = cancel }; }

        public List<ModelEntry> Scan(string root, List<Source> sources, CancellationToken cancel, CancellationToken closed)
        {
            var home = Source.Folder(root);
            sources.Add(home);
            var tocs = new List<string>();
            var cats = new List<string>();
            var walk = new Stack<string>();
            walk.Push(root);
            while (walk.Count > 0)
            {
                cancel.ThrowIfCancellationRequested();
                FileSystemInfo[] inside;
                try { inside = new DirectoryInfo(walk.Pop()).GetFileSystemInfos(); }
                catch (Exception) { continue; }   // no permission: leave it out
                foreach (var item in inside)
                    if (item is DirectoryInfo) { if ((item.Attributes & FileAttributes.ReparsePoint) == 0) walk.Push(item.FullName); }
                    else if (item.Name.Equals("cas.cat", StringComparison.OrdinalIgnoreCase)) cats.Add(item.FullName);
                    else if (item.Extension.Equals(".toc", StringComparison.OrdinalIgnoreCase)) tocs.Add(item.FullName);
            }
            // "Data", then "Patch", which replaces some of it.
            Func<List<string>, string[]> ordered = l => l.OrderBy(f => f.IndexOf("\\Patch\\", StringComparison.OrdinalIgnoreCase) >= 0).ThenBy(f => f, StringComparer.OrdinalIgnoreCase).ToArray();
            foreach (var cat in ordered(cats))
            {
                cancel.ThrowIfCancellationRequested();
                try { ReadPlaces(cat); }
                catch (Exception e) { if (!Unreadable(e)) throw; }
            }
            if (places.Count == 0) return new List<ModelEntry>();

            var files = ordered(tocs);
            var all = new Found[files.Length];
            Parallel.For(0, files.Length, Threads(cancel), i =>
            {
                try { all[i] = ReadBundles(files[i], cancel); }
                catch (Exception e) { if (!Unreadable(e)) throw; }
            });
            Found list = null;
            try { list = ReadManifest(root, cancel); }
            catch (Exception e) { if (!Unreadable(e)) throw; }
            five = list != null;
            foreach (var found in all.Concat(new[] { list }).Where(f => f != null))
            {
                foreach (var r in found.Resources)
                    if (r.Value.Data != null || Have(r.Value.Sha)) (r.Key == ShapeType ? shapes : r.Key == BlocksType ? blocks : pictures)[r.Value.Name] = r.Value;
                foreach (var s in found.Settings)
                    if (Have(s.Value))
                    {
                        Key old;
                        if (settings.TryGetValue(s.Key, out old) && !old.Equals(s.Value) && !firstSettings.ContainsKey(s.Key)) firstSettings[s.Key] = old;
                        settings[s.Key] = s.Value;
                    }
                lookFiles.UnionWith(found.Looks);
                shaderNames.UnionWith(found.Shaders);
                foreach (var c in found.Whole) if (Have(c.Value)) wholeChunks[c.Key] = c.Value;
                foreach (var c in found.Chunks) if (Have(c.Value.Sha)) chunks[c.Key] = c.Value;
            }

            var entries = new List<ModelEntry>();
            foreach (var shape in shapes.Values)
            {
                Place place;
                string file = "Data.cas";
                if (places.TryGetValue(shape.Sha, out place)) file = (folders[place.Folder] + "\\cas_" + place.File.ToString("00") + ".cas").Substring(root.Length).Replace('\\', '/');
                if (!home.Files.ContainsKey(file)) home.Add(file);
                string name = Regex.Replace(shape.Name, "_mesh$", "");
                int slash = name.LastIndexOf('/');
                entries.Add(new ModelEntry { File = home.Files[file], Item = shape.Name, Name = name.Substring(slash + 1), Folder = slash < 0 ? "" : name.Substring(0, slash) });
            }
            if (entries.Count > 0) index = Task.Run(() => FindLooks(closed), closed);
            return entries;
        }

        bool Have(Key sha)
        {
            Change change;
            return places.ContainsKey(sha) || (changes.TryGetValue(sha, out change) && places.ContainsKey(change.From) && places.ContainsKey(change.Changes));
        }

        // ---- Settings: objects with named values, described by a list of types at the start ----

        class Settings
        {
            struct Field { public string Name; public int Kind, Type, At; }
            struct Type { public string Name; public int First, Count, Align, Size; }

            readonly byte[] d;
            readonly Field[] fields;
            readonly Type[] types;
            readonly int texts, arrays, arrayList, arrayCount;
            public readonly Key Id;
            public readonly List<Key> Ids = new List<Key>();   // each object's own id, or an empty one
            readonly List<KeyValuePair<int, int>> objects = new List<KeyValuePair<int, int>>();
            readonly int links;
            readonly int linkCount;

            public static Key FileId(byte[] d) { if (d.Length < 64 || BitConverter.ToUInt32(d, 0) != 0x0FB2D1CE && BitConverter.ToUInt32(d, 0) != 0x0FB4D1CE) throw new InvalidDataException(); return new Key(d, 40, true); }

            // The id of the first object in it.
            public static Key ObjectId(byte[] d) { return new Key(d, checked(BitConverter.ToInt32(d, 4) + BitConverter.ToInt32(d, 28)), true); }

            public Settings(byte[] d)
            {
                this.d = d;
                Id = FileId(d);
                texts = BitConverter.ToInt32(d, 4);
                linkCount = BitConverter.ToInt32(d, 12);
                int groups = BitConverter.ToUInt16(d, 16), withId = BitConverter.ToUInt16(d, 18), typeCount = BitConverter.ToUInt16(d, 22), fieldCount = BitConverter.ToUInt16(d, 24), nameBytes = BitConverter.ToUInt16(d, 26);
                int data = checked(texts + BitConverter.ToInt32(d, 28));
                arrayCount = BitConverter.ToInt32(d, 32);
                arrays = checked(data + BitConverter.ToInt32(d, 36));
                links = 64;
                int p = checked(links + 32 * linkCount), first = p;
                var names = new Dictionary<uint, string>();
                uint hash = 5381;
                for (int i = 0; i < nameBytes; i++)
                    if (d[p + i] != 0) hash = hash * 33 ^ d[p + i];
                    else { names[hash] = Encoding.ASCII.GetString(d, first, p + i - first); first = p + i + 1; hash = 5381; }
                p += nameBytes;
                Func<int, string> name = at => { string n; return names.TryGetValue(BitConverter.ToUInt32(d, at), out n) ? n : "?"; };
                fields = new Field[fieldCount];
                for (int i = 0; i < fieldCount; i++, p += 16) fields[i] = new Field { Name = name(p), Kind = BitConverter.ToUInt16(d, p + 4) >> (d[2] == 0xB4 ? 5 : 4) & 31, Type = BitConverter.ToUInt16(d, p + 6), At = BitConverter.ToInt32(d, p + 8) };
                types = new Type[typeCount];
                for (int i = 0; i < typeCount; i++, p += 16) types[i] = new Type { Name = name(p), First = BitConverter.ToInt32(d, p + 4), Count = d[p + 8], Align = Math.Max(1, (int)d[p + 9]), Size = BitConverter.ToUInt16(d, p + 12) };
                int list = p;
                arrayList = (p + 4 * groups + 15) & ~15;
                int at2 = 0;
                for (int g = 0; g < groups; g++)
                {
                    int t = BitConverter.ToUInt16(d, list + 4 * g), count = BitConverter.ToUInt16(d, list + 4 * g + 2), back = types[t].Align == 4 ? 8 : 0;
                    for (; count > 0; count--)
                    {
                        at2 = (at2 + types[t].Align - 1) / types[t].Align * types[t].Align;
                        if (data + at2 >= d.Length) throw new InvalidDataException();
                        Ids.Add(g < withId ? new Key(d, data + at2, true) : new Key());
                        if (g < withId) at2 += 16;
                        objects.Add(new KeyValuePair<int, int>(t, data + at2 - back));
                        at2 += types[t].Size - back;
                    }
                }
            }

            public Dictionary<string, object> Object(int i) { return Struct(objects[i].Key, objects[i].Value, 0); }

            // A link: the other file's id and the object's id in it.
            public Key[] Link(object value) { var v = value as uint?; if (v == null || v.Value >> 31 == 0) return null; int i = checked((int)(v.Value & 0x7FFFFFFF)); if (i >= linkCount) throw new InvalidDataException(); return new[] { new Key(d, links + 32 * i, true), new Key(d, links + 32 * i + 16, true) }; }

            // A pointer to an object in this file; -1 if it isn't one.
            public int Inside(object value) { var v = value as uint?; return v == null || v.Value == 0 || v.Value >> 31 != 0 || v.Value > objects.Count ? -1 : (int)v.Value - 1; }

            Dictionary<string, object> Struct(int type, int at, int depth)
            {
                if (depth > 20) throw new InvalidDataException();
                var t = types[type];
                var result = new Dictionary<string, object> { { "$", t.Name } };
                for (int i = t.First; i < t.First + t.Count; i++)
                {
                    var f = fields[i];
                    if (f.Kind == 0) { if (f.Type != type) foreach (var pair in Struct(f.Type, at, depth + 1)) if (pair.Key != "$") result[pair.Key] = pair.Value; }
                    else result[f.Name] = Value(f, at + f.At, depth);
                }
                return result;
            }

            object Value(Field f, int at, int depth)
            {
                switch (f.Kind)
                {
                    case 2: return Struct(f.Type, at, depth + 1);
                    case 3: return BitConverter.ToUInt32(d, at);
                    case 4:
                    {
                        int i = BitConverter.ToInt32(d, at);
                        var list = new List<object>();
                        if (i < 0 || i >= arrayCount) return list;
                        int from = checked(arrays + BitConverter.ToInt32(d, arrayList + 12 * i)), count = BitConverter.ToInt32(d, arrayList + 12 * i + 4);
                        var item = fields[types[BitConverter.ToInt32(d, arrayList + 12 * i + 8)].First];
                        int size = item.Kind == 2 ? types[item.Type].Size : item.Kind >= 10 && item.Kind <= 12 ? 1 : item.Kind == 13 || item.Kind == 14 ? 2 : item.Kind == 17 || item.Kind == 18 || item.Kind == 20 || item.Kind == 23 || item.Kind == 9 ? 8 : item.Kind == 21 ? 16 : item.Kind == 22 ? 20 : 4;
                        if (count < 0 || from + (long)count * size > d.Length) throw new InvalidDataException();
                        for (int k = 0; k < count; k++) list.Add(Value(item, from + k * size, depth + 1));
                        return list;
                    }
                    case 7:
                    {
                        int o = BitConverter.ToInt32(d, at);
                        if (o < 0) return "";
                        int start = checked(texts + o), end = Array.IndexOf(d, (byte)0, start);
                        return Encoding.ASCII.GetString(d, start, end - start);
                    }
                    case 10: return d[at] != 0;
                    case 15: case 16: return BitConverter.ToInt32(d, at);
                    case 19: return BitConverter.ToSingle(d, at);
                    default: return null;   // nothing else is needed here
                }
            }

            // The pictures in a "TextureParameters" list.
            public List<KeyValuePair<string, Key>> Pictures(Dictionary<string, object> holder)
            {
                var result = new List<KeyValuePair<string, Key>>();
                object list;
                if (!holder.TryGetValue("TextureParameters", out list)) return result;
                foreach (Dictionary<string, object> p in (List<object>)list)
                {
                    var link = Link(p["Value"]);
                    if (link != null) result.Add(new KeyValuePair<string, Key>((string)p["ParameterName"], link[0]));
                }
                return result;
            }
        }

        // Settings point to each other by id, so the ids of all pictures are read first, and the lists of what goes on what.
        void FindLooks(CancellationToken cancel)
        {
            var jobs = new List<KeyValuePair<string, Key>>();
            Key sha;
            foreach (var name in pictures.Keys) if (settings.TryGetValue(Hash(name), out sha)) jobs.Add(new KeyValuePair<string, Key>(name, sha));
            foreach (var name in shaderNames) if (settings.TryGetValue(Hash(name), out sha)) jobs.Add(new KeyValuePair<string, Key>("*" + name, sha));
            foreach (var hash in lookFiles)
            {
                if (settings.TryGetValue(hash, out sha)) jobs.Add(new KeyValuePair<string, Key>(null, sha));
                if (firstSettings.TryGetValue(hash, out sha)) jobs.Add(new KeyValuePair<string, Key>("", sha));
            }
            Func<Key, long> order = k => { Place p; return places.TryGetValue(k, out p) ? ((long)(p.Folder * 100 + p.File) << 32) + (uint)p.At : 0; };
            var sorted = jobs.OrderBy(j => order(j.Value)).ToArray();
            // Best first: the usual look, one of the other looks, then the same from before the updates.
            Func<Dictionary<Key, List<KeyValuePair<string, Key>>>[]> lists = () => Enumerable.Range(0, 4).Select(i => new Dictionary<Key, List<KeyValuePair<string, Key>>>()).ToArray();
            var all = lists();
            Parallel.ForEach(System.Collections.Concurrent.Partitioner.Create(0, sorted.Length, 256), Threads(cancel), range =>
            {
                var ids = new Dictionary<Key, string>();
                var objects = new Dictionary<Key, string>();
                var here = lists();
                using (var reader = new Reader(this))
                    for (int i = range.Item1; i < range.Item2; i++)
                    {
                        cancel.ThrowIfCancellationRequested();
                        try
                        {
                            var data = reader.Read(sorted[i].Value);
                            if (!string.IsNullOrEmpty(sorted[i].Key)) { ids[Settings.FileId(data)] = sorted[i].Key; if (star && sorted[i].Key[0] != '*') objects[Settings.ObjectId(data)] = sorted[i].Key; continue; }   // a shader's name starts with a star
                            var s = new Settings(data);
                            foreach (Dictionary<string, object> entry in (List<object>)s.Object(0)["Entries"])
                            {
                                var into = here[(sorted[i].Key == null ? 0 : 2) + ((entry["VariationAssetNameHash"] as int?) == 0 ? 0 : 1)];
                                foreach (Dictionary<string, object> m in (List<object>)entry["Materials"])
                                {
                                    var link = s.Link(m["Material"]);
                                    var list = s.Pictures(m);
                                    if (link != null && list.Count > 0) into[link[1]] = list;
                                }
                            }
                        }
                        catch (Exception e) { if (!Unreadable(e)) throw; }
                    }
                lock (all)
                {
                    foreach (var x in ids) if (x.Value[0] == '*') shaderIds[x.Key] = x.Value.Substring(1); else pictureIds[x.Key] = x.Value;
                    foreach (var x in objects) pictureObjects[x.Key] = x.Value;
                    for (int k = 0; k < 4; k++) foreach (var x in here[k]) all[k][x.Key] = x.Value;
                }
            });
            foreach (var list in all) foreach (var x in list) if (!materialPictures.ContainsKey(x.Key)) materialPictures[x.Key] = x.Value;
        }

        // ---- Shapes ----

        internal static double Half(byte[] d, int at)
        {
            int h = d[at] | d[at + 1] << 8, exponent = (h >> 10) & 31, fraction = h & 1023;
            double value = exponent == 0 ? fraction / 16777216.0 : exponent == 31 ? 0 : (1 + fraction / 1024.0) * Math.Pow(2, exponent - 15);
            return (h & 0x8000) != 0 ? -value : value;
        }

        static int Offset(byte[] d, int at)
        {
            long v = BitConverter.ToInt64(d, at);
            if (v < 0 || v > d.Length) throw new InvalidDataException();
            return (int)v;
        }

        byte[] ReadChunk(Reader reader, Key id, out int skipped)
        {
            Key sha;
            Chunk part;
            Place place;
            skipped = 0;
            if (!wholeChunks.TryGetValue(id, out sha)) { if (!chunks.TryGetValue(id, out part)) return null; sha = part.Sha; }
            if (places.TryGetValue(sha, out place)) skipped = place.Skipped;
            return reader.Read(sha);
        }

        public ModelData Load(ModelEntry entry)
        {
            var model = new ModelData();
            try
            {
                using (var reader = new Reader(this))
                {
                    var d = reader.Read(shapes[entry.Item]);
                    for (int level = 0; level < 6; level++)   // the most detailed first
                    {
                        int at = Offset(d, 32 + 8 * level), skipped = 0;
                        if (at == 0) break;
                        int inside = BitConverter.ToInt32(d, at + 116);
                        var buffer = inside >= 0 ? InsideBuffer(d, at, inside, shapes[entry.Item].Main) : ReadChunk(reader, new Key(d, at + 100, true), out skipped);
                        if (buffer == null) continue;
                        AddShape(d, at, level, buffer, reader, entry.Item, model);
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

        // Tiny models keep their points in the shape's own file.
        static byte[] InsideBuffer(byte[] d, int level, int inside, int main)
        {
            int size = checked(BitConverter.ToInt32(d, level + 88) + BitConverter.ToInt32(d, level + 92)), start = main > 0 ? main : InsideStart(d);
            if (size < 0 || start + (long)inside + size > d.Length) throw new InvalidDataException();
            var b = new byte[size];
            Buffer.BlockCopy(d, start + inside, b, 0, size);
            return b;
        }

        // Where they begin, if the game's lists don't say. The first level says where they begin; the others count on from there. Moving models have their lists of bones first.
        static int InsideStart(byte[] d)
        {
            int start = Offset(d, checked(Offset(d, 32) + 120));
            for (int i = 0; i < 6; i++)
            {
                int level = Offset(d, 32 + 8 * i);
                if (level == 0) break;
                if (BitConverter.ToInt32(d, level) != 1) continue;
                int bones = BitConverter.ToInt32(d, level + 164);
                if (bones < 0 || bones > 10000) throw new InvalidDataException();
                if (bones > 0) start = Math.Max(start, Math.Max(Offset(d, level + 168), Offset(d, level + 176)) + 4 * bones);
            }
            return (start + 15) & ~15;
        }

        void AddShape(byte[] d, int level, int number, byte[] b, Reader reader, string name, ModelData model)
        {
            int kind = BitConverter.ToInt32(d, level), count = BitConverter.ToInt32(d, level + 8), sections = Offset(d, level + 12), points = BitConverter.ToInt32(d, level + 92);
            bool wide = BitConverter.ToInt32(d, level + 84) == 0x2E;
            if (count < 0 || count > 10000 || points < 0) throw new InvalidDataException();
            var drawn = new List<KeyValuePair<int, int>>();   // piece, and its group: 0 solid, 1 see-through, 2 decal
            for (int g = 0; g < 3; g++)
                for (int i = 0, list = Offset(d, level + 24 + 12 * g); i < BitConverter.ToInt32(d, level + 20 + 12 * g); i++) drawn.Add(new KeyValuePair<int, int>(d[list + i], g));
            int joints = kind != 2 ? 0 : star ? BitConverter.ToInt32(d, 0x94) : BitConverter.ToInt32(d, level + 164), frames = joints > 0 ? Offset(d, star ? 0x98 : level + 176) : 0;
            int length = star ? 0x160 : 0x130, values = star ? 0x54 : 0x4C, valueCount = star ? 0xB4 : 0x9C;
            var looks = MaterialLooks(reader, name);
            var shared = star ? SectionPictures(reader, name, number) : null;
            var made = new Dictionary<string, Part>();
            var opened = new Dictionary<string, Picture>();
            var marks = new HashSet<Part>();   // badges and the like, whose pictures the game picks while it runs
            foreach (var piece in drawn)
            {
                if (piece.Key >= count) throw new InvalidDataException();
                int s = sections + length * piece.Key, material = BitConverter.ToInt32(d, s + 24), faces = BitConverter.ToInt32(d, s + 32), first = BitConverter.ToInt32(d, s + 36), start = BitConverter.ToInt32(d, s + 40), size = BitConverter.ToInt32(d, s + 44);
                if (d[s + 49] != 3 && d[s + 49] != 9 || faces == 0) continue;   // triangles, or triangles that the graphics card adds bumps to
                int stride = d[s + 48], parts = d[s + valueCount];
                if (faces < 0 || first < 0 || start < 0 || size < 0) throw new InvalidDataException();
                var where = new Dictionary<int, int[]>();
                for (int i = 0; i < Math.Min(16, (int)parts); i++) { int e = s + values + 4 * i; if (!where.ContainsKey(d[e])) where[d[e]] = new int[] { d[e + 1], d[e + 2], d[e + 3] }; }
                int[] pos, nor, uv, bone, panel;
                if (!where.TryGetValue(1, out pos) || pos[0] != 3 && pos[0] != 7 && pos[0] != 8) continue;
                where.TryGetValue(6, out nor);
                where.TryGetValue(33, out uv);
                where.TryGetValue(2, out bone);
                where.TryGetValue(51, out panel);
                int text = Offset(d, s + 16), end = Array.IndexOf(d, (byte)0, text);
                string label = Encoding.ASCII.GetString(d, text, end - text);
                if (label == "") label = "Material " + (material + 1);
                var look = material >= 0 && material < looks.Count ? looks[material] : new Look();
                if (shared != null && piece.Key < shared.Count) look.Shared = shared[piece.Key];
                if (shared != null && look.Shared.Count == 0 && look.Shader != "")
                    for (int i = 0; i < Math.Min(count, shared.Count) && look.Shared.Count == 0; i++)
                    {
                        int other = BitConverter.ToInt32(d, sections + length * i + 24);
                        if (other >= 0 && other < looks.Count && looks[other].Shader == look.Shader) look.Shared = shared[i];
                    }
                bool hidden = look.IsMark(piece.Value) || label.IndexOf("blurred", StringComparison.OrdinalIgnoreCase) >= 0;
                // Guns have their wood on the tile above the picture, and planes number their panels.
                bool wood = look.Pictures.Any(p => p.Key == "WoodPattern" || five && p.Key == "Unique_NSC"), panels = panel != null && panel[0] == 12 && (five ? look.Lists.Count > 0 || look.Pictures.Any(p => p.Key == "NSM") : look.Values.ContainsKey("Index0"));
                Part part = null;
                int zone = -1;
                var known = new Dictionary<int, int>();
                for (int f = 0; f < faces; f++)
                {
                    if (wood || panels)
                    {
                        int c = checked(points + (first + 3 * f) * (wide ? 4 : 2)), o = checked(start + (wide ? BitConverter.ToInt32(b, c) : BitConverter.ToUInt16(b, c)) * stride), now = 0;
                        if (panels) now = Math.Min((int)b[o + panel[1]], five ? 63 : 4);
                        else if (uv != null) { for (int k = 0; k < 3; k++) { c = checked(points + (first + 3 * f + k) * (wide ? 4 : 2)); o = checked(start + (wide ? BitConverter.ToInt32(b, c) : BitConverter.ToUInt16(b, c)) * stride); if (Half(b, o + uv[1] + 2) < -0.001) now++; } now = now >= 2 ? 1 : 0; }
                        if (now != zone) { zone = now; part = null; known.Clear(); }
                    }
                    if (part == null && !made.TryGetValue(material + "/" + zone, out part))
                    {
                        made[material + "/" + zone] = part = new Part { Material = label + (zone <= 0 ? "" : wood ? " wood" : " paint " + (zone + 1)), Color = Color.FromRgb(0x9A, 0x98, 0x92) };
                        if (model.Parts.Any(p => p.Material == part.Material)) part.Material += " " + (material + 1);
                        Paint(part, look, name, piece.Value, zone, wood, reader, opened);
                        if (hidden) marks.Add(part);
                        model.Parts.Add(part);
                    }
                    var face = new int[3];
                    for (int k = 0; k < 3; k++)
                    {
                        int c = checked(points + (first + 3 * f + k) * (wide ? 4 : 2)), v = wide ? BitConverter.ToInt32(b, c) : BitConverter.ToUInt16(b, c);
                        if (v < 0 || v >= size) throw new InvalidDataException();
                        if (!known.TryGetValue(v, out face[k]))
                        {
                            known[v] = face[k] = part.Points.Count;
                            int o = checked(start + v * stride);
                            var point = pos[0] == 3 ? new Point3D(BitConverter.ToSingle(b, o + pos[1]), BitConverter.ToSingle(b, o + pos[1] + 4), BitConverter.ToSingle(b, o + pos[1] + 8)) : new Point3D(Half(b, o + pos[1]), Half(b, o + pos[1] + 2), Half(b, o + pos[1] + 4));
                            var normal = nor == null || nor[0] != 8 ? new Vector3D(0, 1, 0) : new Vector3D(Half(b, o + nor[1]), Half(b, o + nor[1] + 2), Half(b, o + nor[1] + 4));
                            if (frames > 0 && bone != null && (bone[0] == 12 || bone[0] == 23))
                            {
                                int n = bone[0] == 23 ? BitConverter.ToUInt16(b, o + bone[1]) : b[o + bone[1]];   // the part this point belongs to
                                if (n < joints) Move(d, frames + 64 * n, ref point, ref normal);
                            }
                            if (!(Math.Abs(point.X) + Math.Abs(point.Y) + Math.Abs(point.Z) < 1e6)) throw new InvalidDataException();
                            if (normal.LengthSquared > 0) normal.Normalize();
                            part.Points.Add(point);
                            part.Normals.Add(normal);
                            part.Uvs.Add(uv == null || uv[0] != 6 ? new Point() : new Point(Half(b, o + uv[1]), Half(b, o + uv[1] + 2)));
                        }
                    }
                    if (face[0] != face[1] && face[1] != face[2] && face[0] != face[2]) part.Faces.Add(face);
                }
            }
            model.Parts.RemoveAll(p => p.Faces.Count == 0);
            if (model.Parts.Any(p => !marks.Contains(p))) model.Parts.RemoveAll(marks.Contains);
        }

        static void Move(byte[] d, int at, ref Point3D point, ref Vector3D normal)
        {
            var m = new double[16];
            for (int i = 0; i < 16; i++) m[i] = BitConverter.ToSingle(d, at + 4 * i);
            point = new Point3D(point.X * m[0] + point.Y * m[4] + point.Z * m[8] + m[12], point.X * m[1] + point.Y * m[5] + point.Z * m[9] + m[13], point.X * m[2] + point.Y * m[6] + point.Z * m[10] + m[14]);
            normal = new Vector3D(normal.X * m[0] + normal.Y * m[4] + normal.Z * m[8], normal.X * m[1] + normal.Y * m[5] + normal.Z * m[9], normal.X * m[2] + normal.Y * m[6] + normal.Z * m[10]);
        }

        // ---- Materials and pictures ----

        // What the game says about one material.
        class Look
        {
            public string Shader = "";
            public List<string> Shared = new List<string>();   // Star Wars Battlefront II: every picture it uses, also those its shader brings
            public readonly List<KeyValuePair<string, Key>> Pictures = new List<KeyValuePair<string, Key>>();
            public readonly Dictionary<string, double[]> Values = new Dictionary<string, double[]>(StringComparer.OrdinalIgnoreCase);
            public readonly Dictionary<string, List<double[]>> Lists = new Dictionary<string, List<double[]>>(StringComparer.OrdinalIgnoreCase);   // Battlefield V: one for each number in the points

            static double[] Four(object from) { var v = (Dictionary<string, object>)from; return new[] { "x", "y", "z", "w" }.Select(k => (double)(float)v[k]).ToArray(); }

            public bool IsMark(int group) { return Shared.Count == 0 && !Pictures.Any(p => p.Key != "Logo" && p.Key != "DecalTexture") && (group == 2 || Shader.Contains("decal") || Shader.Contains("splinters") || Pictures.Count > 0); }

            // Adds what isn't known yet, and returns the shader it builds on.
            public Key[] Add(Settings s, object from)
            {
                var data = (Dictionary<string, object>)from;
                Pictures.AddRange(s.Pictures(data));
                foreach (Dictionary<string, object> p in (List<object>)data["VectorParameters"])
                {
                    var v = (Dictionary<string, object>)p["Value"];
                    string name = (string)p["ParameterName"];
                    if (!Values.ContainsKey(name)) Values[name] = new[] { "x", "y", "z", "w" }.Select(k => (double)(float)v[k]).ToArray();
                }
                object lists;
                if (data.TryGetValue("VectorArrayParameters", out lists))
                    foreach (Dictionary<string, object> p in (List<object>)lists)
                        if (!Lists.ContainsKey((string)p["ParameterName"])) Lists[(string)p["ParameterName"]] = ((List<object>)p["Values"]).Select(Four).ToList();
                return s.Link(data["Shader"]);
            }
        }

        // Star Wars Battlefront II lists each model's pictures once more, with those that belong to the shaders. This gives those of each piece of one level.
        // It is a list of blocks. One of kind 3 stands for a piece, and says where its material ends; kind 5 has the material's pictures, somewhere before that.
        List<List<string>> SectionPictures(Reader reader, string name, int level)
        {
            Resource resource;
            if (!blocks.TryGetValue(name + Blocks, out resource)) return null;
            try
            {
                var d = reader.Read(resource);
                var list = new List<KeyValuePair<int, int>>();
                for (int p = 0; list.Count == 0 || p < list[0].Key; p += 16)
                {
                    long at = BitConverter.ToInt64(d, p), kind = BitConverter.ToInt64(d, p + 8);
                    if (at < 0 || at >= d.Length || kind < 0 || kind > 9) break;
                    list.Add(new KeyValuePair<int, int>((int)at, (int)kind));
                }
                var levels = Enumerable.Range(0, 6).Select(i => new List<List<string>>()).ToArray();
                foreach (var piece in list)
                {
                    int number = piece.Value == 3 ? BitConverter.ToInt32(d, piece.Key + 20) : -1;
                    if (number < level || number > 5) continue;
                    var names = new List<string>();
                    levels[number].Add(names);
                    for (int i = Math.Min(BitConverter.ToInt32(d, piece.Key + 44), list.Count) - 1; i >= 0 && (list[i].Value == 1 || list[i].Value == 5); i--)
                    {
                        if (list[i].Value != 5) continue;
                        int p = list[i].Key + 28;
                        for (int count = BitConverter.ToInt32(d, p - 4); count > 0 && p + 20 <= d.Length; count--)
                        {
                            bool picture = BitConverter.ToUInt32(d, p + 8) == 0xAD0ABFD3;
                            int size = BitConverter.ToInt32(d, p + 16);
                            string text;
                            p += 20;
                            if (size < 0 || size > 4096) break;
                            if (picture && size > 0 && pictureObjects.TryGetValue(new Key(d, p, true), out text) && !names.Contains(text)) names.Add(text);
                            p += picture ? 16 * size : size;
                        }
                    }
                }
                // Some pieces have none in the most detailed level, but do in the others.
                for (int i = 0; i < levels[level].Count; i++)
                    if (levels[level][i].Count == 0) levels[level][i] = levels.Where(l => l.Count == levels[level].Count && l[i].Count > 0).Select(l => l[i]).FirstOrDefault() ?? levels[level][i];
                return levels[level];
            }
            catch (Exception e) { if (!Damaged(e)) throw; return null; }
        }

        // Is it a map of where dirt and the like go? Those are mostly pure red, green or blue.
        static bool IsMap(Picture p)
        {
            int pure = 0, all = 0;
            for (int i = 0; i < p.Pixels.Length; i += 4 * 37, all++)
            {
                int most = Math.Max(p.Pixels[i], Math.Max(p.Pixels[i + 1], p.Pixels[i + 2])), sum = p.Pixels[i] + p.Pixels[i + 1] + p.Pixels[i + 2];
                if (most > 180 && sum - most < most * 0.35) pure++;
            }
            return pure > all * 0.55;
        }

        // Colours all over the game that aren't the thing's own: weather, dirt and fine grain.
        static readonly Regex Everywhere = new Regex(@"/(weathering|weather_characters)/|snow(flake|sparkle|tracks|packed|rough)|/t_(rain|default|swatch|mud|sand|weather)|cubemap|detail|grunge|grime|dirt|_wear|rust|decal|ramp|scratch|splash|noise|swatch", RegexOptions.Compiled);

        // The picture with a material's colours, of those that its shader brings.
        string SharedColour(Look look, string label, string model, Reader reader, Dictionary<string, Picture> opened)
        {
            string[] ends = { "_n?cs[amw]?", "_c[wmoab]?", "_(bc|col|d|da)", "_(rgb|rgba)" };
            Func<string, string[]> words = t => Regex.Split(t.ToLowerInvariant(), "[^a-z]+").Where(w => w.Length > 3 && w != "mesh" && w != "objects").Distinct().ToArray();
            var about = new HashSet<string>(words(label + " " + model));
            var order = new List<KeyValuePair<int, string>>();
            foreach (var p in look.Shared)
            {
                int end = Array.FindIndex(ends, e => Regex.IsMatch(p, e + @"(_\d+)?$"));
                if (end < 0) continue;
                bool everywhere = Everywhere.IsMatch(p);
                if (end == 3 && (everywhere || !Regex.IsMatch(p, "screen|emissi|holo|display|sign"))) continue;   // these are nearly always something else
                int score = (everywhere ? -100 : 0) - 10 * end + 4 * words(p).Count(about.Contains);
                order.Add(new KeyValuePair<int, string>(-score, p));
            }
            foreach (var p in order.OrderBy(o => o.Key))
            {
                if (p.Key > 40 && look.Values.ContainsKey("BaseColor")) return null;   // plain paint with some grain
                var picture = Open(reader, p.Value, opened);
                if (picture != null && !IsMap(picture)) return p.Value;
            }
            return null;
        }

        // The model's materials, in order.
        List<Look> MaterialLooks(Reader reader, string name)
        {
            var result = new List<Look>();
            Key sha;
            if (!settings.TryGetValue(Hash(name), out sha)) return result;
            try { index.Wait(); }
            catch (AggregateException) { return result; }   // the window was closed
            try
            {
                var s = new Settings(reader.Read(sha));
                var first = new Dictionary<Key, List<KeyValuePair<string, Key>>>();
                if (firstSettings.TryGetValue(Hash(name), out sha))
                    try
                    {
                        var before = new Settings(reader.Read(sha));
                        foreach (var pointer in (List<object>)before.Object(0)["Materials"])
                        {
                            int i = before.Inside(pointer);
                            if (i >= 0) first[before.Ids[i]] = before.Pictures((Dictionary<string, object>)before.Object(i)["Shader"]);
                        }
                    }
                    catch (Exception e) { if (!Damaged(e)) throw; }
                foreach (var pointer in (List<object>)s.Object(0)["Materials"])
                {
                    int i = s.Inside(pointer);
                    var look = new Look();
                    result.Add(look);
                    if (i < 0) continue;
                    List<KeyValuePair<string, Key>> known;
                    if (materialPictures.TryGetValue(s.Ids[i], out known)) look.Pictures.AddRange(known);
                    var shader = look.Add(s, s.Object(i)["Shader"]);
                    if (first.TryGetValue(s.Ids[i], out known)) look.Pictures.AddRange(known);
                    string text;
                    for (int depth = 0; depth < 5 && shader != null && shaderIds.TryGetValue(shader[0], out text) && settings.TryGetValue(Hash(text), out sha); depth++)
                    {
                        look.Shader += text.ToLowerInvariant() + " ";
                        var preset = new Settings(reader.Read(sha));
                        object more;
                        shader = preset.Object(0).TryGetValue("ShaderPreset", out more) ? look.Add(preset, more) : null;
                    }
                }
            }
            catch (Exception e) { if (!Damaged(e)) throw; }
            return result;
        }

        static readonly Regex NotColour = new Regex("normal|nrm|mask|_n$|_nam|_mn$|_ns$|rough|smoothn?ess(map)?$|srm|nrs|noise|flow|height|displace|dirt|occlu|_ao|cube|ramp|distort|emissive|overlay|detail|damage|tilebreaker|logo|variation|camo", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        static readonly string[] Usual = { "BaseColor", "_BaseColor", "BaseColor_Smoothness", "CS_Texture", "BaseColorMap", "Diffuse", "TexBaseColor", "Base_Texture_CS", "BaseColorAlpha", "colorsmoothness", "BaseColor_Mask" };

        internal static byte Shade(double light) { return (byte)Math.Round(255 * Math.Pow(Math.Max(0, Math.Min(1, light)), 1 / 2.2)); }

        Picture Open(Reader reader, string name, Dictionary<string, Picture> opened)
        {
            Picture picture;
            if (opened.TryGetValue(name, out picture)) return picture;
            try { picture = ReadPicture(reader, pictures[name], 2048, -1); }
            catch (Exception e) { if (!Damaged(e) && !(e is FileNotFoundException)) throw; }
            return opened[name] = picture;
        }

        static readonly Regex HouseShader = new Regex(@"/(dk_)?(neu|weu|seu|dev|naf|rot|null)(?:housepreset)?_house\w*?preset_(interior|exteriortrims|exterior|roof|lod)\w* ", RegexOptions.Compiled);

        // Battlefield V has no colour pictures for much of what it paints itself: vehicles, guns and houses.
        bool PaintFive(Part part, Look look, int zone, List<KeyValuePair<string, string>> known, Reader reader, Dictionary<string, Picture> opened)
        {
            Func<string, string> named = n => known.Where(p => p.Key.Equals(n, StringComparison.OrdinalIgnoreCase)).Select(p => p.Value).FirstOrDefault();
            Func<string, double[]> value = n => { double[] v; return look.Values.TryGetValue(n, out v) ? v : null; };
            string vehicle = named("NSM") ?? named("NSM_Texture"), gun = named("Unique_NSC");
            // Wires have no picture, and are nearly black.
            if (known.Count == 0 && Regex.IsMatch(look.Shader, "/(ss_ct_|cablepreset)")) { var wire = value("WireColor") ?? new[] { 0.03, 0.03, 0.03 }; part.Color = Color.FromRgb(Shade(wire[0]), Shade(wire[1]), Shade(wire[2])); return true; }
            // Eyes and teeth: everyone shares a picture, which only the shader knows.
            const string eye = "characters/shared/textures/t_eye_mp_ca", teeth = "shaders/temp_from_old_levels_please_fix_asap/characters/textures/t_mp_teeth_d";
            if (known.Count == 0 && (look.Shader.Contains("_eye_mp") || look.Shader.Contains("_teeth")))
            {
                string shared = look.Shader.Contains("_teeth") ? teeth : look.Shared.FirstOrDefault(p => p.EndsWith("/t_eye_mp_da")) ?? eye;
                var seen = pictures.ContainsKey(shared) ? Open(reader, shared, opened) : null;
                if (seen == null) return false;
                double[] inside = value("IrisColorCenter") ?? new[] { 0.36, 0.42, 0.42 }, outside = value("IrisColorOuter") ?? new[] { 0.22, 0.27, 0.27 }, white = value("ScleraColor") ?? new[] { 0.32, 0.3, 0.28 };
                var drawn = (byte[])seen.Pixels.Clone();
                for (int i = 0; i < drawn.Length; i += 4)
                {
                    drawn[i + 3] = 255;
                    if (shared == teeth) continue;
                    // The picture is grey: the iris is in the middle, and has a colour inside and one outside.
                    double x = (i / 4 % seen.Width + 0.5) / seen.Width - 0.5, y = (i / 4 / seen.Width + 0.5) / seen.Height - 0.5, away = Math.Sqrt(x * x + y * y), much = Math.Max(0, Math.Min(1, (away - 0.09) / 0.12)), bright = Math.Pow(seen.Pixels[i + 1] / 90.0, 2.2);
                    for (int c = 0; c < 3; c++) drawn[i + c] = Shade((away > 0.215 ? white[2 - c] * 1.6 : inside[2 - c] * (1 - much) + outside[2 - c] * much) * bright);
                }
                part.Image = Images.Make(seen.Width, seen.Height, drawn);
                part.ImageName = Path.GetFileName(shared) + (shared == teeth ? "" : "_" + Color.FromRgb(Shade(inside[0]), Shade(inside[1]), Shade(inside[2])).ToString().Substring(3).ToLowerInvariant());
                return true;
            }
            if (vehicle != null || gun != null)
            {
                // These pictures hold bumps (red, green), then how polished it is (blue), then bare metal or, for guns, hollows.
                string name = vehicle ?? gun;
                var from = Open(reader, name, opened);
                if (from == null) return false;
                double[] dark, light;
                if (vehicle != null) dark = light = value("Color" + (Math.Max(0, zone) + 1)) ?? value("Color1") ?? value("Color") ?? new[] { 0.13, 0.13, 0.11 };
                else if (zone == 1) { light = value("WoodColor_01_Highlight") ?? new[] { 0.25, 0.14, 0.075 }; dark = value("WoodColor_03_Lowlight") ?? new[] { 0.09, 0.05, 0.028 }; }
                else { dark = value("MetalColor1") ?? new[] { 0.08, 0.08, 0.085 }; light = value("MetalColor2") ?? dark.Take(3).Select(c => Math.Min(1, c * 2)).ToArray(); }
                var pixels = new byte[from.Pixels.Length];
                var shades = new byte[1024];
                for (int i = 0; i < 1024; i++) shades[i] = Shade(i / 1023.0);
                for (int i = 0; i < pixels.Length; i += 4)
                {
                    double polish = from.Pixels[i] / 255.0, last = from.Pixels[i + 3] / 255.0;
                    for (int c = 0; c < 3; c++)
                    {
                        double v;
                        if (vehicle != null) v = light[c] * (0.65 + 0.8 * polish) * (1 - last) + 0.13 * (0.5 + polish) * last;
                        else v = (dark[c] + (light[c] - dark[c]) * polish) * (0.35 + 0.65 * last);
                        pixels[i + 2 - c] = shades[(int)(1023 * Math.Max(0, Math.Min(1, v)))];
                    }
                    pixels[i + 3] = 255;
                }
                part.Image = Images.Make(from.Width, from.Height, pixels);
                part.ImageName = Path.GetFileName(name) + "_" + Color.FromRgb(Shade(light[0]), Shade(light[1]), Shade(light[2])).ToString().Substring(3).ToLowerInvariant();
                return true;
            }

            // Houses take their walls from a stack of pictures that all houses of a region share.
            var house = HouseShader.Match(look.Shader);
            if (!house.Success || known.Any(p => Usual.Contains(p.Key))) return false;
            string kind = house.Groups[3].Value, sort = kind == "exteriortrims" ? "_Trims" : "_Exterior";
            // Some town fronts leave the region out; their pictures are Rotterdam's.
            string region = house.Groups[2].Value == "null" ? "rot" : house.Groups[2].Value;
            string end = "ta_" + (region == "rot" && kind == "exteriortrims" ? "weu" : region) + (kind == "lod" && region != "rot" ? "_" : "_house") + (kind == "exteriortrims" ? "details" : kind) + "_01_cs";
            string stack = pictures.Keys.Where(k => k.EndsWith(end) && (k[k.Length - end.Length - 1] == '/' || k.EndsWith("/dk_" + end))).OrderBy(k => k.EndsWith("/dk_" + end) == house.Groups[1].Success ? 0 : 1).ThenBy(k => k.Length).ThenBy(k => k, StringComparer.Ordinal).FirstOrDefault();
            if (stack == null) return false;
            Func<string, double[]> listed = n => { List<double[]> l; return look.Lists.TryGetValue(sort + n, out l) && Math.Max(0, zone) < l.Count ? l[Math.Max(0, zone)] : null; };
            var which = listed("Slice");
            int slice = which == null ? 0 : (int)Math.Round(which[0]);
            Picture picture;
            string id = stack + "_" + (slice + 1);
            if (!opened.TryGetValue(id, out picture))
            {
                try { picture = ReadPicture(reader, pictures[stack], 2048, slice); }
                catch (Exception e) { if (!Damaged(e) && !(e is FileNotFoundException)) throw; }
                opened[id] = picture;
            }
            if (picture == null) return false;
            var one = listed("Tint1");
            var two = listed("Tint2") ?? one;
            var tint = one == null ? new double[] { 1, 1, 1 } : new[] { (one[0] + two[0]) / 2, (one[1] + two[1]) / 2, (one[2] + two[2]) / 2 };
            var painted = (byte[])picture.Pixels.Clone();
            for (int c = 0; c < 3; c++)
            {
                var by = new byte[256];
                double much = Math.Pow(Math.Max(0, tint[c]), 1 / 2.2);
                for (int i = 0; i < 256; i++) by[i] = (byte)Math.Min(255, i * much);
                for (int i = 2 - c; i < painted.Length; i += 4) painted[i] = by[painted[i]];
            }
            for (int i = 3; i < painted.Length; i += 4) painted[i] = 255;
            part.Image = Images.Make(picture.Width, picture.Height, painted);
            part.ImageName = Path.GetFileName(id) + "_" + Color.FromRgb(Shade(tint[0]), Shade(tint[1]), Shade(tint[2])).ToString().Substring(3).ToLowerInvariant();
            return true;
        }

        void Paint(Part part, Look look, string model, int group, int zone, bool guns, Reader reader, Dictionary<string, Picture> opened)
        {
            var known = look.Pictures.Where(p => pictureIds.ContainsKey(p.Value)).Select(p => new KeyValuePair<string, string>(p.Key, pictureIds[p.Value])).ToList();
            if (five && (!star || look.Shader.Contains("_eye_mp")) && PaintFive(part, look, zone, known, reader, opened)) return;
            var best = Usual.Select(u => known.FirstOrDefault(p => p.Key.Equals(u, StringComparison.OrdinalIgnoreCase))).FirstOrDefault(p => p.Value != null);
            if (best.Value == null) best = known.FirstOrDefault(p => Regex.IsMatch(p.Key, "colou?r|diffuse|albedo|_cs?a?$", RegexOptions.IgnoreCase) && !NotColour.IsMatch(p.Key.Replace("_Smoothness", "")));
            if (best.Value == null) best = known.FirstOrDefault(p => Regex.IsMatch(p.Value, five ? "_(cs?|ca|bc|d|cm)(_[13]p)?$" : "_(cs?|ca|bc|d|cm)$") && !NotColour.IsMatch(p.Key));
            if (star && best.Value == null) best = new KeyValuePair<string, string>("", SharedColour(look, part.Material, model, reader, opened));
            // Eyes name no picture of their own: everyone shares one.
            const string eyes = "characters/shared/textures/eyes/t_eyes_da";
            if (best.Value == null && look.Shader.Contains("_eyes") && pictures.ContainsKey(eyes)) best = new KeyValuePair<string, string>("BaseColor", eyes);
            Func<string[], double[]> value = names => names.Where(look.Values.ContainsKey).Select(n => look.Values[n]).FirstOrDefault();
            Func<double[], Color> plain = c => Color.FromRgb(Shade(c[0]), Shade(c[1]), Shade(c[2]));
            var picture = best.Value == null ? null : Open(reader, best.Value, opened);
            if (picture == null)
            {
                var only = value(new[] { "AlphaColor", "BaseColor", "ColorTint", "Color" });
                if (star && only == null)
                {
                    only = value(new[] { "Color_Tint4", "CableColor", "WireColor", "MaterialColor", "AluminiumAnodizedAlbedo" });
                    var light = only == null ? value(new[] { "EmissiveColor" }) : null;
                    double strong = light == null ? 0 : light.Take(3).Max();
                    if (strong > 0) only = light.Select(c => c / strong).ToArray();
                }
                if (only != null) part.Color = plain(only);
                if (!look.Shader.Contains("glass")) return;
                part.Transparent = true;
                part.Image = Images.Make(4, 4, Enumerable.Range(0, 64).Select(i => i % 4 == 3 ? (byte)70 : i % 4 == 0 ? part.Color.B : i % 4 == 1 ? part.Color.G : part.Color.R).ToArray());
                part.ImageName = "glass_" + part.Color.ToString().Substring(3);
                return;
            }

            // Vehicles are drawn unpainted. Their paint goes where the see-through channel of the surface picture says.
            string surface = known.Where(p => Regex.IsMatch(p.Value, "_nma$")).Select(p => p.Value).FirstOrDefault();
            bool masked = surface != null && (look.Shader.Contains("vehicle") || look.Shader.Contains("tintablemask"));
            double[] tint = null;
            Picture mask = null, wood = null;
            if (masked)
            {
                tint = value(zone >= 0 && !guns ? new[] { "Index" + zone } : new[] { "Color", "BaseColorTint", "BodyColor" });
                if (tint != null) mask = Open(reader, surface, opened);
                if (mask == null) tint = null;
            }
            else tint = look.Shader.Contains("tintable") || look.Shader.Contains("colortint") ? value(new[] { "ColorTint", "Tint" }) : null;
            if (five && look.Shader.Contains("_hair") && !look.Shader.Contains("_hairsimple")) tint = value(new[] { "DiffuseColor", "HairColor" }) ?? tint;
            bool grey = false;
            if (star)
            {
                grey = Regex.IsMatch(best.Value, @"_ncs(_\d+)?$");   // bumps in red and green, then the shade, then how polished it is
                if (grey) tint = value(new[] { "Color" }) ?? tint;
                else if (look.Shader.Contains("ss_naboo_")) tint = value(new[] { "MaterialColor", "BrickColor", "Color" }) ?? tint;
            }
            double[] repeat = null;
            if (guns && zone == 1)
            {
                wood = Open(reader, known.Where(p => p.Key == "WoodPattern").Select(p => p.Value).FirstOrDefault() ?? best.Value, opened);
                tint = value(new[] { "CamoWoodColor" }) ?? new[] { 0.2384, 0.1563, 0.1082 };
                repeat = value(new[] { "WoodTiling" }) ?? new double[] { 4, 4 };
            }

            bool holes = best.Value != eyes && (group > 0 || Regex.IsMatch(best.Value, "_(ca|bca|da)$") || Regex.IsMatch(look.Shader, "alpha|vegetation|foliage|leaves|grass"));
            if (five && Regex.IsMatch(best.Value, "_cs(_[13]p)?$")) holes = false;   // there it says how polished it is
            if (star && !holes && (look.Shader.Contains("hair") || !Regex.IsMatch(best.Value, @"_cs(_\d+)?$")) && Regex.IsMatch(look.Shader + best.Value, "branch|leaf|leaves|hair|tree|plant|fern|vine|moss|bush|flower|ivy|feather|_fur|root|reed|nature"))
            {
                // Cut out, if the see-through channel is all or nothing.
                int none = 0, full = 0, all = picture.Pixels.Length / 4;
                for (int i = 3; i < picture.Pixels.Length; i += 4) if (picture.Pixels[i] < 40) none++; else if (picture.Pixels[i] > 215) full++;
                holes = none > all / 20 && none < all && (none + full > all * 0.7 || look.Shader.Contains("hair"));
            }
            var pixels = (byte[])picture.Pixels.Clone();
            if (grey) for (int i = 0; i < pixels.Length; i += 4) pixels[i + 1] = pixels[i + 2] = pixels[i];
            int w = picture.Width, h = picture.Height;
            var by = tint == null ? null : new[] { Shade(tint[2]) / 255.0, Shade(tint[1]) / 255.0, Shade(tint[0]) / 255.0 };
            bool seen = false;
            for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++)
                {
                    int i = (y * w + x) * 4, alpha = holes ? pixels[i + 3] : 255;
                    if (by != null)
                    {
                        double much = mask == null ? 1 : mask.Pixels[((long)y * mask.Height / h * mask.Width + (long)x * mask.Width / w) * 4 + 3] / 255.0;
                        int grain = wood == null ? 0 : ((int)(y * (double)wood.Height / h * Math.Abs(repeat[1])) % wood.Height * wood.Width + (int)(x * (double)wood.Width / w * Math.Abs(repeat[0])) % wood.Width) * 4;
                        for (int c = 0; c < 3; c++)
                        {
                            double v = pixels[i + c];
                            if (wood != null) v = Math.Min(255, v * 1.9) * wood.Pixels[grain + c] / 200.0;   // the drawing under the wood is dark grey
                            pixels[i + c] = (byte)Math.Min(255, v * (1 - much + much * by[c]));
                        }
                    }
                    if (holes && group == 0) alpha = alpha >= 100 ? 255 : 0;
                    pixels[i + 3] = (byte)alpha;
                    seen |= alpha < 255;
                }
            part.Transparent = seen;
            part.Image = Images.Make(w, h, pixels);
            part.ImageName = Path.GetFileName(best.Value) + (holes && group > 0 ? "_seethrough" : "") + (tint == null ? "" : wood != null ? "_wood" : "_" + plain(tint).ToString().Substring(3).ToLowerInvariant());
        }
        // "slice" is which picture is wanted from a stack of them.
        Picture ReadPicture(Reader reader, Resource resource, int limit, int slice)
        {
            var d = reader.Read(resource);
            int more = five ? 4 : 0, kind = BitConverter.ToInt32(d, 12), width = BitConverter.ToUInt16(d, 18 + more), height = BitConverter.ToUInt16(d, 20 + more), sizes = d[26 + more], skipped;
            if (width < 1 || height < 1 || width > 16384 || height > 16384 || sizes < 1 || sizes > 15 || BitConverter.ToInt32(d, 8) != (slice < 0 ? 0 : 3)) return null;
            int stack = slice < 0 ? 1 : BitConverter.ToUInt16(d, 28);
            if (slice >= stack) slice = 0;
            var data = ReadChunk(reader, new Key(d, 28 + more, true), out skipped);
            if (data == null) return null;
            bool plain = kind == 18 || kind == 20;
            int each = kind == 54 || kind == 55 || kind == 56 || kind == 57 || kind == 62 ? 8 : 16;
            long at = -(long)skipped;
            for (int level = 0; level < sizes; level++)
            {
                int w = Math.Max(1, width >> level), h = Math.Max(1, height >> level);
                long size = plain ? w * h * 4L : (w + 3) / 4 * ((h + 3) / 4) * (long)each;
                if (at >= 0 && at + size * stack <= data.Length && (Math.Max(w, h) <= limit || level == sizes - 1))
                {
                    var picture = new Picture { Width = w, Height = h, Pixels = new byte[w * h * 4] };
                    int from = (int)(at + size * Math.Max(0, slice));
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
                at += stack * Math.Max(size, BitConverter.ToInt32(d, 44 + more + 4 * level));
            }
            return null;
        }
    }
}