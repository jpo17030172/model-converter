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
    // Arma 3. Its shapes, pictures and settings are in .pbo packs. The settings give each thing its name,
    // its colours and, for soldiers, what they wear.
    public class Arma
    {
        const string Inside = "1100";   // the level of detail seen from the driver's seat
        // Helpers, effects, and people in underwear.
        static readonly Regex Hidden = new Regex(@"basicbody|\\data_f[^\\]*\\(proxies|particleeffects|sky|images)\\|\\proxies\\|\\reticle\\|\\test_roads|\\anims_f|volumelight|\\modules_f|\\templatertm\\|\\(cl_|empty|invisible|dummyweapon)|occluder|_navmesh|\\ui_f|helper|\\3den|\\krater|raindrop|\\surfaces_f|view_cargo_interior_test|\\(horizont?|obloha|skydome)\.|cluttercutter|a3\\core_f|_?skeleton(pivots)?\.|horizont_sphere|blood_splash|\\usertexture_|\\surface10m|core\\default\\|equip_placeholder|cementworks_01_(brick|grey)_ruins|coalplant_01_mainbuilding_ruins|\\factory_02_ruins|mine_01_warehouse_ruins|(carrier|destroyer)_01_hull_base|\\proxymodels\\|\\data_f\\(cam_|point|stars|moon|sunhalo|mrak)|\\dummy|virtualsound|_01_sound_f|pathlod|helipadempty|reflector_01|memoryfragment|analyzer_screen|protectionzone", RegexOptions.IgnoreCase);
        static readonly Regex Skipped = new Regex(@"\\characters_f[^\\]*\\(proxies|templatertm|heads)\\|\\data_f[^\\]*\\(proxies\\|volumelight|images)|\\proxies\\|volumelight|muzzle_?flash|zasleh|\\flags?_|_flag_|\\empty|hidden_f|damagewheel|\\cl_|occluder", RegexOptions.IgnoreCase);
        // One set of roads still asks for its pictures by the names they had before.
        static readonly Regex Renamed = new Regex(@"^(a3\\roads_f\\roads_ae\\data\\)(city|main|high|road|path)(?=_|way)", RegexOptions.IgnoreCase);
        static readonly Regex Bare = new Regex(@"(plane_fighter_03_ejection_seat_f|suitpack_universal_f|suitpack_arttshirt_01_f|suitpack_civilian_f)\.p3d\*\*$", RegexOptions.IgnoreCase);
        static readonly Regex Off = new Regex(@"^(zasleh|muzzle_?flash|clan|insignia|clan_sign|rotor_?blur|velka vrtule blur|mala vrtule blur|velka_vrtule_blur|mala_vrtule_blur)", RegexOptions.IgnoreCase);

        string[] files = new string[0]; readonly Dictionary<string, ArmaPack.Entry> all = new Dictionary<string, ArmaPack.Entry>();
        Dictionary<string, string> words = new Dictionary<string, string>(); ArmaClass top = new ArmaClass { Name = "" };

        byte[] Bytes(ArmaPack.Entry e, int most = int.MaxValue)
        {
            using (var f = new FileStream(files[e.Pack], FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 4096))
            {
                var d = new byte[Math.Min(most, e.Length)]; f.Position = e.Start; int at = 0, n; while (at < d.Length && (n = f.Read(d, at, d.Length - at)) > 0) at += n;
                if (at < d.Length) throw ArmaReader.Bad(); return d;
            }
        }
        static string Tidy(string path, string kind) { string p = path.Trim().ToLowerInvariant().Replace('/', '\\').TrimStart('\\'); return p == "" || p.EndsWith(kind) ? p : p + kind; }

        // ---- the list ----

        public List<ModelEntry> Scan(string folder, List<Source> sources, CancellationToken cancel)
        {
            var found = new List<string>(); var folders = new Stack<string>(); folders.Push(folder);
            while (folders.Count > 0)
            {
                cancel.ThrowIfCancellationRequested();
                try
                {
                    string at = folders.Pop(); found.AddRange(Directory.GetFiles(at, "*.pbo").Where(f => f.EndsWith(".pbo", StringComparison.OrdinalIgnoreCase)));
                    foreach (string d in Directory.GetDirectories(at)) if (!Path.GetFileName(d).StartsWith("!") && (File.GetAttributes(d) & FileAttributes.ReparsePoint) == 0) folders.Push(d);
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
            files = found.OrderBy(f => f, StringComparer.OrdinalIgnoreCase).ToArray(); var packs = new List<ArmaPack.Entry>[files.Length];
            var limit = new ParallelOptions { MaxDegreeOfParallelism = Math.Min(6, Environment.ProcessorCount), CancellationToken = cancel };
            Parallel.For(0, files.Length, limit, i => { try { packs[i] = ArmaPack.Read(files[i], i); } catch (IOException) { } catch (UnauthorizedAccessException) { } });
            foreach (var p in packs) if (p != null) foreach (var e in p) all[e.Path] = e;

            // The settings and the words they use.
            var settings = all.Values.Where(e => e.Path.EndsWith("\\config.bin")).OrderBy(e => e.Pack).ThenBy(e => e.Path, StringComparer.Ordinal).ToArray(); var read = new ArmaClass[settings.Length];
            Parallel.For(0, settings.Length, limit, i => { try { read[i] = ArmaClass.Read(Bytes(settings[i])); } catch (ModelException) { } catch (IOException) { } });
            foreach (var r in read) if (r != null) top.Add(r);
            Parallel.ForEach(all.Values.Where(e => e.Path.EndsWith("\\stringtable.xml")).ToList(), limit, e => { try { ArmaClass.English(Bytes(e), words); } catch (ModelException) { } catch (IOException) { } });

            // Which levels of detail each shape has.
            var shapes = all.Values.Where(e => e.Path.EndsWith(".p3d")).GroupBy(e => e.Pack).ToList(); var levels = new Dictionary<string, float[]>();
            Parallel.ForEach(shapes, limit, g =>
            {
                try
                {
                    using (var f = new FileStream(files[g.Key], FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1024))
                        foreach (var e in g.OrderBy(x => x.Start))
                        {
                            var d = new byte[Math.Min(1024, e.Length)]; f.Position = e.Start; f.Read(d, 0, d.Length); var l = ArmaShape.Levels(d);
                            if (l != null && l.Any(x => x < 1000)) lock (levels) levels[e.Path] = l;
                        }
                }
                catch (IOException) { }
            });
            cancel.ThrowIfCancellationRequested();

            var source = Source.Folder(folder); sources.Add(source); var made = new HashSet<string>(StringComparer.OrdinalIgnoreCase); var used = new HashSet<string>(); var list = new List<ModelEntry>();
            Action<string, string, string, string> add = (where, name, model, item) =>
            {
                if (!levels.ContainsKey(model) || Hidden.IsMatch("\\" + model) || Bare.IsMatch(item) || !made.Add(item)) return;
                string relative = files[all[model].Pack].Substring(folder.Length).Replace('\\', '/'); VFile file; if (!source.Files.TryGetValue(relative, out file)) { source.Add(relative); file = source.Files[relative]; }
                used.Add(model); list.Add(new ModelEntry { File = file, Item = item, Name = name, Folder = where });
            };
            Things(add, levels); cancel.ThrowIfCancellationRequested(); Gear(add);
            foreach (string model in levels.Keys.OrderBy(x => x, StringComparer.Ordinal)) if (!used.Contains(model)) add(Place(model), Stem(model), model, model + "**");
            foreach (var same in list.GroupBy(m => m.Folder + "/" + m.Name, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1).ToList())
                foreach (var m in same.Skip(1).Select((x, n) => new { x, n })) m.x.Name += " (" + (m.n + 2) + ")";
            return list;
        }

        string Say(string text) { string s; text = text.StartsWith("$") ? words.TryGetValue(text.Substring(1).ToLowerInvariant(), out s) ? s : "" : text; return Regex.Replace(text.Replace('/', '-').Replace('\n', ' '), @"\s+", " ").Trim(); }
        static string Named(string shown, string name) { return shown == "" || shown.Equals(name, StringComparison.OrdinalIgnoreCase) ? name : shown + " - " + name; }
        static string Big(string s) { s = s.Replace('_', ' ').Trim(); return s == "" ? s : char.ToUpperInvariant(s[0]) + s.Substring(1); }

        // The folder of a shape that is only known by its file.
        static string Place(string model)
        {
            var p = model.Split('\\').ToList(); if (p[0] == "a3") p.RemoveAt(0); if (p.Count < 2) return "Other";
            string pack = p[0], inner = p.Count > 2 ? Big(p[1]) : ""; Func<string, string> under = s => inner == "" ? s : s + "/" + inner;
            if (pack.StartsWith("structures_f") || pack.StartsWith("a3_structures")) { if (inner == "Ind") inner = "Industrial"; if (inner == "Mil") inner = "Military"; if (inner == "Civ") inner = "Civilian"; if (inner == "Signs") return "Signs"; if (inner == "Vr") inner = "VR"; return under("Buildings and structures"); }
            if (pack.StartsWith("props_f")) return under("Props"); if (pack.StartsWith("signs_f")) return "Signs"; if (pack.StartsWith("roads_f")) return under("Roads");
            if (pack.StartsWith("plants_f") || pack.StartsWith("vegetation_f")) return under("Plants"); if (pack.StartsWith("rocks_f")) return "Rocks"; if (pack.StartsWith("weapons_f")) return "Weapons/Other parts";
            if (Regex.IsMatch(pack, "^(soft|armor|air|boat|drones|static|cargoposes)_f")) return "Vehicles/Parts and wrecks"; if (pack.StartsWith("characters_f")) return "Clothes and gear/Other"; if (pack.StartsWith("animals_f")) return "Animals";
            return "Other/" + Big(Regex.Replace(pack, "_f(_.*)?$", ""));
        }

        // A shape with other pictures on some of its parts.
        static string Item(string model, string[] names, string[] pictures, string[] materials, string level = "")
        {
            var swaps = new List<string>();
            for (int i = 0; i < names.Length; i++)
            {
                string p = i < pictures.Length ? pictures[i].Trim().ToLowerInvariant().TrimStart('\\') : "", m = i < materials.Length ? materials[i].Trim().ToLowerInvariant().TrimStart('\\') : "";
                if ((p != "" || m != "") && names[i] != "" && names[i].IndexOfAny("=?*|".ToCharArray()) < 0 && p.IndexOfAny("=?*|".ToCharArray()) < 0) swaps.Add(names[i].ToLowerInvariant() + "=" + p + "=" + (m.IndexOfAny("=?*|".ToCharArray()) < 0 ? m : ""));
            }
            return model + "*" + level + "*" + string.Join("?", swaps);
        }
        static string Item(string model, ArmaClass c, string level = "") { return Item(model, c.Words("hiddenSelections"), c.Words("hiddenSelectionsTextures"), c.Words("hiddenSelectionsMaterials"), level); }

        // Vehicles, soldiers, buildings and everything else that can stand in the world.
        void Things(Action<string, string, string, string> add, Dictionary<string, float[]> levels)
        {
            ArmaClass things = top.Inner("CfgVehicles"), factions = top.Inner("CfgFactionClasses"); if (things == null) return; var inside = new HashSet<string>();
            foreach (var c in things.Classes.Values.OrderByDescending(x => x.Number("scope")).ThenBy(x => x.Name.Length).ThenBy(x => x.Name, StringComparer.OrdinalIgnoreCase))
            {
                double scope = c.Number("scope"); if (scope < 1) continue;
                string model = Tidy(c.Text("model"), ".p3d"), shown = Say(c.Text("displayName")), name = Named(shown, c.Name); if (model == "" || !levels.ContainsKey(model)) continue;
                if (c.Is("Logic") || c.Is("Module_F") || Regex.IsMatch(c.Name, "^(WeaponHolder|GroundWeapon|Weapon_|Item_|Vest_|Headgear_)")) continue;
                if (c.Is("Animal_Base_F") || c.Is("Animal")) { add("Animals", name, model, Item(model, c)); continue; }
                if (c.Is("CAManBase") || c.Is("Man"))
                {
                    if (scope < 2) continue; var side = factions == null ? null : factions.Inner(c.Text("faction")); string group = side == null ? "" : Say(side.Text("displayName"));
                    add("People/" + (group == "" ? "Other" : group), name, model, Dressed(c, model)); continue;
                }
                bool vehicle = c.Is("LandVehicle") || c.Is("Air") || c.Is("Ship"); string where;
                if (c.Is("StaticWeapon")) where = "Vehicles/Fixed weapons"; else if (c.Is("ParachuteBase")) where = "Vehicles/Parachutes"; else if (c.Is("Tank")) where = "Vehicles/Tanks and tracked"; else if (c.Is("Car")) where = "Vehicles/Cars and trucks";
                else if (c.Is("Helicopter")) where = "Vehicles/Helicopters"; else if (c.Is("Plane")) where = "Vehicles/Planes"; else if (c.Is("Ship")) where = "Vehicles/Boats"; else if (c.Is("Bag_Base")) where = "Clothes and gear/Backpacks";
                else { vehicle = false; where = Place(model); if (where.StartsWith("Weapons/Other")) where = "Weapons/Boxes and explosives"; }
                if (c.Is("Bag_Base") && scope < 2) continue;
                add(where, name, model, Item(model, c));
                if (!vehicle) continue;
                var looks = c.Inner("TextureSources"); if (looks != null) foreach (var l in looks.Classes.Values.OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase)) { string colour = Say(l.Text("displayName")); add(where, Named(shown + " (" + (colour == "" ? l.Name : colour) + ")", c.Name), model, Item(model, c.Words("hiddenSelections"), l.Words("textures"), l.Words("materials"))); }
                if (levels[model].Any(x => x == 1100) && inside.Add(model)) add("Vehicles/Inside", Named(shown + ", inside", c.Name), model, Item(model, c, Inside));
            }
        }

        static int Pick(string s, int count) { uint h = 2166136261; foreach (char c in s) h = (h ^ c) * 16777619; h ^= h >> 15; return (int)(h % (uint)count); }

        // What a piece of clothing looks like when it's worn.
        static string Worn(ArmaClass c)
        {
            var info = c == null ? null : c.Inner("ItemInfo"); if (info == null) return null; string model = Tidy(info.Text("uniformModel"), ".p3d"); if (model.Length < 6) return null;
            var names = info.Words("hiddenSelections"); return Item(model, names.Length > 0 ? names : c.Words("hiddenSelections"), c.Words("hiddenSelectionsTextures"), c.Words("hiddenSelectionsMaterials"));
        }

        // A soldier or civilian: the uniform, a head, and what they carry.
        string Dressed(ArmaClass c, string model)
        {
            var pieces = new List<string>(); ArmaClass weapons = top.Inner("CfgWeapons"), faces = top.Inner("CfgFaces"), heads = top.Inner("CfgHeads"), glasses = top.Inner("CfgGlasses"); string face = "", hands = "";
            var kinds = c.Words("identityTypes"); faces = faces == null ? null : faces.Inner("Man_A3");
            if (faces != null)
            {
                var fits = faces.Classes.Values.Where(f => f.Number("disabled") == 0 && f.Text("texture") != "" && f.Text("texture").IndexOf("_co", StringComparison.OrdinalIgnoreCase) > 0 && f.Words("identityTypes").Any(k => kinds.Contains(k, StringComparer.OrdinalIgnoreCase))).OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase).ToList();
                if (fits.Count == 0) fits = faces.Classes.Values.Where(f => f.Name.StartsWith("WhiteHead_0", StringComparison.OrdinalIgnoreCase)).OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase).ToList();
                if (fits.Count > 0)
                {
                    var f = fits[Pick(c.Name, fits.Count)]; var h = heads == null ? null : heads.Inner(f.Text("head")); face = f.Text("texture"); hands = f.Text("textureHL");
                    string m = h == null ? "" : Tidy(h.Text("model"), ".p3d"); if (m != "" && all.ContainsKey(m)) pieces.Add(Item(m, new[] { "personality", "hl" }, new[] { face, hands }, new string[0]));
                }
            }
            string body = Item(model, c.Words("hiddenSelections").Concat(new[] { "hl" }).ToArray(), Fill(c.Words("hiddenSelectionsTextures"), c.Words("hiddenSelections").Length).Concat(new[] { hands }).ToArray(), c.Words("hiddenSelectionsMaterials"));
            pieces.Insert(0, body);
            if (weapons != null) foreach (string w in c.Words("linkedItems"))
            {
                var g = weapons.Inner(w); if (g == null || g.Is("NVGoggles")) continue; string worn = Worn(g); if (worn != null && all.ContainsKey(worn.Split('*')[0])) pieces.Add(worn);
            }
            var bag = top.Inner("CfgVehicles").Inner(c.Text("backpack")); if (bag != null && c.Text("backpack") != "") { string m = Tidy(bag.Text("model"), ".p3d"); if (all.ContainsKey(m)) pieces.Add(Item(m, bag)); }
            return string.Join("|", pieces.Distinct());
        }
        static string[] Fill(string[] a, int n) { return Enumerable.Range(0, n).Select(i => i < a.Length ? a[i] : "").ToArray(); }

        // Weapons, ammunition, and clothes on their own.
        void Gear(Action<string, string, string, string> add)
        {
            ArmaClass weapons = top.Inner("CfgWeapons"), things = top.Inner("CfgVehicles"), glasses = top.Inner("CfgGlasses"), ammo = top.Inner("CfgMagazines");
            if (weapons != null) foreach (var c in weapons.Classes.Values.OrderBy(x => x.Name.Length).ThenBy(x => x.Name, StringComparer.OrdinalIgnoreCase))
            {
                if (c.Number("scope") < 2) continue; string name = Named(Say(c.Text("displayName")), c.Name), model = Tidy(c.Text("model"), ".p3d"); var info = c.Inner("ItemInfo");
                int kind = info == null ? 0 : (int)info.Number("type");
                if (kind == 801) { var who = things == null ? null : things.Inner(info.Text("uniformClass")); if (who != null && info.Text("uniformClass") != "") { string m = Tidy(who.Text("model"), ".p3d"); add("Clothes and gear/Uniforms", name, m, Item(m, who)); } continue; }
                if (kind == 605 || kind == 701) { string worn = Worn(c); if (worn != null) add(kind == 605 ? "Clothes and gear/Helmets and hats" : "Clothes and gear/Vests", name, worn.Split('*')[0], worn); continue; }
                string where = c.Is("Pistol_Base_F") || c.Is("PistolCore") ? "Weapons/Pistols" : c.Is("Launcher") || c.Is("Launcher_Base_F") || c.Is("LauncherCore") ? "Weapons/Launchers" : c.Is("Rifle") || c.Is("RifleCore") || c.Is("Rifle_Base_F") ? "Weapons/Rifles and machine guns" : kind == 101 || kind == 201 || kind == 301 || kind == 302 ? "Weapons/Attachments" : "Clothes and gear/Equipment";
                add(where, name, model, Item(model, c));
            }
            if (glasses != null) foreach (var c in glasses.Classes.Values.OrderBy(x => x.Name.Length).ThenBy(x => x.Name, StringComparer.OrdinalIgnoreCase)) { string m = Tidy(c.Text("model"), ".p3d"); add("Clothes and gear/Glasses and masks", Named(Say(c.Text("displayName")), c.Name), m, Item(m, c)); }
            if (ammo != null) foreach (var c in ammo.Classes.Values.OrderBy(x => x.Name.Length).ThenBy(x => x.Name, StringComparer.OrdinalIgnoreCase)) if (c.Number("scope") >= 1) { string m = Tidy(c.Text("model"), ".p3d"); add("Weapons/Ammunition", Named(Say(c.Text("displayName")), c.Name), m, Item(m, c)); }
        }

        // ---- one model ----

        class Swap { public string Picture, Material; }
        class Look { public string Key, Name; public System.Windows.Media.Imaging.BitmapSource Image; public Color Color = Color.FromRgb(0xC9, 0xCF, 0xCA); public bool Clear; public int Set; public float[] Move; }
        class Job
        {
            public ModelData Data = new ModelData(); public Dictionary<string, Look> Looks = new Dictionary<string, Look>(); public Dictionary<string, ArmaPictures.Paa> Pictures = new Dictionary<string, ArmaPictures.Paa>(); public Dictionary<string, ArmaShape> Shapes = new Dictionary<string, ArmaShape>(); public Dictionary<string, Part> Parts = new Dictionary<string, Part>();
            public Dictionary<string, Painting> Paintings = new Dictionary<string, Painting>(); public int Pieces;
        }
        // Faces whose blended picture is painted once all of them are known.
        class Painting { public ArmaPictures.Mix Mix; public Part Part; public List<double[]> At = new List<double[]>(); public List<double[]>[] Tiles; public List<Point>[] Loose; }

        public ModelData Load(ModelEntry entry)
        {
            var job = new Job(); bool first = true;
            foreach (string piece in entry.Item.Split('|'))
            {
                var f = piece.Split('*'); var swaps = new Dictionary<string, Swap>(StringComparer.OrdinalIgnoreCase);
                if (f.Length > 2) foreach (string s in f[2].Split('?')) { var x = s.Split('='); if (x.Length == 3) swaps[x[0]] = new Swap { Picture = x[1], Material = x[2] }; }
                try { Add(job, f[0], f.Length > 1 ? f[1] : "", swaps, Matrix3D.Identity, 0); }
                catch (ModelException) { if (first) throw; job.Data.Missing++; }
                catch (IOException) { if (first) throw ArmaReader.Bad(); job.Data.Missing++; }
                first = false;
            }
            foreach (var p in job.Paintings.Values)
            {
                if (p.Part == null) continue; int most = ArmaPictures.Repeats(p.Mix, p.At); Picture done;
                if (most >= 0 && most < p.Loose.Length && p.Mix.Tiles[most] != null) { done = p.Mix.Tiles[most]; for (int i = 3; i < done.Pixels.Length; i += 4) done.Pixels[i] = 255; p.Part.Uvs.Clear(); p.Part.Uvs.AddRange(p.Loose[most]); }
                else done = ArmaPictures.Bake(p.Mix, p.At, p.Tiles);
                p.Part.Image = Images.Make(done.Width, done.Height, done.Pixels);
            }
            if (job.Data.FaceCount == 0) throw new ModelException("There's nothing to show in this model.");
            return job.Data;
        }

        void Add(Job job, string path, string level, Dictionary<string, Swap> swaps, Matrix3D place, int depth)
        {
            ArmaShape shape; if (!job.Shapes.TryGetValue(path, out shape)) { ArmaPack.Entry e; if (!all.TryGetValue(path, out e)) throw ArmaReader.Bad(); job.Shapes[path] = shape = new ArmaShape(Bytes(e)); }
            int use = -1; for (int i = 0; i < shape.Sizes.Length; i++) if (level == Inside ? shape.Sizes[i] == 1100 : shape.Sizes[i] < 1000 && (use < 0 || shape.Sizes[i] < shape.Sizes[use])) use = i;
            if (use < 0) throw new ModelException("There's nothing to show in this model.");
            var l = shape.Read(use); var swap = new Swap[l.Sections.Count]; var off = new bool[l.Sections.Count];
            foreach (var s in l.Selections)
            {
                Swap w; bool gone = Off.IsMatch(s.Name); if (!gone && !swaps.TryGetValue(s.Name, out w)) continue; swaps.TryGetValue(s.Name, out w);
                foreach (int i in s.Sections) if (i >= 0 && i < swap.Length) { if (gone) off[i] = true; else swap[i] = w; }
            }
            var centre = new Vector3D(shape.Centre[0], shape.Centre[1], shape.Centre[2]); bool flip = place.Determinant < 0;
            for (int n = 0; n < l.Sections.Count; n++)
            {
                var s = l.Sections[n]; if (off[n] || (s.Special & 0x10000000) != 0) continue;
                string picture = swap[n] != null && swap[n].Picture != "" ? swap[n].Picture : s.Texture >= 0 && s.Texture < l.Textures.Length ? l.Textures[s.Texture].ToLowerInvariant().TrimStart('\\') : "";
                var material = s.Material >= 0 && s.Material < l.Materials.Length ? l.Materials[s.Material] : null;
                var look = LookOf(job, picture, material, l.Uvs.Length); if (look == null) continue;
                Part part; if (!job.Parts.TryGetValue(look.Key, out part)) { string name = look.Name; int again = 2; while (job.Data.Parts.Any(p => p.Material == name)) name = look.Name + "_" + again++; job.Parts[look.Key] = part = new Part { Material = name, Image = look.Image, ImageName = look.Name, Color = look.Color, Transparent = look.Clear }; job.Data.Parts.Add(part); }
                Painting painting; job.Paintings.TryGetValue(look.Key, out painting); if (painting != null && painting.Part == null) painting.Part = part;
                int low = Array.BinarySearch(l.Offsets, s.From), high = Array.BinarySearch(l.Offsets, s.To); if (low < 0) low = ~low; if (high < 0) high = ~high;
                var moved = new Dictionary<int, int>(); var uv = l.Uvs[Math.Min(look.Set, l.Uvs.Length - 1)];
                for (int i = low; i < high && i < l.Faces.Length; i++)
                {
                    var f = l.Faces[i]; var to = new int[f.Length];
                    for (int k = 0; k < f.Length; k++)
                    {
                        int v = f[k], at;
                        if (!moved.TryGetValue(v, out at))
                        {
                            moved[v] = at = part.Points.Count; var p = place.Transform(new Point3D(l.Points[3 * v], l.Points[3 * v + 1], l.Points[3 * v + 2]) + centre); part.Points.Add(new Point3D(p.X, p.Y, -p.Z));
                            int z = v < l.Normals.Length ? l.Normals[v] : 0; var q = place.Transform(new Vector3D(Ten(z), Ten(z >> 10), Ten(z >> 20))); q = new Vector3D(q.X, q.Y, -q.Z); if (q.Length > 1e-6) q.Normalize(); else q = new Vector3D(0, 1, 0); part.Normals.Add(q);
                            part.Uvs.Add(Moved(uv, v, look.Move));
                            if (painting != null) for (int t = 0; t < painting.Tiles.Length; t++) { var how = material.Pixel == 103 ? Layout(material, t) : null; if (painting.Loose == null) painting.Loose = painting.Tiles.Select(x => new List<Point>()).ToArray(); painting.Loose[t].Add(Moved(l.Uvs[how == null ? 0 : Math.Min(how.Item1, l.Uvs.Length - 1)], v, how == null ? null : how.Item2)); }
                        }
                        to[k] = at;
                    }
                    if (!flip) Array.Reverse(to); part.Faces.Add(to);
                    if (painting == null) continue;
                    for (int k = 2; k < f.Length; k++)
                    {
                        int[] c = { f[0], f[k - 1], f[k] }; painting.At.Add(Corners(uv, c, look.Move));
                        for (int t = 0; t < painting.Tiles.Length; t++) { var how = material.Pixel == 103 ? Layout(material, t) : null; painting.Tiles[t].Add(Corners(l.Uvs[how == null ? 0 : Math.Min(how.Item1, l.Uvs.Length - 1)], c, how == null ? null : how.Item2)); }
                    }
                }
            }
            if (depth > 2) return;
            foreach (var p in l.Proxies)
            {
                string model = Tidy(p.Model, ".p3d"); if (Skipped.IsMatch("\\" + model) || !all.ContainsKey(model) || p.Section >= 0 && p.Section < off.Length && off[p.Section]) continue;
                if (++job.Pieces > 400) break;
                var m = p.Place; var at = new Matrix3D(m[0], m[1], m[2], 0, m[3], m[4], m[5], 0, m[6], m[7], m[8], 0, m[9] + centre.X, m[10] + centre.Y, m[11] + centre.Z, 1); at.Append(place);
                try { Add(job, model, "", new Dictionary<string, Swap>(), at, depth + 1); } catch (ModelException) { } catch (IOException) { }
            }
        }
        // The file name in a path from the game. Path would stop at characters that damaged files can hold.
        static string Stem(string path) { path = path.Substring(path.LastIndexOfAny(new[] { '\\', '/' }) + 1); int dot = path.LastIndexOf('.'); return dot < 0 ? path : path.Substring(0, dot); }
        static double Ten(int v) { v &= 1023; if (v > 511) v -= 1024; return v / 511.0; }

        static Point Moved(float[] uv, int v, float[] m)
        {
            if (2 * v + 1 >= uv.Length) return new Point(); double x = uv[2 * v], y = uv[2 * v + 1];
            return m == null ? new Point(x, y) : new Point(x * m[0] + y * m[3] + m[9], x * m[1] + y * m[4] + m[10]);
        }
        static double[] Corners(float[] uv, int[] c, float[] m) { Point a = Moved(uv, c[0], m), b = Moved(uv, c[1], m), d = Moved(uv, c[2], m); return new[] { a.X, a.Y, b.X, b.Y, d.X, d.Y }; }

        // Which texture layout a stage of a material uses, and how it is stretched.
        static Tuple<int, float[]> Layout(ArmaShape.Material m, int stage)
        {
            int t = stage < m.Stage.Length ? m.Stage[stage] : -1; if (t < 0 || t >= m.Moves.Length) return null; var v = m.Moves[t];
            bool plain = Math.Abs(v[0] - 1) + Math.Abs(v[4] - 1) + Math.Abs(v[1]) + Math.Abs(v[3]) + Math.Abs(v[9]) + Math.Abs(v[10]) < 1e-4 || Math.Abs(v[0]) + Math.Abs(v[1]) < 1e-6; return Tuple.Create(m.Uv[t] >= 5 ? 1 : 0, plain ? null : v);
        }

        ArmaPictures.Paa PictureOf(Job job, string path, int limit)
        {
            if (path == "" || path[0] == '#') return null; string key = path + limit; ArmaPictures.Paa p; if (job.Pictures.TryGetValue(key, out p)) return p; ArmaPack.Entry e;
            string file = Tidy(path, ".paa"); if (!all.ContainsKey(file)) file = Renamed.Replace(file, z => z.Groups[1].Value + (z.Groups[2].Value == "city" ? "surf_roadconcrete_" : z.Groups[2].Value == "main" || z.Groups[2].Value == "high" ? "surf_roadtarmac_" : "surf_roaddirt_") + z.Groups[2].Value);
            try { p = all.TryGetValue(file, out e) ? ArmaPictures.Read(Bytes(e), limit) : null; } catch (ModelException) { p = null; } catch (IOException) { p = null; }
            return job.Pictures[key] = p;
        }

        // "#(argb,8,8,3)color(1,0.5,0,1,CO)": a plain colour, as blue, green, red, alpha.
        static float[] Plain(string path)
        {
            var m = Regex.Match(path, @"color\(([^)]*)\)", RegexOptions.IgnoreCase); if (!path.StartsWith("#") || !m.Success) return null; var x = m.Groups[1].Value.Split(','); var c = new float[] { 0, 0, 0, 255 }; float v;
            for (int i = 0; i < 4 && i < x.Length; i++) if (float.TryParse(x[i], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out v)) c[i == 3 ? 3 : 2 - i] = 255 * Math.Max(0, Math.Min(1, v));
            return c;
        }

        Look LookOf(Job job, string picture, ArmaShape.Material m, int sets)
        {
            string key = picture + "|" + (m == null ? "" : m.Name); Look look; if (job.Looks.TryGetValue(key, out look)) return look;
            look = new Look { Key = key, Name = Stem(picture != "" && picture[0] != '#' ? picture : m != null && m.Name != "" ? m.Name : "plain") }; job.Looks[key] = look; string file = m == null ? "" : m.Name;
            if (m != null && m.Pixel == 103 && m.Textures.Length > 4)
            {
                var tiles = Enumerable.Range(0, 4).Select(i => PictureOf(job, m.Textures[i].ToLowerInvariant().TrimStart('\\'), 1024)).ToArray(); var colours = Enumerable.Range(0, 4).Select(i => Plain(m.Textures[i])).ToArray();
                if (tiles[0] != null || colours[0] != null)
                {
                    var mask = PictureOf(job, m.Textures[4].ToLowerInvariant().TrimStart('\\'), 1024); var cover = m.Textures.Length > 9 ? PictureOf(job, m.Textures[9].ToLowerInvariant().TrimStart('\\'), 2048) : null; var how = Layout(m, 4) ?? Tuple.Create(0, (float[])null);
                    look.Name = Stem(m.Name); look.Set = how.Item1; look.Move = how.Item2;
                    job.Paintings[key] = new Painting { Mix = new ArmaPictures.Mix { Tiles = tiles.Select(t => t == null ? null : t.Picture).ToArray(), Colours = colours, Mask = mask == null ? null : mask.Picture, Cover = cover == null || !cover.Clear ? null : cover.Picture }, Tiles = Enumerable.Range(0, mask == null ? 1 : 4).Select(i => new List<double[]>()).ToArray() };
                    return look;
                }
            }
            var p = PictureOf(job, picture, 2048);
            if (p == null)
            {
                var c = Plain(picture); if (c != null) { look.Color = Color.FromArgb((byte)c[3], (byte)c[2], (byte)c[1], (byte)c[0]); look.Clear = c[3] < 250; if (c[3] < 8) return job.Looks[key] = null; }
                else if (picture == "" && m == null) return job.Looks[key] = null;   // never drawn
                return look;
            }
            var top = m != null && m.Pixel == 102 && m.Textures.Length > 3 && !p.Clear ? PictureOf(job, m.Textures[3].ToLowerInvariant().TrimStart('\\'), 2048) : null;
            if (top != null && top.Clear)
            {
                var how = Layout(m, 3) ?? Tuple.Create(0, (float[])null); look.Set = how.Item1; look.Move = how.Item2;
                job.Paintings[key] = new Painting { Mix = new ArmaPictures.Mix { Tiles = new[] { p.Picture }, Colours = new float[1][], Cover = top.Picture }, Tiles = new[] { new List<double[]>() } }; return look;
            }
            Look same; if (job.Looks.TryGetValue(picture, out same) && same != null) return job.Looks[key] = same; look.Key = picture; job.Looks[picture] = look;   // the same picture with another shine
            look.Clear = p.Clear && Holes(p.Picture); if (!look.Clear) for (int i = 3; i < p.Picture.Pixels.Length; i += 4) p.Picture.Pixels[i] = 255;
            if (m != null && (m.Pixel == 114 || m.Pixel == 116 || m.Pixel == 59 || m.Pixel == 148)) Lift(p.Picture);
            look.Image = Images.Make(p.Picture.Width, p.Picture.Height, p.Picture.Pixels); return look;
        }
        // Many plants have nearly black pictures, which the game brightens when it draws them.
        static void Lift(Picture p)
        {
            var q = p.Pixels; long sum = 0, n = 0; for (int i = 0; i + 3 < q.Length; i += 28) if (q[i + 3] > 128) { sum += q[i] + q[i + 1] + q[i + 2]; n += 3; }
            if (n == 0 || sum >= 48 * n || sum == 0) return; double by = Math.Min(5, 58.0 * n / sum); for (int i = 0; i < q.Length; i++) if (i % 4 != 3) q[i] = (byte)Math.Min(255, q[i] * by);
        }
        static bool Holes(Picture p) { int n = 0, all = 0; for (int i = 3; i < p.Pixels.Length; i += 28) { all++; if (p.Pixels[i] < 200) n++; } return n * 500L > all; }
    }
}
