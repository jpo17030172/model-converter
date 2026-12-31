using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows;
using System.Windows.Media.Media3D;

namespace ModelConverter
{
    // Games made with Unreal Engine 5.2, like RoboCop: Rogue City, 5.4 ("Late"), like Firefighting Simulator - Ignite, and 5.6 ("Latest"), like Fernbus Simulator. The archives are nearly the same as in 4.27, but values are stored
    // without their names, so where each one is has to be known here, and most shapes have a finer version called "Nanite".
    public partial class Unreal
    {
        // ---- Packages ----

        // A list of names: how many, how long together, a check for each, then the size of each.
        static string[] Batch(byte[] d, ref int at)
        {
            int count = BitConverter.ToInt32(d, at);
            at += 4;
            if (count == 0) return new string[0];
            if (count < 0 || count > d.Length / 10) throw new InvalidDataException();
            int sizes = at + 12 + 8 * count;
            var names = new string[count];
            at = sizes + 2 * count;
            for (int i = 0; i < count; i++)
            {
                int size = (d[sizes + 2 * i] & 0x7F) << 8 | d[sizes + 2 * i + 1];
                bool wide = (d[sizes + 2 * i] & 0x80) != 0;
                names[i] = wide ? Encoding.Unicode.GetString(d, at, 2 * size) : Encoding.UTF8.GetString(d, at, size);
                at += wide ? 2 * size : size;
            }
            return names;
        }

        void ReadScripts5(byte[] d)
        {
            int at = 0;
            var table = Batch(d, ref at);
            for (int i = BitConverter.ToInt32(d, at), p = at + 4; i > 0; i--, p += 32)
                scripts[BitConverter.ToUInt64(d, p + 8)] = Name(table, BitConverter.ToInt32(d, p), BitConverter.ToInt32(d, p + 4));
        }

        // Which packages each package needs. That is kept apart from them, once for each archive.
        readonly Dictionary<string, ulong[]> needs = new Dictionary<string, ulong[]>(StringComparer.OrdinalIgnoreCase);

        void ReadNeeds(Container c)
        {
            int one = Array.IndexOf(c.Kinds, (byte)6);
            if (one < 0) return;
            byte[] d;
            using (var stream = WarThunder.OpenShared(c.File)) d = Read(stream, c, one, 0, c.Size[one]);
            if (BitConverter.ToUInt32(d, 0) != 0x496F436E) throw new InvalidDataException();
            int count = BitConverter.ToInt32(d, 16), ids = 20, rows = checked(ids + 8 * count + 4), wide = c.Late ? 16 : 24;
            if (count < 0 || rows + (long)wide * count > d.Length) throw new InvalidDataException();
            for (int i = 0; i < count; i++)
            {
                string path;
                if (!packages.TryGetValue(BitConverter.ToUInt64(d, ids + 8 * i), out path) || files[path].Container != c) continue;
                int p = rows + wide * i + (c.Late ? 0 : 8), many = BitConverter.ToInt32(d, p), from = checked(p + BitConverter.ToInt32(d, p + 4));
                if (many < 0 || from < 0 || from + 8L * many > d.Length) continue;
                var list = new ulong[many];
                Buffer.BlockCopy(d, from, list, 0, 8 * many);
                needs[path] = list;
            }
        }

        Package Parse5(string path, byte[] d, bool late, bool latest)
        {
            Func<int, int> num = p => BitConverter.ToInt32(d, p);
            int head = num(4), hashesAt = num(24), importsAt = num(28), thingsAt = num(32), stepsAt = num(36), graphAt = num(40), at = latest ? 60 : late ? 52 : 44;
            if (num(0) != 0 || hashesAt < at || importsAt < hashesAt || thingsAt < importsAt || stepsAt < thingsAt || graphAt < stepsAt || head < graphAt || head > d.Length) throw new InvalidDataException();
            var package = new Package { Path = path, Data = d, New = true, Late = late, Latest = latest, Names = Batch(d, ref at), Imports = new ulong[(thingsAt - importsAt) / 8], Things = new Thing[(stepsAt - thingsAt) / Row] };
            if (late) { long fill = BitConverter.ToInt64(d, at); if (fill < 0 || fill > 64) throw new InvalidDataException(); at += 8 + (int)fill; }
            long size = BitConverter.ToInt64(d, at);
            if (size < 0 || at + 8 + size > hashesAt) throw new InvalidDataException();
            package.Bulks = new Bulk[size / 32];
            for (int i = 0, p = at + 8; i < package.Bulks.Length; i++, p += 32) package.Bulks[i] = new Bulk { At = BitConverter.ToInt64(d, p), Size = BitConverter.ToInt64(d, p + 16), Flags = num(p + 24) };
            package.Hashes = new ulong[(importsAt - hashesAt) / 8];
            for (int i = 0; i < package.Hashes.Length; i++) package.Hashes[i] = BitConverter.ToUInt64(d, hashesAt + 8 * i);
            for (int i = 0; i < package.Imports.Length; i++) package.Imports[i] = BitConverter.ToUInt64(d, importsAt + 8 * i);
            for (int i = 0, p = thingsAt; i < package.Things.Length; i++, p += Row)
            {
                string kind;
                scripts.TryGetValue(BitConverter.ToUInt64(d, p + 32), out kind);
                package.Things[i] = new Thing { Name = Name(package.Names, num(p + 16), num(p + 20)), Kind = kind ?? "", Size = checked((int)BitConverter.ToInt64(d, p + 8)), Id = BitConverter.ToUInt64(d, p + 56) };
                if (late) { int fore = latest ? 0 : 4; package.Things[i].At = checked(head + (int)BitConverter.ToInt64(d, p) + fore); package.Things[i].Size -= fore; }
            }
            if (!late) for (int p = stepsAt, from = head; p + 8 <= graphAt; p += 8)
                if (num(p + 4) == 1) { var thing = package.Things[num(p)]; thing.At = from; from = checked(from + thing.Size); }
            ulong[] list;
            package.Needs = needs.TryGetValue(path, out list) ? list : new ulong[0];
            return package;
        }

