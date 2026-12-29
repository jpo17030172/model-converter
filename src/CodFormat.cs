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
    // Call of Duty: Modern Warfare II (2022). Each gun part, body, head and charm has its own small .ff file, named after it.
    // Materials are in global_stream_mp.ff (a few are elsewhere, and stay grey), and pictures are in the .xsub archives, which the .xpak files list.
    public class CallOfDuty
    {
        const string Shared = "global_stream_mp.ff";
        const double Inch = 0.0254;
        const int Largest = 2048;
        const ulong NameBits = ulong.MaxValue >> 1;   // the highest bit only says "this is somewhere else"

        string root;
        readonly Dictionary<string, string> files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);   // short name -> path
        readonly object gate = new object();
        Materials materials;

        static ModelException Bad() { return new ModelException("The game stores this one in a way Model Converter can't read."); }

        // ---- the list ----

        static readonly Regex Useful = new Regex(@"^mp_(av|aw|bd|hd|vh|wv|ww)_(.+?)_tr$", RegexOptions.IgnoreCase);
        static readonly Regex Gun = new Regex(@"^att_vm_(p\d+)_(ar|dm|lm|sm|sn|sh|pi|la|me)_([a-z0-9]+)(?:_(.+))?$", RegexOptions.IgnoreCase);
        static readonly Regex Detail = new Regex(@"(?:_(?:lod\d*[a-z]?|m|merge|s\d+))*(?:_?s?\d*(?:l|r)\d+([a-c]?))?$", RegexOptions.IgnoreCase);
        static readonly Dictionary<string, string> Kinds = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) {
            { "ar", "Assault rifles" }, { "dm", "Marksman rifles" }, { "lm", "Light machine guns" }, { "sm", "Submachine guns" }, { "sn", "Sniper rifles" },
            { "sh", "Shotguns" }, { "pi", "Pistols" }, { "la", "Launchers" }, { "me", "Melee" } };

        // Of a body or head, without the words for its level of detail: "head_mp_ghost_iw9_1_1_lod0_l15" is "head_mp_ghost_iw9_1_1".
        static string Plain(string name)
        {
            var m = Detail.Match(name); string letter = m.Groups[1].Value;
            return name.Substring(0, m.Index) + (letter.Length > 0 ? "_" + letter : "");
        }

        static bool Simple(string name) { return Regex.IsMatch(name, @"r\d+[a-c]?$", RegexOptions.IgnoreCase); }   // the plainer of two versions

        // Of two versions of a body or head: the larger file, but never the plainer one.
        bool Better(string a, string b)
        {
            bool x = Simple(Useful.Match(a).Groups[2].Value), y = Simple(Useful.Match(b).Groups[2].Value); if (x != y) return y;
            return new FileInfo(files[a]).Length > new FileInfo(files[b]).Length;
        }

        public List<ModelEntry> Scan(string folder, List<Source> sources, CancellationToken cancel)
        {
            root = folder; Oodle.Beside = folder;
            var folders = new Stack<string>(); folders.Push(folder);
            while (folders.Count > 0)
            {
                cancel.ThrowIfCancellationRequested();
                try
                {
                    string at = folders.Pop();
                    foreach (string d in Directory.GetDirectories(at)) if ((File.GetAttributes(d) & FileAttributes.ReparsePoint) == 0) folders.Push(d);
                    foreach (string f in Directory.GetFiles(at, "mp_*_tr.ff")) { string name = Path.GetFileNameWithoutExtension(f); if (Useful.IsMatch(name) && !files.ContainsKey(name)) files[name] = f; }
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
            var source = Source.Folder(folder); sources.Add(source);
            var list = new List<ModelEntry>();
            Action<string, string, string, string> add = (file, item, name, where) =>
            {
                string relative = files[file].Substring(folder.Length).Replace('\\', '/');
                VFile v; if (!source.Files.TryGetValue(relative, out v)) { source.Add(relative); v = source.Files[relative]; }
                // Without "att_vm_", a whole gun comes right before its own parts in the list.
                list.Add(new ModelEntry { File = v, Item = item, Name = Regex.Replace(name, "^att_[vw]m_", ""), Folder = where });
            };
            // Bodies and heads: the detailed version, when there are two.
            var people = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (string f in files.Keys.OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
            {
                cancel.ThrowIfCancellationRequested();
                var m = Useful.Match(f); string kind = m.Groups[1].Value.ToLowerInvariant(), name = m.Groups[2].Value;
                if (kind == "aw" || kind == "ww")   // the version others see: only if there is no close-up version
                {
                    string near = Regex.Replace(name, @"(_lod\d)?_l\d+$", "");
                    if (near.StartsWith("cos_") || files.ContainsKey("mp_" + kind[0] + "v_" + near.Replace("_wm_", "_vm_") + "_tr") || files.ContainsKey("mp_" + kind[0] + "v_" + near.Replace("_wm_", "_vm_") + "_lod0_tr")) continue;
                    add(f, "", near, "Weapon parts/Other");
                }
                else if (kind == "av" || kind == "wv")
                {
                    var g = Gun.Match(name);
                    if (name.StartsWith("cos_", StringComparison.OrdinalIgnoreCase)) add(f, "", name, "Charms");
                    else if (g.Success) add(f, "", name, "Weapon parts/" + Kinds[g.Groups[2].Value] + "/" + g.Groups[1].Value + "_" + g.Groups[2].Value + "_" + g.Groups[3].Value);
                    else add(f, "", name, "Weapon parts/Shared by several guns");
                }
                else
                {
                    string plain = Plain(name), old;
                    if (!people.TryGetValue(plain, out old) || Better(f, old)) people[plain] = f;
                }
            }
            foreach (var p in people)
            {
                string kind = p.Value.Substring(3, 2).ToLowerInvariant();
                add(p.Value, "", p.Key, kind == "vh" ? "Characters/First-person arms" : kind == "hd" ? "Characters/Heads" : "Characters/Bodies");
                if (kind != "bd" || !p.Key.StartsWith("body_", StringComparison.OrdinalIgnoreCase)) continue;
                string who = p.Key.Substring(5), head; if (!people.TryGetValue("head_" + who, out head)) continue;
                var all = new List<string> { p.Value, head }; string helmet; if (people.TryGetValue("helmet_" + who, out helmet)) all.Add(helmet);
                add(p.Value, string.Join("|", all), who, "Characters/Complete");
            }
            // Whole guns, from the receiver and one of each part that fits on it.
            foreach (string f in files.Keys.OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
            {
                var g = Regex.Match(f, @"^mp_av_(att_vm_(p\d+_([a-z]{2})_([a-z0-9]+)))_rec_v0_tr$", RegexOptions.IgnoreCase);
                if (!g.Success || !Kinds.ContainsKey(g.Groups[3].Value)) continue;
                add(f, "gun|" + g.Groups[1].Value, g.Groups[2].Value, "Complete guns/" + Kinds[g.Groups[3].Value]);
            }
            return list;
        }

        // ---- opening one ----

        public ModelData Load(ModelEntry entry)
        {
            try
            {
                Materials looks = Looks();
                var model = new ModelData();
                string item = entry.Item ?? "";
                if (item.StartsWith("gun|")) Assemble(model, looks, item.Substring(4), entry.File.DiskPath);
                else if (item.Length > 0)
                {
                    Piece body = null;
                    foreach (string f in item.Split('|'))
                    {
                        Piece piece; try { piece = Read(files[f]); } catch (ModelException) { if (body == null) throw; model.Missing++; continue; }
                        if (body == null) { body = piece; Put(model, looks, piece, Matrix3D.Identity); continue; }
                        Matrix3D at; if (Fits(piece, body, out at)) Put(model, looks, piece, at); else model.Missing++;
                    }
                }
                else Put(model, looks, Read(entry.File.DiskPath), Matrix3D.Identity);
                model.Parts.RemoveAll(x => x.Faces.Count == 0);
                if (model.Parts.Count == 0) throw new ModelException("There is nothing to show in this one: the game uses it only as a marker.");
                return model;
            }
            catch (IndexOutOfRangeException) { throw Bad(); }
            catch (ArgumentException) { throw Bad(); }
            catch (OverflowException) { throw Bad(); }
            catch (InvalidDataException) { throw Bad(); }
            catch (OutOfMemoryException) { throw Bad(); }
        }

        Materials Looks()
        {
            lock (gate)
            {
                if (materials != null) return materials;
                var archives = new Archives(root); string path = Path.Combine(root, Shared);
                if (File.Exists(path))
                    try { materials = new Materials(Zone.Open(path), archives); }
                    catch (ModelException) { }   // damaged: the shapes can still be read
                    catch (ArgumentException) { }
                    catch (IndexOutOfRangeException) { }
                if (materials == null) materials = new Materials(null, archives);
                return materials;
            }
        }

        // The game's names for the places where parts go.
        const uint Barrel = 0x0DA612E4, Grip = 0xB700C241, Magazine = 0x3E804D41, Stock = 0x3F2F5A0A, Trigger = 0x6F960E34, Guard = 0x0619D75B, Bolt = 0x2418EDB0;
        static readonly uint[] Needed = { Barrel, Grip, Magazine, Trigger, Guard, Bolt };   // a gun has these even if none is called the standard one
        static readonly HashSet<string> Standard = new HashSet<string>("barrel barstd mag stock stockstd stockstnd rstock pstlgrp pstlgrip pistolgrip pgrip grip gripstd trigger trig guard guardstd bolt scope arms armsstd wire pump lever xbox".Split(' '));

        void Assemble(ModelData model, Materials looks, string gun, string receiver)
        {
            var main = Read(receiver); Put(model, looks, main, Matrix3D.Identity);
            var rx = new Regex("^mp_av_" + Regex.Escape(gun) + "_([a-z0-9]+)_v0_tr$", RegexOptions.IgnoreCase);
            var parts = files.Keys.Select(f => new { f, m = rx.Match(f) }).Where(x => x.m.Success && !x.m.Groups[1].Value.Equals("rec", StringComparison.OrdinalIgnoreCase))
                .Select(x => new { x.f, word = x.m.Groups[1].Value.ToLowerInvariant() }).OrderBy(x => Standard.Contains(x.word) ? 0 : 1).ThenBy(x => x.word.Length).ThenBy(x => x.word, StringComparer.Ordinal).ToList();
            var placed = new List<KeyValuePair<Piece, Matrix3D>> { new KeyValuePair<Piece, Matrix3D>(main, Matrix3D.Identity) };
            var used = new HashSet<uint>(); var waiting = new List<Piece>();
            foreach (var p in parts)
            {
                Piece piece; try { piece = Read(files[p.f]); } catch (ModelException) { continue; } catch (IOException) { continue; }
                if (piece.Names.Length == 0 || used.Contains(piece.Names[0]) || !Standard.Contains(p.word) && !Needed.Contains(piece.Names[0])) continue;
                used.Add(piece.Names[0]); waiting.Add(piece);
            }
            for (bool more = true; more; )   // some parts go on other parts, such as a guard on a barrel
            {
                more = false;
                foreach (var piece in waiting.ToList())
                    foreach (var on in placed.ToList())
                    {
                        Matrix3D at; if (!Fits(piece, on.Key, out at)) continue;
                        at.Append(on.Value); Put(model, looks, piece, at); placed.Add(new KeyValuePair<Piece, Matrix3D>(piece, at)); waiting.Remove(piece); more = true; break;
                    }
            }
        }

        // Where a piece goes on another: the place on the other one that has the name of the piece's own first bone.
        static bool Fits(Piece piece, Piece on, out Matrix3D at)
        {
            at = Matrix3D.Identity; if (piece.Names.Length == 0 || piece.Bones.Length == 0) return false;
            int i = Array.IndexOf(on.Names, piece.Names[0]); if (i < 0 || i >= on.Bones.Length) return false;
            var back = piece.Bones[0]; if (!back.HasInverse) return false;
            back.Invert(); back.Append(on.Bones[i]); at = back; return true;
        }

        // ---- shapes ----

        class Piece { public string Name; public List<Surface> Surfaces = new List<Surface>(); public uint[] Names = new uint[0]; public Matrix3D[] Bones = new Matrix3D[0]; }
        class Surface { public Point3D[] Points; public Vector3D[] Normals; public Point[] Uvs; public ushort[] Corners; public ulong Material; }

        // Forward is X and up is Z in the game.
        static Point3D Turn(Point3D p) { return new Point3D(p.Y * Inch, p.Z * Inch, p.X * Inch); }
        static Vector3D Turn(Vector3D v) { return new Vector3D(v.Y, v.Z, v.X); }

        static void Put(ModelData model, Materials looks, Piece piece, Matrix3D at)
        {
            foreach (var s in piece.Surfaces)
            {
                Look look = looks.Get(s.Material);
                var part = model.PartFor(look.Name, look.Part); int first = part.Points.Count;
                for (int i = 0; i < s.Points.Length; i++) { part.Points.Add(Turn(at.Transform(s.Points[i]))); part.Normals.Add(Turn(at.Transform(s.Normals[i]))); part.Uvs.Add(s.Uvs[i]); }
                for (int i = 0; i + 2 < s.Corners.Length; i += 3)
                {
                    int a = s.Corners[i], b = s.Corners[i + 1], c = s.Corners[i + 2];
                    if (a != b && b != c && a != c) part.Faces.Add(new[] { first + a, first + c, first + b });
                }
            }
        }

        static bool Minus(byte[] d, int at, int low) { return d[at] == low && d[at + 1] == 255 && BitConverter.ToInt16(d, at + 2) == -1 && BitConverter.ToInt32(d, at + 4) == -1; }

        // A pointer that says the thing itself follows.
        static bool Fresh(byte[] d, int at) { return Minus(d, at, 254) || Minus(d, at, 255); }

        static Piece Read(string path)
        {
            var zone = Zone.Open(path); byte[] d = zone.Data; int q = zone.After;
            if (!zone.Kinds.Contains(Zone.Shapes)) throw new ModelException("The game keeps the shape of this one somewhere else, so Model Converter can't show it.");
            if (zone.Kinds[0] != Zone.Shapes) throw Bad();
            // The first list of surfaces is the most detailed version.
            int count = BitConverter.ToInt32(d, q + 0x28), head = q + 0x50;
            if (count < 1 || count > 5000 || head + 0xD0L * count + 16 > d.Length) throw Bad();
            int start = head + 0xD0 * count; long size = BitConverter.ToUInt32(d, start + 8); start += 16;
            if (!Minus(d, start - 16, 254) || start + size > d.Length) throw Bad();
            var piece = new Piece();
            for (int i = 0; i < count; i++)
            {
                int r = head + 0xD0 * i, points = BitConverter.ToUInt16(d, r + 2), faces = BitConverter.ToUInt16(d, r + 4);
                var at = Enumerable.Range(0, 4).Select(k => (long)BitConverter.ToUInt32(d, r + 0x3C + 4 * k)).ToArray();   // places, texture places, directions, corners
                if (at[0] + 8L * points > size || at[1] + 4L * points > size || at[2] + 4L * points > size || at[3] + 6L * faces > size) throw Bad();
                float scale = BitConverter.ToSingle(d, r + 0x38);
                var move = new double[3]; for (int k = 0; k < 3; k++) move[k] = BitConverter.ToSingle(d, r + (scale > 0 ? 0x2C : 0xA8) + 4 * k);
                double by = scale > 0 ? scale : Enumerable.Range(0, 3).Max(k => BitConverter.ToSingle(d, r + 0xB4 + 4 * k));
                if (move.Any(x => double.IsNaN(x) || Math.Abs(x) > 1e6) || double.IsNaN(by) || Math.Abs(by) > 1e6) throw Bad();
                var s = new Surface { Points = new Point3D[points], Normals = new Vector3D[points], Uvs = new Point[points], Corners = new ushort[3 * faces] };
                for (int v = 0; v < points; v++)
                {
                    ulong p = BitConverter.ToUInt64(d, start + (int)at[0] + 8 * v); Func<int, double> one = k => ((p >> 21 * k & 0x1FFFFF) / (double)0x1FFFFF * 2 - 1) * by + move[k];
                    s.Points[v] = new Point3D(one(0), one(1), one(2));
                    s.Uvs[v] = new Point(Half(d, start + (int)at[1] + 4 * v), Half(d, start + (int)at[1] + 4 * v + 2));
                    s.Normals[v] = Direction(BitConverter.ToUInt32(d, start + (int)at[2] + 4 * v));
                }
                Buffer.BlockCopy(d, start + (int)at[3], s.Corners, 0, 6 * faces);
                if (s.Corners.Any(c => c >= points)) throw Bad();
                piece.Surfaces.Add(s);
            }
            Describe(piece, d, start + (int)size, Path.GetFileNameWithoutExtension(path));
            return piece;
        }

        static double Half(byte[] d, int at)
        {
            int h = BitConverter.ToUInt16(d, at), e = h >> 10 & 31, m = h & 1023;
            double v = e == 31 ? 0 : e == 0 ? m / 16777216.0 : (1 + m / 1024.0) * Math.Pow(2, e - 15);
            return h > 0x7FFF ? -v : v;
        }

        // A turn as its three smallest numbers: two of 10 bits, one of 9, which way it is mirrored, and which one was left out.
        static Vector3D Direction(uint v)
        {
            double r = Math.Sqrt(0.5), a = ((v & 1023) / 511.5 - 1) * r, b = ((v >> 10 & 1023) / 511.5 - 1) * r, c = ((v >> 20 & 511) / 255.5 - 1) * r, w = Math.Sqrt(Math.Max(0, 1 - a * a - b * b - c * c));
            double x, y, z; uint skip = v >> 30;
            if (skip == 0) { x = w; y = a; z = b; w = c; } else if (skip == 1) { x = a; y = w; z = b; w = c; } else if (skip == 2) { x = a; y = b; z = w; w = c; } else { x = a; y = b; z = c; }
            return new Vector3D(2 * (x * z + y * w), 2 * (y * z - x * w), 1 - 2 * (x * x + y * y));
        }

        // The model's own record: its name, its bones, and which material each surface has. A file can hold the same shape in
        // several paint jobs; the one named after the file is the standard one.
        static void Describe(Piece piece, byte[] d, int from, string file)
        {
            var found = new List<int>();
            for (int x = from; x + 0x190 < d.Length; x++)
                if (d[x + 0x2A] == 0x73 && d[x + 0x2B] == 0x2C && d[x + 0x28] >= 0xC0 && d[x + 0x29] >= 0xB0 && Minus(d, x + 8, 254) && BitConverter.ToInt32(d, x + 0x50) == 0x3F800000) found.Add(x);
            if (found.Count == 0) return;
            string wanted = Regex.Replace(Useful.Match(file).Groups[2].Value, @"_l\d+$", "");
            Func<int, string> name = x => { int e = Array.IndexOf(d, (byte)0, x + 0x180); return e < 0 || e - x > 0x400 ? "" : Encoding.ASCII.GetString(d, x + 0x180, e - x - 0x180); };
            int i = found.FindIndex(x => name(x).Equals(wanted, StringComparison.OrdinalIgnoreCase)); if (i < 0) i = found.FindIndex(x => !name(x).Contains("::")); if (i < 0) i = 0;
            int at = found[i], end = i + 1 < found.Count ? found[i + 1] : d.Length; piece.Name = name(at);
            int surfaces = BitConverter.ToUInt16(d, at + 0x10), after = at + 0x180 + piece.Name.Length + 1;

            // The paint jobs share their bones, which are written out only in the first of them.
            if (!Skeleton(piece, d, at, end)) for (int n = 0; n < found.Count && !Skeleton(piece, d, found[n], n + 1 < found.Count ? found[n + 1] : d.Length); n++) { }

            // One pointer for each surface of every version, then the names of the materials that are pointed to for the first time.
            for (int p = after; surfaces >= piece.Surfaces.Count && p + 8L * surfaces + 0x60 <= end; p++)
            {
                if (!Fresh(d, p)) continue;
                int fresh = 0, k = 0; var list = new int[surfaces]; bool good = true;
                for (; k < surfaces && good; k++)
                {
                    int o = p + 8 * k, low = BitConverter.ToInt32(d, o), block = BitConverter.ToInt32(d, o + 4);
                    if (Fresh(d, o)) list[k] = -1 - fresh++;
                    else { good = (block == 0x1F || block == 0x0F) && (low & 1) == 1 && low > 0; list[k] = block == 0x1F ? low - 1 : int.MaxValue; }
                }
                int stubs = p + 8 * surfaces; good &= stubs + 0x60L * fresh <= end;
                for (k = 0; k < fresh && good; k++) good = d[stubs + 0x60 * k + 7] >= 128 && Enumerable.Range(8, 0x50).All(n => d[stubs + 0x60 * k + n] == 0);
                if (!good) continue;
                // The other pointers are places counted from the start of the record, so where the list itself starts has to match.
                // Usually it is a few bytes later than counted; when something before it is kept elsewhere, it is earlier.
                int start = p - (at + 0x180), pad = 0, tries = 0;
                for (; tries < 0x1000; tries++)
                {
                    pad = tries < 64 ? tries : 63 - tries; int b = start + pad;
                    if (list.Select((v, n) => v < 0 || v == int.MaxValue || (v - b) % 8 == 0 && v >= b && (v - b) / 8 < n && list[(v - b) / 8] < 0).All(ok => ok)) break;
                }
                for (k = 0; k < piece.Surfaces.Count; k++)
                {
                    int v = list[k]; if (v >= 0 && v != int.MaxValue) v = tries < 0x1000 ? list[(v - start - pad) / 8] : int.MaxValue;
                    if (v < 0) piece.Surfaces[k].Material = BitConverter.ToUInt64(d, stubs + 0x60 * (-1 - v)) & NameBits;
                }
                break;
            }
        }

        static bool Skeleton(Piece piece, byte[] d, int at, int end)
        {
            int bones = d[at + 0x20], roots = d[at + 0x21], all = bones + BitConverter.ToUInt16(d, at + 0x22), after = Array.IndexOf(d, (byte)0, at + 0x180) + 1;
            // Bones where they stand at rest: a turn, a place, and the number 2 at the end of each.
            for (int p = after; after > 0 && bones > 0 && p + 32 * bones <= end; p++)
            {
                int k = 0; while (k < bones && BitConverter.ToInt32(d, p + 32 * k + 28) == 0x40000000) k++;
                if (k < bones) continue;
                var rest = new Matrix3D[bones]; bool good = true;
                for (k = 0; k < bones && good; k++)
                {
                    var f = new float[7]; Buffer.BlockCopy(d, p + 32 * k, f, 0, 28);
                    if (f.Any(v => float.IsNaN(v) || float.IsInfinity(v)) || Math.Abs(f[0] * f[0] + f[1] * f[1] + f[2] * f[2] + f[3] * f[3] - 1) > 0.02) { good = false; break; }
                    var m = Matrix3D.Identity; m.Rotate(new Quaternion(f[0], f[1], f[2], f[3])); m.OffsetX = f[4]; m.OffsetY = f[5]; m.OffsetZ = f[6]; rest[k] = m;
                }
                if (!good) continue;
                uint[] names = BoneNames(d, after, p - bones, all, roots); if (names == null) continue;
                piece.Names = names; piece.Bones = rest; return true;
            }
            return false;
        }

        // The names come before each bone's parent (2 bytes), turn (8) and place (12); small gaps are possible.
        static uint[] BoneNames(byte[] d, int from, int end, int count, int roots)
        {
            int children = count - roots; if (count < 1 || children < 0) return null;
            int last = end - 4 * count - 22 * children;
            for (int p = children == 0 ? last : Math.Max(from, last - 0x400); p >= from && p <= last; p++)
            {
                bool good = true;
                for (int i = 0; i < children && good; i++) { int up = BitConverter.ToUInt16(d, p + 4 * count + 2 * i); good = i == 0 ? up == 1 : up > 0 && up <= i + roots; }
                for (int i = 0; i < count && good; i++) good = BitConverter.ToUInt32(d, p + 4 * i) > 0xFFFF;
                if (!good) continue;
                var names = new uint[count]; Buffer.BlockCopy(d, p, names, 0, 4 * count); return names;
            }
            return null;
        }

        // ---- one unpacked .ff file ----

        class Zone
        {
            public const int Shapes = 8, Picture = 19;
            public byte[] Data; public int[] Kinds; public int List, After;   // where the list of things in it starts, and where the things themselves do

            public static Zone Open(string path)
            {
                byte[] b;
                try { b = File.ReadAllBytes(path); }
                catch (IOException) { throw new ModelException("The game's file \"" + Path.GetFileName(path) + "\" can't be read."); }
                catch (UnauthorizedAccessException) { throw new ModelException("The game's file \"" + Path.GetFileName(path) + "\" can't be read."); }
                if (b.Length < 0x80F0 || Encoding.ASCII.GetString(b, 0, 8) != "IWffa100") throw Bad();
                var z = new Zone { Data = Unpack(b) };
                try { z.Index(); } catch (ArgumentException) { throw Bad(); }
                return z;
            }

            static byte[] Unpack(byte[] b)
            {
                // Blocks of up to 64 KB, with a table of checksums after the first 511 and then after every 512.
                var places = new List<int[]>(); long total = 0;
                for (int q = 0x80E4, n = 0; q + 12 <= b.Length; n++)
                {
                    if (n == 511) { q += 0x4000; n = -1; if (q + 12 > b.Length) break; }
                    int packed = BitConverter.ToInt32(b, q), full = BitConverter.ToInt32(b, q + 4);
                    if (packed <= 0 || packed > 0x20000 || full <= 0 || full > 0x100000 || (long)q + 12 + packed > b.Length) throw Bad();
                    places.Add(new[] { q + 12, packed, full, (int)total }); total += full; if (total > 1 << 30) throw Bad();
                    q += 12 + (packed + 3 & ~3);
                }
                Zone.Ready();
                var data = new byte[total]; bool damaged = false;
                Parallel.ForEach(places, new ParallelOptions { MaxDegreeOfParallelism = Math.Min(8, Environment.ProcessorCount) }, (p, state) =>
                {
                    try { Buffer.BlockCopy(Oodle.Unpack(b, p[0], p[1], p[2]), 0, data, p[3], p[2]); }
                    catch (InvalidDataException) { damaged = true; state.Stop(); }
                });
                if (damaged) throw Bad();
                return data;
            }

            // Finds the unpacker first, so a missing one is explained in plain words.
            static void Ready() { try { Oodle.Unpack(new byte[16], 0, 16, 16); } catch (InvalidDataException) { } }

            void Index()
            {
                byte[] d = Data; long words = BitConverter.ToInt64(d, 0), count = BitConverter.ToInt64(d, 16), q = 32 + 8 * words;
                if (words < 0 || count < 0 || words > d.Length / 8 || count > d.Length / 16 || q > d.Length) throw Bad();
                for (int i = 0; i < words; i++)
                    if (BitConverter.ToInt32(d, 36 + 8 * i) == -1) { q = Array.IndexOf(d, (byte)0, (int)q); if (q < 0) throw Bad(); q++; }
                int pad = 0;
                Func<long, bool> starts = x => x + 16 <= d.Length && BitConverter.ToInt32(d, (int)x) > 0 && BitConverter.ToInt32(d, (int)x) < 256 && BitConverter.ToInt32(d, (int)x + 4) == 0 && (Minus(d, (int)x + 8, 254) || Minus(d, (int)x + 8, 255));
                while (count > 0 && pad < 9 && !starts(q + pad)) pad++;
                q += pad; if (pad == 9 || q + 16 * count > d.Length) throw Bad();
                List = (int)q; Kinds = new int[count]; for (int i = 0; i < count; i++) Kinds[i] = BitConverter.ToInt32(d, List + 16 * i);
                After = List + 16 * (int)count;
            }
        }

        // ---- the .xsub archives ----

        class Archives
        {
            class Index { public string Name; public byte[] Rows; public int Count; }
            readonly List<Index> all = new List<Index>(); readonly string root;

            public Archives(string root)
            {
                this.root = root; string[] lists; try { lists = Directory.GetFiles(root, "*.xpak"); } catch (IOException) { return; }
                foreach (string f in lists.OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
                {
                    if (f.EndsWith("_cdn.xpak", StringComparison.OrdinalIgnoreCase)) continue;   // what the game fetches from the internet
                    try
                    {
                        byte[] b = File.ReadAllBytes(f); if (b.Length < 0x8000 || Encoding.ASCII.GetString(b, 0, 4) != "KAPI") continue;
                        long n = Math.Min(BitConverter.ToInt64(b, 0x7A0), (b.Length - 0x8000) / 20); if (n > 0) all.Add(new Index { Name = Path.Combine(root, Path.GetFileNameWithoutExtension(f)), Rows = b, Count = (int)n });
                    }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                }
            }

            public bool Find(ulong key, out string file, out long at, out int size)
            {
                foreach (var x in all)
                {
                    int low = 0, high = x.Count - 1;
                    while (low <= high)
                    {
                        int mid = (low + high) / 2, row = 0x8000 + 20 * mid; ulong k = BitConverter.ToUInt64(x.Rows, row);
                        if (k < key) low = mid + 1; else if (k > key) high = mid - 1;
                        else
                        {
                            uint place = BitConverter.ToUInt32(x.Rows, row + 12); size = BitConverter.ToInt32(x.Rows, row + 8);
                            file = x.Name + "-" + (place >> 23).ToString("00000") + ".xsub"; at = (long)(place & 0x7FFFFF) << 7; return true;
                        }
                    }
                }
                file = null; at = 0; size = 0; return false;
            }

            public byte[] Read(ulong key)
            {
                string file; long at; int size; if (!Find(key, out file, out at, out size) || size <= 0 || size > 1 << 28 || !File.Exists(file)) return null;
                byte[] b;
                using (var s = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    b = new byte[(int)Math.Max(0, Math.Min(size + 0x200L, s.Length - at))]; s.Position = Math.Min(at, s.Length);
                    int n = 0, r; while (n < b.Length && (r = s.Read(b, n, b.Length - n)) > 0) n += r; if (n < b.Length) return null;
                }
                if (b.Length < 0x2C || b[0] != 0x1D || b[1] != 0xF0 || BitConverter.ToUInt64(b, 2) != key) return null;
                var parts = new List<byte[]>(); long total = 0;
                for (int i = 0; i < b[0x16]; i++)
                {
                    int r = 0x17 + 21 * i; if (r + 21 > b.Length) return null;
                    int packed = BitConverter.ToInt32(b, r + 1), full = BitConverter.ToInt32(b, r + 5), from = BitConverter.ToInt32(b, r + 9);
                    if (packed < 0 || full < 0 || from < 0 || (long)from + packed > b.Length || (total += full) > 1 << 28) return null;
                    byte[] one;
                    if (b[r] == 6) one = Oodle.Unpack(b, from, packed, full);
                    else if (packed == full) { one = new byte[full]; Buffer.BlockCopy(b, from, one, 0, full); }
                    else return null;
                    parts.Add(one);
                }
                return parts.SelectMany(x => x).ToArray();
            }
        }

        // ---- materials and pictures ----

        class Look
        {
            public string Name, ImageName; public BitmapSource Image; public Color Color = Color.FromRgb(0x8E, 0x92, 0x90);
            public Part Part() { return new Part { Image = Image, ImageName = ImageName, Color = Color }; }
        }

        class Texture { public ulong Name; public int Width, Height, Format, Use; public ulong[] Keys; public int[] Sizes; public byte[] Small; }

        class Materials
        {
            readonly Dictionary<ulong, int[]> known = new Dictionary<ulong, int[]>();   // name -> slot, picture, slot, picture...
            readonly Dictionary<ulong, Look> made = new Dictionary<ulong, Look>();
                        readonly Texture[] textures = new Texture[0]; readonly Archives archives;

            public Materials(Zone zone, Archives archives)
            {
                this.archives = archives; if (zone == null) return;
                byte[] d = zone.Data; int first = Array.IndexOf(zone.Kinds, Zone.Picture), count = zone.Kinds.Count(k => k == Zone.Picture); if (first < 0) return;
                textures = Textures(d, zone.After, count) ?? textures; if (textures.Length == 0) return;
                var records = new List<int>(); int list = zone.List - 32 + 15 & ~15;   // where the list of things is, the way pointers count
                for (int m = Array.IndexOf(d, (byte)0x73, zone.After); m >= 0 && m + 0x200 < d.Length; m = Array.IndexOf(d, (byte)0x73, m + 1))
                {
                    if (d[m + 1] != 0x2C || d[m - 1] < 0xB0 || d[m - 2] < 0xC0) continue;
                    int r = m - 10; bool own = Fresh(d, r + 0x30);
                    if (!Points(d, r + 0x28) || !Points(d, r + 0x30) || !Points(d, r + 0x38)) continue;
                    records.Add(r); if (own) known[BitConverter.ToUInt64(d, r) & NameBits] = Slots(d, r, list, first, count);
                }
                foreach (var pair in Borrowed(d, records)) known[BitConverter.ToUInt64(d, pair.Key) & NameBits] = Slots(d, pair.Value, list, first, count);
            }

            static bool Points(byte[] d, int at) { int block = BitConverter.ToInt32(d, at + 4); return block == 0 || block == 15 || block == -1; }

            static int[] Slots(byte[] d, int r, int list, int first, int count)
            {
                var slots = new List<int>();
                for (int i = 0, o = r + 0x60; i < d[r + 0x18] && o + 16 <= d.Length; i++, o += 16)
                {
                    int slot = BitConverter.ToInt32(d, o), low = BitConverter.ToInt32(d, o + 8), n = (low - 9 - list) / 16 - first;
                    if (BitConverter.ToInt32(d, o + 12) == 15 && (low - 9 - list) % 16 == 0 && n >= 0 && n < count) { slots.Add(slot); slots.Add(n); }
                }
                return slots.ToArray();
            }

            // Some materials point to an earlier one's table of pictures, by its address in the game's memory. The addresses are worked
            // out by adding up what comes before; where something unknown lies between, they are off by a fixed amount from there on.
            // The materials' other pointers tell those amounts: they only fit when the amount is right.
            static Dictionary<int, int> Borrowed(byte[] d, List<int> records)
            {
                Func<int, int> address = at => BitConverter.ToInt32(d, at + 4) == 15 ? BitConverter.ToInt32(d, at) - 1 : -1;
                var tables = new Dictionary<int, int>(); var techniques = new HashSet<int>(); var numbers = new HashSet<int>(); int a = 0;
                foreach (int r in records)
                {
                    if (Minus(d, r + 0x28, 253)) { a = a + 7 & ~7; techniques.Add(a); a += 8; }
                    if (Fresh(d, r + 0x30))
                    {
                        a = a + 7 & ~7; tables[a] = r; a += 16 * d[r + 0x18];
                        for (int i = 0; i < d[r + 0x18]; i++) if (Minus(d, r + 0x68 + 16 * i, 253)) a = (a + 7 & ~7) + 8;
                    }
                    if (Fresh(d, r + 0x38)) { a = a + 15 & ~15; numbers.Add(a); a += 20 * d[r + 0x19]; }
                }
                var toTechniques = new HashSet<int>(records.Select(r => address(r + 0x28)).Where(x => x >= 0));
                var toNumbers = new HashSet<int>(records.Select(r => address(r + 0x38)).Where(x => x >= 0));
                var votes = new Dictionary<int, int>();
                foreach (int t in toTechniques) foreach (int s in techniques) { int n; votes.TryGetValue(t - s, out n); votes[t - s] = n + 1; }
                var amounts = votes.Where(v => v.Value >= 4).Select(v => v.Key).ToList();
                var fits = amounts.Select(b => toTechniques.Where(t => techniques.Contains(t - b)).Concat(toNumbers.Where(t => numbers.Contains(t - b))).OrderBy(t => t).ToArray()).ToList();
                var found = new Dictionary<int, int>();
                foreach (int r in records)
                {
                    int to = address(r + 0x30); if (to < 0) continue;
                    double best = 0; int from = -1;
                    for (int i = 0; i < amounts.Count; i++)
                    {
                        int table; if (!tables.TryGetValue(to - amounts[i], out table) || table > r || d[table + 0x18] != d[r + 0x18]) continue;
                        int near = Array.BinarySearch(fits[i], to); if (near < 0) near = ~near;
                        double score = 0; for (int k = Math.Max(0, near - 6); k < Math.Min(fits[i].Length, near + 6); k++) score += 1 / (1 + Math.Abs((double)fits[i][k] - to) / 20000);
                        if (score > best) { best = score; from = table; }
                    }
                    if (from >= 0) found[r] = from;
                }
                return found;
            }

            // The pictures' records follow each other without a table, so the right start is the one from which exactly all of them can be read.
            static Texture[] Textures(byte[] d, int from, int count)
            {
                for (int x = from; x + 0x100 < d.Length; x++)
                {
                    if (d[x + 0x24] == 0 || d[x + 0x24] > 16 || d[x + 0x30] != 254 && d[x + 0x40] != 254 || Next(d, x) == 0) continue;
                    int at = x, n = 0; while (n < count && at + 0x100 < d.Length) { int to = Next(d, at); if (to == 0) break; at = to; n++; }
                    if (n < count) continue;
                    var all = new Texture[count]; at = x;
                    for (n = 0; n < count; n++)
                    {
                        int to = Next(d, at), pieces = d[at + 0x2E], bytes = BitConverter.ToInt32(d, at + 0x18);
                        var t = all[n] = new Texture { Name = BitConverter.ToUInt64(d, at) & NameBits, Width = BitConverter.ToUInt16(d, at + 0x20), Height = BitConverter.ToUInt16(d, at + 0x22), Format = d[at + 0x2A], Use = d[at + 0x2B] };
                        if (Minus(d, at + 0x30, 254))
                        {
                            t.Keys = new ulong[pieces]; t.Sizes = new int[pieces];
                            for (int i = 0; i < pieces; i++) { t.Keys[i] = BitConverter.ToUInt64(d, at + 0x48 + 24 * i); t.Sizes[i] = BitConverter.ToUInt16(d, at + 0x58 + 24 * i); }
                        }
                        if (Minus(d, at + 0x40, 254) && bytes < 1 << 20) { t.Small = new byte[bytes]; Buffer.BlockCopy(d, to - bytes, t.Small, 0, bytes); }
                        at = to;
                    }
                    return all;
                }
                return null;
            }

            static int Next(byte[] d, int x)
            {
                if (BitConverter.ToInt64(d, x + 8) != 0) return 0;
                int w = BitConverter.ToUInt16(d, x + 0x20), h = BitConverter.ToUInt16(d, x + 0x22), n = d[x + 0x2E]; if (w < 1 || h < 1 || w > 16384 || h > 16384 || n > 16) return 0;
                for (int k = 0x30; k <= 0x40; k += 8) if (!Minus(d, x + k, 254) && !Minus(d, x + k, 255) && BitConverter.ToInt64(d, x + k) != 0 && BitConverter.ToInt32(d, x + k + 4) != 15) return 0;
                long e = x + 0x48L;
                if (Minus(d, x + 0x30, 254)) e += 24 * n;
                if (Minus(d, x + 0x38, 254))
                {
                    if (e + 0x40 > d.Length) return 0;
                    bool here = Minus(d, (int)e, 254) || Minus(d, (int)e, 255); e += 16;
                    if (here) { if (!Minus(d, (int)e + 16, 254)) return 0; e += 0x28 + (long)BitConverter.ToUInt32(d, (int)e + 24); }
                }
                if (Minus(d, x + 0x40, 254)) e += BitConverter.ToUInt32(d, x + 0x18);
                return e + 0x60 > d.Length ? 0 : (int)e;
            }

            public Look Get(ulong name)
            {
                lock (made)
                {
                    Look look; if (made.TryGetValue(name, out look)) return look;
                    look = new Look { Name = name == 0 ? "plain" : "material_" + name.ToString("x16") };
                    int[] slots; if (known.TryGetValue(name, out slots)) Dress(look, slots);
                    if (made.Count > 200) made.Clear();   // each holds a picture
                    return made[name] = look;
                }
            }

            const int Colours = 0;

            void Dress(Look look, int[] slots)
            {
                Func<int, int> slot = s => { for (int i = 0; i < slots.Length; i += 2) if (slots[i] == s) return slots[i + 1]; return -1; };
                int colour = slot(Colours); if (colour < 0) return;
                var p = Load(colour); if (p == null) return;
                // What is in the colour picture's alpha is how metallic a place is, not how clear.
                byte[] px = (byte[])p.Pixels.Clone(); for (int i = 3; i < px.Length; i += 4) px[i] = 255;
                look.Image = Images.Make(p.Width, p.Height, px); look.ImageName = "picture_" + textures[colour].Name.ToString("x16");
            }

            Picture Load(int n)
            {
                try { return Decode(textures[n]); }
                catch (IOException) { return null; }
                catch (UnauthorizedAccessException) { return null; }
                catch (InvalidDataException) { return null; }
                catch (IndexOutOfRangeException) { return null; }
                catch (ArgumentException) { return null; }
            }

            // The largest size that is on this PC. The game itself fetches bigger ones from the internet while it runs.
            Picture Decode(Texture t)
            {
                string format = t.Format == 0x24 || t.Format == 0x25 ? "DXT1" : t.Format == 0x2A ? "BC5" : t.Format == 0x2F || t.Format == 0x30 ? "BC7" : null; if (format == null) return null;
                for (int i = t.Keys == null ? -1 : t.Keys.Length - 1; i >= 0; i--)
                {
                    int w = t.Sizes[i]; if (t.Keys[i] == 0 || w < 1 || w > Largest) continue;
                    byte[] b = archives.Read(t.Keys[i]); if (b == null) continue;
                    return Make(b, w, Math.Max(1, (int)((long)w * t.Height / t.Width)), format);
                }
                return t.Small == null ? null : Make(t.Small, t.Width, t.Height, format);
            }

            static Picture Make(byte[] b, int w, int h, string format)
            {
                int each = format == "DXT1" || format == "BC4" ? 8 : 16; if (b.Length < (w + 3) / 4 * ((h + 3) / 4) * each) return null;
                var p = new Picture { Width = w, Height = h, Pixels = new byte[4 * w * h] };
                if (format == "BC7") Bc7.Decode(b, 0, w, h, p.Pixels); else if (format == "DXT1") Dds.Blocks(b, 0, w, h, "DXT1", p.Pixels); else Bc7.Grey(b, 0, w, h, each, false, p.Pixels);
                return p;
            }
        }
    }
}
