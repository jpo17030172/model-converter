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
    // Call of Duty: WWII. Each mission is one large .ff file ("zone"), packed with LZ4, that holds all kinds of things one after
    // another. Finding them takes a while, so where they are is remembered in a file of our own. The larger shapes are in the
    // xpakfile archives and nearly all pictures in the imagefile archives; the .toc files list what is in them.
    public class CallOfDutyWw2
    {
        const double Inch = 0.0254;
        const int Largest = 2048;
        const int Buffers = 8, Shapes = 9, Models = 10, Bases = 11, Materials = 13, Techniques = 20, Images = 21;   // kinds of things in a zone
        const uint ColourSlot = 0xA0AB1041;

        static ModelException Bad() { return new ModelException("The game stores this one in a way Model Converter can't read."); }

        public static bool IsHere(string root)
        {
            try
            {
                foreach (string f in Directory.GetFiles(root, "*.ff"))
                    using (var s = Share(f)) { var b = new byte[8]; if (s.Read(b, 0, 8) == 8) return Encoding.ASCII.GetString(b) == "S1ffu100"; }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            return false;
        }

        static FileStream Share(string path) { return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16); }

        string root;
        List<Zone> zones = new List<Zone>();
        readonly Dictionary<int, Dictionary<string, Spot>> named = new Dictionary<int, Dictionary<string, Spot>>();   // kind -> name -> where it really is
        Archive pictures, shapes;

        class Spot { public Zone Zone; public int Index; }

        // ---- the list ----

        public List<ModelEntry> Scan(string folder, List<Source> sources, CancellationToken cancel)
        {
            root = folder;
            var paths = new List<string>();
            foreach (string f in Directory.GetFiles(folder, "*.ff").OrderBy(x => x, StringComparer.OrdinalIgnoreCase)) paths.Add(f);   // the subfolders only hold speech and texts
            zones = Index(paths, cancel);
            // The files every mission shares come first, so that is where a thing is taken from when several have it.
            zones = zones.OrderBy(z => z.Name.StartsWith("common", StringComparison.OrdinalIgnoreCase) ? 0 : 1).ThenBy(z => z.Name, StringComparer.OrdinalIgnoreCase).ToList();
            foreach (int kind in new[] { Buffers, Shapes, Models, Bases, Materials, Images })
            {
                var all = named[kind] = new Dictionary<string, Spot>(StringComparer.OrdinalIgnoreCase);
                foreach (var z in zones)
                    for (int i = 0; i < z.Names[kind].Length; i++)
                    {
                        string n = z.Names[kind][i];
                        if (!string.IsNullOrEmpty(n) && n[0] != ',' && !all.ContainsKey(n)) all[n] = new Spot { Zone = z, Index = i };
                    }
            }
            pictures = new Archive(Path.Combine(folder, "imagefile"), 0x14, 72, 8);
            shapes = new Archive(Path.Combine(folder, "xpakfile"), 0x10, 30, 16);
            var source = Source.Folder(folder); sources.Add(source);
            foreach (var z in zones) source.Add(Path.GetFileName(z.Path));
            // The missions each model is in, and the models that are made of others.
            var missions = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase); var whole = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var z in zones)
            {
                cancel.ThrowIfCancellationRequested();
                string mission, before; if (!Missions.TryGetValue(z.Name, out mission)) mission = z.Name;
                foreach (string n in z.Names[Models]) if (!string.IsNullOrEmpty(n) && n[0] != ',') missions[n] = missions.TryGetValue(n, out before) && before != mission ? null : mission;
                try { Inside(z, 0); foreach (int i in z.Whole) if (!string.IsNullOrEmpty(z.Names[Models][i])) whole.Add(z.Names[Models][i]); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
                catch (ModelException) { }
                catch (InvalidDataException) { }
                catch (IndexOutOfRangeException) { }
                catch (ArgumentException) { }
            }
            var list = new List<ModelEntry>(); var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var m in named[Models].OrderBy(x => x.Key, StringComparer.OrdinalIgnoreCase))
            {
                cancel.ThrowIfCancellationRequested();
                string where = Place(m.Key, whole.Contains(m.Key), missions[m.Key]); if (where == null) continue;
                // Some names start with a short group. It only matters when two are alike otherwise.
                int cut = m.Key.IndexOf('/') + 1; string name = m.Key.Substring(cut); if (cut > 0 && named[Models].ContainsKey(name) || !used.Add(where + "/" + name)) name += " (" + m.Key.Substring(0, Math.Max(0, cut - 1)) + ")";
                list.Add(new ModelEntry { File = source.Files[Path.GetFileName(m.Value.Zone.Path)], Item = m.Key, Name = name, Folder = where });
            }
            return list;
        }

        // ---- where a model goes in the list ----

        static readonly Dictionary<string, string> Missions = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            { "common", "Shared" }, { "normandy", "D-Day" }, { "cobra", "Operation Cobra" }, { "marigny", "Stronghold" }, { "train", "S.O.E." }, { "paris", "Liberation" },
            { "aachen", "Collateral Damage" }, { "aachen_b", "Collateral Damage" }, { "hurtgen", "Death Factory" }, { "hill", "Hill 493" }, { "bulge", "Battle of the Bulge" },
            { "taken", "Ambush" }, { "taken_tent", "Ambush" }, { "remagen", "The Rhine" }, { "labor_camp", "Epilogue" }, { "transport_ship", "Troop ship" }, { "mission_select", "Mission menu" }, { "code_post_gfx", "Shared" }
        };

        // Bare hands, limbs and wounds, eyes on their own, and what is only there for the game itself.
        static readonly Regex Hidden = new Regex(@"(^|_)(limbs?|dism|dismember|entrails|invisible|eyes|nude|naked|topless)(_|$)|^(ger|zom|zmb)_.*gib|^zom_gib|^(base|player_base|usa|usa_f|erica|civ|civ_[fm])_([fmk]_)*(k_)?(hands?|arms|legs)(_|$)|^player_usa_\w*_hands_|viewhands|_dead_prisoner|^(viewmodel_)?default(_|$)|^(empty_model|fx)$|^me/default", RegexOptions.IgnoreCase);
        static readonly Regex GunPart = new Regex(@"_(barrel|stock|receiver|clip|optics|sight|sling|charm|master|bipod|magazine|reticle|lens|handle|strap|grip|bolt|ammo|shell|cartridge|rounds?|bayonet)(_|$)", RegexOptions.IgnoreCase);
        static readonly Regex Vehicle = new Regex(@"^(vehicle|opel|mercedes|peugeot|truck|citroen|fra_(car|truck|tractor)|(ger|usa|eng|us|fr|rus)_(tank|trans|apc|bomber|fighter|car|truck|boat|mercedes|half\w*|motor\w*|tra_|jeep|plane|transport|u?boat|flakpanzer|halftrack|rem_trans|trrans)|vm_usa_tank|car_)", RegexOptions.IgnoreCase);
        static readonly Regex Plant = new Regex(@"foliage|(^|_)(trees?|bush|shrub|grass|ivy|hedge|weeds?|branch|leaf|leaves|stump|fern|flowers?|roots?)(_|$)", RegexOptions.IgnoreCase);
        static readonly Regex Effect = new Regex(@"^(v?fx|deb|gib|chippable|crushable|damage|brokenglass|projectile)_|_chunks?(_|$)|_shatter", RegexOptions.IgnoreCase);

        static string Place(string name, bool whole, string mission)
        {
            string n = Regex.Replace(name, @"^\w{2,4}/", ""); if (Hidden.IsMatch(n)) return null;
            if (n.StartsWith("viewmodel_reticle")) return "Weapons/Sight marks";
            if (Regex.IsMatch(n, "^(vm_|npc_)?memento_")) return "Mementos";
            if (Effect.IsMatch(n)) return "Debris and effects";
            if (Vehicle.IsMatch(n)) return "Vehicles";
            bool own = n.StartsWith("vm_"), others = n.StartsWith("npc_");
            if (own || others || n.StartsWith("turret_") || n.StartsWith("weapon_") || n.StartsWith("viewmodel_")) return "Weapons/" + (!whole && GunPart.IsMatch(n) ? "Parts of guns" : others ? "As others hold them" : "As you hold them");
            if (Regex.IsMatch(n, @"^(sp_|s2_|ger_|usa_|civ_)?(hd|head)_")) return "Characters/Heads";
            if (Regex.IsMatch(n, @"^(ger|usa|eng|civ\w*)_(\w_)?(m1helmet|m38helmet|m40helmet|m43cap|\w*cap|\w*gloves\w*|\w*helmet\w*|handwraps|flashlight)(_|$)")) return "Characters/Helmets and gear";
            if (Regex.IsMatch(n, @"^player_\w*view_arms")) return "Characters/First-person arms";
            if (Regex.IsMatch(n, @"^player_|^(usa|us)_(inf|infantry\w*|f|med|tnk|army_soldier)(_|$)|usa_dead")) return "Characters/Americans";
            if (Regex.IsMatch(n, @"^(ger|germany)_(inf\w*|ss|m_ss|erica|metz|heinrich|officer\w*|command\w*)(_|$)|ger_dead")) return "Characters/Germans";
            if (Regex.IsMatch(n, @"^(civ|civil|civilian)_([fm]|\w+_org\d)|^(eng_vivian|fra_rousseau)|dead_soldier")) return "Characters/Others";
            if (Regex.IsMatch(n, @"^ani_|^dead_cow")) return "Animals";
            if (Plant.IsMatch(n)) return "Plants";
            return "Things/" + (mission ?? "In several missions");
        }
        // ---- opening one ----

        public ModelData Load(ModelEntry entry)
        {
            try
            {
                var model = new ModelData(); var placed = new List<KeyValuePair<Piece, Matrix3D>>();
                Spot spot; if (!named[Models].TryGetValue(entry.Item, out spot)) throw Bad();
                Build(model, spot.Zone, spot.Index, placed, 0);
                model.Parts.RemoveAll(x => x.Faces.Count == 0);
                if (model.Parts.Count == 0) throw new ModelException("There is nothing to show in this one: the game uses it only as a marker.");
                return model;
            }
            catch (IndexOutOfRangeException) { throw Bad(); }
            catch (ArgumentException) { throw Bad(); }
            catch (OverflowException) { throw Bad(); }
            catch (FormatException) { throw Bad(); }
            catch (InvalidDataException) { throw Bad(); }
            catch (OutOfMemoryException) { throw Bad(); }
            catch (IOException) { throw new ModelException("One of the game's files can't be read."); }
            catch (UnauthorizedAccessException) { throw new ModelException("One of the game's files can't be read."); }
        }

        class Piece { public string[] Names = new string[0]; public Matrix3D[] Bones = new Matrix3D[0]; }

        // Follows a name that starts with a comma to the file that really has the thing.
        bool Real(int kind, ref Zone zone, ref int index)
        {
            if (index < 0 || index >= zone.At[kind].Length || zone.At[kind][index] <= 0) return false;
            string n = zone.Names[kind][index]; if (string.IsNullOrEmpty(n) || n[0] != ',') return true;
            Spot to; if (!named[kind].TryGetValue(n.Substring(1), out to)) return false;
            zone = to.Zone; index = to.Index; return true;
        }

        // A model is either one shape with its materials, or a set of other models, such as a gun and its parts.
        void Build(ModelData model, Zone zone, int index, List<KeyValuePair<Piece, Matrix3D>> placed, int deep)
        {
            if (deep > 8) throw Bad();
            if (!Real(Models, ref zone, ref index)) { model.Missing++; return; }
            long at = zone.At[Models][index]; byte[] d = zone.Read(at, 48); int parts = d[0x2A];
            long after = at + 48 + zone.Tail(Models, index);
            if (BitConverter.ToInt64(d, 8) == -1)
            {
                byte[] e = zone.Read(after, 48 * parts); var inner = Inside(zone, index); int used = 0;
                for (int i = 0; i < parts; i++)
                {
                    long p = BitConverter.ToInt64(e, 48 * i); int child;
                    if (p == -1) child = inner[used++]; else { child = Linked(zone, p, index); if (child < 0) { model.Missing++; continue; } }
                    Build(model, zone, child, placed, deep + 1);
                }
                return;
            }
            int looks = d[0x2B]; byte[] m = zone.Read(after, 8 * looks);
            Zone bz = zone; int bi = zone.Which(Bases, BitConverter.ToInt64(d, 8)); if (!Real(Bases, ref bz, ref bi)) { model.Missing++; return; }
            var piece = Skeleton(bz, bi); Matrix3D where = Matrix3D.Identity;
            foreach (var on in placed)
            {
                if (piece.Names.Length == 0) break;
                int k = Array.IndexOf(on.Key.Names, piece.Names[0]); if (k < 0) continue;
                var back = piece.Bones[0]; if (!back.HasInverse) break;
                back.Invert(); back.Append(on.Key.Bones[k]); back.Append(on.Value); where = back; break;
            }
            if (placed.Count == 0 && piece.Names.Length > 0 && Array.IndexOf(Upper, piece.Names[0]) >= 0) where = Upright;
            placed.Add(new KeyValuePair<Piece, Matrix3D>(piece, where));
            // The first level of detail is the best one.
            byte[] b = bz.Read(bz.At[Bases][bi], 888); int count = BitConverter.ToUInt16(b, 0x8C), first = BitConverter.ToUInt16(b, 0x8E);
            Zone sz = bz; int si = bz.Which(Shapes, BitConverter.ToInt64(b, 0x90)); if (!Real(Shapes, ref sz, ref si)) { model.Missing++; return; }
            long s = sz.At[Shapes][si]; int surfaces = BitConverter.ToInt32(sz.Read(s, 80), 16);
            byte[] r = sz.Read(s + 80 + sz.Tail(Shapes, si), 0x68 * surfaces);
            for (int i = 0; i < surfaces && i < count; i++)
            {
                int o = 0x68 * i, points = BitConverter.ToUInt16(r, o + 2), faces = BitConverter.ToUInt16(r, o + 4), buffer = sz.Which(Buffers, BitConverter.ToInt64(r, o + 16));
                Zone lz = zone; int li = first + i < looks ? zone.Which(Materials, BitConverter.ToInt64(m, 8 * (first + i))) : -1;
                Look look = Real(Materials, ref lz, ref li) ? Dressed(lz, li) : new Look { Name = "plain" };
                if (buffer < 0 || !Put(model, look, sz, buffer, points, faces, where)) { model.Missing++; }
            }
        }

        // The model that a link from one made of others means. Most links are places in the list of things, which has the models by
        // name; in the file, one that is written inside another comes earlier than that. The other links are addresses in the
        // game's memory of an earlier link, whose model is written there.
        static int Linked(Zone zone, long pointer, int from)
        {
            lock (zone.Names) if (zone.Order == null) Arrange(zone);
            int n = zone.Which(Models, pointer); if (n >= 0) return n < zone.Order.Length ? zone.Order[n] : -1;
            return zone.Links.TryGetValue(pointer, out n) && n < from ? n : -1;
        }

        static List<int> Inside(Zone zone, int index)
        {
            lock (zone.Names) if (zone.Order == null) Arrange(zone);
            List<int> list; return zone.Inner.TryGetValue(index, out list) ? list : new List<int>();
        }

        static void Arrange(Zone zone)
        {
            string[] names = zone.Names[Models]; long[] at = zone.At[Models]; int count = names.Length; var arrays = new byte[count][]; var sizes = new int[count];
            for (int i = 0; i < count; i++)
            {
                if (at[i] <= 0) continue;
                byte[] d = zone.Read(at[i], 48); if ((names[i] ?? "").StartsWith(",")) continue;
                if (BitConverter.ToInt64(d, 8) == -1) { arrays[i] = zone.Read(at[i] + 48 + zone.Tail(Models, i), 48 * d[0x2A]); sizes[i] = arrays[i].Length; } else sizes[i] = 10 * d[0x2B];
            }
            var order = new List<int>(); var inside = new List<int>(); var slots = new List<int[]>(); var open = new HashSet<long>();
            for (int i = 0; i < count; ) { int next = Past(arrays, i, 0, slots); order.Add(i); for (i++; i < next; i++) inside.Add(i); }
            var early = inside.OrderBy(i => names[i], StringComparer.Ordinal).ToList(); var all = new List<int>(); int e = 0;
            foreach (int i in order)
            {
                while (e < early.Count && !string.IsNullOrEmpty(names[i]) && string.CompareOrdinal(names[early[e]], names[i]) < 0) all.Add(early[e++]);
                all.Add(i);
            }
            zone.Inner = slots.GroupBy(x => x[0]).ToDictionary(x => x.Key, x => x.OrderBy(y => y[1]).Select(y => y[2]).ToList());
            all.AddRange(early.Skip(e)); zone.Links = new Dictionary<long, int>();
            foreach (var x in arrays) if (x != null) for (int o = 0; o < x.Length; o += 48) { long p = BitConverter.ToInt64(x, o); if (p > 0 && zone.Which(Models, p) < 0) open.Add(p); }
            // In memory there is a model's name, then its parts or materials at the next multiple of 8. Where the first one is follows
            // from all the links having to fit.
            Dictionary<long, int> best = null; int most = 0; bool same = false;
            // If several fit, the names have to be alike.
            var users = new List<KeyValuePair<string, long>>();
            for (int i = 0; i < count; i++) if (arrays[i] != null) for (int o = 0; o < arrays[i].Length; o += 48) { long p = BitConverter.ToInt64(arrays[i], o); if (open.Contains(p)) users.Add(new KeyValuePair<string, long>(names[i] ?? "", p)); }
            if (open.Count > 0) for (int phase = 0; phase < 8; phase++)
            {
                var place = new long[count]; long m = phase;
                for (int i = 0; i < count; i++) { m = m + zone.Tail(Models, i) + 7 & ~7L; place[i] = m; m += sizes[i]; }
                long first = open.Min(); var where = new Dictionary<long, int>(); foreach (var x in slots) where[place[x[0]] + 48 * x[1]] = x[2];
                foreach (long slot in where.Keys)
                {
                    long shift = first - slot; if (shift % 8 != 1 && shift % 8 != -7) continue;
                    int fit = 100 * open.Count(p => where.ContainsKey(p - shift)); if (fit + 99 < most) continue;
                    var now = open.Where(p => where.ContainsKey(p - shift)).ToDictionary(p => p, p => where[p - shift]);
                    fit += Math.Min(99, users.Sum(x => { int v; return now.TryGetValue(x.Value, out v) ? x.Key.Split('_').Intersect((names[v] ?? "").Split('_')).Count() : 0; })); if (fit < most) continue;
                    if (fit == most) { if (!now.All(x => { int v; return best.TryGetValue(x.Key, out v) && v == x.Value; })) same = true; }
                    else { most = fit; best = now; same = false; }
                }
            }
            if (best != null && !same) zone.Links = best;
            zone.Whole = Enumerable.Range(0, count).Where(i => arrays[i] != null).ToArray(); zone.Order = all.ToArray();
        }

        // A head on its own lies along its neck, which points up in a body.
        static readonly string[] Upper = { "j_spinelower", "j_spineupper", "j_spine4", "j_neck", "j_head", "j_helmet" };
        static readonly Matrix3D Upright = new Matrix3D(0, 0, 1, 0, -1, 0, 0, 0, 0, -1, 0, 0, 0, 0, 0, 1);

        // The number of the first model after this one and the ones written inside it.
        static int Past(byte[][] arrays, int index, int deep, List<int[]> slots)
        {
            if (deep > 8 || index >= arrays.Length) throw Bad();
            byte[] e = arrays[index]; int next = index + 1; if (e == null) return next;
            for (int i = 0; 48 * i < e.Length; i++) if (BitConverter.ToInt64(e, 48 * i) == -1) { slots.Add(new[] { index, i, next }); next = Past(arrays, next, deep + 1, slots); }
            return next;
        }

        // ---- shapes ----

        // Forward is X and up is Z in the game.
        static Point3D Turn(Point3D p) { return new Point3D(p.Y * Inch, p.Z * Inch, p.X * Inch); }
        static Vector3D Turn(Vector3D v) { return new Vector3D(v.Y, v.Z, v.X); }

        bool Put(ModelData model, Look look, Zone zone, int buffer, int points, int faces, Matrix3D at)
        {
            if (!Real(Buffers, ref zone, ref buffer)) return false;
            long o = zone.At[Buffers][buffer];
            byte[] h = zone.Read(o, 72); int corners = BitConverter.ToInt32(h, 34), size = BitConverter.ToInt32(h, 42);
            if (corners != 3 * faces || BitConverter.ToUInt16(h, 38) != points || size < 6 * faces + 32 * points || size > 1 << 28) return false;
            byte[] d;
            if (zone.Streamed(buffer)) { d = shapes.Read(Bytes(Encoding.ASCII.GetString(h, 0, 32)), 0); if (d == null || d.Length < size) return false; }
            else d = zone.Read(o + 70, size);
            // Corners, places, two sets of directions we don't need, texture places, directions.
            int p = 6 * faces + 7 & ~7, u = p + 12 * points; for (int i = 0; i < 2; i++) u = (u + 7 & ~7) + 4 * points; u = u + 7 & ~7; int n = u + 4 * points + 7 & ~7;
            if (n + 4 * points > d.Length) return false;
            for (int i = 0; i < corners; i++) if (BitConverter.ToUInt16(d, 2 * i) >= points) return false;
            var part = model.PartFor(look.Name, look.Part); int first = part.Points.Count;
            for (int v = 0; v < points; v++)
            {
                float x = BitConverter.ToSingle(d, p + 12 * v), y = BitConverter.ToSingle(d, p + 12 * v + 4), z = BitConverter.ToSingle(d, p + 12 * v + 8); uint q = BitConverter.ToUInt32(d, n + 4 * v);
                if (!(Math.Abs(x) < 1e6 && Math.Abs(y) < 1e6 && Math.Abs(z) < 1e6)) throw Bad();
                part.Points.Add(Turn(at.Transform(new Point3D(x, y, z))));
                part.Normals.Add(Turn(at.Transform(new Vector3D((q & 1023) / 511.5 - 1, (q >> 10 & 1023) / 511.5 - 1, (q >> 20 & 1023) / 511.5 - 1))));
                part.Uvs.Add(new Point(Half(d, u + 4 * v), Half(d, u + 4 * v + 2)));
            }
            for (int i = 0; i + 2 < corners; i += 3)
            {
                int a = BitConverter.ToUInt16(d, 2 * i), b = BitConverter.ToUInt16(d, 2 * i + 2), c = BitConverter.ToUInt16(d, 2 * i + 4);
                if (a != b && b != c && a != c) part.Faces.Add(new[] { first + a, first + c, first + b });
            }
            return true;
        }

        static double Half(byte[] d, int at)
        {
            int h = BitConverter.ToUInt16(d, at), e = h >> 10 & 31, m = h & 1023;
            double v = e == 31 ? 0 : e == 0 ? m / 16777216.0 : (1 + m / 1024.0) * Math.Pow(2, e - 15);
            return h > 0x7FFF ? -v : v;
        }

        static byte[] Bytes(string hex) { var b = new byte[hex.Length / 2]; for (int i = 0; i < b.Length; i++) b[i] = Convert.ToByte(hex.Substring(2 * i, 2), 16); return b; }

        // The bones' names and where they are at rest.
        static Piece Skeleton(Zone zone, int index)
        {
            var piece = new Piece(); long at = zone.At[Bases][index]; byte[] h = zone.Read(at, 16);
            int bones = BitConverter.ToUInt16(h, 8), children = bones - h[10]; if (bones == 0 || bones > 1024 || children < 0) return piece;
            if (BitConverter.ToInt64(zone.Read(at + 0x58, 8), 0) != -1)
            {
                // The bones are those of an earlier shape, which has as many and nearly the same name.
                int best = -1, most = -1; string mine = zone.Names[Bases][index] ?? "";
                for (int i = index - 1; i >= 0; i--)
                {
                    string n = zone.Names[Bases][i]; if (n != null && n.StartsWith(",")) continue;
                    byte[] o = zone.Read(zone.At[Bases][i], 0x60); if (BitConverter.ToUInt16(o, 8) != bones || o[10] != h[10] || BitConverter.ToInt64(o, 0x58) != -1) continue;
                    int same = 0; while (n != null && same < n.Length && same < mine.Length && n[same] == mine[same]) same++;
                    if (same > most) { most = same; best = i; }
                }
                if (best < 0) return piece; index = best; at = zone.At[Bases][index];
            }
            byte[] d = zone.Read(at + 888 + zone.Tail(Bases, index), 4 * bones + 22 * children + bones + 32 * bones); int p = 5 * bones + 22 * children;
            var names = new string[bones]; var rest = new Matrix3D[bones]; var words = zone.Words();
            for (int k = 0; k < bones; k++)
            {
                uint n = BitConverter.ToUInt32(d, 4 * k); if (n >= words.Length) return piece; names[k] = words[n] ?? "";
                var f = new float[7]; Buffer.BlockCopy(d, p + 32 * k, f, 0, 28);
                if (f.Any(v => float.IsNaN(v) || Math.Abs(v) > 1e6) || Math.Abs(f[0] * f[0] + f[1] * f[1] + f[2] * f[2] + f[3] * f[3] - 1) > 0.02) return piece;
                var m = Matrix3D.Identity; m.Rotate(new Quaternion(f[0], f[1], f[2], f[3])); m.OffsetX = f[4]; m.OffsetY = f[5]; m.OffsetZ = f[6]; rest[k] = m;
            }
            piece.Names = names; piece.Bones = rest; return piece;
        }

        // ---- materials and pictures ----

        class Look
        {
            public string Name, ImageName; public BitmapSource Image; public bool Transparent; public Color Color = Color.FromRgb(0x8E, 0x92, 0x90);
            public Part Part() { return new Part { Image = Image, ImageName = ImageName, Transparent = Transparent, Color = Color }; }
        }

        readonly Dictionary<string, Look> made = new Dictionary<string, Look>();

        Look Dressed(Zone zone, int index)
        {
            string name = zone.Names[Materials][index]; if (string.IsNullOrEmpty(name)) name = zone.Name + "_material_" + index;
            lock (made)
            {
                Look look; if (made.TryGetValue(name, out look)) return look;
                look = new Look { Name = name };
                try { Dress(look, zone, index); }
                catch (InvalidDataException) { }
                catch (IndexOutOfRangeException) { }
                catch (ArgumentException) { }
                if (made.Count > 200) made.Clear();   // each holds a picture
                return made[name] = look;
            }
        }

        void Dress(Look look, Zone zone, int index)
        {
            long at = zone.At[Materials][index]; int count = zone.Read(at + 162, 1)[0]; byte[] t = zone.Read(at + 360 + zone.Tail(Materials, index), 16 * count);
            for (int i = 0; i < count; i++)
            {
                if (BitConverter.ToUInt32(t, 16 * i) != ColourSlot) continue;
                Zone iz = zone; int n = zone.Which(Images, BitConverter.ToInt64(t, 16 * i + 8)); if (!Real(Images, ref iz, ref n)) return;
                var p = Load(iz, n); if (p == null) return;
                look.Image = ModelConverter.Images.Make(p.Width, p.Height, p.Pixels); look.Transparent = ModelConverter.Images.HasTransparency(look.Image); look.ImageName = Regex.Replace(iz.Names[Images][n], @"[^\w]+", "_").Trim('_');
                return;
            }
        }

        // The largest version of a picture.
        Picture Load(Zone zone, int n)
        {
            long at = zone.At[Images][n]; byte[] h = zone.Read(at, 96); string format = Format(h[72]); if (format == null) return null;
            int stream = zone.Stream(n);
            for (int i = 3; i >= 0 && stream >= 0; i--)
            {
                int w = BitConverter.ToUInt16(h, 40 + 8 * i), tall = BitConverter.ToUInt16(h, 42 + 8 * i); if (w == 0 || tall == 0 || w > Largest || tall > Largest) continue;
                byte[] key = zone.Keys[4 * stream + i]; if (key == null) continue;
                byte[] b = pictures.Read(key, i); if (b != null && b.Length >= Size(w, tall, format)) return Make(b, w, tall, format);
            }
            int size = BitConverter.ToInt32(h, 84), width = BitConverter.ToUInt16(h, 76), height = BitConverter.ToUInt16(h, 78);
            if (stream >= 0 || size < Size(width, height, format) || size > 1 << 26) return null;
            return Make(zone.Read(at + 96 + zone.Tail(Images, n), size), width, height, format);
        }

        static string Format(int f)
        {
            switch (f)
            {
                case 7: case 8: return "DXT1";
                case 9: case 10: return "DXT3";
                case 11: case 12: return "DXT5";
                case 13: return "BC4";
                case 18: case 19: return "BC7";
                default: return null;
            }
        }

        static int Size(int w, int h, string format) { return (w + 3) / 4 * ((h + 3) / 4) * (format == "DXT1" || format == "BC4" ? 8 : 16); }

        static Picture Make(byte[] b, int w, int h, string format)
        {
            var p = new Picture { Width = w, Height = h, Pixels = new byte[4 * w * h] };
            if (format == "BC7") Bc7.Decode(b, 0, w, h, p.Pixels); else if (format == "BC4") Bc7.Grey(b, 0, w, h, 8, false, p.Pixels); else Dds.Blocks(b, 0, w, h, format, p.Pixels);
            return p;
        }

        // ---- the .pak archives ----

        class Archive
        {
            readonly string name; readonly Dictionary<ulong, int> rows = new Dictionary<ulong, int>(); readonly byte[] d = new byte[0]; readonly int start, each, key;

            // A list of 16-byte names, each with one or more places: where (8 bytes), how long (4), in which file (2).
            public Archive(string name, int start, int each, int key)
            {
                this.name = name; this.start = start; this.each = each; this.key = key;
                try { d = File.ReadAllBytes(name + ".toc"); }
                catch (IOException) { return; }
                catch (UnauthorizedAccessException) { return; }
                for (int o = start; o + each <= d.Length; o += each) rows[BitConverter.ToUInt64(d, o)] = o;
            }

            public bool Has(byte[] id) { int o; return rows.TryGetValue(BitConverter.ToUInt64(id, 0), out o) && Enumerable.Range(0, key).All(i => d[o + i] == id[i]); }

            public byte[] Read(byte[] id, int version)
            {
                if (!Has(id)) return null;
                int o = rows[BitConverter.ToUInt64(id, 0)] + 16 + 14 * version; long at = BitConverter.ToInt64(d, o); int size = BitConverter.ToInt32(d, o + 8);
                string file = name + BitConverter.ToUInt16(d, o + 12) + ".pak"; if (size < 20 || size > 1 << 28 || at < 0 || !File.Exists(file)) return null;
                var b = new byte[size];
                try { using (var s = Share(file)) { s.Position = at; int n = 0, r; while (n < size && (r = s.Read(b, n, size - n)) > 0) n += r; if (n < size) return null; } }
                catch (IOException) { return null; }
                catch (UnauthorizedAccessException) { return null; }
                int full = BitConverter.ToInt32(b, 0); if (full <= 0 || full > 1 << 28 || BitConverter.ToInt32(b, 8) != 0x03010000) return null;
                var all = new byte[full]; int put = 0;
                try
                {
                    for (int p = 12; put < full; )
                    {
                        int packed = BitConverter.ToInt32(b, p), whole = BitConverter.ToInt32(b, p + 4); if (packed <= 0 || whole <= 0 || packed > size - p - 8 || whole > full - put) return null;
                        Lz4.Unpack(b, p + 8, packed, all, put, whole); put += whole; p += 8 + (packed + 3 & ~3);
                    }
                }
                catch (InvalidDataException) { return null; }
                catch (IndexOutOfRangeException) { return null; }
                catch (ArgumentException) { return null; }
                return all;
            }
        }

        internal static class Lz4
        {
            public static void Unpack(byte[] d, int p, int count, byte[] to, int start, int size)
            {
                int end = p + count, o = start, stop = start + size;
                while (p < end)
                {
                    int token = d[p++], n = token >> 4, more;
                    if (n == 15) do { more = d[p++]; n = checked(n + more); } while (more == 255);
                    if (n > end - p || n > stop - o) throw new InvalidDataException();
                    if (n < 16) for (int i = 0; i < n; i++) to[o + i] = d[p + i]; else Buffer.BlockCopy(d, p, to, o, n);
                    p += n; o += n;
                    if (p >= end) break;
                    int back = d[p] | d[p + 1] << 8; p += 2; n = token & 15;
                    if (n == 15) do { more = d[p++]; n = checked(n + more); } while (more == 255);
                    n += 4; if (back == 0 || back > o - start || n > stop - o) throw new InvalidDataException();
                    if (back >= n && n > 31) { Buffer.BlockCopy(to, o - back, to, o, n); o += n; }
                    else for (; n > 0; n--, o++) to[o] = to[o - back];
                }
                if (o != stop) throw new InvalidDataException();
            }
        }

        // ---- the zones ----

        class Zone
        {
            public string Path, Name; public long Length, Changed;
            public long[] Place; public int[] Packed; public long[] Start;   // of each block: where it is in the file, and where what is in it starts
            public long Base; public int ListEnd; public byte[][] Keys;      // what pointers to the list of things count from; the names of the pictures' versions
            public readonly Dictionary<int, int> First = new Dictionary<int, int>();
            public readonly Dictionary<int, long[]> At = new Dictionary<int, long[]>();
            public readonly Dictionary<int, string[]> Names = new Dictionary<int, string[]>();   // null: the name is written somewhere else
            public bool[] Kept;     // of each buffer: whether it is in an archive
            public int[] Order;     // of each model in the list of things: its number in the file
            public int[] Whole;     // the models that are made of others
            public Dictionary<int, List<int>> Inner; public Dictionary<long, int> Links;   // the models written inside each; the ones that addresses mean
            public int[] Streams;   // of each picture: its number among those in the archives, or -1

            public int Tail(int kind, int index) { string n = Names[kind][index]; return n == null ? 0 : n.Length + 1; }
            public bool Streamed(int buffer) { return Kept[buffer]; }
            public int Stream(int image) { int n = Streams[image]; return n >= 0 && 4 * n + 3 < Keys.Length ? n : -1; }

            // Pointers to other things are places in the list of things.
            public int Which(int kind, long pointer)
            {
                long n = pointer - Base; if (pointer <= 0 || n < 0 || n % 16 != 0) return -1;
                n = n / 16 - First[kind]; return n >= 0 && n < At[kind].Length ? (int)n : -1;
            }

            readonly LinkedList<KeyValuePair<int, byte[]>> recent = new LinkedList<KeyValuePair<int, byte[]>>();

            public byte[] Read(long at, int count)
            {
                if (count < 0 || at < 0 || at + count > Start[Start.Length - 1]) throw Bad();
                var all = new byte[count]; int done = 0; int i = Array.BinarySearch(Start, at); if (i < 0) i = ~i - 1;
                lock (recent)
                {
                    FileStream s = null;
                    try
                    {
                        while (done < count)
                        {
                            while (Start[i + 1] <= at + done) i++;
                            var node = recent.First; while (node != null && node.Value.Key != i) node = node.Next;
                            if (node != null) recent.Remove(node);
                            else
                            {
                                if (s == null) s = Share(Path);
                                var b = new byte[Packed[i]]; s.Position = Place[i]; int n = 0, r; while (n < b.Length && (r = s.Read(b, n, b.Length - n)) > 0) n += r; if (n < b.Length) throw Bad();
                                var u = new byte[(int)(Start[i + 1] - Start[i])]; Lz4.Unpack(b, 0, b.Length, u, 0, u.Length); node = new LinkedListNode<KeyValuePair<int, byte[]>>(new KeyValuePair<int, byte[]>(i, u));
                            }
                            recent.AddFirst(node); if (recent.Count > 64) recent.RemoveLast();
                            int from = (int)(at + done - Start[i]), take = Math.Min(count - done, node.Value.Value.Length - from);
                            Buffer.BlockCopy(node.Value.Value, from, all, done, take); done += take;
                        }
                    }
                    finally { if (s != null) s.Dispose(); }
                }
                return all;
            }

            string[] words;

            // The words that bones are named with.
            public string[] Words()
            {
                lock (Names)
                {
                    if (words != null) return words;
                    byte[] d = Read(0, ListEnd); int n = BitConverter.ToInt32(d, 0), q = 0x28 + 8 * n; var all = new string[n];
                    for (int i = 0; i < n; i++)
                    {
                        if (BitConverter.ToInt64(d, 0x28 + 8 * i) == 0) continue;
                        int e = Array.IndexOf(d, (byte)0, q); if (e < 0) throw Bad(); all[i] = Encoding.ASCII.GetString(d, q, e - q); q = e + 1;
                    }
                    return words = all;
                }
            }
        }

        // ---- finding everything in the zones ----

        const int Version = 1;

        static string Memory { get { return System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ModelConverter", "call-of-duty-wwii.index"); } }

        static List<Zone> Index(List<string> paths, CancellationToken cancel)
        {
            var known = Recall(); var all = new Zone[paths.Count]; bool changed = false;
            var work = new List<int>();
            for (int i = 0; i < paths.Count; i++)
            {
                var f = new FileInfo(paths[i]); Zone z;
                if (known.TryGetValue(paths[i], out z) && z.Length == f.Length && z.Changed == f.LastWriteTimeUtc.Ticks) all[i] = z; else work.Add(i);
            }
            Parallel.ForEach(work.OrderByDescending(i => new FileInfo(paths[i]).Length), new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, Math.Min(4, Environment.ProcessorCount / 3)), CancellationToken = cancel }, i =>
            {
                try { all[i] = new Finder(paths[i], cancel).Find(); changed = true; }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
                catch (ModelException) { }          // damaged, or without models
                catch (InvalidDataException) { }
                catch (IndexOutOfRangeException) { }
                catch (ArgumentException) { }
            });
            cancel.ThrowIfCancellationRequested();
            var list = all.Where(z => z != null).ToList(); if (changed) Remember(list);
            return list;
        }

        static void Remember(List<Zone> list)
        {
            try
            {
                Directory.CreateDirectory(System.IO.Path.GetDirectoryName(Memory)); string part = Memory + "." + Guid.NewGuid().ToString("N");
                var m = new MemoryStream(); using (var w = new BinaryWriter(m))
                {
                    w.Write(Version); w.Write(list.Count);
                    foreach (var z in list)
                    {
                        w.Write(z.Path); w.Write(z.Length); w.Write(z.Changed); w.Write(z.Base); w.Write(z.ListEnd);
                        w.Write(z.Place.Length); for (int i = 0; i < z.Place.Length; i++) { w.Write(z.Place[i]); w.Write(z.Packed[i]); w.Write(z.Start[i]); } w.Write(z.Start[z.Place.Length]);
                        w.Write(z.Keys.Length); foreach (var k in z.Keys) w.Write(k == null ? 0L : BitConverter.ToInt64(k, 0));
                        w.Write(z.At.Count); foreach (int kind in z.At.Keys)
                        {
                            w.Write(kind); w.Write(z.First[kind]); w.Write(z.At[kind].Length); foreach (long a in z.At[kind]) w.Write(a);
                            foreach (string n in z.Names[kind]) { w.Write(n != null); if (n != null) w.Write(n); }
                        }
                        foreach (bool k in z.Kept) w.Write(k); foreach (int n in z.Streams) w.Write(n);
                    }
                    byte[] all = m.ToArray(); using (var s = File.Create(part)) { s.Write(Sum(all, 0), 0, 16); s.Write(all, 0, all.Length); }
                }
                if (File.Exists(Memory)) File.Delete(Memory); File.Move(part, Memory);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        static Dictionary<string, Zone> Recall()
        {
            var all = new Dictionary<string, Zone>(StringComparer.OrdinalIgnoreCase);
            try
            {
                if (!File.Exists(Memory)) return all;
                byte[] d = File.ReadAllBytes(Memory); if (d.Length < 16 || !Sum(d, 16).SequenceEqual(d.Take(16))) return all;
                using (var r = new BinaryReader(new MemoryStream(d, 16, d.Length - 16)))
                {
                    if (r.ReadInt32() != Version) return all;
                    for (int left = r.ReadInt32(); left > 0; left--)
                    {
                        var z = new Zone { Path = r.ReadString(), Length = r.ReadInt64(), Changed = r.ReadInt64(), Base = r.ReadInt64(), ListEnd = r.ReadInt32() }; z.Name = System.IO.Path.GetFileNameWithoutExtension(z.Path);
                        int n = Count(r, 20); z.Place = new long[n]; z.Packed = new int[n]; z.Start = new long[n + 1];
                        for (int i = 0; i < n; i++) { z.Place[i] = r.ReadInt64(); z.Packed[i] = r.ReadInt32(); z.Start[i] = r.ReadInt64(); } z.Start[n] = r.ReadInt64();
                        z.Keys = new byte[Count(r, 8)][]; for (int i = 0; i < z.Keys.Length; i++) { long k = r.ReadInt64(); z.Keys[i] = k == 0 ? null : BitConverter.GetBytes(k); }
                        for (int kinds = r.ReadInt32(); kinds > 0; kinds--)
                        {
                            int kind = r.ReadInt32(); z.First[kind] = r.ReadInt32(); var at = new long[Count(r, 8)]; for (int i = 0; i < at.Length; i++) at[i] = r.ReadInt64(); z.At[kind] = at;
                            { var names = new string[at.Length]; for (int i = 0; i < names.Length; i++) if (r.ReadBoolean()) names[i] = r.ReadString(); z.Names[kind] = names; }
                        }
                        z.Kept = new bool[z.At[Buffers].Length]; for (int i = 0; i < z.Kept.Length; i++) z.Kept[i] = r.ReadBoolean();
                        z.Streams = new int[z.At[Images].Length]; for (int i = 0; i < z.Streams.Length; i++) z.Streams[i] = r.ReadInt32();
                        all[z.Path] = z;
                    }
                }
            }
            catch (IOException) { return new Dictionary<string, Zone>(); }
            catch (UnauthorizedAccessException) { return new Dictionary<string, Zone>(); }
            catch (ArgumentException) { return new Dictionary<string, Zone>(); }
            catch (FormatException) { return new Dictionary<string, Zone>(); }
            catch (KeyNotFoundException) { return new Dictionary<string, Zone>(); }
            return all;
        }

        static byte[] Sum(byte[] d, int from) { using (var h = System.Security.Cryptography.SHA256.Create()) return h.ComputeHash(d, from, d.Length - from).Take(16).ToArray(); }

        static int Count(BinaryReader r, int each)
        {
            int n = r.ReadInt32(); if (n < 0 || (long)n * each > r.BaseStream.Length) throw new IOException(); return n;
        }

        // Things have no table that says where they are, but their pointers and names give them away: each kind is recognised by
        // what has to be in it, and has to be found exactly as often as the list says.
        class Finder
        {
            const int Ahead = 8192;
            readonly string path; readonly CancellationToken cancel; Zone zone; int[] kinds;
            readonly Dictionary<int, List<KeyValuePair<long, string>>> found = new Dictionary<int, List<KeyValuePair<long, string>>>();
            readonly Dictionary<int, long> low = new Dictionary<int, long>(), high = new Dictionary<int, long>(); readonly Dictionary<int, int> want = new Dictionary<int, int>();
            readonly List<int> sizes = new List<int>(); readonly List<bool> levels = new List<bool>(); long least = long.MaxValue, most = long.MinValue;

            public Finder(string path, CancellationToken cancel) { this.path = path; this.cancel = cancel; }

            public Zone Find()
            {
                var info = new FileInfo(path); zone = new Zone { Path = path, Name = System.IO.Path.GetFileNameWithoutExtension(path), Length = info.Length, Changed = info.LastWriteTimeUtc.Ticks };
                foreach (int k in new[] { Buffers, Shapes, Models, Bases, Materials, Images }) found[k] = new List<KeyValuePair<long, string>>();
                using (var s = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 20, FileOptions.SequentialScan)) Walk(s);
                if (kinds == null || found[Models].Count == 0) throw Bad();
                foreach (int k in found.Keys)
                {
                    var f = found[k]; int n = want[k], missing = n - f.Count;
                    if (missing != 0 && k != Images) { f.Clear(); missing = n; }   // then nothing tells which is which
                    // The few pictures without a normal record are the first ones.
                    int skip = k == Images ? missing : 0;
                    zone.First[k] = Array.IndexOf(kinds, k); zone.At[k] = new long[n]; zone.Names[k] = new string[n];
                    for (int i = 0; i < f.Count; i++) { zone.At[k][skip + i] = f[i].Key; zone.Names[k][skip + i] = f[i].Value; }
                    if (f.Count == 0 || k == Images) for (int i = 0; i < n && i < missing; i++) zone.Names[k][i] = "";
                }
                var b = zone.At[Buffers]; zone.Kept = new bool[b.Length];
                for (int i = 0; i < sizes.Count && i < b.Length; i++) zone.Kept[i] = i + 1 < sizes.Count && b[i + 1] < b[i] + 60 + sizes[i];
                zone.Streams = Enumerable.Repeat(-1, want[Images]).ToArray(); int streamed = levels.Count(x => x), at = zone.Keys.Length / 4 - streamed;
                for (int i = 0; i < levels.Count; i++) if (levels[i]) { if (at >= 0) zone.Streams[want[Images] - levels.Count + i] = at; at++; }
                return zone;
            }

            void Walk(FileStream s)
            {
                var head = new byte[1 << 22]; int have = 0, r; while (have < head.Length && (r = s.Read(head, have, head.Length - have)) > 0) have += r;
                if (have < 0x100 || Encoding.ASCII.GetString(head, 0, 8) != "S1ffu100") throw Bad();
                int streams = BitConverter.ToInt32(head, 0x20); if (streams < 0 || 0x24 + 16L * streams > have) throw Bad();
                zone.Keys = new byte[streams][]; for (int i = 0; i < streams; i++) { var k = new byte[8]; Buffer.BlockCopy(head, 0x24 + 16 * i, k, 0, 8); if (BitConverter.ToInt64(k, 0) != 0) zone.Keys[i] = k; }
                int q = 0x24 + 16 * streams; for (; ; q++)
                {
                    if (q + 12 > have) throw Bad();
                    if (head[q] != 0 || head[q + 1] != 0 || head[q + 2] != 1 || head[q + 3] != 3) continue;
                    int a = BitConverter.ToInt32(head, q + 4), b = BitConverter.ToInt32(head, q + 8); if (a > 0 && a <= 0x12000 && b > 0 && b <= 0x10000) break;
                }
                s.Position = q + 4;
                var places = new List<long>(); var packed = new List<int>(); var starts = new List<long> { 0 };
                const int Window = 48 << 20; var d = new byte[Window + Ahead + 0x20000]; int kept = 0; long origin = 0, file = q + 4; var small = new byte[8]; bool looking = true;
                while (true)
                {
                    cancel.ThrowIfCancellationRequested();
                    var batch = new List<KeyValuePair<byte[], int[]>>(); int fill = kept; bool last = false;
                    while (fill < Window)
                    {
                        if (file + 8 > s.Length) { last = true; break; }
                        Fully(s, small, 8); int a = BitConverter.ToInt32(small, 0), b = BitConverter.ToInt32(small, 4);
                        if (a <= 0 || a > 0x20000 || b <= 0 || b > 0x10000 || file + 8 + a > s.Length) throw Bad();
                        int padded = (int)Math.Min(a + 3 & ~3, s.Length - file - 8);
                        places.Add(file + 8); packed.Add(a); starts.Add(starts[starts.Count - 1] + b); file += 8 + padded;
                        if (!looking) { s.Position = file; if (places.Count % 256 == 0) cancel.ThrowIfCancellationRequested(); continue; }
                        var block = new byte[padded]; Fully(s, block, padded); batch.Add(new KeyValuePair<byte[], int[]>(block, new[] { a, fill, b })); fill += b;
                    }
                    if (!looking) break;
                    bool damaged = false; var to = d;
                    Parallel.ForEach(batch, new ParallelOptions { MaxDegreeOfParallelism = Math.Min(8, Environment.ProcessorCount) }, x =>
                    {
                        try { Lz4.Unpack(x.Key, 0, x.Value[0], to, x.Value[1], x.Value[2]); }
                        catch (InvalidDataException) { damaged = true; }
                        catch (IndexOutOfRangeException) { damaged = true; }
                    });
                    if (damaged) throw Bad();
                    if (last) Array.Clear(d, fill, Math.Min(d.Length - fill, Ahead));
                    int from = 0; if (kinds == null) { from = List(d, fill); if (want[Models] == 0) throw Bad(); }
                    else if (origin > 0) from = Back;
                    int end = last ? fill : fill - Ahead; if (end > from) Search(d, origin, from, end);
                    if (last) break;
                    if (found[Models].Count >= want[Models] && found[Materials].Count >= want[Materials]) { looking = false; kept = 0; continue; }
                    int keep = Ahead + Back; Buffer.BlockCopy(d, fill - keep, d, 0, keep); origin += fill - keep; kept = keep;
                }
                zone.Place = places.ToArray(); zone.Packed = packed.ToArray(); zone.Start = starts.ToArray();
            }

            const int Back = 512;   // some things are recognised by what is this far after their start at most

            static void Fully(Stream s, byte[] b, int count) { int n = 0, r; while (n < count) { r = s.Read(b, n, count - n); if (r <= 0) throw Bad(); n += r; } }

            int List(byte[] d, int size)
            {
                long words = BitConverter.ToInt64(d, 0), count = BitConverter.ToInt64(d, 16); long q = 0x28 + 8 * words;
                if (words < 0 || count <= 0 || count > 1 << 20 || words > size / 8) throw Bad();
                for (int x = (int)q; ; x++)
                {
                    if (x + 16 * count > size || x > q + (1 << 22)) throw Bad();
                    int i = 0; while (i < 12 && i < count && Entry(d, x + 16 * i)) i++;
                    if (i < Math.Min(12, count)) continue;
                    kinds = new int[count]; for (i = 0; i < count; i++) kinds[i] = BitConverter.ToInt32(d, x + 16 * i);
                    foreach (int k in new[] { Buffers, Shapes, Models, Bases, Materials, Images, Techniques }) want[k] = kinds.Count(v => v == k);
                    zone.ListEnd = x + 16 * (int)count; zone.Base = (x - 0x15 & ~15) + 1; return zone.ListEnd;
                }
            }

            static bool Entry(byte[] d, int x)
            {
                if (d[x] == 0 && d[x + 1] == 0 && x % 2 == 0 && d[x + 8] != 255 || d[x] > 127 || d[x + 1] != 0 || BitConverter.ToInt32(d, x + 2) != 0 || d[x + 6] != 0 || d[x + 7] != 0) return false;
                int low = d[x + 8]; return low >= 254 && d[x + 9] == 255 && BitConverter.ToInt32(d, x + 10) == -1 && d[x + 14] == 255 && d[x + 15] == 255 || BitConverter.ToInt32(d, x + 12) == 0;
            }

            // Pointers to the first and last thing of each kind. The buffers that the shapes point to tell what the pointers count from.
            void Ranges()
            {
                if (least <= most)
                {
                    long first = Array.IndexOf(kinds, Buffers), a = most - 16 * (first + want[Buffers] - 1), b = least - 16 * first;
                    if (zone.Base < a) zone.Base = a; if (zone.Base > b) zone.Base = b;
                }
                foreach (int k in want.Keys) { int f = Array.IndexOf(kinds, k); low[k] = zone.Base + 16L * f; high[k] = zone.Base + 16L * (f + want[k] - 1); if (want[k] == 0) { low[k] = 1; high[k] = 0; } }
            }

            bool Points(byte[] d, int x, int kind)
            {
                long p = BitConverter.ToInt64(d, x); return p >= low[kind] && p <= high[kind] && (p - low[kind]) % 16 == 0;
            }

            static bool Minus(byte[] d, int x) { return BitConverter.ToInt64(d, x) == -1; }
            static bool Zero(byte[] d, int from, int to) { for (; from < to; from++) if (d[from] != 0) return false; return true; }

            static string Text(byte[] d, int x)
            {
                int e = x; while (e < d.Length && e < x + 250 && d[e] >= 32 && d[e] < 127) e++;
                return e < d.Length && d[e] == 0 && e > x + 1 ? Encoding.ASCII.GetString(d, x, e - x) : null;
            }

            void Add(int kind, long at, string name)
            {
                var f = found[kind]; if (f.Count > 0 && f[f.Count - 1].Key >= at) return; f.Add(new KeyValuePair<long, string>(at, name));
            }

            void Search(byte[] d, long origin, int from, int end)
            {
                Ranges();
                if (found[Buffers].Count == 0) Elsewhere(d, origin, from, end);
                for (int p = from; p < end; )
                {
                    // Once one picture is found, the others follow right after it.
                    if (picture >= 0 && picture <= origin + p) { p = Math.Max(0, (int)(picture - origin)); if (p >= end) return; if (!OnePicture(d, origin, p)) { picture = -1; pictures = levels.Count(x => x) == zone.Keys.Length / 4 && found[Images].Count > 4; if (!pictures) { found[Images].Clear(); levels.Clear(); } } else { long to = picture - origin; p = to > end ? end : (int)to; continue; } }
                    // So do the models.
                    if (model >= 0 && model <= origin + p) { p = (int)(model - origin); if (p >= end) return; if (!OneModel(d, origin, p)) { model = -1; if (found[Models].Count < want[Models]) found[Models].Clear(); } else { long to = model - origin; p = to > end ? end : (int)to; continue; } }
                    if (d[p + 7] != 255) { p += 8; continue; }
                    if (!Minus(d, p)) { p++; continue; }
                    One(d, origin, p); p++;
                }
            }

            // Buffers that are really in another zone come before all others.
            void Elsewhere(byte[] d, long origin, int from, int end)
            {
                for (int p = from; p < end && !(p > from + 72 && found[Buffers].Count == 0 && p > from + (1 << 20)); p++)
                {
                    if (!Digit(d[p + 1]) || !Digit(d[p + 32]) || d[p + 33] != 0) continue;
                    int i = 1; while (i < 33 && Digit(d[p + i])) i++; if (i < 33) continue;
                    if (d[p] != ',') break;
                    Add(Buffers, origin + p, Encoding.ASCII.GetString(d, p, 33)); sizes.Add(0); p += 71;
                }
            }

            void One(byte[] d, long origin, int p)
            {
                byte next = d[p + 8];
                // A buffer: its name of 32 digits or none, how many corners and points, how long it is.
                if (p >= 46 && d[p - 14] == 0 && d[p - 13] == 0 && (Digit(d[p - 46]) && Digit(d[p - 15]) || d[p - 46] == 0 && d[p - 15] == 0) && (Minus(d, p + 8) || Zero(d, p + 8, p + 16)))
                {
                    int i = p - 46; while (i < p - 14 && Digit(d[i])) i++;
                    if (i == p - 46 && Zero(d, i, p - 13)) { int c = BitConverter.ToInt32(d, p - 12), v = BitConverter.ToUInt16(d, p - 8); if (c > 0 && c % 3 == 0 && c < 1 << 20 && v > 0 && BitConverter.ToInt32(d, p - 4) >= 2 * c + 32 * v && BitConverter.ToInt32(d, p - 4) < 1 << 26) i = p - 14; }
                    if (i == p - 14) { int before = found[Buffers].Count; Add(Buffers, origin + p - 46, Encoding.ASCII.GetString(d, p - 46, 32)); if (found[Buffers].Count > before) sizes.Add(BitConverter.ToInt32(d, p - 4)); return; }
                }
                // Something that is really in another zone: nothing but a name that starts with a comma.
                if (next == 0 && Zero(d, p + 8, p + 48))
                {
                    int z = p + 48; while (z < p + 890 && d[z] == 0) z++;
                    int kind = z - p == 80 ? Shapes : z - p == 360 ? Materials : z - p == 888 ? Bases : 0;
                    if (z - p == 48 && d[z] == ',' && model < 0 && OneModel(d, origin, p)) return;
                    if (kind != 0 && d[z] == ',') { string n = Text(d, z); if (n != null) { Add(kind, origin + p, n); return; } }
                }
                if (!pictures && picture < 0 && next == 0 && Zero(d, p + 8, p + 40) && OnePicture(d, origin, p)) return;
                if (next == 255 && Minus(d, p + 8))
                {
                    int many = BitConverter.ToInt32(d, p + 16);
                    if (many > 0 && many <= 255)
                    {
                        string n = Text(d, p + 80);
                        for (int i = 0; n != null && i < many; i++) { int o = p + 80 + n.Length + 1 + 0x68 * i; if (o + 24 > d.Length) break; long to = BitConverter.ToInt64(d, o + 16); if (to <= 0 || to >= 1 << 28 || to % 8 != 1 || BitConverter.ToUInt16(d, o + 2) == 0) n = null; }
                        if (n != null)
                        {
                            Add(Shapes, origin + p, n);
                            for (int i = 0, o = p + 80 + n.Length + 1 + 16; i < many && o + 8 <= d.Length; i++, o += 0x68) { long to = BitConverter.ToInt64(d, o); if (to > 0 && to < 1 << 28) { least = Math.Min(least, to); most = Math.Max(most, to); } }
                            Ranges(); return;
                        }
                    }
                }
                // A shape or base whose name is written somewhere else.
                if (p >= 8 && !Minus(d, p - 8) && BitConverter.ToInt32(d, p - 4) == 0 && BitConverter.ToInt32(d, p - 8) > 0 && next > 0 && Zero(d, p + 9, p + 12))
                {
                    int i = 0, many = next; for (; i < many && Points(d, p + 72 + 16 + 0x68 * i, Buffers) && BitConverter.ToUInt16(d, p + 72 + 2 + 0x68 * i) > 0; i++) { }
                    if (i == many) { Add(Shapes, origin + p - 8, null); return; }
                }
                if (p >= 128 && BitConverter.ToUInt16(d, p + 12) > 0 && Points(d, p + 16, Shapes) && !Minus(d, p - 128) && BitConverter.ToInt32(d, p - 124) == 0 && BitConverter.ToInt32(d, p - 128) > 0) { Add(Bases, origin + p - 128, null); return; }
                if (model < 0 && found[Materials].Count > 0 && (next == 255 || Points(d, p + 8, Bases)) && OneModel(d, origin, p)) return;
                if (BitConverter.ToUInt16(d, p + 0x8C) > 0 && Points(d, p + 0x90, Shapes)) { string n = Text(d, p + 888); if (n != null) { Add(Bases, origin + p, n); return; } }
                if (Points(d, p + 184, Techniques)) { string n = Text(d, p + 360); if (n != null) { Add(Materials, origin + p, n); return; } }
                if (p >= 192 && Points(d, p - 8, Techniques))
                {
                    if (Minus(d, p - 192)) { string n = Text(d, p + 168); if (n != null) Add(Materials, origin + p - 192, n); }
                    else if (BitConverter.ToInt32(d, p - 188) == 0 && BitConverter.ToInt32(d, p - 192) > 0) Add(Materials, origin + p - 192, null);
                }
            }

            // A picture: up to four versions, their format and size. What is not in an archive follows it.
            bool OnePicture(byte[] d, long origin, int p)
            {
                bool own = Minus(d, p); if (!own && (BitConverter.ToInt32(d, p + 4) != 0 || BitConverter.ToInt32(d, p) <= 0)) return false;
                string n = own ? Text(d, p + 96) : null; if (own && n == null || found[Images].Count >= want[Images]) return false;
                bool far = own && n[0] == ','; int size = 0;
                if (!far)
                {
                    int w = BitConverter.ToUInt16(d, p + 76), h = BitConverter.ToUInt16(d, p + 78); size = BitConverter.ToInt32(d, p + 84);
                    if (d[p + 72] == 0 || d[p + 72] >= 128 || !Zero(d, p + 73, p + 76) || w < 1 || h < 1 || w > 16384 || h > 16384 || size < 0 || size > 1 << 28) return false;
                }
                else if (!Zero(d, p + 8, p + 96)) return false;
                int before = found[Images].Count; Add(Images, origin + p, n); if (found[Images].Count == before) return false;
                levels.Add(!far && BitConverter.ToInt32(d, p + 40) != 0); picture = origin + p + 96 + (n == null ? 0 : n.Length + 1) + size; return true;
            }

            // A model with a shape of its own, one made of other models, or one that is really in another zone.
            bool OneModel(byte[] d, long origin, int p)
            {
                bool own = Minus(d, p); if (!own && (BitConverter.ToInt32(d, p + 4) != 0 || BitConverter.ToInt32(d, p) <= 0)) return false;
                string n = own ? Text(d, p + 48) : null; if (own && n == null || found[Models].Count >= want[Models]) return false;
                int size = 0, parts = d[p + 0x2A], looks = d[p + 0x2B];
                if (own && n[0] == ',') { if (!Zero(d, p + 8, p + 48)) return false; }
                else if (Minus(d, p + 8)) { size = 48 * parts; if (parts == 0 || !Zero(d, p + 16, p + 32) || BitConverter.ToInt32(d, p + 0x24) != 48 + size) return false; }
                else if (Points(d, p + 8, Bases)) size = 10 * looks; else return false;
                int before = found[Models].Count; Add(Models, origin + p, n); if (found[Models].Count == before) return false;
                model = origin + p + 48 + (n == null ? 0 : n.Length + 1) + size; return true;
            }

            long picture = -1, model = -1;   // where the next one has to be
            bool pictures;                   // whether all have been seen

            static bool Digit(byte b) { return b >= '0' && b <= '9' || b >= 'a' && b <= 'f'; }
        }

    }
}