        // The same things as they are in a .pak: what a package holds and needs is written out in tables, and the objects follow in a file of their own.
        static Package ParsePlain5(string path, byte[] d, byte[] more)
        {
            var r = new Reader(d, 8, null);
            for (int i = 0; i < 5; i++) if (r.Int() != 0) throw new InvalidDataException();   // versions, which finished games leave out
            int head = r.Int();
            r.Text();
            if ((r.Int() & 0x2000) == 0) throw new InvalidDataException();   // only values without names
            int nameCount = r.Int(), namesAt = r.Int();
            r.Skip(16);
            int thingCount = r.Int(), thingsAt = r.Int(), importCount = r.Int(), importsAt = r.Int();
            if (head != d.Length || namesAt < 100 || nameCount < 0 || nameCount > d.Length || importCount < 0 || thingCount < 0 || importsAt < 0 || thingsAt < 0 || importsAt + 32L * importCount > d.Length || thingsAt + 96L * thingCount > d.Length) throw new InvalidDataException();
            Func<int, int> num = p => BitConverter.ToInt32(d, p);
            var package = new Package { Path = path, Data = d, New = true, BulkAt = d.Length, Names = new string[nameCount], Imports = new ulong[importCount], Things = new Thing[thingCount], Places = new string[importCount], Needs = new ulong[0], Bulks = new Bulk[0], Hashes = new ulong[0] };
            r.At = namesAt;
            for (int i = 0; i < nameCount; i++) { package.Names[i] = r.Text(); r.Int(); }
            var kinds = new string[importCount];
            for (int i = 0; i < importCount; i++)
            {
                package.Imports[i] = ulong.MaxValue;
                kinds[i] = Name(package.Names, num(importsAt + 32 * i + 20), num(importsAt + 32 * i + 24));
                int top = i;
                for (int steps = 0, up; (up = num(importsAt + 32 * top + 16)) < 0 && -up <= importCount && steps < 20; steps++) top = -up - 1;
                package.Places[i] = Name(package.Names, num(importsAt + 32 * top + 20), num(importsAt + 32 * top + 24));
            }
            for (int i = 0, p = thingsAt; i < thingCount; i++, p += 96)
            {
                int kind = num(p);
                package.Things[i] = new Thing { Name = Name(package.Names, num(p + 16), num(p + 20)), Kind = kind < 0 && -kind <= importCount ? kinds[-kind - 1] : "", Size = checked((int)BitConverter.ToInt64(d, p + 28)), At = checked((int)BitConverter.ToInt64(d, p + 36)), Id = ulong.MaxValue };
            }
            // Where the large data is that may be kept in a file of its own.
            int bulkAt = num(namesAt - 4);
            if (bulkAt > 0)
            {
                int count = num(bulkAt + 4);
                if (num(bulkAt) != 1 || count < 0 || bulkAt + 8 + 44L * count > d.Length) throw new InvalidDataException();
                package.Bulks = new Bulk[count];
                for (int i = 0, p = bulkAt + 8; i < count; i++, p += 44) package.Bulks[i] = new Bulk { At = BitConverter.ToInt64(d, p + 4), Size = BitConverter.ToInt64(d, p + 20), Flags = num(p + 40) };
            }
            if (more != null)
            {
                package.Data = new byte[checked(d.Length + more.Length)];
                Buffer.BlockCopy(d, 0, package.Data, 0, d.Length);
                Buffer.BlockCopy(more, 0, package.Data, d.Length, more.Length);
            }
            return package;
        }

        // A link to another package says which of the needed ones it is.
        string Follow5(Package package, object link)
        {
            string path;
            if (link is string) return called.TryGetValue((string)link, out path) ? path : null;
            int index = link is Link ? ((Link)link).Index : 0;
            if (package.Places != null) return index < 0 && -index <= package.Places.Length && called.TryGetValue(package.Places[-index - 1], out path) ? path : null;
            if (index >= 0 || -index > package.Imports.Length) return null;
            ulong id = package.Imports[-index - 1];
            int one = (int)(id >> 32 & 0x3FFFFFFF);
            return id >> 62 == 2 && one < package.Needs.Length && packages.TryGetValue(package.Needs[one], out path) ? path : null;
        }

        // Some shapes only have the name of a material, as the game chooses it while it runs.
        Dictionary<string, string> materials;

        string Material5(string name)
        {
            if (materials == null)
                materials = files.Keys.Where(k => k.EndsWith(".uasset", StringComparison.OrdinalIgnoreCase)).Select(k => new { Path = k, Name = k.Substring(k.LastIndexOf('/') + 1) }).Where(k => k.Name.StartsWith("M", StringComparison.OrdinalIgnoreCase))
                    .GroupBy(k => k.Name.Substring(0, k.Name.Length - 7), StringComparer.OrdinalIgnoreCase).Where(k => k.Count() == 1).ToDictionary(k => k.Key, k => k.First().Path, StringComparer.OrdinalIgnoreCase);
            string path;
            return name != null && materials.TryGetValue(name, out path) ? path : null;
        }

        // ---- Values ----

        // The start of an object says by number which of its values follow. Those marked as empty are left out.
        static List<int> Header(Reader r)
        {
            var runs = new List<int[]>();
            int empty = 0;
            for (bool last = false; !last; )
            {
                int v = r.Short(), count = v >> 9;
                last = (v & 256) != 0;
                runs.Add(new[] { v & 127, v >> 7 & 1, count });
                if ((v & 128) != 0) empty += count;
                if (runs.Count > 64) throw new InvalidDataException();
            }
            int marks = r.At;
            if (empty > 0) r.Skip(empty <= 8 ? 1 : empty <= 16 ? 2 : (empty + 31) / 32 * 4);
            var list = new List<int>();
            int at = 0, mark = 0;
            foreach (var run in runs)
            {
                at += run[0];
                for (int i = 0; i < run[2]; i++, at++)
                {
                    if (run[1] == 1) { bool none = (r.Data[marks + mark / 8] >> mark % 8 & 1) != 0; mark++; if (none) continue; }
                    list.Add(at);
                }
            }
            return list;
        }

