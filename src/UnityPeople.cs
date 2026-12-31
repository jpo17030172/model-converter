using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Media.Media3D;

namespace ModelConverter
{
    // Two Point Hospital keeps people in pieces without colours: hair, coats, trousers. Its records say which pieces make up a
    // doctor or a clown (CharModule), and which materials a piece can have (MatSelection, MeshMaterialBindings).
    public partial class Unity
    {
        const int RecordKind = 114;

        static readonly Regex Bare = new Regex(@"Nude|_Body_|_Body$|_Hands_|_Skin_|Short_Legs|Legs_Gown|Cavemen$|_W_Feet$|^CHR_Unique_Zara_Body", RegexOptions.IgnoreCase);   // not listed by themselves
        static readonly Regex Uncovered = new Regex("Nude|Body_Boxing", RegexOptions.IgnoreCase);   // nor somebody who wears nothing over these

        // Somebody with nothing but these is a head with a hat, or a leg in plaster; what is special about them is among the clothes.
        static readonly Regex Extra = new Regex(@"Head_BS|_Hands_|_Hair_|_Hat_|^CHR_\w+_FF_|^CHR_(FF|LF|LC)_|_(LF|LC)_|Cast|Skin|Shoe|Boot|Prop_|Headset|_Arm(_|$)|_Hat|Mask|Gloves|Headcrab|Helmet|Camel_Toe|Short_Legs|Caveman_Head|SquareEyes|Head_Frog", RegexOptions.IgnoreCase);

        class Worn { public long Thing; public int Wants; public long First, Second; }

        static int Pick(string s, int n) { int h = 17; foreach (char c in s) h = unchecked(h * 31 + c); return (h & 0x7FFFFFFF) % n; }

        // What a material's name adds to the name of the thing that has it: "M_CHR_F_Hair_Bob_Red_V1" on "CHR_F_Hair_Bob_V1" is "Red".
        static string Difference(string name, string material)
        {
            var has = new HashSet<string>(name.Split('_', ' '), StringComparer.OrdinalIgnoreCase);
            var words = Clean(material).Split('_').Where(w => w != "" && !has.Contains(w) && !Regex.IsMatch(w, "^(M|T|F|MF|CHR|Mod|LS|SS|LC|LF|O|B|UN|FF|Internal|Staight|V1)$", RegexOptions.IgnoreCase));
            return string.Join("_", words);
        }

