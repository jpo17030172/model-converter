using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Media3D;

namespace ModelConverter
{
    // Underground Garage keeps its cars and engines as hundreds of loose parts, with a map for each that says where every part goes.
    // The maps are listed as whole cars and engines, put together from the parts they first have.
    public partial class Unreal
    {
        static readonly Regex Linked = new Regex(@"/SocketMaps/Reimported/(?:FbxScene_(?:Car|Engine)_)?(ST\d\d)_Linked\.uasset$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        // Shapes for bumping into, for holding other parts and for drawing on, the sky, bare dummies and what the makers tried things out with.
        static readonly Regex Spare = new Regex(@"/PCC_Baked/|/UltraDynamicSky/|/TempTestAssets/|/CC_Test/|Mannequin|/PlaneCut[^/]*$|/Skeletal/|/ST\d\d_Bone_[^/]*$|/SM_(Sky|Space_|Nebula)[^/]*$|_LODGroup\.uasset$|/ThirdPerson", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        Dictionary<string, string> families;   // the names that cars and engines have in the game, by their number

        void Families()
        {
            families = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var told = new Regex(@"/Items/Items_Reimport/(?:[^/]*/)*(ST\d\d)_(?:Frame|EngineBlock|Hood|OilPan)_[^/]*\.uasset$", RegexOptions.IgnoreCase);
            foreach (var group in files.Keys.Where(k => k.Contains("/Items_Reimport/") && told.IsMatch(k)).GroupBy(k => told.Match(k).Groups[1].Value.ToUpperInvariant()))
            {
                string code = group.Key, item = group.OrderBy(k => k, StringComparer.Ordinal).First();
                try
                {
                    string family = Load(item).Names.FirstOrDefault(n => n.StartsWith("PartFamily.") && n != "PartFamily.Utility");
                    if (family != null) families[code] = Regex.Replace(family.Substring("PartFamily.".Length), "[\\\\/:*?\"<>|]", " ").Trim();
                }
                catch (Exception e) { if (!Damaged(e) && !(e is IOException)) throw; }
            }
        }

        string Family(string code) { string name; code = code.ToUpperInvariant(); return families.TryGetValue(code, out name) ? name + " (" + code + ")" : code; }

        // The loose parts of a car or an engine, and those that fit all of them, by name.
        Dictionary<string, string> Loose(string code)
        {
            var list = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var where = new Regex(@"/UndergroundGarage/Models/(New(Cars|Engines)_Reimport/" + code + "(_Replace)?/|Utilities_(Reimport|Linked)/)", RegexOptions.IgnoreCase);
            foreach (var path in files.Keys.Where(k => k.EndsWith(".uasset", StringComparison.OrdinalIgnoreCase) && where.IsMatch(k)).OrderBy(k => k.IndexOf("/" + code + "/", StringComparison.OrdinalIgnoreCase) < 0).ThenBy(k => k, StringComparer.OrdinalIgnoreCase))
            {
                string name = Path.GetFileNameWithoutExtension(path);
                if (!list.ContainsKey(name)) list[name] = path;
            }
            return list;
        }

        partial class Builder
        {
            class Socket { public string Name; public Matrix3D Place = Matrix3D.Identity; }

            // A socket has its place among values that say which they are, then its name.
            static Socket Hole(Package package, Thing thing)
            {
                var d = package.Data;
                int end = Math.Min(d.Length, thing.At + thing.Size);
                for (int p = thing.At + 4; p < Math.Min(thing.At + 60, end - 34); p++)
                {
                    var given = new List<int>(); int at = p, next = 0; bool good = true, last = false;   // which of turn, move and scale there are
                    while (good && !last && at < p + 6)
                    {
                        int v = BitConverter.ToUInt16(d, at), count = v >> 9; at += 2; last = (v & 256) != 0; next += v & 127;
                        good = (v & 128) == 0 && count > 0 && next + count <= 3;
                        for (; good && count > 0; count--) given.Add(next++);
                    }
                    if (!good || !last || at + given.Sum(i => i == 0 ? 32 : 24) + 8 > end) continue;
                    double[] turn = { 0, 0, 0, 1 }, move = { 0, 0, 0 }, scale = { 1, 1, 1 };
                    foreach (int i in given) { var to = i == 0 ? turn : i == 1 ? move : scale; for (int k = 0; k < to.Length; k++, at += 8) to[k] = BitConverter.ToDouble(d, at); }
                    double length = turn.Sum(t => t * t);
                    if (!(Math.Abs(length - 1) < 0.01) || !move.All(m => Math.Abs(m) < 2000) || !scale.All(m => m > 0.05 && m < 20)) continue;
                    int name = BitConverter.ToInt32(d, at), number = BitConverter.ToInt32(d, at + 4);
                    if (name < 0 || name >= package.Names.Length || number < 0 || number > 9999 || !package.Names[name].Contains("_")) continue;
                    // The same swap of Y and Z as for the points turns a rotation the other way round.
                    var m4 = Matrix3D.Identity;
                    m4.Scale(new Vector3D(scale[0], scale[2], scale[1]));
                    var q = new Quaternion(-turn[0], -turn[2], -turn[1], turn[3]); q.Normalize(); m4.Rotate(q);
                    m4.Translate(new Vector3D(move[0] / 100, move[2] / 100, move[1] / 100));
                    return new Socket { Name = Name(package.Names, name, number), Place = m4 };
                }
                return null;
            }

            // The part that a socket has at first: the plainest one of its kind that is made for this place.
            static string Fitting(Dictionary<string, string> loose, string code, string socket)
            {
                string path;
                if (loose.TryGetValue(socket, out path)) return path;
                var m = Regex.Match(socket, @"^([^_]+)_([^_]+)_(.+)$");
                if (!m.Success) return null;
                string kind = m.Groups[2].Value, rest = m.Groups[3].Value;
                string head = "(" + m.Groups[1].Value + "|" + code + "_Utilities)_" + kind.Replace("ValvesSprings", "Valves?Springs");
                var near = loose.Keys.Where(k => k.IndexOf(kind.Substring(0, 4), StringComparison.OrdinalIgnoreCase) >= 0).OrderBy(k => k, StringComparer.OrdinalIgnoreCase).ToList();
                // The names of places say more than those of parts: "FLX" can be filled by one for "FL", for "L", or for anywhere.
                var tails = new List<string> { rest };
                var sub = Regex.Match(rest, "^(.+?)(_[A-Z]_part)$");
                string stem = sub.Success ? sub.Groups[1].Value : rest, end = sub.Groups[2].Value;
                if (Regex.IsMatch(stem, "_[A-Z]{2}$")) tails.Add((stem = stem.Substring(0, stem.Length - 3)) + end);
                if (Regex.IsMatch(stem, "^[FB]?[LRX]?X$")) foreach (var less in new[] { stem.TrimEnd('X'), Regex.Match(stem, "[LR]").Value, "X" }) if (less != "") tails.Add(less + end);
                // These are many of the same.
                if (sub.Success && Regex.IsMatch(kind, "^(Valve|RodCaps|CamshaftHolder|CrankshaftMount|PushRods)")) { foreach (var tail in tails.ToList()) tails.Add(tail.Replace(end, "")); tails.Add(stem + "_part"); tails.Add("X_part"); }
                foreach (var more in new[] { "", @"(_(?!part)[A-Z]{2})*\d?" })
                    foreach (var tail in tails)
                    {
                        var fits = new Regex(@"^(Car_ST\d\d_\w+?_)?" + head + @"(_Stock)*(_var\d+)?_" + tail + more + @"(_\d{3})?$", RegexOptions.IgnoreCase);
                        string best = near.FirstOrDefault(k => fits.IsMatch(k));
                        if (best != null) return loose[best];
                    }
                if (loose.TryGetValue("Car_" + code + "_" + kind, out path)) return path;
                // What a car can't do without, but doesn't have in its plainest kind.
                if (!Regex.IsMatch(kind, "^(Frame|Windshield|RearWindow|SideSkirt|Fender|QuarterPanel|BumperFront|BumperRear|Hatch|Hood|Door)$")) return null;
                var any = new Regex("^" + head + @"_(Sport|Luxury)_var\d+_(" + rest + @"|X)(_\d{3})?$", RegexOptions.IgnoreCase);
                string other = near.FirstOrDefault(k => any.IsMatch(k));
                return other == null ? null : loose[other];
            }
            void Assemble(Package package)
            {
                limit = 1024;
                string code = Linked.Match(package.Path).Groups[1].Value.ToUpperInvariant();
                var loose = game.Loose(code);
                var sockets = new Dictionary<string, Matrix3D>(StringComparer.OrdinalIgnoreCase);
                var small = new List<Socket>();
                foreach (var thing in package.Things)
                {
                    if (!thing.Kind.Contains("ModularSocket") || thing.Kind.Contains("Screw")) continue;
                    var one = Hole(package, thing);
                    if (one == null) continue;
                    if (thing.Kind.Contains("SubPart")) small.Add(one);
                    else sockets[one.Name.StartsWith("WheelSubItem_") && sockets.ContainsKey(one.Name) ? one.Name + "_2" : one.Name] = one.Place;   // two wheels can have the same name by mistake
                }
                foreach (var main in new[] { "Frame", "EngineBlock" }) if (!sockets.ContainsKey(code + "_" + main + "_X")) sockets[code + "_" + main + "_X"] = Matrix3D.Identity;   // the one that the others hang on
                foreach (var one in small.OrderBy(o => o.Name.Length))
                {
                    var own = Regex.Match(one.Name, "^(.+)_[A-Z]_part$");
                    Matrix3D under;
                    if (own.Success && sockets.TryGetValue(own.Groups[1].Value, out under)) sockets[one.Name] = one.Place * under;
                }
                // Lights under the car, nitro, and places that take one of several: for driving the front, all or the back wheels, with or without a turbo.
                foreach (var name in sockets.Keys.Where(k => Regex.IsMatch(k, "^Utilities_(Neon|Nitro)|_(ON|OFF|BD)$|^/Game/|^Socket_")).ToList()) sockets.Remove(name);
                foreach (var set in new[] { new[] { "IA", "IB", "IC" }, new[] { "MS", "MR" }, new[] { "DR", "DF", "DP" }, new[] { "ES", "EB" }, new[] { "TF", "TT", "TS" } })
                {
                    var any = new Regex("^(.*)_(" + string.Join("|", set) + ")(_[A-Z]_part)?$");
                    foreach (var group in sockets.Keys.Where(k => any.IsMatch(k)).GroupBy(k => set[0] == "TF" ? "" : any.Match(k).Groups[1].Value).ToList())
                    {
                        string keep = set.First(e => group.Any(k => any.Match(k).Groups[2].Value == e));
                        foreach (var name in group.Where(k => any.Match(k).Groups[2].Value != keep)) sockets.Remove(name);
                    }
                }
                string size = sockets.Keys.Any(k => k.StartsWith(code + "_BrakeDrum_")) ? "12" : "17";   // of the wheels, in inches: the player chooses them, and only the smallest car has drum brakes of its own
                var whole = new Dictionary<string, Part>(); var used = new HashSet<string>();
                foreach (var socket in sockets)
                {
                    string wheel = Regex.Match(socket.Key, "^WheelSubItem_(Rim|Tire)_").Groups[1].Value, path = null;
                    if (wheel != "") { path = loose.Where(k => Regex.IsMatch(k.Key, "^Utilities_" + wheel + @"_Stock_var\d+_X_Cal" + size + "$", RegexOptions.IgnoreCase)).OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase).Select(k => k.Value).FirstOrDefault(); }
                    else path = Fitting(loose, code, socket.Key);
                    var at = socket.Value;
                    if (path == null || !used.Add(path + "|" + Math.Round(at.OffsetX, 3) + "|" + Math.Round(at.OffsetY, 3) + "|" + Math.Round(at.OffsetZ, 3))) continue;
                    model.Parts.Clear();
                    try { Read(path); }
                    catch (Exception e) { if (!Damaged(e)) throw; model.Missing++; continue; }
                    foreach (var part in model.Parts)
                    {
                        string material = Regex.Replace(part.Material, @"_\d$", ""), key = material + "|" + part.ImageName + "|" + part.Color + "|" + part.Transparent;
                        Part all;
                        if (!whole.TryGetValue(key, out all))
                        {
                            whole[key] = all = new Part { Material = material, Image = part.Image, ImageName = part.ImageName, Color = part.Color, Transparent = part.Transparent };
                            for (int i = 2; whole.Values.Any(p => p != all && p.Material == all.Material); i++) all.Material = material + "_" + i;
                            all.TextureMaps.AddRange(part.TextureMaps);
                        }
                        int from = all.Points.Count;
                        all.Points.AddRange(part.Points.Select(p => socket.Value.Transform(p)));
                        all.Normals.AddRange(part.Normals.Select(n => { var t = socket.Value.Transform(n); if (t.LengthSquared > 0) t.Normalize(); return t; }));
                        all.Uvs.AddRange(part.Uvs);
                        all.Faces.AddRange(part.Faces.Select(f => f.Select(c => c + from).ToArray()));
                    }
                }
                model.Parts.Clear();
                model.Parts.AddRange(whole.Values);
            }
        }
    }
}