        static double[] Floats(Reader r, int count) { var v = new double[count]; for (int i = 0; i < count; i++) v[i] = r.Float(); return v; }

        static int Many(Reader r) { int n = r.Int(); if (n < 0 || n > r.Data.Length - r.At) throw new InvalidDataException(); return n; }

        // Which setting of a material is meant. Some are for one of its layers, and some (-1) for how two layers are mixed.
        static Values Setting(Reader r)
        {
            var v = new Values();
            int kind = 0, layer = 0;
            foreach (int i in Header(r)) if (i == 0) v["Name"] = r.Name(); else if (i == 1) kind = r.Byte(); else if (i == 2) layer = r.Int(); else throw new InvalidDataException();
            if (kind != 2) v["Layer"] = kind == 0 ? layer : -1.0;
            return v;
        }

        static List<object> Settings(Reader r, Func<object> value)
        {
            var list = new List<object>();
            for (int n = Many(r); n > 0; n--)
            {
                var one = new Values();
                foreach (int i in Header(r))
                    if (i == 0) one["ParameterInfo"] = Setting(r);
                    else if (i == 1) one["ParameterValue"] = value();
                    else if (i == 2) r.Skip(16);
                    else throw new InvalidDataException();
                list.Add(one);
            }
            return list;
        }

        static List<object> Switches(Reader r)
        {
            var list = new List<object>();
            for (int n = Many(r); n > 0; n--)
            {
                var one = new Values();
                one["Value"] = 0.0;
                foreach (int i in Header(r))
                    if (i == 0) one["Value"] = (double)r.Byte();
                    else if (i == 1) one["ParameterInfo"] = Setting(r);
                    else if (i == 2) r.Byte();
                    else if (i == 3) r.Skip(16);
                    else throw new InvalidDataException();
                list.Add(one);
            }
            return list;
        }

        static string Blend(int kind) { return new[] { "BLEND_Opaque", "BLEND_Masked", "BLEND_Translucent", "BLEND_Additive", "BLEND_Modulate" }.ElementAtOrDefault(kind) ?? "BLEND_Translucent"; }

        // The values that the rest of the program asks for, under the names they had in the older games.
        // Leaves the reader after an object's values where what follows is wanted.
        static Values Start5(Package package, Thing thing, out Reader reader)
        {
            var values = new Values();
            var r = reader = new Reader(package.Data, thing.At, package.Names);
            var given = Header(r);
            if (package.Latest && thing.Kind == "StaticMesh" && given.Count > 1 && given[0] == 1) { r.Skip(8); given.RemoveAt(0); }   // the coarsest version to use
            int end = thing.At + thing.Size;
            if (thing.Kind == "StaticMesh")
            {
                if (given.Count > 0 && given[0] == (package.Latest ? 3 : 2))
                {
                    var list = new List<object>();
                    for (int n = Many(r); n > 0; n--)
                    {
                        var one = new Values();
                        foreach (int i in Header(r))
                            if (i == 0) one["MaterialInterface"] = new Link { Index = r.Int() };
                            else if (i == 1) one["MaterialSlotName"] = r.Name();
                            else if (i == 2) r.Name();
                            else if (i == 3) foreach (int j in Header(r)) r.Skip(j < 2 ? 1 : 4);
                            else throw new InvalidDataException();
                        list.Add(one);
                    }
                    values["StaticMaterials"] = list;
                }
                reader.At = Body(package, r.At, end, SolidHere);
            }
            else if (thing.Kind == "SkeletalMesh")
            {
                foreach (int i in given)
                    if (i == 0) r.Int();
                    else
                    {
                        if (i == (package.Places != null || package.Late && !package.Latest ? 6 : 7) && Many(r) > 0)
                        {
                            var level = new Values();
                            foreach (int j in Header(r))
                                if (j == 0) r.Skip(8);
                                else if (j == 1) r.Skip(4);
                                else { if (j == 2) { var map = new List<object>(); for (int n = Many(r); n > 0; n--) map.Add((double)r.Int()); level["LODMaterialMap"] = map; } break; }
                            values["LODInfo"] = new List<object> { level };
                        }
                        break;
                    }
                reader.At = Body(package, r.At, end, SkinnedHere);
            }
            else if (thing.Kind == "Texture2D")
            {
                foreach (int i in given) r.Skip(i < 4 ? 4 : i == 4 ? 8 : i == 5 ? 16 : i == 26 ? 0 : 1);
                // The name of how the picture is packed comes a fixed way after the values.
                int at = -1;
                for (int p = thing.At; p < Math.Min(end - 8, thing.At + 4096); p++)
                    if (package.Data[p] == 'P' && package.Data[p + 1] == 'F' && package.Data[p + 2] == '_') { at = p; break; }
                if (at < thing.At + 56) throw new InvalidDataException();
                reader.At = at - 56;
                return values;
            }
            else if (thing.Kind == "Material")
            {
                foreach (int i in given)
                    if (i == 0) r.Int();
                    else if (i == 11) values["Domain"] = (double)r.Byte();
                    else if (i == 12) { values["BlendMode"] = Blend(r.Byte()); break; }
                    else break;
                try { values["CachedExpressionData"] = Stock(package, thing, r); }
                catch (Exception e) { if (!Damaged(e)) throw; }
            }
            else if (thing.Kind == "MaterialInstanceConstant")
            {
                bool late = package.Late || package.Places != null;   // Underground Garage has these as they are from 5.4
                foreach (int place in given)
                {
                    // From 5.6 there are six more yes-or-no values before the settings, and one more after them.
                    int i = !package.Latest || place < 13 ? place : place < 20 ? 13 : place < 24 ? place - 6 : place < 29 ? 18 : place - 8;
                    if (i < 10) r.Int();
                    else if (i == 10) values["Parent"] = new Link { Index = r.Int() };
                    else if (i == 11 && late) { r.Skip(8); foreach (int j in Header(r)) r.Byte(); }
                    else if (i == 11) { r.Name(); r.Name(); r.Text(); r.Skip(8); }
                    else if (i < 14) r.Byte();
                    else if (i == 14) values["ScalarParameterValues"] = Settings(r, () => (double)r.Float());
                    else if (i == 15) values["VectorParameterValues"] = Settings(r, () => Floats(r, 4));
                    else if (i == 16) Settings(r, () => { r.Skip(32); return null; });
                    else if (i == 17) values["TextureParameterValues"] = Settings(r, () => new Link { Index = r.Int() });
                    else if (i == 21)
                    {
                        var over = new Values();
                        over["BlendMode"] = Blend(0);
                        int kind = package.Latest ? 24 : late ? 19 : 14, small = package.Latest ? 26 : 21;
                        if (late)
                        {
                            foreach (int j in Header(r)) if (j == kind) over["BlendMode"] = Blend(r.Byte()); else if (package.Latest && (j == 27 || j == 28)) foreach (int k in Header(r)) r.Float(); else r.Skip(j < small ? 1 : 4);
                            values["BasePropertyOverrides"] = over;
                            continue;
                        }
                        foreach (int j in Header(r)) if (j < kind) r.Byte(); else { if (j == kind) over["BlendMode"] = Blend(r.Byte()); break; }
                        values["BasePropertyOverrides"] = over;
                        break;
                    }
                    else if (i == 22 && late)
                    {
                        // Which of its ways of making a colour are switched on.
                        try { if (Header(r).Concat(new[] { 1 }).First() == 0) values["Switches"] = Switches(r); }
                        catch (Exception e) { if (!Damaged(e)) throw; }
                        break;
                    }
                    else break;
                }
                // A material with layers has the settings of all of them.
                try { values["CachedExpressionData"] = Stock(package, thing, r); }
                catch (Exception e) { if (!Damaged(e)) throw; }
            }
            return values;
        }