        // Finds the pieces and the people in a file, and tells which things need no row without their colours.
        HashSet<long> Wardrobe(UnityFile file, Dictionary<long, Node> nodes, int order, List<Found> list, CancellationToken cancel)
        {
            var dressed = new HashSet<long>();
            var choices = new Dictionary<long, List<long>>(); var coats = new Dictionary<long, List<long>>(); var tones = new Dictionary<long, Dictionary<long, long>>(); var people = new List<KeyValuePair<string, UnityReader>>();
            var place = nodes.Values.GroupBy(n => n.Thing).ToDictionary(g => g.Key, g => g.First());
            file.Each(k => k == RecordKind, cancel, (id, kind, r) =>
            {
                try
                {
                    r.P += 28; int at = r.P; int length = BitConverter.ToInt32(r.D, at); if (length < 8 || length > 120) return;
                    string name = r.S();
                    if (name.StartsWith("MatSelection_"))
                    {
                        r.I(); var all = new List<long>();
                        for (int n = r.Count(32); n > 0; n--) { r.P += 8; var m = r.Ref(); r.Ref(); if (m.File == 0 && m.Id != 0 && file.Kind(m.Id) == MaterialKind) all.Add(m.Id); }
                        choices[id] = all;
                    }
                    else if (name.StartsWith("MatSkinSelection_"))   // one for each colour of skin
                    {
                        r.I(); var all = tones[id] = new Dictionary<long, long>();
                        for (int n = r.Count(40); n > 0; n--) { var skin = r.Ref(); r.I(); var m = r.Ref(); r.Ref(); if (m.File == 0 && m.Id != 0) all[skin.Id] = m.Id; }
                    }
                    else if (name.StartsWith("MeshMaterialBindings_"))
                    {
                        r.I();
                        for (int n = r.Count(24); n > 0; n--)
                        {
                            var g = r.Ref(); var m = r.Ref(); if (g.File != 0 || m.File != 0 || file.Kind(m.Id) != MaterialKind) continue;
                            List<long> l; if (!coats.TryGetValue(g.Id, out l)) coats[g.Id] = l = new List<long>(); if (!l.Contains(m.Id)) l.Add(m.Id);
                        }
                    }
                    else if (name.StartsWith("CharModule_")) people.Add(new KeyValuePair<string, UnityReader>(name.Substring(11), file.Get(id, RecordKind)));
                }
                catch (Exception e) { if (!Broken(e)) throw; }
            });
            if (people.Count == 0) return dressed;

            var skins = new List<long>(); long eyes = 0;
            file.Each(k => k == MaterialKind, cancel, (id, kind, r) => { string n; try { n = r.S(); } catch (Exception e) { if (!Broken(e)) throw; return; } if (Regex.IsMatch(n, @"^M_CHR_Mod_SkinTone_\d$")) skins.Add(id); else if (n == "M_CHR_Mod_Eyes_Brown_V1" || eyes == 0 && Regex.IsMatch(n, "^M_CHR_Mod_Eye(s|_|$)(?!lid)")) eyes = id; });

            Func<long, string> title = id => { var x = new UnityRef { Id = id }; return MaterialName(file, x); };
            var seconds = new Dictionary<string, long>(); var bases = new Dictionary<string, List<Worn>>();
            foreach (var person in people.OrderBy(p => Regex.IsMatch(p.Key, "^[FM]_") ? 0 : 1).ThenBy(p => p.Key, StringComparer.Ordinal))
            {
                try
                {
                    var r = person.Value; r.P += 28; r.S(); r.I(); r.S();
                    int kinds = r.Count(12);
                    for (int v = 0; v < kinds; v++)
                    {
                        r.P += 8; var wears = new List<Worn>(); var names = new List<string>();
                        for (int n = r.Count(72); n > 0; n--)
                        {
                            var g = r.Ref(); r.I(); int wants = r.I(); var a = r.Ref(); var b = r.Ref(); r.I(); var c = r.Ref(); r.P += 12;
                            Node node; if (g.File != 0 || !place.TryGetValue(g.Id, out node)) continue;
                            if (Uncovered.IsMatch(node.Name)) names.Add(node.Name); if (node.Count == 0) continue;
                            List<long> first, second; choices.TryGetValue(a.Id, out first); choices.TryGetValue(c.Id, out second);
                            string thing = Clean(node.Name); string who = person.Key + v;
                            if (first != null && first.Count > 0 && wants == 0)
                            {
                                List<long> l; if (!coats.TryGetValue(g.Id, out l)) coats[g.Id] = l = new List<long>();
                                foreach (long m in first) { if (!l.Contains(m)) l.Add(m); if (second != null && second.Count > 0) seconds[g.Id + "|" + m] = second[0]; }
                            }
                            var w = new Worn { Thing = g.Id, Wants = wants };
                            if (wants == 0 && first != null && first.Count > 0) w.First = first[Pick(who + thing, first.Count)];
                            else if (wants == 1 || wants == 4)
                            {
                                Dictionary<long, long> tone; long skin = skins.Count > 0 ? skins[Pick(who, skins.Count)] : 0; w.First = skin;
                                if (wants == 4 && tones.TryGetValue(b.Id, out tone) && tone.ContainsKey(skin)) w.First = tone[skin];
                            }
                            if (second != null && second.Count > 0) w.Second = second[0]; else if (thing.Contains("Head_BS")) w.Second = eyes; else { long glass; if (seconds.TryGetValue(g.Id + "|" + w.First, out glass)) w.Second = glass; }
                            wears.Add(w); names.Add(thing);
                        }
                        if (wears.Count < 2 || names.Any(n => Uncovered.IsMatch(n)) || names.Any(n => n == "CHR_F_Cavemen") && !names.Any(n => Regex.IsMatch(n, "Top|Tunic"))) continue;
                        if (person.Key.EndsWith("_FootballCrazy")) { bases[person.Key] = wears; continue; }   // the player; the kits come by themselves
                        List<Worn> player; if (bases.TryGetValue(Regex.Replace(person.Key, @"_V\d+$", ""), out player)) wears.AddRange(player);
                        if (names.All(n => Bare.IsMatch(n) || Extra.IsMatch(n))) continue;
                        // Hair takes one colour of those its records give it.
                        foreach (var w in wears) { List<long> l; if (w.Wants == 2 && coats.TryGetValue(w.Thing, out l)) w.First = l[Pick(person.Key + v, l.Count)]; }
                        string label = person.Key; if (!Regex.IsMatch(label, "(^|_)[MF](_|$)")) label += names.Any(n => n.StartsWith("CHR_F_")) ? " - F" : names.Any(n => n.StartsWith("CHR_M_")) ? " - M" : "";
                        string item = string.Join(";", wears.Select(w => place[w.Thing].Id + "," + w.First + "," + w.Second));
                        list.Add(new Found { File = file.Name, Id = place[wears[0].Thing].Id, Name = label, Key = "person|" + person.Key + "|" + string.Join(";", wears.Select(w => Clean(place[w.Thing].Name) + "," + w.Wants).ToArray()), Place = "Other", Order = order, Prefab = true, Worn = item, Folder = "Characters/People and outfits" });
                    }
                }
                catch (Exception e) { if (!Broken(e)) throw; }
            }
            foreach (var coat in coats)
            {
                Node n; if (!place.TryGetValue(coat.Key, out n) || n.Count == 0) continue;
                dressed.Add(n.Id);
                string name = Clean(n.Name); if (Bare.IsMatch(name) || Hidden.IsMatch(name) || name.Contains("Head_BS")) continue;
                foreach (long m in coat.Value)
                {
                    string more = coat.Value.Count > 1 ? Difference(name, title(m)) : ""; long second; seconds.TryGetValue(coat.Key + "|" + m, out second);
                    list.Add(new Found { File = file.Name, Id = n.Id, Name = name + (more != "" ? " - " + more : ""), Key = "worn|" + name + "|" + title(m), Place = "Other", Order = order, Prefab = true, Worn = n.Id + "," + m + "," + second, Folder = Regex.IsMatch(name, "^CHR_") ? "Characters/Clothes and hair" : null });
                }
            }
            return dressed;
        }

