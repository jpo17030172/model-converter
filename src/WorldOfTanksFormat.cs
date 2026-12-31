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
    // World of Tanks. The settings of each vehicle say which hull, tracks, turrets and guns belong together and where they sit, so tanks come out whole.
    // Buildings and scenery are single models, each a .visual_processed (materials, bones) with a .primitives_processed (shapes); trees are SpeedTree files.
    partial class WorldOfTanks
    {
        const int Limit = 2048;

        static readonly Dictionary<string, string> Nations = new Dictionary<string, string> { { "ussr", "USSR" }, { "usa", "USA" }, { "uk", "UK" }, { "czech", "Czechoslovakia" }, { "germany", "Germany" }, { "france", "France" }, { "china", "China" }, { "japan", "Japan" }, { "poland", "Poland" }, { "italy", "Italy" }, { "sweden", "Sweden" } };
        static readonly string[][] Kinds = { new[] { "lightTank", "Light tanks" }, new[] { "mediumTank", "Medium tanks" }, new[] { "heavyTank", "Heavy tanks" }, new[] { "AT-SPG", "Tank destroyers" }, new[] { "SPG", "Artillery" } };
        static readonly Dictionary<string, string> Groups = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { { "MilitaryEnvironment", "Military" }, { "MillitaryInstallations", "Military" }, { "GatesAndFences", "Gates and fences" }, { "Outland", "Mountains and horizon" }, { "Decor", "Decor" }, { "3D_Customization", "Tank decorations" }, { "LastStand", "Special events" }, { "Hangars", "Garage" }, { "animation", "Animated scenery" }, { "Environment", "Scenery" }, { "Railway", "Railway" }, { "Buildings", "Buildings" }, { "Characters", "People and animals" } };
        static readonly Regex Skip = new Regex(@"/havok/|/Audio/|^content/Interface|SoundObstacle|collision|_col(\.|_)|occlu|shadow|outline|naked|nude|underwear|volumetric|light_?cone|god_?ray|_glow|collider|capsule?(\.|_)|proxy_?meshes", RegexOptions.IgnoreCase);
        static readonly Regex Code = new Regex(@"^((hd|h\d+|hv\d+|NY\d+|nyh)_?)*((bld|env|mle|gaf|out|dec|rlw|rail|char|mil|Cus)_?)?(([A-Z]{2,4}|\d+)_(?=.*[A-Za-z]{3}))*");

        readonly ConcurrentDictionary<string, Node> shared = new ConcurrentDictionary<string, Node>();
        Source home;

        // ---- The list ----

        public List<ModelEntry> Scan(string root, List<Source> sources, CancellationToken cancel)
        {
            var entries = new List<ModelEntry>(); string at = Home(root); if (at == null) return entries;
            home = Source.Folder(root); sources.Add(home); Open(at, cancel); cancel.ThrowIfCancellationRequested();
            var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            Action<string, string, string, string> add = (folder, name, code, item) =>
            {
                name = name.Replace('/', '-').Replace('\\', '-').Trim(); string final = name;
                if (!used.Add(folder + "/" + final)) { final = name + " (" + code + ")"; for (int i = 2; !used.Add(folder + "/" + final); i++) final = name + " (" + code + ", " + i + ")"; }
                entries.Add(new ModelEntry { File = new VFile { Source = home, Path = item.Split('|')[1] }, Item = item, Name = final, Folder = folder });
            };
            Vehicles(add, cancel);
            foreach (var path in files.Keys.Where(k => k.EndsWith(".srt", StringComparison.OrdinalIgnoreCase) || k.EndsWith(".visual_processed", StringComparison.OrdinalIgnoreCase) && k.StartsWith("content/", StringComparison.OrdinalIgnoreCase)).OrderBy(k => k, StringComparer.OrdinalIgnoreCase))
            {
                cancel.ThrowIfCancellationRequested(); if (Skip.IsMatch(path)) continue; var bits = path.Split('/'); string file = System.IO.Path.GetFileNameWithoutExtension(path);
                if (path.EndsWith(".srt", StringComparison.OrdinalIgnoreCase))
                {
                    if (Regex.IsMatch(file, @"_lod\d", RegexOptions.IgnoreCase)) continue;
                    add("Trees and plants/" + Words(bits.Length > 2 ? bits[1] : "Other"), Words(file), bits[Math.Max(0, bits.Length - 2)], "S|" + path); continue;
                }
                if (!path.EndsWith(".visual_processed", StringComparison.OrdinalIgnoreCase) || !path.StartsWith("content/", StringComparison.OrdinalIgnoreCase)) continue;
                int fine = path.IndexOf("/lod0/", StringComparison.OrdinalIgnoreCase); if (fine < 0 || Shape(path) == null) continue;
                bool crash = path.IndexOf("/crash/", StringComparison.OrdinalIgnoreCase) >= 0; int end = Array.FindIndex(bits, b => b.Equals("normal", StringComparison.OrdinalIgnoreCase) || b.Equals("crash", StringComparison.OrdinalIgnoreCase)); if (end < 0) end = Array.FindIndex(bits, b => b.Equals("lod0", StringComparison.OrdinalIgnoreCase));
                string group; if (!Groups.TryGetValue(bits[1], out group)) group = Words(bits[1]);
                string folder = group + string.Concat(bits.Skip(2).Take(Math.Max(0, end - 2)).Select(b => "/" + Tidy(b))), code = Regex.Match(end > 1 ? bits[end - 1] : file, @"(?<=_)([A-Z]{2,4}_)?\d+(?=_)").Value;
                add(folder, Tidy(file) + (crash ? " (destroyed)" : ""), code == "" ? file : code.Replace('_', ' '), "M|" + path);
            }
            return entries;
        }

        // The shapes lie next to the materials, unless a repainted copy uses another model's shapes and says which. Null if there are none.
        string Shape(string visual)
        {
            string own = visual.Substring(0, visual.Length - ".visual_processed".Length) + ".primitives_processed"; if (files.ContainsKey(own)) return own;
            try { var v = Xml(visual); own = v == null ? "" : v.Get("primitivesName") + ".primitives_processed"; return files.ContainsKey(own) ? own : null; } catch (Exception e) { if (!Damaged(e)) throw; return null; }
        }

        static string Words(string s) { s = Regex.Replace(s.Replace('_', ' '), @"(?<=[a-z])(?=[A-Z])", " "); s = Regex.Replace(s, @"\s+", " ").Trim(); return s.Length > 1 ? char.ToUpperInvariant(s[0]) + s.Substring(1) : s; }

        static string Tidy(string s) { string left = s.Substring(Code.Match(s).Length); return Words(Regex.IsMatch(left, "[A-Za-z]{2}") ? left : s); }

        void Vehicles(Action<string, string, string, string> add, CancellationToken cancel)
        {
            var styles = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var path in files.Keys.Where(k => Regex.IsMatch(k, @"customization/styles/\w+\.xml$")).ToList())
                try { Styles(Xml(path), styles, 0); } catch (Exception e) { if (!Damaged(e)) throw; }
            var all = new List<Tuple<string, string, string, Node>>();   // settings file, nation, code name, line in the list
            foreach (var path in files.Keys.Where(k => Regex.IsMatch(k, @"(^|/)scripts/item_defs/vehicles/\w+/list\.xml$")).OrderBy(k => k.Count(c => c == '/')).ThenBy(k => k).ToList())
                try
                {
                    string dir = path.Substring(0, path.Length - 8), nation = dir.TrimEnd('/').Split('/').Last();
                    foreach (var v in Xml(path).Kids)
                    {
                        string def = dir + v.Name + ".xml"; if (!files.ContainsKey(def)) def = "scripts/item_defs/vehicles/" + nation + "/" + v.Name + ".xml";
                        if (files.ContainsKey(def) && !(" " + v.Get("tags") + " ").Contains(" observer ")) all.Add(Tuple.Create(def, nation, v.Name, v));
                    }
                }
                catch (Exception e) { if (!Damaged(e)) throw; }
            var roots = new Node[all.Count];
            Parallel.For(0, all.Count, new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = cancel }, i => { try { roots[i] = Xml(all[i].Item1); } catch (Exception e) { if (!Damaged(e)) throw; } });
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            // The game has many copies of a tank for events and training. The plainest name goes first; copies that look the same are left out.
            foreach (int i in Enumerable.Range(0, all.Count).Where(i => roots[i] != null).OrderBy(i => all[i].Item1.StartsWith("scripts/") ? 0 : 1).ThenBy(i => all[i].Item3.Length).ThenBy(i => all[i].Item3, StringComparer.Ordinal))
            {
                cancel.ThrowIfCancellationRequested();
                try
                {
                    var v = all[i]; var r = roots[i]; string name = Say(v.Item4.Get("userString")) ?? Words(Regex.Replace(v.Item3, @"^[A-Za-z]+\d+_", "")), nation, code = Regex.Match(v.Item3, @"^[A-Za-z]+\d+").Value; if (code == "") code = v.Item3;
                    if (!Nations.TryGetValue(v.Item2, out nation)) nation = Words(v.Item2);
                    var tags = v.Item4.Get("tags").Split(' '); var kind = Kinds.FirstOrDefault(k => tags.Contains(k[0])); string folder = nation + "/" + (kind == null ? "Other" : kind[1]);
                    var towers = r["turrets0"] == null ? new List<Node>() : r["turrets0"].Kids; var titles = new HashSet<string>();
                    for (int t = towers.Count - 1; t >= 0; t--)
                    {
                        var guns = towers[t]["guns"] == null ? new List<Node>() : towers[t]["guns"].Kids;
                        for (int g = guns.Count - 1; g >= 0; g--)
                        {
                            bool best = t == towers.Count - 1 && g == guns.Count - 1; string item = v.Item1 + "|" + t + "|" + g + "|", look = Look(r, t, g, "", false);
                            if (look == null || !seen.Add(look)) continue;
                            string title = name;
                            if (!best)
                            {
                                string gun = Say(guns[g].Get("userString") != "" ? guns[g].Get("userString") : Component(v.Item1, guns[g].Name)) ?? Words(guns[g].Name); title = name + ", " + gun;
                                if (!titles.Add(title)) { string tower = Say(towers[t].Get("userString")); title += tower == null ? "" : ", turret " + tower; }
                            }
                            add("Tanks/" + folder, title, code, "T|" + item + "|");
                        }
                    }
                    if (towers.Count == 0) continue; int gl = towers[towers.Count - 1]["guns"] == null ? -1 : towers[towers.Count - 1]["guns"].Kids.Count - 1; if (gl < 0) continue;
                    string top = v.Item1 + "|" + (towers.Count - 1) + "|" + gl + "|";
                    foreach (var set in Sets(r))
                    {
                        string look = Look(r, towers.Count - 1, gl, set, false), style; if (look == null || !seen.Add(look)) continue;
                        if (!styles.TryGetValue(set, out style)) style = "3D style"; add("Tanks in 3D styles/" + folder, name + ", " + style, set, "T|" + top + set + "|");
                    }
                    string wreck = Look(r, towers.Count - 1, gl, "", true); if (wreck != null && seen.Add(wreck)) add("Wrecks/" + folder, name + " (destroyed)", code, "T|" + top + "|d");
                }
                catch (Exception e) { if (!Damaged(e)) throw; }
            }
        }

        string Component(string def, string gun)
        {
            string file = def.Substring(0, def.LastIndexOf('/')) + "/components/guns.xml";
            var book = shared.GetOrAdd(file, f => { try { return Xml(f) ?? new Node(); } catch (Exception e) { if (!Damaged(e)) throw; return new Node(); } });
            var line = book.Down("shared", gun); return line == null ? "" : line.Get("userString");
        }

        // Which name goes with which set of models.
        void Styles(Node n, Dictionary<string, string> to, int depth)
        {
            if (n == null || depth > 8) return; string set = n.Get("modelsSet"), text = n.Get("userString"), say; if (set != "" && text != "" && !to.ContainsKey(set) && (say = Say(text)) != null) to[set] = say;
            foreach (var k in n.Kids) if (k.Kids.Count > 0) Styles(k, to, depth + 1);
        }

        static IEnumerable<string> Sets(Node r)
        {
            var sets = r.Down("hull", "models", "sets"); return sets == null ? new string[0] : sets.Kids.Select(k => k.Name).Distinct().ToArray();
        }

        class Bit { public string File; public Vector3D At; }

        static string Model(Node part, string set, bool wreck)
        {
            var m = part == null ? null : part["models"]; if (m == null) return null; if (set != "" && m.Down("sets", set) != null) m = m.Down("sets", set); string file = m.Get(wreck ? "destroyed" : "undamaged"); return file == "" ? null : file;
        }

        static Vector3D Spot(Node n) { var v = n == null ? new double[0] : n.Row(); return v.Length < 3 ? new Vector3D() : new Vector3D(v[0], v[1], v[2]); }

        // The pieces of a whole tank. The last tracks in the list are the best ones.
        static List<Bit> Pieces(Node r, int turret, int gun, string set, bool wreck)
        {
            var bits = new List<Bit>(); var chassis = r["chassis"] == null ? null : r["chassis"].Kids.LastOrDefault(); var hull = r["hull"]; if (chassis == null || hull == null) return bits;
            string file = Model(chassis, set, wreck); if (file != null) bits.Add(new Bit { File = file });
            var up = Spot(chassis["hullPosition"]); file = Model(hull, set, wreck); if (file != null) bits.Add(new Bit { File = file, At = up });
            var spots = hull["turretPositions"] == null ? new List<Node>() : hull["turretPositions"].Kids;
            for (int i = 0; i < Math.Max(1, spots.Count); i++)
            {
                var towers = r["turrets" + i]; if (towers == null || towers.Kids.Count == 0) break; var tower = i == 0 && turret < towers.Kids.Count ? towers.Kids[turret] : towers.Kids[towers.Kids.Count - 1];
                var at = up + (i < spots.Count ? Spot(spots[i]) : new Vector3D()); file = Model(tower, set, wreck); if (file != null) bits.Add(new Bit { File = file, At = at });
                var guns = tower["guns"]; if (guns == null || guns.Kids.Count == 0) continue; var weapon = i == 0 && gun < guns.Kids.Count ? guns.Kids[gun] : guns.Kids[guns.Kids.Count - 1];
                file = Model(weapon, set, wreck); if (file != null) bits.Add(new Bit { File = file, At = at + Spot(weapon["gunPosition"] ?? tower["gunPosition"]) });
            }
            return bits;
        }

        string Look(Node r, int turret, int gun, string set, bool wreck)
        {
            var bits = Pieces(r, turret, gun, set, wreck); return bits.Count < 2 || !bits.Any(b => files.ContainsKey(Visual(b.File))) ? null : string.Join(";", bits.Select(b => b.File));
        }

        static string Visual(string model) { return (model.EndsWith(".model", StringComparison.OrdinalIgnoreCase) ? model.Substring(0, model.Length - 6) : model) + ".visual_processed"; }

        // ---- Opening ----

        class Work { public ModelData Model = new ModelData(); public readonly Dictionary<string, Part> Parts = new Dictionary<string, Part>(); public int Broken; public readonly List<Batch> Mixed = new List<Batch>(); }

        // Faces that share one mixed material, however many pieces they come from.
        class Batch { public string Key; public Material Material; public readonly List<Point3D> Points = new List<Point3D>(); public readonly List<Vector3D> Normals = new List<Vector3D>(); public readonly List<Point> Uvs = new List<Point>(), Cover = new List<Point>(); public readonly List<int> Faces = new List<int>(); }

        public ModelData Load(ModelEntry entry)
        {
            var item = entry.Item.Split('|'); var work = new Work();
            try
            {
                if (item[0] == "S") Plant(work, item[1]);
                else if (item[0] == "M") Add(work, item[1], new Vector3D(), true);
                else
                {
                    var root = Xml(item[1]); if (root == null) throw Bad();
                    foreach (var b in Pieces(root, int.Parse(item[2]), int.Parse(item[3]), item[4], item[5] == "d"))
                        try { Add(work, Visual(b.File), b.At, false); } catch (Exception e) { if (!Damaged(e)) throw; work.Broken++; }
                }
            }
            catch (ModelException) { throw; }
            catch (Exception e) { if (!Damaged(e)) throw; throw Bad(); }
            foreach (var b in work.Mixed) Tiled(work, b.Material, b.Points.ToArray(), b.Normals.ToArray(), b.Uvs.ToArray(), b.Cover.ToArray(), b.Faces.ToArray());
            var model = work.Model; model.Missing = work.Broken; model.Parts.RemoveAll(p => p.Faces.Count == 0);
            if (model.FaceCount == 0) throw new ModelException(work.Broken > 0 ? "This model's file is damaged, or is a kind that Model Converter doesn't know." : "There is nothing to show in this one: the game only uses it for effects, shadows or bumping into.");
            return model;
        }

        class Material { public string Name, Shader; public readonly Dictionary<string, Node> Set = new Dictionary<string, Node>();
            public string Text(string k) { Node n; return Set.TryGetValue(k, out n) ? n.Text : ""; }
            public double[] Row(string k) { Node n; return Set.TryGetValue(k, out n) ? n.Row() : new double[0]; } }

        static void Bones(Node n, Matrix3D parent, Dictionary<string, Matrix3D> to, int depth)
        {
            if (depth > 60) return; var t = n["transform"] == null ? new double[0] : n["transform"].Row(); var m = t.Length < 12 ? parent : new Matrix3D(t[0], t[1], t[2], 0, t[3], t[4], t[5], 0, t[6], t[7], t[8], 0, t[9], t[10], t[11], 1) * parent;
            to[n.Get("identifier")] = m; foreach (var k in n.Kids) if (k.Name == "node") Bones(k, m, to, depth + 1);
        }

        void Add(Work work, string visual, Vector3D at, bool single)
        {
            var v = Xml(visual); string shape = Shape(visual); var d = shape == null ? null : Read(shape); if (v == null || d == null) throw Bad();
            var sections = Sections(d); var bones = new Dictionary<string, Matrix3D>(); foreach (var n in v.Kids) if (n.Name == "node") Bones(n, Matrix3D.Identity, bones, 0);
            foreach (var set in v.Kids.Where(k => k.Name == "renderSet"))
            {
                var places = set.Kids.Where(k => k.Name == "node").Select(k => { Matrix3D m; return bones.TryGetValue(k.Text, out m) ? m : Matrix3D.Identity; }).ToArray(); bool skinned = set.Get("treatAsWorldSpaceObject") == "true";
                foreach (var g in set.Kids.Where(k => k.Name == "geometry"))
                    try { Geometry(work, d, sections, g, places, skinned, at); } catch (Exception e) { if (!Damaged(e)) throw; work.Broken++; }
            }
        }

        // The table at the end: size and name of each section. They follow each other from byte 4.
        static Dictionary<string, int[]> Sections(byte[] d)
        {
            var found = new Dictionary<string, int[]>(); int n = BitConverter.ToInt32(d, d.Length - 4), p = d.Length - 4 - n, at = 4; if (n < 0 || p < 4) throw Bad();
            while (p + 24 <= d.Length - 4)
            {
                int size = BitConverter.ToInt32(d, p), name = BitConverter.ToInt32(d, p + 20); if (size < 0 || name < 0 || name > 1000 || p + 24 + name > d.Length || at + (long)size > d.Length) throw Bad();
                found[Encoding.UTF8.GetString(d, p + 24, name)] = new[] { at, size }; at += (size + 3) & ~3; p += 24 + ((name + 3) & ~3);
            }
            return found;
        }

        void Geometry(Work work, byte[] d, Dictionary<string, int[]> sections, Node g, Matrix3D[] places, bool skinned, Vector3D at)
        {
            int[] vs, fs, us = null; if (!sections.TryGetValue(g.Get("vertices"), out vs) || !sections.TryGetValue(g.Get("primitive"), out fs)) throw Bad();
            string head = Encoding.ASCII.GetString(d, vs[0], 64).Split('\0')[0]; int q = vs[0] + 64, stride; if (head.StartsWith("BPVT")) { head = Encoding.ASCII.GetString(d, vs[0] + 68, 64).Split('\0')[0]; q = vs[0] + 132; }
            int count = BitConverter.ToInt32(d, q); q += 4; var kind = Regex.Match(head, @"^set3/xyznuv(iiiww|i)?(tb)?pc$"); if (!kind.Success) throw Bad(); string joints = kind.Groups[1].Value; stride = 24 + (joints == "iiiww" ? 8 : joints == "i" ? 4 : 0) + (kind.Groups[2].Success ? 8 : 0);
            if (count < 0 || q + (long)count * stride > vs[0] + vs[1]) throw Bad();
            var stream = g.Kids.FirstOrDefault(k => k.Name == "stream" && k.Text.EndsWith("uv2")); if (stream != null) sections.TryGetValue(stream.Text, out us); int uv2 = us == null ? 0 : us[0] + (Encoding.ASCII.GetString(d, us[0], 4) == "BPVS" ? 136 : 0); if (us != null && uv2 + 8L * count > us[0] + us[1]) us = null;
            var lost = new bool[count]; var points = new Point3D[count]; var normals = new Vector3D[count]; var uvs = new Point[count]; var second = us == null ? null : new Point[count];
            for (int i = 0; i < count; i++)
            {
                int o = q + i * stride; var p = new Point3D(BitConverter.ToSingle(d, o), BitConverter.ToSingle(d, o + 4), BitConverter.ToSingle(d, o + 8)); var n = new Vector3D((d[o + 12] - 127) / 127.0, (d[o + 13] - 127) / 127.0, (d[o + 14] - 127) / 127.0);
                if (joints == "iiiww" && places.Length > 0)
                {
                    var to = new Vector3D(); var turned = new Vector3D(); double sum = 0;
                    for (int k = 0; k < 3; k++) { double w = d[o + 28 + k] / 255.0; if (w == 0) continue; var m = places[Math.Min(places.Length - 1, d[o + 24 + k] / 3)]; to += w * (Vector3D)m.Transform(p); turned += w * m.Transform(n); sum += w; }
                    if (sum > 0) { p = (Point3D)(to / sum); n = turned; }
                }
                else if (places.Length > 0) { var m = places[joints == "i" ? Math.Min(places.Length - 1, d[o + 24] / 3) : 0]; p = m.Transform(p); n = m.Transform(n); }
                if (n.LengthSquared > 1e-9) n.Normalize(); if (!(Math.Abs(p.X) + Math.Abs(p.Y) + Math.Abs(p.Z) < 1e6)) { lost[i] = true; p = new Point3D(); }   // a few of the game's own points are broken; their faces are left out
                points[i] = new Point3D(p.X + at.X, p.Y + at.Y, -p.Z - at.Z); normals[i] = new Vector3D(n.X, n.Y, -n.Z);   // the game is left-handed
                uvs[i] = new Point(Sane(BitConverter.ToSingle(d, o + 16)), Sane(BitConverter.ToSingle(d, o + 20))); if (us != null) second[i] = new Point(Sane(BitConverter.ToSingle(d, uv2 + 8 * i)), Sane(BitConverter.ToSingle(d, uv2 + 8 * i + 4)));
            }
            int wide = Encoding.ASCII.GetString(d, fs[0], 64).Split('\0')[0] == "list32" ? 4 : 2, corners = BitConverter.ToInt32(d, fs[0] + 64), groups = BitConverter.ToInt32(d, fs[0] + 68), f = fs[0] + 72; long table = f + (long)corners * wide; if (corners < 0 || groups < 0 || table + 16L * groups > fs[0] + fs[1]) throw Bad();
            var materials = new List<KeyValuePair<int, Material>>();
            foreach (var pg in g.Kids.Where(k => k.Name == "primitiveGroup"))
            {
                int number; var m = pg["material"]; if (m == null || !int.TryParse(pg.Text == "" ? "0" : pg.Text, out number)) continue; var made = new Material { Name = m.Get("identifier"), Shader = System.IO.Path.GetFileNameWithoutExtension(m.Get("fx")) };
                foreach (var p in m.Kids) if (p.Name == "property" && p.Kids.Count > 0) made.Set[p.Text] = p.Kids[0]; materials.Add(new KeyValuePair<int, Material>(number, made));
            }
            // A model that can be destroyed has its ruins too (d_). Shapes to bump into have no shader.
            bool whole = materials.Any(m => m.Value.Name.StartsWith("n_") && m.Value.Shader != "");
            foreach (var pair in materials)
            {
                var m = pair.Value; if (pair.Key < 0 || pair.Key >= groups || m.Shader == "" || whole && m.Name.StartsWith("d_") || Regex.IsMatch(m.Shader, @"^(glow|volumetric|vector_animation|shadow|distortion)|god_?ray|flare", RegexOptions.IgnoreCase)) continue;
                int e = (int)table + 16 * pair.Key, start = BitConverter.ToInt32(d, e), faces = BitConverter.ToInt32(d, e + 4); if (start < 0 || faces < 0 || start + 3L * faces > corners) throw Bad();
                var list = new int[3 * faces];
                for (int i = 0; i < list.Length; i++) { int c = wide == 2 ? BitConverter.ToUInt16(d, f + 2 * (start + i)) : BitConverter.ToInt32(d, f + 4 * (start + i)); if (c < 0 || c >= count) throw Bad(); list[i] = c; }
                if (list.Any(c => lost[c])) list = Enumerable.Range(0, list.Length / 3).Where(i => !lost[list[3 * i]] && !lost[list[3 * i + 1]] && !lost[list[3 * i + 2]]).SelectMany(i => new[] { list[3 * i], list[3 * i + 1], list[3 * i + 2] }).ToArray();
                Outward(points, normals, list);
                Paint(work, m, points, normals, uvs, second, list);
            }
        }

        static double Sane(float v) { return float.IsNaN(v) || Math.Abs(v) > 1e5 ? 0 : v; }

        // ---- Materials ----

        void Paint(Work work, Material m, Point3D[] points, Vector3D[] normals, Point[] uvs, Point[] second, int[] list)
        {
            if (m.Shader.Contains("tiled") || m.Shader == "VAT") 
            {
                string same = m.Shader + string.Concat(m.Set.OrderBy(x => x.Key, StringComparer.Ordinal).Select(x => "|" + x.Key + "=" + x.Value.Text)); var batch = work.Mixed.FirstOrDefault(b => b.Key == same); if (batch == null) work.Mixed.Add(batch = new Batch { Key = same, Material = m });
                var at = new Dictionary<int, int>(); foreach (int c in list) { int n; if (!at.TryGetValue(c, out n)) { at[c] = n = batch.Points.Count; batch.Points.Add(points[c]); batch.Normals.Add(normals[c]); batch.Uvs.Add(uvs[c]); batch.Cover.Add((second ?? uvs)[c]); } batch.Faces.Add(n); }
                return;
            }
            string picture = new[] { "diffuseMap", "g_albedoMap", "emissionMap", "emissiveTexture", "diffuseTex", "albedoMap" }.Select(m.Text).FirstOrDefault(t => t != ""); bool glass = m.Shader.Contains("glass");
            bool see = m.Text("alphaTestEnable") == "true" || m.Shader.Contains("decal") || m.Shader.Contains("fade") || m.Shader.Contains("emissive");
            string key = m.Shader + "|" + picture + "|" + see; Part part;
            if (!work.Parts.TryGetValue(key, out part))
            {
                part = Start(work, key, m.Name); var made = glass || picture == null ? null : Picture(picture, Limit);
                if (glass) { part.Color = Color.FromArgb(0x5A, 0xBC, 0xCB, 0xCE); part.Transparent = true; }
                else if (made != null) { if (!see) Solid(made); part.Image = Images.Make(made.Width, made.Height, made.Pixels); part.ImageName = System.IO.Path.GetFileNameWithoutExtension(picture); part.Transparent = see && Images.HasTransparency(part.Image); }
                else part.Color = Color.FromRgb(0xA4, 0xA6, 0x9E);
            }
            Put(part, points, normals, uvs, list);
        }

        static Part Start(Work work, string key, string name)
        {
            string material = Regex.Replace(name == "" ? "material" : name, "^[nd]_", ""); if (work.Model.Parts.Any(p => p.Material == material)) { int i = 2; while (work.Model.Parts.Any(p => p.Material == material + "_" + i)) i++; material += "_" + i; }
            var part = new Part { Material = material }; work.Parts[key] = part; work.Model.Parts.Add(part); return part;
        }

        static void Put(Part part, Point3D[] points, Vector3D[] normals, Point[] uvs, IList<int> list)
        {
            var at = new Dictionary<int, int>();
            for (int i = 0; i + 2 < list.Count; i += 3)
            {
                var face = new int[3]; if (points[list[i]] == points[list[i + 1]] || points[list[i]] == points[list[i + 2]] || points[list[i + 1]] == points[list[i + 2]]) continue;
                for (int k = 0; k < 3; k++) { int c = list[i + k], n; if (!at.TryGetValue(c, out n)) { at[c] = n = part.Points.Count; part.Points.Add(points[c]); part.Normals.Add(normals[c]); part.Uvs.Add(uvs[c]); } face[k] = n; }
                part.Faces.Add(face);
            }
        }

        static void Solid(Picture p) { for (int i = 3; i < p.Pixels.Length; i += 4) p.Pixels[i] = 255; }

        // The sharper copy, where the high-quality pictures are installed, has "_hd" at the end of its name.
        Picture Picture(string path, int limit)
        {
            int dot = path.LastIndexOf('.'); string stem = dot < 0 ? path : path.Substring(0, dot);
            foreach (var name in new[] { stem + "_hd.dds", stem + ".dds", path, stem + ".png" })
            {
                if (!files.ContainsKey(name)) continue;
                try
                {
                    var d = Read(name); if (Dds.Is(d, 0, d.Length)) { var made = Dds.Read(d, 0, d.Length, limit); if (made != null) return made; continue; }
                    var image = Images.Load(d); return new Picture { Width = image.PixelWidth, Height = image.PixelHeight, Pixels = Images.Pixels(image) };
                }
                catch (Exception e) { if (!Damaged(e)) throw; }
            }
            return null;
        }

        class Tile
        {
            public readonly List<Picture> Sizes = new List<Picture>(); public double R = 1, G = 1, B = 1;
            // u and v count whole tiles; "level" picks a smaller copy when many of its points fall into one.
            public void Add(double u, double v, int level, double weight, ref double b, ref double g, ref double r)
            {
                var p = Sizes[Math.Min(level, Sizes.Count - 1)]; double x = (u - Math.Floor(u)) * p.Width - .5, y = (v - Math.Floor(v)) * p.Height - .5; int x0 = (int)Math.Floor(x), y0 = (int)Math.Floor(y); double fx = x - x0, fy = y - y0;
                int xa = (x0 + p.Width) % p.Width, xb = (x0 + 1) % p.Width, ya = (y0 + p.Height) % p.Height * p.Width, yb = (y0 + 1) % p.Height * p.Width; int i = 4 * (ya + xa), j = 4 * (ya + xb), k = 4 * (yb + xa), l = 4 * (yb + xb); double wi = (1 - fx) * (1 - fy) * weight, wj = fx * (1 - fy) * weight, wk = (1 - fx) * fy * weight, wl = fx * fy * weight; var c = p.Pixels;
                b += B * (c[i] * wi + c[j] * wj + c[k] * wk + c[l] * wl); g += G * (c[i + 1] * wi + c[j + 1] * wj + c[k + 1] * wk + c[l + 1] * wl); r += R * (c[i + 2] * wi + c[j + 2] * wj + c[k + 2] * wk + c[l + 2] * wl);
            }
        }

        Tile MakeTile(Picture p, double[] tint)
        {
            var t = new Tile(); if (p == null) p = new Picture { Width = 1, Height = 1, Pixels = new byte[] { 150, 155, 158, 255 } }; if (tint.Length >= 3) { t.R = tint[0]; t.G = tint[1]; t.B = tint[2]; }
            t.Sizes.Add(p); while (p.Width > 4 && p.Height > 4) t.Sizes.Add(p = p.Halve()); return t;
        }

        // Walls and rocks mix three repeating pictures; a mask over the whole model says how much of each. The mix is painted into one picture that follows the mask.
        void Tiled(Work work, Material m, Point3D[] points, Vector3D[] normals, Point[] uvs, Point[] second, int[] list)
        {
            var tiles = new Tile[3]; var scale = m.Row("g_tileUVScale"); double su = scale.Length > 1 && scale[0] > 0 && m.Shader.Contains("global") ? scale[0] : 1, sv = scale.Length > 1 && scale[1] > 0 && m.Shader.Contains("global") ? scale[1] : 1; Picture mask;
            if (m.Text("atlasAlbedoHeight") != "")
            {
                var sheet = Picture(m.Text("atlasAlbedoHeight"), 8192); var grid = m.Row("g_atlasSizes"); var which = m.Row("g_atlasIndexes"); mask = Picture(m.Text("atlasBlend"), 2048);
                for (int i = 0; i < 3; i++) tiles[i] = MakeTile(sheet == null || grid.Length < 2 || which.Length < 3 ? null : Cell(sheet, Math.Max(1, (int)grid[0]), Math.Max(1, (int)grid[1]), (int)which[i]), m.Row("g_tile" + i + "Tint"));
            }
            else
            {
                mask = Picture(m.Text("blendMask"), 2048); if (tiles.All(t => t == null)) for (int i = 0; i < 3; i++) tiles[i] = MakeTile(Picture(m.Text("albedoHeightTile" + i), 1024), m.Row("g_tile" + i + "Tint"));
            }
            var cover = second ?? uvs; if (list.Length == 0) return; double x0 = 1e9, y0 = 1e9, x1 = -1e9, y1 = -1e9, small = 0, large = 0; foreach (int c in list) { var p = cover[c]; x0 = Math.Min(x0, p.X); y0 = Math.Min(y0, p.Y); x1 = Math.Max(x1, p.X); y1 = Math.Max(y1, p.Y); }
            Func<Point[], int, double> area = (a, i) => Math.Abs((a[list[i + 1]].X - a[list[i]].X) * (a[list[i + 2]].Y - a[list[i]].Y) - (a[list[i + 2]].X - a[list[i]].X) * (a[list[i + 1]].Y - a[list[i]].Y));
            for (int i = 0; i < list.Length; i += 3) { small += area(cover, i); large += area(uvs, i) * su * sv; }
            double span = Math.Max(1e-4, Math.Max(x1 - x0, y1 - y0));
            if (span > 2.5 || small < 1e-9)   // the mask itself repeats: give each face the picture there is most of
            {
                for (int t = 0; t < 3; t++)
                {
                    var some = new List<int>(); for (int i = 0; i < list.Length; i += 3) { var w = Mix(mask, (cover[list[i]].X + cover[list[i + 1]].X + cover[list[i + 2]].X) / 3, (cover[list[i]].Y + cover[list[i + 1]].Y + cover[list[i + 2]].Y) / 3); int most = w[1] > w[0] ? w[2] > w[1] ? 2 : 1 : w[2] > w[0] ? 2 : 0; if (most == t) { some.Add(list[i]); some.Add(list[i + 1]); some.Add(list[i + 2]); } }
                    if (some.Count == 0) continue; var p = tiles[t].Sizes[0]; string same = "tile|" + m.Text("albedoHeightTile" + t) + "|" + tiles[t].R + "|" + tiles[t].G + "|" + tiles[t].B; Part one;
                    if (!work.Parts.TryGetValue(same, out one)) { one = Start(work, same, m.Name); var x = new byte[p.Pixels.Length]; for (int i = 0; i < x.Length; i += 4) { x[i] = (byte)Math.Min(255, p.Pixels[i] * tiles[t].B); x[i + 1] = (byte)Math.Min(255, p.Pixels[i + 1] * tiles[t].G); x[i + 2] = (byte)Math.Min(255, p.Pixels[i + 2] * tiles[t].R); x[i + 3] = 255; } one.Image = Images.Make(p.Width, p.Height, x); one.ImageName = System.IO.Path.GetFileNameWithoutExtension(m.Text("albedoHeightTile" + t)); }
                    Put(one, points, normals, uvs, some);
                }
                return;
            }
            double want = Math.Sqrt(large / small) * tiles.Max(t => t.Sizes[0].Width), per = want * span > Limit ? Limit / span : want; per = Math.Max(per, 64 / span);
            int wide = Math.Max(4, Math.Min(Limit, (int)Math.Ceiling((x1 - x0) * per) + 4)), high = Math.Max(4, Math.Min(Limit, (int)Math.Ceiling((y1 - y0) * per) + 4)), level = Math.Max(0, (int)Math.Round(Math.Log(Math.Max(1, want / per), 2)));
            var pixels = new byte[4 * wide * high]; double px = (wide - 4) / Math.Max(1e-9, x1 - x0), py = (high - 4) / Math.Max(1e-9, y1 - y0);
            var moved = new Point[cover.Length]; foreach (int c in list) moved[c] = new Point((cover[c].X - x0) * px + 2, (cover[c].Y - y0) * py + 2);
            // Bands of rows, so that two threads never paint the same point.
            int bands = Math.Max(1, high / 32);
            Parallel.For(0, bands, new ParallelOptions { MaxDegreeOfParallelism = 8 }, band =>
            {
                var w = new double[3]; int from = (int)((long)high * band / bands), to = (int)((long)high * (band + 1) / bands);
                for (int i = 0; i < list.Length; i += 3)
                {
                    Point a = moved[list[i]], b = moved[list[i + 1]], c = moved[list[i + 2]]; double turn = (b.X - a.X) * (c.Y - a.Y) - (c.X - a.X) * (b.Y - a.Y); if (Math.Abs(turn) < 1e-9) continue;
                    int top = Math.Max(from, (int)Math.Floor(Math.Min(a.Y, Math.Min(b.Y, c.Y)) - 1)), low = Math.Min(to - 1, (int)Math.Ceiling(Math.Max(a.Y, Math.Max(b.Y, c.Y)) + 1)), left = Math.Max(0, (int)Math.Floor(Math.Min(a.X, Math.Min(b.X, c.X)) - 1)), side = Math.Min(wide - 1, (int)Math.Ceiling(Math.Max(a.X, Math.Max(b.X, c.X)) + 1));
                    double ea = (c - b).Length / Math.Abs(turn), eb = (a - c).Length / Math.Abs(turn), ec = (b - a).Length / Math.Abs(turn);   // one point outside the edge still counts
                    Point ta = uvs[list[i]], tb = uvs[list[i + 1]], tc = uvs[list[i + 2]];
                    for (int y = top; y <= low; y++)
                        for (int x = left; x <= side; x++)
                        {
                            double X = x + .5, Y = y + .5, wa = ((b.X - X) * (c.Y - Y) - (c.X - X) * (b.Y - Y)) / turn, wb = ((c.X - X) * (a.Y - Y) - (a.X - X) * (c.Y - Y)) / turn, wc = 1 - wa - wb; if (wa < -ea || wb < -eb || wc < -ec) continue;
                            bool inside = wa >= 0 && wb >= 0 && wc >= 0; int o = 4 * (y * wide + x); if (pixels[o + 3] == 255 || !inside && pixels[o + 3] != 0) continue;   // painted already
                            double u = (wa * ta.X + wb * tb.X + wc * tc.X) * su, v = (wa * ta.Y + wb * tb.Y + wc * tc.Y) * sv, mu = (X - 2) / px + x0, mv = (Y - 2) / py + y0, B = 0, G = 0, R = 0; Mix(mask, mu, mv, w);
                            for (int t = 0; t < 3; t++) if (w[t] > .004) tiles[t].Add(u, v, level, w[t], ref B, ref G, ref R);
                            pixels[o] = (byte)Math.Min(255, B); pixels[o + 1] = (byte)Math.Min(255, G); pixels[o + 2] = (byte)Math.Min(255, R); pixels[o + 3] = (byte)(inside ? 255 : 254);
                        }
                }
            });
            for (int i = 0; i < pixels.Length; i += 4) if (pixels[i + 3] == 0) { pixels[i] = 110; pixels[i + 1] = 116; pixels[i + 2] = 118; pixels[i + 3] = 255; } else pixels[i + 3] = 255;
            var part = Start(work, "mix" + work.Parts.Count, m.Name); part.Image = Images.Make(wide, high, pixels); part.ImageName = System.IO.Path.GetFileNameWithoutExtension(m.Text("atlasBlend") != "" ? m.Text("atlasBlend") : m.Text("blendMask")).Replace("_blend", "") + "_mix";
            var laid = new Point[moved.Length]; foreach (int c in list) laid[c] = new Point(moved[c].X / wide, moved[c].Y / high); Put(part, points, normals, laid, list);
        }

        static Picture Cell(Picture p, int across, int down, int which)
        {
            int w = p.Width / across, h = p.Height / down, x = which % across, y = which / across; if (w < 1 || h < 1 || which < 0 || y >= down) return null; var made = new Picture { Width = w, Height = h, Pixels = new byte[4 * w * h] };
            for (int i = 0; i < h; i++) Buffer.BlockCopy(p.Pixels, 4 * ((y * h + i) * p.Width + x * w), made.Pixels, 4 * i * w, 4 * w); return made;
        }

        static void Sample(Picture p, double u, double v, ref double b, ref double g, ref double r)
        {
            double x = (u - Math.Floor(u)) * p.Width - .5, y = (v - Math.Floor(v)) * p.Height - .5; int x0 = (int)Math.Floor(x), y0 = (int)Math.Floor(y); double fx = x - x0, fy = y - y0;
            for (int k = 0; k < 4; k++) { int i = 4 * ((y0 + k / 2 + p.Height) % p.Height * p.Width + (x0 + k % 2 + p.Width) % p.Width); double w = (k % 2 == 0 ? 1 - fx : fx) * (k < 2 ? 1 - fy : fy); b += p.Pixels[i] * w; g += p.Pixels[i + 1] * w; r += p.Pixels[i + 2] * w; }
        }

        static double[] Mix(Picture mask, double u, double v, double[] w = null)
        {
            if (w == null) w = new double[3]; w[0] = 1; w[1] = w[2] = 0; if (mask == null) return w; double b = 0, g = 0, r = 0; Sample(mask, u, v, ref b, ref g, ref r); double sum = r + g + b; if (sum >= 3) { w[0] = r / sum; w[1] = g / sum; w[2] = b / sum; } return w;
        }

        // ---- Trees ----

        // SpeedTree 6. After the names come the materials, each 680 bytes and one more for the flat far-away tree, then the versions from fine to coarse.
        // Every material says itself how its points are stored: groups of a number type, four meanings, which part of each (x, y, z) and where.
        void Plant(Work work, string path)
        {
            const int Table = 1420, State = 680; var d = Read(path); if (d == null || d.Length < 3000 || Encoding.ASCII.GetString(d, 0, 10) != "SRT 06.0.0") throw Bad(); string dir = path.Substring(0, path.LastIndexOf('/') + 1); int system = d[17];   // which way is up
            int count = BitConverter.ToInt32(d, Table); if (count < 1 || count > 1000) throw Bad(); var names = new string[count]; int p = Table + 4 + 8 * count;
            for (int i = 0; i < count; i++) { int n = BitConverter.ToInt32(d, Table + 8 + 8 * i); if (n < 0 || n > d.Length - p) throw Bad(); names[i] = Encoding.UTF8.GetString(d, p, n).Split('\0')[0]; p += n; }
            int first = -1; for (int i = p; i + 700 < d.Length && first < 0; i++) if (d[i] == 0 && d[i + 1] == 0 && d[i + 2] == 0 && d[i + 4] == 0 && d[i + 5] == 1 && d[i + 6] == 2 && d[i + 7] == 0 && d[i + 8] == 0 && (d[i - 1] == 1 && d[i + 9] == 2 && d[i + 10] == 4 && d[i + 11] == 6 || d[i - 1] == 0 && d[i + 9] == 4 && d[i + 10] == 8 && d[i + 11] == 12)) first = i - 207;
            if (first < p) throw Bad(); int states = BitConverter.ToInt32(d, first - 16); if (states < 1 || states > 2000) throw Bad(); int sets = 1 + (BitConverter.ToInt32(d, first - 12) != 0 ? 1 : 0) + (BitConverter.ToInt32(d, first - 8) != 0 ? 1 : 0);
            p = first + State * (states + 1) * sets; int versions = BitConverter.ToInt32(d, p); p += 4; if (versions < 1 || versions > 100) throw Bad(); int draws = 0, wanted = BitConverter.ToInt32(d, p); for (int i = 0; i < versions; i++) draws += Math.Max(0, BitConverter.ToInt32(d, p + 24 * i));
            p += 24 * versions; if (draws > 5000) throw Bad(); int data = p + 40 * draws;
            for (int i = 0; i < Math.Min(wanted, draws); i++)
            {
                int q = p + 40 * i, state = BitConverter.ToInt32(d, q + 8), count2 = BitConverter.ToInt32(d, q + 12), corners = BitConverter.ToInt32(d, q + 24), wide = d[q + 28] != 0 ? 4 : 2; if (state < 0 || state >= states || count2 < 0 || corners < 0) throw Bad();
                int at = first + State * state, stride = d[at + 663], number = BitConverter.ToInt32(d, at), start = data; long faces = data + (long)count2 * stride, next = faces + (corners * (long)wide + 3) / 4 * 4; if (stride < 12 || next > d.Length) throw Bad(); data = (int)next;
                string picture = number > 0 && number < count ? names[number] : ""; if (picture == "" || corners < 3) continue;   // without a picture it is only for bumping into
                Func<int, int, int[]> find = (meaning, part) => { for (int k = 0; k < 16; k++) { int g = at + 206 + 14 * k; for (int c = 0; c < 4; c++) if (d[g] <= 2 && d[g + 1 + c] == meaning && d[g + 5 + c] == part) return new int[] { d[g], d[g + 9 + c] }; } return null; };
                Func<int[], int, double> get = (where, v) => { if (where == null) return 0; int o = start + v * stride + where[1]; if (where[1] >= stride) throw Bad(); return where[0] == 0 ? Sane(BitConverter.ToSingle(d, o)) : where[0] == 1 ? Sane(Half(BitConverter.ToUInt16(d, o))) : d[o] / 127.5 - 1; };
                int[] x = find(0, 0), y = find(0, 1), z = find(0, 2), a = find(3, 0), b = find(3, 1), nx = find(15, 0), ny = find(15, 1), nz = find(15, 2), side = d[at + 203] != 0 ? find(4, 0) : null, up = side == null ? null : find(4, 1); if (x == null || y == null || z == null) throw Bad();
                Func<double, double, double, Vector3D> turn = (X, Y, Z) => system == 3 ? new Vector3D(X, Y, -Z) : system == 1 ? new Vector3D(X, Y, Z) : system == 2 ? new Vector3D(X, Z, Y) : new Vector3D(X, Z, -Y);
                var points = new Point3D[count2]; var other = side == null ? null : new Point3D[count2]; var normals = new Vector3D[count2]; var uvs = new Point[count2]; var list = new int[corners / 3 * 3];
                for (int v = 0; v < count2; v++)
                {
                    points[v] = (Point3D)turn(get(x, v), get(y, v), get(z, v)); normals[v] = turn(get(nx, v), get(ny, v), get(nz, v)); uvs[v] = new Point(get(a, v), get(b, v));
                    // Leaves that always turn to the viewer have all their corners in one place, and how far each goes to the side and up. Two crossed cards can be seen from all around.
                    if (side != null) { double right = get(side, v), high = get(up, v); if (Math.Abs(right) > 100 || Math.Abs(high) > 100) right = high = 0; other[v] = points[v] + new Vector3D(0, high, right); points[v] += new Vector3D(right, high, 0); }
                }
                for (int k = 0; k < list.Length; k++) { int c = wide == 2 ? BitConverter.ToUInt16(d, (int)faces + 2 * k) : BitConverter.ToInt32(d, (int)faces + 4 * k); if (c < 0 || c >= count2) throw Bad(); list[k] = c; }
                Part piece; string key = "tree|" + picture;
                if (!work.Parts.TryGetValue(key, out piece))
                {
                    piece = Start(work, key, System.IO.Path.GetFileNameWithoutExtension(picture)); var made = Picture(dir + picture.Replace('\\', '/'), Limit);
                    if (made == null) piece.Color = Color.FromRgb(0x6E, 0x7B, 0x52); else { piece.Image = Images.Make(made.Width, made.Height, made.Pixels); piece.ImageName = System.IO.Path.GetFileNameWithoutExtension(picture); piece.Transparent = Images.HasTransparency(piece.Image); }
                }
                foreach (var set in new[] { points, other }) if (set != null) { var some = (int[])list.Clone(); Outward(set, normals, some); Put(piece, set, normals, uvs, some); }
            }
        }

        static float Half(ushort h)
        {
            int e = h >> 10 & 31, m = h & 1023; double v = e == 0 ? m * Math.Pow(2, -24) : e == 31 ? 0 : (1 + m / 1024.0) * Math.Pow(2, e - 15); return (float)((h & 0x8000) != 0 ? -v : v);
        }

        // Turns the faces over if most look the other way from their normals.
        static void Outward(Point3D[] points, Vector3D[] normals, int[] list)
        {
            int right = 0, wrong = 0; for (int i = 0; i + 2 < list.Length; i += 3) { double way = Vector3D.DotProduct(Vector3D.CrossProduct(points[list[i + 1]] - points[list[i]], points[list[i + 2]] - points[list[i]]), normals[list[i]]); if (way > 0) right++; else if (way < 0) wrong++; }
            if (wrong > right) for (int i = 0; i + 2 < list.Length; i += 3) { int c = list[i + 1]; list[i + 1] = list[i + 2]; list[i + 2] = c; }
        }
    }
}