        // What the settings of a material are when nothing changes them.
        static Values Stock(Package package, Thing thing, Reader r)
        {
            var d = package.Data;
            int at = r.At, end = thing.At + thing.Size - 12;
            while (at < end && !((package.Late || package.Places != null ? (d[at + 8] & 0x7F) == 0 && (package.Latest ? d[at + 9] >= 0x58 && d[at + 9] < 0x5E : (d[at + 9] & 0xFE) == 0x44) : d[at + 8] == 0x80 && d[at + 9] == 0x45) && d[at + 4] == 1 && BitConverter.ToInt32(d, at) == 0 && BitConverter.ToInt32(d, at + 4) == 1)) at++;
            var all = new Values();
            if (at >= end) return all;
            r = new Reader(d, at + 8, package.Names);
            var parts = new Values();
            all["Parameters"] = parts;
            foreach (int place in Header(r))
            {
                // From 5.6 there is one more kind of setting.
                int i = !package.Latest || place < 8 ? place : place == 8 ? 7 : place < 17 ? place - 1 : place == 17 ? 18 : place - 2;
                if (i < 8)
                {
                    var one = new Values();
                    var names = new List<object>();
                    foreach (int j in Header(r))
                    {
                        if (j != 0) throw new InvalidDataException();
                        r.Skip(8L * Many(r));
                        for (int n = Many(r); n > 0; n--) names.Add(Setting(r));
                    }
                    one["ParameterInfos"] = names;
                    if (i < 2 || i == 3) parts[i == 0 ? "RuntimeEntries" : i == 1 ? "RuntimeEntries#1" : "RuntimeEntries#2"] = one;
                    continue;
                }
                var list = new List<object>();
                int count = Many(r);
                if (i < 10) r.Skip(4L * count);
                else if (i < 13)
                {
                    if (i == 10) for (; count > 0; count--) list.Add((double)r.Float());
                    else r.Skip(count);
                }
                else if (i == 13) for (; count > 0; count--) list.Add(Floats(r, 4));
                else if (i == 14) r.Skip(32L * count);
                else if (i < 20 && i != 17) for (; count > 0; count--) { list.Add(r.Name()); r.Name(); r.Text(); }
                else if (i == 17) r.Skip(4L * count);
                else if (i == 20) for (; count > 0; count--) list.Add(new Link { Index = r.Int() });
                if (i == 10) parts["ScalarValues"] = list;
                if (i == 13) parts["VectorValues"] = list;
                if (i == 15) parts["TextureValues"] = list;
                if (i == 20) all["ReferencedTextures"] = list;
                if (i >= 20) break;
            }
            return all;
        }

        // The rest of a shape's values aren't needed, so where they end is found by what must follow: no number of its own, then a plausible start.
        static int Body(Package package, int at, int end, Func<Package, int, int, bool> here)
        {
            var d = package.Data;
            end = Math.Min(end, d.Length) - 100;
            for (; at < end; at++)
                if (d[at] == 0 && d[at + 1] == 0 && d[at + 2] == 0 && d[at + 3] == 0 && d[at + 4] < 16 && d[at + 5] < 8 && here(package, at + 6, end)) return at + 4;
            throw new InvalidDataException();
        }

        static bool SolidHere(Package package, int at, int end)
        {
            var d = package.Data;
            if (BitConverter.ToInt32(d, at) != 1) return false;
            uint one = BitConverter.ToUInt32(d, at + 4), two = BitConverter.ToUInt32(d, at + 8);
            int sockets = BitConverter.ToInt32(d, at + 28);
            if (one > package.Things.Length || two > package.Things.Length || sockets < 0 || sockets > 1000 || at + 40L + 4 * sockets > end) return false;
            int levels = BitConverter.ToInt32(d, at + 32 + 4 * sockets);
            return levels > 0 && levels <= 8 && d[at + 36 + 4 * sockets] < 16;
        }