        // Somebody, put together from pieces.
        ModelData Dress(string name, string worn)
        {
            var model = new ModelData(); var parts = new Dictionary<string, Part>();
            foreach (string piece in worn.Split(';'))
            {
                try
                {
                    var ids = piece.Split(','); string from = name; int colon = ids[0].IndexOf(':'); bool dyed = ids[1].StartsWith("*:");
                    if (colon > 0) { from = ids[0].Substring(0, colon); ids[0] = ids[0].Substring(colon + 1); }
                    long first = dyed ? 0 : long.Parse(ids[1]), second = long.Parse(ids[2]);
                    var s = new Scene { File = Open(from) }; var top = At(s, long.Parse(ids[0])); var cloth = dyed ? Elsewhere("*", long.Parse(ids[1].Substring(2))) : new UnityRef();
                    Fill(s, top, false, "", 0);
                    Draws(s, top, d =>
                    {
                        if (dyed) for (int i = 0; i < d.Materials.Length; i++) d.Materials[i] = cloth;
                        if (first != 0) d.Materials[0] = new UnityRef { Id = first };
                        if (second != 0) { if (d.Materials.Length > 1) d.Materials[1] = new UnityRef { Id = second }; else d.Materials = new[] { d.Materials[0], new UnityRef { Id = second } }; }
                    });
                    Draw(s, top, model, parts);
                }
                catch (Exception e) { if (!Broken(e)) throw; model.Missing++; }
            }
            return model;
        }

        static void Draws(Scene s, Node n, Action<Drawn> each) { if (n.Draw != null && !s.Far.Contains(n.Draw.Id) && n.Draw.Materials.Length > 0) each(n.Draw); foreach (var k in n.Kids) Draws(s, k, each); }
    }
}
