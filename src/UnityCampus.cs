using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace ModelConverter
{
    // Two Point Campus. Everything is in .bundle files, which say where in the project each thing came from. People are put together
    // from pieces again, but records name the pieces by the 32 letters of their asset, which the game's catalog looks up, and the
    // materials of clothes aren't there as such: a picture 1081 wide holds their colours, and lists of pictures their patterns.
    public partial class Unity
    {
        const int TextKind = 49, ContentsKind = 142, ManyKind = 187;

        bool campus;
        readonly List<KeyValuePair<string, long>> extra = new List<KeyValuePair<string, long>>();   // things pointed at from files that don't know theirs

        UnityRef Elsewhere(string file, long id)
        {
            lock (extra)
            {
                int i = extra.FindIndex(x => x.Value == id && x.Key == file);
                if (i < 0) { i = extra.Count; extra.Add(new KeyValuePair<string, long>(file, id)); }
                return new UnityRef { File = -1 - i, Id = id == 0 ? 1 : id };
            }
        }

        KeyValuePair<string, long> Extra2(UnityRef r) { lock (extra) { if (-1 - r.File >= extra.Count) throw new InvalidDataException(); return extra[-1 - r.File]; } }

        static bool Unwanted(string pack) { return Regex.IsMatch(pack, "^(ui|effects|audio|video|fonts|animations|catalog|local|rendering|shaders|scenes-seasonal|character-module|character-shared-|characters-|common-characters|configs-|environment-terrain)", RegexOptions.IgnoreCase) || pack.EndsWith("_monoscripts.bundle", StringComparison.OrdinalIgnoreCase); }

        // "scenes_scenes_scene_magiclevel_optimised.unity.bundle" -> "Magic"
        static string Level(string pack)
        {
            var m = Regex.Match(pack, @"scenes_scenes_(?:scene_)?(\w+?)(?:level)?(?:_optimised)?(?:_nostate)?\.unity", RegexOptions.IgnoreCase);
            if (!m.Success) return "Other";
            string n = m.Groups[1].Value.Replace('_', ' ').Replace("performingarts", "performing arts");
            return n.StartsWith("metagame") ? "Metagame" : char.ToUpperInvariant(n[0]) + n.Substring(1);
        }

        static Dictionary<long, string> Contents(UnityFile file, Action<string, UnityRef> each = null)
        {
            var paths = new Dictionary<long, string>();
            file.Each(k => k == ContentsKind, CancellationToken.None, (id, kind, r) =>
            {
                r.S(); int n = r.Count(12); r.P += 12 * n;
                for (n = r.Count(20); n > 0; n--) { string path = r.S(); r.P += 8; var to = r.Ref(); if (to.File != 0) continue; paths[to.Id] = path; if (each != null) each(path, to); }
            });
            return paths;
        }

        static string CampusFolder(string pack, string path, string name)
        {
            string p = "/" + path + "/";
            if (Regex.IsMatch(p, "/Characters/|/Bookworm/", RegexOptions.IgnoreCase)) return "Characters";
            if (p.IndexOf("/Vehicles/", StringComparison.OrdinalIgnoreCase) >= 0 || pack.StartsWith("vehicles")) return "Vehicles";
            if (p.IndexOf("/Foliage/", StringComparison.OrdinalIgnoreCase) >= 0 || Regex.IsMatch(name, "Hedge|_Fol_", RegexOptions.IgnoreCase)) return "Plants";
            if (pack.StartsWith("environment-metamap") || Regex.IsMatch(name, "^A_Map_")) return "County map";
            var m = Regex.Match(pack, "^items-(?:courses|rooms)-([a-z_]+?)_assets", RegexOptions.IgnoreCase);
            if (m.Success) { string n = m.Groups[1].Value.Replace('_', ' ').Replace("performingarts", "performing arts").Replace("lecturehall", "lecture hall"); return "Items/" + (n == "vr" ? "VR" : char.ToUpperInvariant(n[0]) + n.Substring(1)); }
            if (pack.StartsWith("items-clubs")) return "Items/Clubs";
            if (pack.StartsWith("items-seasonal")) return "Items/Seasonal";
            if (pack.StartsWith("unlockables") || pack.StartsWith("defaultlocal")) return "Items/Unlockables";
            if (pack.StartsWith("rooms") || Regex.IsMatch(p, "/Environment/(Building|Rooms)/", RegexOptions.IgnoreCase) || pack.StartsWith("environment-buildings") || pack.StartsWith("environment-common")) return "Walls, doors and floors";
            if (p.IndexOf("/Landscape/Buildings/", StringComparison.OrdinalIgnoreCase) >= 0 || pack.StartsWith("environment-landscape-buildings")) return "Outdoors/Buildings";
            if (Regex.IsMatch(p, "/Roads/|Paving|Kerbs|/Smart_Brush/", RegexOptions.IgnoreCase) || Regex.IsMatch(name, "_Road_|_Pav")) return "Outdoors/Roads and paving";
            if (pack.StartsWith("environment")) return "Outdoors";
            return "Items/General";
        }

        // ---- people ----

        class Asset { public string Name, Id; public int Kind, Wants; public List<string> Coats = new List<string>(); }
        class Module { public string Name; public List<KeyValuePair<int, List<Asset>>> Variants = new List<KeyValuePair<int, List<Asset>>>(); public List<KeyValuePair<int, List<long>>> Kids = new List<KeyValuePair<int, List<long>>>(); }

        class Dyes { public UnityFile File; public Dictionary<string, int> Place = new Dictionary<string, int>(); public int[][] Layers; public byte[] Colours; public int Wide; public long Patterns, Masks; public int PatternStep, MaskStep; }
        Dyes dyes;

        static string Letters(UnityReader r) { string id = r.S(); r.S(); r.I(); return id; }

        static Module ReadModule(string name, UnityReader r)
        {
            var m = new Module { Name = name }; r.I(); r.S(); r.I(); r.I();
            for (int n = r.Count(12); n > 0; n--)
            {
                float weight = r.F(); var pieces = new List<Asset>(); var variant = new KeyValuePair<int, List<Asset>>(r.I(), pieces);
                for (int k = r.Count(20); k > 0; k--)
                {
                    var a = new Asset { Name = r.S(), Id = Letters(r), Kind = r.I(), Wants = r.I() };
                    for (int c = r.Count(12); c > 0; c--) { r.F(); a.Coats.Add(Letters(r)); }
                    for (int c = r.Count(4); c > 0; c--) r.S();
                    r.I(); pieces.Add(a);
                }
                if (weight > 0) m.Variants.Add(variant);
            }
            for (int n = r.Count(8); n > 0; n--)
            {
                int mask = r.I(); var to = new List<long>();
                for (int c = r.Count(20); c > 0; c--) { float weight = r.F(); r.I(); var kid = r.Ref(); if (weight > 0) to.Add(kid.File == 0 ? kid.Id : 0); }
                m.Kids.Add(new KeyValuePair<int, List<long>>(mask, to));
            }
            return m;
        }

        string Pack(string start) { return inside.Where(x => !x.Key.Contains(".") && Path.GetFileName(x.Value).StartsWith(start, StringComparison.OrdinalIgnoreCase)).Select(x => x.Key).FirstOrDefault(); }

        // What the letters of the assets in the catalog stand for.
        Dictionary<string, string> Catalog()
        {
            var to = new Dictionary<string, string>(); string name = Pack("catalog"), text = null;
            if (name == null) return to;
            Open(name).Each(k => k == TextKind, CancellationToken.None, (id, kind, r) => { r.S(); text = r.S(); });
            var all = new System.Web.Script.Serialization.JavaScriptSerializer { MaxJsonLength = int.MaxValue }.DeserializeObject(text ?? "") as Dictionary<string, object>;
            if (all == null) throw new InvalidDataException();
            var ids = (object[])all["m_InternalIds"]; byte[] keys = Convert.FromBase64String((string)all["m_KeyDataString"]), buckets = Convert.FromBase64String((string)all["m_BucketDataString"]), entries = Convert.FromBase64String((string)all["m_EntryDataString"]);
            var b = new UnityReader(buckets);
            for (int n = b.Count(8); n > 0; n--)
            {
                int key = b.I(), many = b.Count(4), first = many > 0 ? BitConverter.ToInt32(buckets, b.P) : -1; b.P += 4 * many;
                if (first < 0 || keys[key] != 0 || BitConverter.ToInt32(keys, key + 1) != 32) continue;
                to[Encoding.ASCII.GetString(keys, key + 5, 32)] = (string)ids[BitConverter.ToInt32(entries, checked(4 + 28 * first))];
            }
            return to;
        }

        void ReadDyes()
        {
            string name = Pack("common-characters_"); if (name == null) return;
            var d = new Dyes { File = Open(name) }; var f = d.File;
            f.Each(k => k == RecordKind, CancellationToken.None, (id, kind, r) =>
            {
                r.P += 28; if (r.S() != "MML_GenericCharacter") return;
                r.I(); int n = r.Count(36); for (int i = 0; i < n; i++) d.Place[r.S()] = i;
                d.Layers = new int[n][]; if (r.Count(20) != n) throw new InvalidDataException();
                for (int i = 0; i < n; i++) { r.I(); d.Layers[i] = new[] { r.I(), r.I(), r.I(), r.I() }; }
            });
            for (int i = 0; i < f.Ids.Length; i++)
            {
                if (f.Kinds[i] != ManyKind && f.Kinds[i] != PictureKind) continue;
                var r = f.Get(f.Ids[i], f.Kinds[i], 4096); string title = r.S();
                int from = r.P, size = 0, wide = 0, steps = 0, start = 0;
                if (f.Kinds[i] == PictureKind) { if (!title.EndsWith("PropertyTexture")) continue; d.Wide = BitConverter.ToInt32(r.D, from + 8); size = d.Wide * 32; }
                else { int format = BitConverter.ToInt32(r.D, from + 12); if (format != 96 && format != 97) continue; wide = BitConverter.ToInt32(r.D, from + 16); steps = BitConverter.ToInt32(r.D, from + 28); size = BitConverter.ToInt32(r.D, from + 32); if (steps > 14) throw new InvalidDataException(); if (wide != 512) continue; }
                for (int p = from + 36; p < 300 && p + 4 <= r.D.Length; p += 4) if (BitConverter.ToInt32(r.D, p) == size) { start = p + 4; break; }
                if (start == 0) throw new InvalidDataException();
                int one = 0; for (int s = 0, x = wide; s < steps; s++, x = Math.Max(1, x / 2)) one += Math.Max(1, (x + 3) / 4) * Math.Max(1, (x + 3) / 4) * 8;
                if (wide == 0) d.Colours = f.Store.Read(f.Starts[i] + start, size);
                else if (title.Contains("Albedo")) { d.Patterns = f.Starts[i] + start; d.PatternStep = one; }
                else if (title.Contains("Tint")) { d.Masks = f.Starts[i] + start; d.MaskStep = one; }
            }
            if (d.Layers != null && d.Colours != null && d.PatternStep > 0 && d.MaskStep > 0 && d.Wide == d.Layers.Length) dyes = d;
        }

        static readonly double[] Light = Enumerable.Range(0, 256).Select(i => i / 255.0 <= 0.04045 ? i / 255.0 / 12.92 : Math.Pow((i / 255.0 + 0.055) / 1.055, 2.4)).ToArray();
        static byte Seen(double v) { v = Math.Max(0, Math.Min(1, v)); return (byte)(255 * (v <= 0.0031308 ? v * 12.92 : 1.055 * Math.Pow(v, 1 / 2.4) - 0.055) + 0.5); }

        // A material of clothes: a pattern in one colour, with up to three more where a mask says so. Small: only a few pixels of it, to tell its colour.
        byte[] Cloth(int index, bool small, out int size)
        {
            var d = dyes; size = small ? 16 : 512;
            if (d == null || index < 0 || index >= d.Layers.Length) throw new InvalidDataException();
            int skip = 0; for (int x = 512; x > size; x /= 2) skip += x * x / 2;
            byte[] a = new byte[size * size * 4], m = new byte[size * size * 4]; int bytes = size * size / 2;
            Dds.Blocks(d.File.Store.Read(d.Patterns + (long)d.PatternStep * d.Layers[index][0] + skip, bytes), 0, size, size, "DXT1", a);
            Dds.Blocks(d.File.Store.Read(d.Masks + (long)d.MaskStep * d.Layers[index][3] + skip, bytes), 0, size, size, "DXT1", m);
            var dye = new double[4, 3];
            for (int k = 0; k < 4; k++) for (int c = 0; c < 3; c++) dye[k, c] = d.Colours[4 * ((k == 0 ? 0 : k + 3) * d.Wide + index) + c] / 255.0;   // red first
            var to = new byte[a.Length];
            for (int y = 0; y < size; y++)
                for (int x = 0; x < size; x++)
                {
                    int i = 4 * (y * size + x), o = 4 * ((size - 1 - y) * size + x);
                    for (int c = 0; c < 3; c++)
                    {
                        double v = dye[0, c];
                        for (int k = 1; k < 4; k++) { double part = m[i + 3 - k] / 255.0; v += (dye[k, c] - v) * part; }
                        to[o + 2 - c] = Seen(v * Light[a[i + 2 - c]]);
                    }
                    to[o + 3] = 255;
                }
            return to;
        }

        Look ClothLook(int index)
        {
            string key = "*|" + index; WeakReference w; Look look;
            lock (looks) if (looks.TryGetValue(key, out w) && (look = (Look)w.Target) != null) return look;
            int size; var px = Cloth(index, false, out size);
            look = new Look { Key = key, Name = "Cloth_" + index, ImageName = "Cloth_" + index, Image = Images.Make(size, size, px) };
            lock (looks) looks[key] = new WeakReference(look);
            return look;
        }

        static string ColourName(int r, int g, int b)
        {
            int top = Math.Max(r, Math.Max(g, b)), low = Math.Min(r, Math.Min(g, b)); double span = top - low;
            if (top < 45) return "Black";
            if (span < 28 || span / top < 0.12) return top > 205 ? "White" : top > 80 ? "Grey" : "Dark grey";
            double h = top == r ? (g - b) / span : top == g ? 2 + (b - r) / span : 4 + (r - g) / span; h = (h * 60 + 360) % 360;
            string n = h < 14 || h >= 345 ? "Red" : h < 42 ? (top < 170 ? "Brown" : span / top < 0.45 ? "Beige" : "Orange") : h < 68 ? (top < 130 ? "Olive" : "Yellow") : h < 160 ? "Green" : h < 192 ? "Teal" : h < 255 ? "Blue" : h < 290 ? "Purple" : "Pink";
            return top < 110 && n != "Brown" && n != "Olive" ? "Dark " + n.ToLowerInvariant() : n;
        }

        string ClothName(int index)
        {
            int size; var px = Cloth(index, true, out size); var names = new Dictionary<string, int>();
            for (int i = 0; i < px.Length; i += 4) { string n = ColourName(px[i + 2], px[i + 1], px[i]); int c; names.TryGetValue(n, out c); names[n] = c + 1; }
            var order = names.OrderByDescending(x => x.Value).ToList();
            return order[0].Key + (order.Count > 1 && order[1].Value * 5 > px.Length / 4 ? " and " + order[1].Key.ToLowerInvariant() : "");
        }

        // 0 when a piece has no shape, 1 when it has only the material everything starts with, 2 when it has one of its own.
        int Finished(string at)
        {
            try
            {
                var s = new Scene { File = Open(at.Substring(0, at.IndexOf(':'))) }; var top = At(s, long.Parse(at.Substring(at.IndexOf(':') + 1))); int best = 0;
                Fill(s, top, false, "", 0); Draws(s, top, d => best = Math.Max(best, d.Materials.Any(m => MaterialName(s.File, m).StartsWith("M_")) ? 2 : 1)); return best;
            }
            catch (Exception e) { if (!Broken(e)) throw; return 0; }
        }

        // Puts together the people the records describe, and lists their clothes in each colour.
        void Students(List<string[]> starts, List<Found> list, CancellationToken cancel)
        {
            string configs = Pack("configs_"), common = Pack("configs-common"); if (configs == null) return;
            ReadDyes(); if (dyes == null) return;
            int order = starts.FindIndex(s => s[0] == configs);
            var modules = new Dictionary<long, Module>(); var file = Open(configs);
            file.Each(k => k == RecordKind, cancel, (id, kind, r) =>
            {
                try { r.P += 28; string n = r.S(); if (Regex.IsMatch(n, "^(Root_CharModule|RootModule|CharModule)_")) modules[id] = ReadModule(n, r); }
                catch (Exception e) { if (!Broken(e)) throw; }
            });
            var hair = new Dictionary<string, List<string>>(); var skins = new List<string>[3];
            if (common != null) Open(common).Each(k => k == RecordKind, cancel, (id, kind, r) =>
            {
                try
                {
                    r.P += 28; string n = r.S();
                    if (n == "Config_HairMaterials")
                    {
                        r.I();
                        for (int i = r.Count(24); i > 0; i--)
                        {
                            string one = Letters(r), two = Letters(r); var coats = new List<string>();
                            for (int k = r.Count(12); k > 0; k--) { r.I(); int floats = r.Count(4); r.P += 4 * floats; for (int c = r.Count(12); c > 0; c--) coats.Add(Letters(r)); }
                            hair[one] = coats; if (two != "") hair[two] = coats;
                        }
                    }
                    else if (n == "Config_CharacterModule") { r.I(); r.Ref(); for (int k = 0; k < 3; k++) { skins[k] = new List<string>(); for (int c = r.Count(12); c > 0; c--) skins[k].Add(Letters(r)); } }
                }
                catch (Exception e) { if (!Broken(e)) throw; }
            });
            cancel.ThrowIfCancellationRequested();

            // A few hairstyles have no colours listed. They get the ones most others have.
            var usual = hair.Values.Where(x => x.Count > 0).GroupBy(x => string.Join("/", x)).OrderByDescending(x => x.Count()).ThenBy(x => x.Key, StringComparer.Ordinal).Select(x => x.First()).FirstOrDefault();
            if (usual != null) foreach (string id in hair.Where(x => x.Value.Count == 0).Select(x => x.Key).ToList()) hair[id] = usual;
            // Where each piece is.
            var catalog = Catalog(); var need = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase); var place = new Dictionary<string, string>();
            foreach (var a in modules.Values.SelectMany(m => m.Variants).SelectMany(v => v.Value)) { string path; if (catalog.TryGetValue(a.Id, out path)) { List<string> l; if (!need.TryGetValue(path, out l)) need[path] = l = new List<string>(); if (!l.Contains(a.Id + "|" + a.Name)) l.Add(a.Id + "|" + a.Name); } }
            foreach (var s in starts.Where(x => !Regex.IsMatch(Path.GetFileName(x[2]), "^(audio|video|fonts|animations|catalog|scenes|local|ui)", RegexOptions.IgnoreCase)))
            {
                cancel.ThrowIfCancellationRequested();
                try
                {
                    var f = Open(s[0]);
                    Contents(f, (path, to) =>
                    {
                        List<string> l; if (f.Kind(to.Id) != ThingKind || !need.TryGetValue(path, out l)) return;
                        try
                        {
                            string n; bool on; long at = ReadThing(f.Get(to.Id, ThingKind), out n, out on).FirstOrDefault(c => f.Kind(c) == PlaceKind); if (at == 0) return;
                            bool root = ReadPlace(at, f.Get(at, PlaceKind)).FatherId == 0;
                            foreach (string x in l) { string id = x.Substring(0, 32); if (root || !place.ContainsKey(id) && Clean(n) == x.Substring(33)) place[id] = f.Name + ":" + at; }
                        }
                        catch (Exception e) { if (!Broken(e)) throw; }
                    });
                }
                catch (Exception e) { if (!Broken(e)) throw; }
            }

            Func<string, string> dye = id => { int i; return dyes.Place.TryGetValue(id, out i) ? "*:" + i : "0"; };
            Func<Asset, string, string> coat = (a, who) =>
            {
                List<string> all = a.Coats;
                if (a.Wants == 2) hair.TryGetValue(a.Id, out all); else if (a.Wants == 1) all = skins[0]; else if (a.Wants == 4) all = skins[1]; else if (a.Wants == 3) all = skins[2];
                var there = (all ?? a.Coats).Select(dye).Where(x => x != "0").ToList();
                return there.Count == 0 ? "0" : there[Pick(a.Wants == 1 || a.Wants == 3 || a.Wants == 4 ? who : who + a.Name, there.Count)];
            };
            foreach (var root in modules.Values.OrderBy(m => m.Name, StringComparer.Ordinal))
            {
                bool any = root.Name.StartsWith("Root"); if (!any && !Regex.IsMatch(root.Name, "VIP|Influencer|ist$|ist_|Drummer|DJ|Saxophone|Gig|Dancer$|Knight$|Student|ArtRender")) continue;
                if (Regex.IsMatch(root.Name, "Naked|Nude", RegexOptions.IgnoreCase)) continue;
                string label = Regex.Replace(root.Name, "^(Root_CharModule|RootModule|CharModule)_", ""); var made = new HashSet<string>(); var mine = new List<Found>(); bool both = !Regex.IsMatch(label, "(^|_)([MF]|Male|Female)(_|$)");
                foreach (int bit in both ? new[] { 2, 1 } : new[] { Regex.IsMatch(label, "(^|_)(M|Male)(_|$)") ? 1 : 2 })
                    for (int version = 0; version < (any ? 4 : 1); version++)
                    {
                        string who = label + version; var wears = new List<Asset>();
                        Action<Module, int> wear = null;
                        wear = (m, depth) =>
                        {
                            if (depth > 12 || wears.Count > 200) return;
                            var v = m.Variants.Where(x => (x.Key & bit) != 0).ToList(); if (v.Count > 0) wears.AddRange(v[Pick(who + m.Name, v.Count)].Value);
                            for (int i = 0; i < m.Kids.Count; i++) { Module kid; var k = m.Kids[i]; if ((k.Key & bit) != 0 && k.Value.Count > 0 && modules.TryGetValue(k.Value[Pick(who + m.Name + i, k.Value.Count)], out kid)) wear(kid, depth + 1); }
                        };
                        wear(root, 0);
                        wears = wears.GroupBy(a => a.Name + a.Id).Select(x => x.First()).Where(a => place.ContainsKey(a.Id)).ToList();
                        int kinds = wears.Aggregate(0, (x, a) => x | a.Kind);
                        if ((kinds & 11) != 11 || wears.Any(a => Regex.IsMatch(a.Name, "Nude|Naked", RegexOptions.IgnoreCase))) continue;   // a head, clothes and shoes
                        string item = string.Join(";", wears.Select(a => place[a.Id] + "," + coat(a, who) + ",0"));
                        if (!made.Add(item)) continue;
                        mine.Add(new Found { File = configs, Name = label + "|" + bit + "|" + (any ? " " + (version + 1) : ""), Key = "person|" + item, Place = "Other", Order = order, Prefab = true, Worn = item, Folder = "Characters/People and outfits" });
                    }
                bool two = mine.Any(f => f.Name.Contains("|1|")) && mine.Any(f => f.Name.Contains("|2|"));
                foreach (var f in mine) f.Name = f.Name.Replace("|1|", two ? " - M" : "").Replace("|2|", two ? " - F" : "");
                list.AddRange(mine);
            }

            var told = new Dictionary<int, string>(); var listed = new HashSet<string>();
            var wardrobe = modules.Values.SelectMany(m => m.Variants).SelectMany(v => v.Value).Where(a => place.ContainsKey(a.Id) && a.Wants != 1 && a.Wants != 4 && !Bare.IsMatch(a.Name) && !Regex.IsMatch(a.Name, @"_Head_V\d|_Eyes?_|_Teeth_|_Ears_")).GroupBy(a => a.Name + "|" + a.Id);
            foreach (var same in wardrobe.OrderBy(x => x.Key, StringComparer.Ordinal))
            {
                cancel.ThrowIfCancellationRequested();
                var a = same.First(); List<string> all = same.SelectMany(x => x.Coats).Distinct().ToList(), more; if (hair.TryGetValue(a.Id, out more)) all = all.Concat(more).Distinct().ToList();
                var dyed = all.Select(dye).Where(x => x != "0").Distinct().ToList(); int state = Finished(place[a.Id]); if (state == 0) continue; if (dyed.Count == 0 && state == 2) dyed.Add("0");
                foreach (string d in dyed)
                {
                    string worn = place[a.Id] + "," + d + ",0", look = ""; if (!listed.Add(worn)) continue;
                    if (d != "0") { int i = int.Parse(d.Substring(2)); if (!told.TryGetValue(i, out look)) { try { look = ClothName(i); } catch (Exception e) { if (!Broken(e)) throw; look = ""; } told[i] = look; } }
                    list.Add(new Found { File = configs, Name = Clean(a.Name) + (look != "" ? " - " + look : ""), Key = "worn|" + worn, Place = "Other", Order = order, Prefab = true, Worn = worn, Folder = "Characters/Clothes and hair" });
                }
            }
        }
    }
}