        static bool SkinnedHere(Package package, int at, int end)
        {
            var d = package.Data;
            for (int i = 0; i < 7; i++)
            {
                if (at + 8 * i + 8 > end) return false;
                double v = BitConverter.ToDouble(d, at + 8 * i);
                if (!(Math.Abs(v) < 1e6) || (i > 2 && v < 0) || (i == 6 && v < 1e-3)) return false;
            }
            int slots = BitConverter.ToInt32(d, at + 56);
            if (slots < 0 || slots > 4096) return false;
            long bones = at + 60 + (package.Latest ? 44L : 40L) * slots;
            if (bones + 16 > end) return false;
            int count = BitConverter.ToInt32(d, (int)bones);
            if (count < 1 || count > 65536 || bones + 4 + 12L * count > end || BitConverter.ToInt32(d, (int)bones + 12) != -1) return false;
            for (int i = 1; i < count; i++) { int over = BitConverter.ToInt32(d, (int)bones + 12 + 12 * i); if (over < -1 || over >= i) return false; }
            return true;
        }

        // ---- The finer shapes ----

        // "Nanite" keeps a shape as groups of up to 128 triangles, for every distance. Those with a negative length are the finest,
        // and all of them together are the whole shape. Points that groups share are only stored in one of them.
        class Fine
        {
            class Group
            {
                public int Points, Faces, Precision, Uvs, Tinted, Tint, Least, UvBits, Slots, AttributeBits;
                public int[] From = new int[3], Bits = new int[3];
                public int Index, Map, Shared, PlaceAt, AttributeAt, Old, New, Marks, Ranges, SharedAt;
                public float Length;
                public int[] Own;       // the points that are stored here
                public int[] Numbers;   // where each point has ended up in the lists below
                public bool Whole;
                public int[] Streams;   // later games keep each byte of a number apart
            }

            class Page { public byte[] Data; public Group[] Groups; public int Shared; public int[] Needs; }

            struct Key : IEquatable<Key>
            {
                public int X, Y, Z, Turn, Paint; public float U, V;
                public bool Equals(Key o) { return X == o.X && Y == o.Y && Z == o.Z && Turn == o.Turn && Paint == o.Paint && U.Equals(o.U) && V.Equals(o.V); }
                public override bool Equals(object o) { return o is Key && Equals((Key)o); }
                public override int GetHashCode() { return unchecked(((X * 73856093 ^ Y * 19349663 ^ Z * 83492791) * 31 + Turn) * 31 + U.GetHashCode() * 17 + V.GetHashCode()); }
            }

            public readonly List<Point3D> Places = new List<Point3D>();
            public readonly List<Vector3D> Turns = new List<Vector3D>();
            public readonly List<Point> Uvs = new List<Point>();
            public readonly List<int> Paints = new List<int>();   // later games: red, green and blue of each point
            public readonly SortedDictionary<int, List<int>> Faces = new SortedDictionary<int, List<int>>();   // by number of material
            public int Count { get; private set; }

            readonly Dictionary<Key, int> numbers = new Dictionary<Key, int>();
            Page[] pages;
            bool late;

            const int Most = 4000000;

            // Reads what comes after the plain versions of a shape. Null when there is no finer one.
            public static Fine Read(Unreal game, Package package, Reader r)
            {
                r.Skip(3 + 4);
                int which = r.Int(), size = Many(r), start = r.At;
                r.Skip(size);
                if (size == 0) return null;
                int count = Many(r), rows = r.At, wide = package.Late ? 20 : 24;
                r.Skip((long)wide * count);
                r.Skip(208L * Many(r));
                r.Skip(4L * Many(r));
                int needed = Many(r), needAt = r.At;
                r.Skip(4L * needed);
                r.Skip(2L * Many(r));
                int first = r.Int();
                r.Skip(8);
                int faces = r.Int();
                if (faces < 1 || faces > Most || first < 1) return null;
                var fine = new Fine { pages = new Page[count], late = package.Late };
                byte[] rest = null;
                for (int i = 0; i < count; i++)
                {
                    Func<int, int> num = n => BitConverter.ToInt32(r.Data, rows + wide * i + 4 * n);
                    int at = num(0), packed = num(1), long_ = num(2), needFrom = num(3), needs = num(4) & 0xFFFF;
                    var from = r.Data;
                    if (i < first) at = checked(at + start);
                    else
                    {
                        if (rest == null) rest = which < 0 || which >= package.Bulks.Length ? null : game.Read(package, package.Bulks[which]);
                        if (rest == null) return null;
                        from = rest;
                    }
                    if (at < 0 || long_ < 32 || packed < long_ || (long)at + packed > from.Length || needFrom < 0 || needFrom + needs > needed) throw new InvalidDataException();
                    var d = new byte[long_ + 8];
                    Buffer.BlockCopy(from, at + packed - long_, d, 0, long_);
                    fine.pages[i] = new Page { Data = d, Needs = Enumerable.Range(needFrom, needs).Select(n => BitConverter.ToInt32(r.Data, needAt + 4 * n)).ToArray() };
                    fine.Split(fine.pages[i]);
                }
                foreach (var page in fine.pages) foreach (var group in page.Groups) if (group.Length < 0) fine.Take(page, group);
                if (fine.Count != faces) throw new InvalidDataException();   // a piece is missing
                return fine;
            }

            void Split(Page page)
            {
                var d = page.Data;
                Func<int, int> num = p => BitConverter.ToInt32(d, p);
                if (late) { SplitLate(page); return; }
                int count = num(4), maps = num(12), ranges = num(20), strips = num(24), marks = num(28);
                page.Shared = num(16);
                if (count < 0 || count > 4096 || maps < 0 || maps > 4) throw new InvalidDataException();
                page.Groups = new Group[count];
                for (int i = 0; i < count; i++)
                {
                    int p = 32 + 32 * i, q = 48 + 32 * count;
                    Func<int, int, int> row = (n, k) => num(q + 16 * (n * count + i) + 4 * k);
                    var g = page.Groups[i] = new Group { Index = num(p), Map = num(p + 4), Shared = num(p + 8), PlaceAt = num(p + 12), AttributeAt = num(p + 16), SharedAt = num(p + 20), Old = num(p + 24), New = num(p + 28), Marks = strips + 48 * i, Ranges = ranges + 32 * maps * i };
                    g.Points = row(0, 0) & 511; g.Faces = row(0, 1) & 255; g.Tint = row(0, 3);
                    int bits = row(1, 3);
                    for (int k = 0; k < 3; k++) { g.From[k] = row(1, k); g.Bits[k] = bits >> 9 + 5 * k & 31; }
                    g.Precision = (bits >> 4 & 31) - 8;
                    g.Length = (float)Builder.Half(d, q + 16 * (3 * count + i) + 14);
                    g.AttributeBits = (int)((uint)row(5, 0) >> 22);
                    g.Uvs = row(5, 1) >> 22 & 7; g.Tinted = row(5, 1) >> 25 & 3; g.UvBits = row(5, 2); g.Slots = row(5, 3);
                    g.Own = Enumerable.Range(0, Math.Min(g.Points, 256)).Where(n => (d[marks + 32 * i + n / 8] >> n % 8 & 1) == 0).ToArray();
                    if (g.Uvs > maps) throw new InvalidDataException();
                }
            }

            void SplitLate(Page page)
            {
                var d = page.Data;
                Func<int, int> num = p => BitConverter.ToInt32(d, p);
                int count = num(0), strips = num(16), marks = num(20);
                page.Shared = num(8);
                if (count < 0 || count > 4096) throw new InvalidDataException();
                page.Groups = new Group[count];
                for (int i = 0; i < count; i++)
                {
                    int p = 24 + 36 * i, start = 24 + 36 * count, q = start + 16;
                    Func<int, int, int> row = (n, k) => num(q + 16 * (n * count + i) + 4 * k);
                    var g = page.Groups[i] = new Group { Index = num(p), Map = num(p + 4), Shared = num(p + 8), Streams = new[] { num(p + 12), num(p + 16), num(p + 20) }, Old = num(p + 28), New = num(p + 32), Marks = strips + 48 * i };
                    g.Points = row(0, 0) & 511; g.Faces = row(0, 1) & 255; g.Least = row(0, 2); g.Tint = row(0, 3);
                    int bits = row(1, 3);
                    for (int k = 0; k < 3; k++) { g.From[k] = row(1, k); g.Bits[k] = bits >> 9 + 5 * k & 31; }
                    g.Precision = (bits >> 3 & 63) - 20;
                    g.Length = (float)Builder.Half(d, q + 16 * (3 * count + i) + 14);
                    int more = row(5, 1);
                    g.Ranges = start + (more & 0x3FFFFF); g.Uvs = more >> 23 & 7; g.Tinted = more >> 22 & 1 | (more >> 26 & 3) << 1; g.Slots = row(5, 3);
                    g.Own = Enumerable.Range(0, Math.Min(g.Points, 256)).Where(n => (d[marks + 32 * i + n / 8] >> n % 8 & 1) == 0).ToArray();
                    if (g.Uvs > 4) throw new InvalidDataException();
                }
            }

            // Numbers that each say how much they differ from the one before, with their low, middle and high bytes kept apart.
            static int[] Steps(byte[] d, int[] streams, int points, int[] bits, bool middle)
            {
                int kinds = bits.Length, size = (bits.Max() + 7) / 8;
                var all = new int[points * kinds];
                var now = bits.Select(b => middle ? 1 << b >> 1 : 0).ToArray();
                for (int i = 0, n = 0; i < points; i++)
                    for (int k = 0; k < kinds; k++, n++)
                    {
                        int v = 0;
                        for (int j = 0; j < size; j++) v |= d[streams[j]++] << 8 * j;
                        all[n] = now[k] = now[k] + (v >> 1 ^ -(v & 1)) & (1 << bits[k]) - 1;
                    }
                return all;
            }

            Key[] KeysLate(byte[] d, Group g)
            {
                int count = g.Own.Length;
                var at = (int[])g.Streams.Clone();
                if (g.Bits.Max() > 24) throw new InvalidDataException();
                var places = Steps(d, at, count, g.Bits, true);
                var turns = Steps(d, at, count, new[] { 8, 8 }, false);
                if ((g.Tinted & 1) != 0) Steps(d, at, count, new[] { 8 }, false);
                int[] deep = { g.Tint & 15, g.Tint >> 4 & 15, g.Tint >> 8 & 15, g.Tint >> 12 & 15 }, paints = g.Tinted > 1 ? Steps(d, at, count, deep, false) : null;
                var keys = new Key[count];
                for (int i = 0; i < count; i++) keys[i] = new Key { X = g.From[0] + places[3 * i], Y = g.From[1] + places[3 * i + 1], Z = g.From[2] + places[3 * i + 2], Turn = turns[2 * i] | turns[2 * i + 1] << 8 };
                for (int i = 0; i < count; i++)
                    for (int k = 0; k < 3; k++) keys[i].Paint |= Math.Min(255, (g.Least >> 8 * k & 255) + (paints == null ? 0 : paints[4 * i + k])) << 16 - 8 * k;
                if (g.Uvs == 0) return keys;
                int wide = BitConverter.ToInt32(d, g.Ranges), high = BitConverter.ToInt32(d, g.Ranges + 4);
                if ((wide & 31) > 24 || (high & 31) > 24) throw new InvalidDataException();
                var uvs = Steps(d, at, count, new[] { wide & 31, high & 31 }, false);
                for (int i = 0; i < count; i++) { keys[i].U = Uv((int)((uint)wide >> 5) + uvs[2 * i]); keys[i].V = Uv((int)((uint)high >> 5) + uvs[2 * i + 1]); }
                return keys;
            }

            // A small kind of number: a sign, 5 bits for the size and 14 for the rest.
            static float Uv(int v)
            {
                bool plus = (v >> 19 & 1) == 1;
                v = (plus ? v : ~v) & 0x7FFFF;
                int size = v >> 14;
                double rest = (v & 0x3FFF) / 16384.0, all = size == 0 ? rest : Math.Pow(2, size - 1) * (1 + rest);
                return (float)(plus ? all : -all);
            }

            static ulong Bits(byte[] d, int at, int size) { ulong v = 0; for (int i = Math.Min(size, 8) - 1; i >= 0; i--) v = v << 8 | d[at + i]; return v; }

            // First the points that a group has of its own: others in the same page can point to those, both ways round.
            int[] Own(Page page, Group g)
            {
                if (g.Numbers != null) return g.Numbers;
                var d = page.Data;
                var all = g.Numbers = Enumerable.Repeat(-1, g.Points).ToArray();
                int step = (g.Bits[0] + g.Bits[1] + g.Bits[2] + 7) / 8, jump = (g.AttributeBits + 7) / 8;
                double scale = Math.Pow(2, -g.Precision) / 100;
                var keys = late ? KeysLate(d, g) : null;
                for (int i = 0; i < g.Own.Length; i++)
                {
                    ulong v = late ? 0 : Bits(d, g.PlaceAt + step * i, step);
                    var key = late ? keys[i] : new Key
                    {
                        X = g.From[0] + (int)(v & (1u << g.Bits[0]) - 1), Y = g.From[1] + (int)(v >> g.Bits[0] & (1u << g.Bits[1]) - 1), Z = g.From[2] + (int)(v >> g.Bits[0] + g.Bits[1] & (1u << g.Bits[2]) - 1),
                        Turn = d[g.AttributeAt + jump * i] | d[g.AttributeAt + jump * i + 1] << 8
                    };
                    if (g.Uvs > 0 && !late)
                    {
                        int skip = 16 + (g.Tinted == 2 ? (g.Tint & 15) + (g.Tint >> 4 & 15) + (g.Tint >> 8 & 15) + (g.Tint >> 12 & 15) : 0), at = g.AttributeAt + jump * i + skip / 8, wide = g.UvBits & 15, high = g.UvBits >> 4 & 15;
                        ulong uv = Bits(d, at, Math.Min(8, d.Length - at)) >> skip % 8;
                        key.U = Uv(d, g.Ranges, (int)(uv & (1u << wide) - 1), 0); key.V = Uv(d, g.Ranges, (int)(uv >> wide & (1u << high) - 1), 4);
                    }
                    int number;
                    if (!numbers.TryGetValue(key, out number))
                    {
                        numbers[key] = number = Places.Count;
                        Places.Add(new Point3D(key.X * scale, key.Z * scale, key.Y * scale));
                        double x = (key.Turn & 255) / 127.5 - 1, y = (key.Turn >> 8) / 127.5 - 1, z = 1 - Math.Abs(x) - Math.Abs(y), t = Math.Max(-z, 0);
                        var turn = new Vector3D(x + (x >= 0 ? -t : t), z, y + (y >= 0 ? -t : t));
                        turn.Normalize();
                        Turns.Add(turn);
                        Uvs.Add(new Point(key.U, key.V));
                        if (late) Paints.Add(key.Paint);
                    }
                    all[g.Own[i]] = number;
                }
                return all;
            }

            int[] Points(Page page, Group g, int depth = 0)
            {
                var d = page.Data;
                var all = Own(page, g);
                if (g.Whole) return all;
                if (depth > 200) throw new InvalidDataException();
                g.Whole = true;
                for (int i = 0, n = 0, last = 0; i < g.Points; i++)
                {
                    if (all[i] >= 0) continue;
                    int from = BitConverter.ToInt32(d, g.Map + 4 * d[g.Shared + n]), point = d[g.Shared + n + page.Shared];
                    n++;
                    if (late) point = last = last + (point >> 1 ^ -(point & 1)) & 255;
                    var there = from >> 8 == 0 ? page : pages[page.Needs[(from >> 8) - 1]];
                    var other = there.Groups[from & 255];
                    all[i] = there == page ? Own(page, other)[late ? point : other.Own[point]] : Points(there, other, depth + 1)[point];
                    if (all[i] < 0) throw new InvalidDataException();
                }
                return all;
            }

            static float Uv(byte[] d, int at, int v, int side)
            {
                long gap = BitConverter.ToUInt32(d, at + 8 + side);
                return (float)((BitConverter.ToInt32(d, at + side) + (double)v + (v > gap ? BitConverter.ToUInt32(d, at + 16 + side) : 0)) * Math.Pow(2, -BitConverter.ToInt32(d, at + 24)));
            }

            static int Bit(uint v, int i) { return (int)(v >> i & 1); }

            static int Ones(uint v) { v -= v >> 1 & 0x55555555; v = (v & 0x33333333) + (v >> 2 & 0x33333333); return (int)(unchecked((v + (v >> 4) & 0x0F0F0F0F) * 0x01010101) >> 24); }

            // Triangles follow each other in strips: most only name one new point, or one of the last 32.
            void Take(Page page, Group g)
            {
                var d = page.Data;
                var points = Points(page, g);
                int one = g.Slots & 63, two = g.Slots >> 6 & 63, three = g.Slots >> 12 & 63, first = (g.Slots >> 18 & 127) + 1, second = g.Slots >> 25 & 127;
                bool listed = second == 127;
                int table = listed ? checked((late ? 24 + 36 * page.Groups.Length : 32 + 32 * page.Groups.Length) + 4 * (g.Slots & 0x7FFFF)) : 0, rows = listed ? (g.Slots >> 19 & 63) + 1 : 0;
                List<int> list = null;
                int held = -1;
                Func<int, int> five = null;
                five = i => { if (i < 0) return five(0) << 5; int p = g.Index + i * 5 / 8; return (int)(Bits(d, p, 3) >> i * 5 % 8); };
                for (int t = 0; t < g.Faces; t++)
                {
                    int word = t >> 5, bit = t & 31;
                    uint start = BitConverter.ToUInt32(d, g.Marks + 12 * word), left = BitConverter.ToUInt32(d, g.Marks + 12 * word + 4), old = BitConverter.ToUInt32(d, g.Marks + 12 * word + 8);
                    uint both = start & left, head = (both | ~start) & old, before = (1u << bit) - 1;
                    int baseOld = word == 0 ? 0 : g.Old >> word * 10 - 10 & 1023, baseNew = word == 0 ? 0 : g.New >> word * 10 - 10 & 1023;
                    int olds = (Ones(both & before) << 1) + Ones(old & before), news = (Ones(start & before) << 1) + bit - olds + baseNew;
                    olds += baseOld;
                    int isLeft = Bit(left, bit), isOld = Bit(old, bit), a, b, c;
                    if (Bit(start, bit) == 1)
                    {
                        int far = five(olds), many = isLeft * 2 + isOld, next = news;
                        a = many > 0 ? news - 1 - (far & 31) : next++;
                        b = many > 1 ? news - 1 - (far >> 5 & 31) : next++;
                        c = many > 2 ? news - 1 - (far >> 10 & 31) : next++;
                    }
                    else
                    {
                        if (bit == 0) throw new InvalidDataException();
                        int far = five(olds - 1), prev = bit - 1;
                        b = news - 1 + (Bit(head, prev) == 1 ? (Bit(start, prev) == 1 ? 3 - (Bit(left, prev) * 2 | Bit(old, prev)) : 0) - (far & 31) : 0);
                        c = news + (isOld == 1 ? -1 - (far >> 5 & 31) : 0);
                        // The third is where the strip last turned the other way.
                        uint search = (start | left ^ (isLeft == 1 ? uint.MaxValue : 0)) & before;
                        if (search == 0) throw new InvalidDataException();
                        int turn = 31;
                        while (Bit(search, turn) == 0) turn--;
                        bool begins = Bit(start, turn) == 1;
                        uint earlier = (1u << turn) - 1;
                        int turnOld = (Ones(both & earlier) << 1) + Ones(old & earlier), turnNew = (Ones(start & earlier) << 1) + turn - turnOld + baseNew;
                        turnOld += baseOld;
                        int named = Bit(left, turn) * 2 + Bit(old, turn);
                        bool byName = begins ? named >= 1 + isLeft : turn > 0 && Bit(head, turn - 1) == 1;
                        a = byName ? turnNew - 1 - (five(turnOld - (begins ? -isLeft : 1)) & 31) : turnNew + (begins ? (isLeft == 1 && named == 0 ? 1 : 0) : -1);
                        if (isLeft == 1) { int swap = b; b = c; c = swap; }
                    }
                    int slot = one;
                    if (!listed) slot = t < first ? one : t < first + second ? two : three;
                    else
                        for (int k = 0; k < rows; k++)
                        {
                            int row = BitConverter.ToInt32(d, table + 4 * k), from = row & 255, many = row >> 8 & 255;
                            if (t >= from && t < from + many) { slot = row >> 16 & 63; break; }
                            if (k == rows - 1) throw new InvalidDataException();
                        }
                    if (held != slot || list == null) { if (!Faces.TryGetValue(slot, out list)) Faces[slot] = list = new List<int>(); held = slot; }
                    list.Add(points[a]); list.Add(points[b]); list.Add(points[c]);
                    Count++;
                }
            }
        }

        // ---- Pictures ----

        // Most pictures are kept as squares with a border round each, for every size of the picture.
        Picture Tiled5(Package package, Reader r, int most, out bool hasAlpha)
        {
            hasAlpha = false;
            if (r.Int() != 1 || r.Int() != 1) return null;
            int layers = r.Int();
            r.Skip(8);
            int tile = r.Int(), border = r.Int();
            Func<int[]> list = () => { var v = new int[Many(r)]; for (int i = 0; i < v.Length; i++) v[i] = r.Int(); return v; };
            var steps = list();
            int sizes = r.Int(), width = r.Int(), height = r.Int();
            if (layers < 1 || layers > 8 || steps.Length != layers || tile < 8 || tile > 1024 || border < 0 || border > 64 || sizes < 1 || sizes > 20 || width < 1 || height < 1 || width > 16384 || height > 16384) throw new InvalidDataException();
            int[] chunkOf = list(), baseOf = list();
            var firsts = new int[Many(r)][];
            var places = new int[firsts.Length][];
            for (int i = 0; i < firsts.Length; i++) { r.Skip(12); firsts[i] = list(); places[i] = list(); }
            for (int i = 0; i < 3; i++) list();
            string kind = null;
            for (int i = 0; i < layers; i++) { string name = r.Text(); if (i == 0) kind = name; }
            r.Skip(16 * layers);
            int chunks = r.Int(), size = 0;
            if (chunks < 1 || chunks > 100 || firsts.Length < sizes || chunkOf.Length < sizes || baseOf.Length < sizes) throw new InvalidDataException();
            var bulks = new Bulk[chunks];
            for (int i = 0; i < chunks; i++)
            {
                r.Skip(20 + 4 + 4);
                for (int j = 0; j < layers; j++) { if (r.Byte() != 4 && j == 0) return null; r.Skip(4); }
                bulks[i] = package.Bulks[r.Int()];
            }
            while (size + 1 < sizes && Math.Max(width >> size, height >> size) > most) size++;
            width = Math.Max(1, width >> size); height = Math.Max(1, height >> size);
            var data = Read(package, bulks[chunkOf[size]]);
            if (data == null) return null;
            var whole = new Picture { Width = width, Height = height, Pixels = new byte[checked(width * height * 4)] };
            int side = tile + 2 * border, step = steps[layers - 1];
            for (int y = 0; y * tile < height; y++)
                for (int x = 0; x * tile < width; x++)
                {
                    int at = 0, run = 0;
                    for (int bit = 0; bit < 12; bit++) at |= (x >> bit & 1) << 2 * bit | (y >> bit & 1) << 2 * bit + 1;
                    while (run + 1 < firsts[size].Length && firsts[size][run + 1] <= at) run++;
                    if (places[size][run] == -1) continue;   // nothing is stored here
                    long from = baseOf[size] + (long)step * (places[size][run] + at - firsts[size][run]);
                    if (from < 0 || from + step > data.Length) throw new InvalidDataException();
                    var piece = Decode(kind, data, (int)from, side, side, out hasAlpha);
                    if (piece == null) return null;
                    int wide = Math.Min(tile, width - x * tile), high = Math.Min(tile, height - y * tile);
                    for (int row = 0; row < high; row++) Buffer.BlockCopy(piece.Pixels, ((row + border) * side + border) * 4, whole.Pixels, ((y * tile + row) * width + x * tile) * 4, wide * 4);
                }
            return whole;
        }
    }
}