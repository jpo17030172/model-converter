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
    // Ghost Recon Breakpoint. Everything is in .forge files: a list of names, numbers and places, then the files, each packed with Oodle.
    // A file holds one or more objects (a mesh often comes with its materials). Objects point at each other by number.
    public class Forge
    {
        struct Place { public short Store; public long At; public int Size; public uint Kind; }

        const uint MeshKind = 0x415D9568, PictureKind = 0xA2B7E917, DetailKind = 0x1D4B87A3, BundleKind = 0x5768183B, MaterialKind = 0x85C817C3, SetKind = 0xD70E6670;
        const ulong Magic = 0x1004FA9957FBAA33;
        const int Largest = 2048;   // the biggest picture to load, in pixels across

        static readonly byte[] Compiled = { 0x43, 0xEE, 0x51, 0xC3 }, Group = { 0xB5, 0xAB, 0x45, 0x06 }, Piece = { 0xEF, 0x87, 0x73, 0xA5 },
            Wearing = { 0xC1, 0x34, 0x1D, 0x0B }, Scales = { 0x1A, 0, 0, 0, 7, 0, 0, 0 }, Data = { 0xE9, 0x7F, 0x23, 0x13 }, Drawing = { 0x0E, 0x6C, 0x5D, 0xDF };

        // Copies the game uses for shadows, bumping into, hiding behind or rooms, and the surface of the sea.
        static readonly Regex Hidden = new Regex(@"^TGT_WorldMap_|^text_mesh_|RoomVolume|_[RI]VOL|^WaterVisual|^River_|^GrassMesh_|InvisibleMat|Collision|ShadowProxy|FakeShadow|Occluder|_eye(Shadow|Sowet|Reflection)|^GFX_|^x[A-Z]|^Unit(Circle|Cone|Sphere|Plane|Cube)|^UI_|^TST_|^DBG|^TPL|Placeholder", RegexOptions.IgnoreCase);
        // Undressed base figures, which the game only uses under clothes.
        static readonly Regex Bare = new Regex(@"FullBody\d|^Base_(Fe)?male_|^F?T(pri|sec|ter|civ)_[A-Za-z]+_Body|^F?T[a-z]+_([A-Za-z]+_)*((Base|Male|Female|Child)_Legs|MaleLegs)", RegexOptions.IgnoreCase);
        static readonly Regex Level = new Regex(@"^(.*)_LOD(\d+)$", RegexOptions.IgnoreCase);

        readonly List<string> stores = new List<string>();
        readonly Dictionary<ulong, Place> places = new Dictionary<ulong, Place>();
        readonly Dictionary<string, ulong[]> meshes = new Dictionary<string, ulong[]>(StringComparer.OrdinalIgnoreCase);   // a model -> its versions, best first

        // Things that many models share are kept only once, in the file of one of them or in one big bundle.
        readonly Dictionary<ulong, ulong> inside = new Dictionary<ulong, ulong>();
        readonly Dictionary<ulong, Dictionary<ulong, Thing>> bundles = new Dictionary<ulong, Dictionary<ulong, Thing>>();
        Task index;

        static bool Damaged(Exception e) { return e is InvalidDataException || e is EndOfStreamException || e is IndexOutOfRangeException || e is ArgumentException || e is OverflowException; }

        // ---- Lists ----

        public List<ModelEntry> Scan(string root, List<Source> sources, CancellationToken cancel, CancellationToken closed)
        {
            Oodle.Beside = root;
            var source = Source.Folder(root);
            sources.Add(source);
            var found = new Dictionary<string, SortedDictionary<int, List<ulong>>>(StringComparer.OrdinalIgnoreCase);
            var names = new Dictionary<ulong, string>();
            // Updates come last, so that what is in them replaces what was there.
            foreach (var file in Directory.GetFiles(root, "*.forge").OrderBy(f => f.IndexOf("_patch_", StringComparison.OrdinalIgnoreCase) >= 0).ThenBy(f => f, StringComparer.OrdinalIgnoreCase))
            {
                cancel.ThrowIfCancellationRequested();
                try { ReadList(file, names, cancel); }
                catch (Exception e) { if (!Damaged(e) && !(e is IOException) && !(e is UnauthorizedAccessException)) throw; }
            }
            foreach (var pair in names.OrderBy(n => n.Key))
            {
                var level = Level.Match(pair.Value);
                string name = level.Success ? level.Groups[1].Value : pair.Value;
                if (name == "" || Hidden.IsMatch(name) || Bare.IsMatch(name)) continue;
                SortedDictionary<int, List<ulong>> levels;
                List<ulong> same;
                if (!found.TryGetValue(name, out levels)) found[name] = levels = new SortedDictionary<int, List<ulong>>();
                int number = level.Success && level.Groups[2].Length < 4 ? int.Parse(level.Groups[2].Value) : 0;
                if (!levels.TryGetValue(number, out same)) levels[number] = same = new List<ulong>();
                same.Add(pair.Key);
            }
            var models = new List<ModelEntry>();
            if (found.Count == 0) return models;
            string first = Path.GetFileName(stores[0]);
            source.Add(first);
            foreach (var pair in found)
            {
                // Different models can have the same name.
                var best = pair.Value.First().Value;
                for (int i = 0; i < best.Count; i++)
                {
                    string name = i == 0 ? pair.Key : pair.Key + " (" + (i + 1) + ")";
                    if (meshes.ContainsKey(name)) continue;
                    meshes[name] = pair.Value.Values.Where(v => v.Count == best.Count).Select(v => v[i]).ToArray();
                    models.Add(new ModelEntry { File = source.Files[first], Item = name, Name = name, Folder = FolderOf(pair.Key) });
                }
            }
            index = Task.Run(() => FindInside(closed));
            return models;
        }

        // Reads the list at the start of every file that can hold something shared.
        void FindInside(CancellationToken closed)
        {
            var work = places.Where(p => p.Value.Kind == MeshKind || p.Value.Kind == BundleKind).GroupBy(p => p.Value.Store)
                .SelectMany(g => g.OrderBy(p => p.Value.At).Select((p, i) => new { p, i }).GroupBy(x => x.i / 1500, x => x.p).Select(x => x.ToArray())).ToArray();
            Parallel.ForEach(work, new ParallelOptions { MaxDegreeOfParallelism = Math.Min(4, Environment.ProcessorCount) }, batch =>
            {
                var found = new List<KeyValuePair<ulong, ulong>>();
                try
                {
                    using (var stream = new FileStream(stores[batch[0].Value.Store], FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 4096))
                        foreach (var pair in batch)
                        {
                            if (closed.IsCancellationRequested) return;
                            try
                            {
                                int size = pair.Value.Size;
                                stream.Position = pair.Value.At;
                                var d = WarThunder.ReadBytes(stream, Math.Min(size, 4096));
                                int blocks = d.Length < 27 ? 0 : BitConverter.ToInt32(d, 15);
                                if (blocks < 1 || blocks > 10000) continue;
                                if (blocks > 1 || 27 + 4 + BitConverter.ToInt32(d, 23) > d.Length)
                                {
                                    stream.Position = pair.Value.At;
                                    d = WarThunder.ReadBytes(stream, Math.Min(size, 27 + blocks * 40000));
                                }
                                var list = Unpack(d, 1)[0];
                                int count = BitConverter.ToUInt16(list, 0);
                                for (int i = 0; i < count; i++)
                                {
                                    ulong id = BitConverter.ToUInt64(list, 2 + 14 * i);
                                    if (id != pair.Key && !places.ContainsKey(id)) found.Add(new KeyValuePair<ulong, ulong>(id, pair.Key));
                                }
                            }
                            catch (Exception e) { if (!Damaged(e)) throw; }
                        }
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
                lock (inside) foreach (var f in found) inside[f.Key] = f.Value;
            });
        }

        // Something shared, wherever it is kept.
        List<Thing> OpenShared(ulong id)
        {
            ulong file;
            if (index != null) index.Wait();
            if (!inside.TryGetValue(id, out file)) return new List<Thing>();
            if (places[file].Kind != BundleKind) return Open(file);
            Dictionary<ulong, Thing> bundle;
            lock (bundles)
                if (!bundles.TryGetValue(file, out bundle))
                {
                    bundles[file] = bundle = new Dictionary<ulong, Thing>();
                    foreach (var t in Open(file, true)) bundle[t.Id] = t;
                }
            Thing thing;
            return bundle.TryGetValue(id, out thing) ? new List<Thing> { thing } : new List<Thing>();
        }

        void ReadList(string file, Dictionary<ulong, string> names, CancellationToken cancel)
        {
            using (var stream = WarThunder.OpenShared(file))
            {
                var head = WarThunder.ReadBytes(stream, 64);
                if (Encoding.ASCII.GetString(head, 0, 8) != "scimitar") throw new InvalidDataException();
                stream.Position = BitConverter.ToInt64(head, 13);
                long next = BitConverter.ToInt64(WarThunder.ReadBytes(stream, 64), 36);
                short store = (short)stores.Count;
                stores.Add(file);
                for (int blocks = 0; next > 0 && blocks < 10000; blocks++)
                {
                    cancel.ThrowIfCancellationRequested();
                    stream.Position = next;
                    var d = WarThunder.ReadBytes(stream, 64);
                    int count = BitConverter.ToInt32(d, 0);
                    long rowsAt = BitConverter.ToInt64(d, 8), namesAt = BitConverter.ToInt64(d, 32);
                    next = BitConverter.ToInt64(d, 16);
                    if (count < 0 || count > 1000000 || rowsAt < 0 || namesAt < 0 || namesAt + 192L * count > stream.Length) throw new InvalidDataException();
                    stream.Position = rowsAt;
                    var rows = WarThunder.ReadBytes(stream, 20 * count);
                    stream.Position = namesAt;
                    var info = WarThunder.ReadBytes(stream, 192 * count);
                    for (int i = 0; i < count; i++)
                    {
                        uint kind = BitConverter.ToUInt32(info, 192 * i + 16);
                        if (kind != MeshKind && kind != PictureKind && kind != DetailKind && kind != MaterialKind && kind != SetKind && kind != BundleKind) continue;
                        ulong id = BitConverter.ToUInt64(rows, 20 * i + 8);
                        places[id] = new Place { Store = store, At = BitConverter.ToInt64(rows, 20 * i), Size = BitConverter.ToInt32(rows, 20 * i + 16), Kind = kind };
                        if (kind != MeshKind) continue;
                        int start = 192 * i + 44, end = start;
                        while (end < start + 128 && info[end] != 0) end++;
                        names[id] = Encoding.UTF8.GetString(info, start, end - start);
                    }
                }
            }
        }

        static readonly Dictionary<string, string> Vehicles = new Dictionary<string, string> { { "AWD", "Cars" }, { "GT", "Cars" }, { "CIV", "Civilian" }, { "HLC", "Helicopters" }, { "PLN", "Planes" },
            { "BKE", "Motorbikes" }, { "TRK", "Trucks" }, { "PMV", "Armoured" }, { "SHP", "Boats" }, { "AGMV", "Mounted guns" } };
        static readonly Dictionary<string, string> Guns = new Dictionary<string, string> { { "ASR", "Assault rifles" }, { "SMG", "Submachine guns" }, { "HDG", "Handguns" }, { "SHG", "Shotguns" }, { "STG", "Shotguns" },
            { "SNR", "Sniper rifles" }, { "DMR", "Marksman rifles" }, { "LMG", "Machine guns" }, { "AT", "Attachments" }, { "RL", "Launchers" }, { "RLA", "Launchers" }, { "GRL", "Launchers" } };
        static readonly Regex People = new Regex(@"^(F?)T(p|pri|civ|sec|ter|kid|fac|reb|foc|fhs|pmc|ghost)(Dead)?_([A-Za-z]+)", RegexOptions.IgnoreCase);
        static readonly Dictionary<string, string> Groups = new Dictionary<string, string> { { "ENV", "Environment" }, { "ANP", "Animated props" }, { "VEG", "Plants" }, { "CIN", "Film scenes" }, { "DRN", "Drones" }, { "CHAR", "Animals" } };

        // The game keeps no folders, but its names start with what a thing is.
        static string FolderOf(string name)
        {
            var words = name.Split(new[] { '_', '-' }, StringSplitOptions.RemoveEmptyEntries);
            string first = words.Length == 0 ? "" : words[0].ToUpperInvariant(), second = words.Length > 1 ? words[1] : "", third = words.Length > 2 ? words[2] : "", group;
            Func<string, string> under = w => w == "" || char.IsDigit(w[0]) ? "" : "/" + w;
            if (first == "VHC") return "Vehicles/" + (Vehicles.TryGetValue(second.ToUpperInvariant(), out group) ? group + under(third) : "Other");
            if (first == "WI" || first == "WG" || first == "WEA") return "Weapons/" + (Guns.TryGetValue(second.ToUpperInvariant(), out group) ? group + under(third) : "Other");
            var person = People.Match(name);
            if (person.Success)
            {
                string kind = person.Groups[2].Value.ToLowerInvariant(), sort = kind == "p" ? "Player" : kind == "pri" ? "Main characters" : kind == "civ" ? "Civilians" : kind == "kid" ? "Children" : kind == "sec" ? "Second characters" : kind == "ter" ? "Third characters" : "Other";
                string part = person.Groups[4].Value;
                if (person.Groups[3].Success || part.StartsWith("deadbody", StringComparison.OrdinalIgnoreCase)) sort = "Bodies";
                return "Characters/" + sort + (kind == "p" && sort != "Bodies" ? "/" + char.ToUpperInvariant(part[0]) + part.Substring(1).ToLowerInvariant() : "");
            }
            if (Regex.IsMatch(name, @"^(lavaStream|cable|snow_mesh|glacier_part|frozen|ice)[_\d]", RegexOptions.IgnoreCase)) return "Map pieces";
            if (Groups.TryGetValue(first, out group)) return group + under(second) + (under(second) == "" ? "" : under(third));
            return "Other";
        }

        // ---- Files ----

        class Thing { public ulong Id; public uint Kind; public string Name; public byte[] Data; }

        // Unpacks a file: a list of the objects in it, then the objects.
        byte[][] Unpack(byte[] d, int most = 2)
        {
            var parts = new List<byte[]>();
            for (int p = 0; p + 19 <= d.Length && parts.Count < most && BitConverter.ToUInt64(d, p) == Magic; )
            {
                int count = BitConverter.ToInt32(d, p + 15), at = p + 19;
                if (count < 0 || at + 8L * count > d.Length) throw new InvalidDataException();
                long total = 0;
                for (int i = 0; i < count; i++) { int s = BitConverter.ToInt32(d, at + 8 * i); if (s < 0) throw new InvalidDataException(); total += s; }
                if (total > 1 << 29) throw new InvalidDataException();
                var whole = new byte[total];
                int from = at + 8 * count, to = 0;
                for (int i = 0; i < count; i++)
                {
                    int size = BitConverter.ToInt32(d, at + 8 * i), packed = BitConverter.ToInt32(d, at + 8 * i + 4);
                    from += 4;   // a checksum
                    if (packed < 0 || from + (long)packed > d.Length) throw new InvalidDataException();
                    if (packed == size) Buffer.BlockCopy(d, from, whole, to, size);
                    else Buffer.BlockCopy(Oodle.Unpack(d, from, packed, size), 0, whole, to, size);
                    from += packed;
                    to += size;
                }
                parts.Add(whole);
                p = from;
            }
            return parts.ToArray();
        }

        List<Thing> Open(ulong id, bool looksOnly = false)
        {
            Place place;
            if (!places.TryGetValue(id, out place)) return new List<Thing>();
            byte[] raw;
            using (var stream = WarThunder.OpenShared(stores[place.Store]))
            {
                if (place.At < 0 || place.Size < 0 || place.At + place.Size > stream.Length) throw new InvalidDataException();
                stream.Position = place.At;
                raw = WarThunder.ReadBytes(stream, place.Size);
            }
            var parts = Unpack(raw);
            if (parts.Length < 2) throw new InvalidDataException();
            byte[] list = parts[0], d = parts[1];
            int count = BitConverter.ToUInt16(list, 0), at = 0;
            var things = new List<Thing>();
            for (int i = 0; i < count; i++)
            {
                int size = BitConverter.ToInt32(list, 10 + 14 * i), name = BitConverter.ToInt32(d, at + 8), body = at + 12 + name;
                if (size < 0 || name < 0 || at + (long)size > d.Length || body > at + size) throw new InvalidDataException();
                uint kind = BitConverter.ToUInt32(d, at);
                if (looksOnly && kind != MaterialKind && kind != SetKind && kind != PictureKind) { at += size; continue; }
                var data = new byte[at + size - body];
                Buffer.BlockCopy(d, body, data, 0, data.Length);
                things.Add(new Thing { Id = BitConverter.ToUInt64(list, 2 + 14 * i), Kind = kind, Name = Encoding.UTF8.GetString(d, at + 12, name), Data = data });
                at += size;
            }
            return things;
        }

        static int Find(byte[] d, byte[] what, int from)
        {
            for (int i = Math.Max(0, from); i <= d.Length - what.Length; i++)
            {
                if (d[i] != what[0]) continue;
                int n = 1;
                while (n < what.Length && d[i + n] == what[n]) n++;
                if (n == what.Length) return i;
            }
            return -1;
        }

        // ---- Meshes ----

        class Slice { public int FirstPoint, Points, FirstCorner, Triangles; public ulong Material; }
        class Shape { public byte[] Data; public int Format, Stride, PointsAt, PointCount, CornersAt, CornerCount; public double Size, Wrap; public readonly List<Slice> Slices = new List<Slice>(); }

        // Reads the lists of pieces. There are two, the second for shadows. Returns where they end.
        static int Slices(byte[] d, int at, Shape shape)
        {
            shape.Format = d[at + 5];
            shape.Stride = d[at + 6];
            int count = BitConverter.ToInt32(d, at + 7), p = at + 11;
            for (int list = 0; list < 2; list++)
            {
                if (list == 1) { count = BitConverter.ToInt32(d, p); p += 4; }
                if (count < 0 || p + 36L * count > d.Length) throw new InvalidDataException();
                for (int i = 0; i < count; i++, p += 36)
                {
                    if (Find(d, Piece, p + 8) != p + 8) throw new InvalidDataException();
                    if (list == 0) shape.Slices.Add(new Slice { FirstPoint = checked(BitConverter.ToInt32(d, p + 12) + BitConverter.ToInt32(d, p + 16)), Points = BitConverter.ToInt32(d, p + 20), FirstCorner = BitConverter.ToInt32(d, p + 24), Triangles = BitConverter.ToInt32(d, p + 28) });
                }
            }
            return p;
        }

        static Shape ReadShape(byte[] d)
        {
            var shape = new Shape { Data = d, Size = 1, Wrap = 1 };
            int at = Find(d, Compiled, 0), after;
            if (at >= 0)
            {
                int p = at + 41, pieces = BitConverter.ToInt32(d, p);
                p += 4;
                for (int i = 0; i < 2; i++)
                {
                    if (pieces < 0 || BitConverter.ToInt32(d, p) != pieces) throw new InvalidDataException();
                    p = checked(p + 4 + 4 * pieces);
                }
                int end = Buffers(d, p + 1, shape), group = Find(d, Group, end);
                if (group < 0) throw new InvalidDataException();
                after = Slices(d, group, shape);
            }
            else   // some are written the other way round
            {
                int group = Find(d, Group, 0);
                if (group < 0) return null;
                after = Buffers(d, Slices(d, group, shape), shape);
                foreach (var slice in shape.Slices) slice.FirstPoint = 0;   // here the corners count from the first point of all
            }
            if (shape.Stride < 16 || (shape.PointCount & 0x7FFFFFFF) % shape.Stride != 0) throw new InvalidDataException();
            shape.PointCount /= shape.Stride;
            int worn = Find(d, Wearing, after), last = after;
            for (int i = 0; worn >= 0 && i < shape.Slices.Count; i++, worn = Find(d, Wearing, worn + 4))
            {
                // In the order of the pieces, each with the number of points in its piece.
                int points = BitConverter.ToInt32(d, worn + 10) >> 8;
                var slice = (points == (shape.Slices[i].Points & 0xFFFFFF) ? shape.Slices[i] : shape.Slices.FirstOrDefault(x => x.Points == points && x.Material == 0)) ?? shape.Slices[i];
                if (slice.Material == 0) slice.Material = BitConverter.ToUInt64(d, worn + 14);
                last = worn;
            }
            int sizes = Find(d, Scales, last);
            if (sizes >= 0) { shape.Size = BitConverter.ToSingle(d, sizes + 8); shape.Wrap = BitConverter.ToSingle(d, sizes + 12); }
            return shape;
        }

        static int Buffers(byte[] d, int p, Shape shape)
        {
            int points = BitConverter.ToInt32(d, p + 4);
            shape.PointsAt = p + 8;
            shape.PointCount = points;   // in bytes for now
            if (points < 0 || shape.PointsAt + (long)points + 4 > d.Length) throw new InvalidDataException();
            int corners = BitConverter.ToInt32(d, shape.PointsAt + points);
            shape.CornersAt = shape.PointsAt + points + 4;
            shape.CornerCount = corners / 2;
            if (corners < 0 || shape.CornersAt + (long)corners > d.Length) throw new InvalidDataException();
            return shape.CornersAt + corners;
        }

        public ModelData Load(ModelEntry entry)
        {
            ulong[] versions;
            if (!meshes.TryGetValue(entry.Item, out versions)) throw new ModelException("This model isn't in the game's files any more.");
            bool damaged = false;
            foreach (var id in versions)
            {
                try
                {
                    var model = Build(id);
                    if (model.Parts.Count > 0) return model;
                }
                catch (Exception e) { if (!Damaged(e)) throw; damaged = true; }
            }
            throw new ModelException(damaged ? "This model's data is damaged. In Steam, verifying the game's files may repair it." : "There is nothing to show in this one: the game only uses it for effects, shadows or bumping into.");
        }

        ModelData Build(ulong id)
        {
            var model = new ModelData();
            var things = Open(id);
            var mesh = things.FirstOrDefault(t => t.Kind == MeshKind);
            var shape = mesh == null ? null : ReadShape(mesh.Data);
            if (shape == null) return model;
            var looks = new Looks(this, things);
            bool alone = shape.Slices.All(s => looks.Get(s.Material).Extra || looks.Get(s.Material).Hide);
            foreach (var slice in shape.Slices)
            {
                if (slice.Triangles == 0) continue;
                if (slice.FirstPoint < 0 || slice.FirstCorner < 0 || slice.Triangles < 0 || slice.FirstCorner + 3L * slice.Triangles > shape.CornerCount) throw new InvalidDataException();
                var look = looks.Get(slice.Material);
                if (look.Hide || (look.Extra && !alone)) continue;
                AddSlice(model.PartFor(look.Name, look.Part), shape, slice);
            }
            model.Parts.RemoveAll(p => p.Faces.Count == 0);
            return model;
        }

        static void AddSlice(Part part, Shape shape, Slice slice)
        {
            var d = shape.Data;
            var map = new Dictionary<int, int>();
            bool jointed = shape.Format < 10;   // these have one size; in the others every point says its own
            int uvAt = shape.Format == 12 ? 16 : shape.Stride >= 24 ? 20 : -1;
            for (int t = 0; t < slice.Triangles; t++)
            {
                var face = new int[3];
                for (int k = 0; k < 3; k++)
                {
                    int corner = slice.FirstPoint + BitConverter.ToUInt16(d, shape.CornersAt + 2 * (slice.FirstCorner + 3 * t + k)), index;
                    if (corner >= shape.PointCount) throw new InvalidDataException();
                    if (!map.TryGetValue(corner, out index))
                    {
                        int at = shape.PointsAt + corner * shape.Stride;
                        double size = (jointed ? shape.Size : BitConverter.ToInt16(d, at + 6)) / 32768;
                        map[corner] = index = part.Points.Count;
                        part.Points.Add(new Point3D(BitConverter.ToInt16(d, at) * size, BitConverter.ToInt16(d, at + 4) * size, -BitConverter.ToInt16(d, at + 2) * size));
                        var normal = new Vector3D(d[at + 8] - 127.5, d[at + 10] - 127.5, 127.5 - d[at + 9]);
                        normal.Normalize();
                        part.Normals.Add(normal);
                        part.Uvs.Add(uvAt < 0 ? new Point() : new Point(BitConverter.ToInt16(d, at + uvAt) * shape.Wrap / 32767, BitConverter.ToInt16(d, at + uvAt + 2) * shape.Wrap / 32767));
                    }
                    face[k] = index;
                }
                if (face[0] != face[1] && face[1] != face[2] && face[0] != face[2]) part.Faces.Add(face);
            }
        }

        // ---- Materials ----

        class Look
        {
            public string Name, ImageName;
            public System.Windows.Media.Imaging.BitmapSource Image;
            public Color Color = Color.FromRgb(0xB4, 0xB8, 0xB6);
            public bool Transparent, Hide, Extra;
            public Part Part() { return new Part { Image = Image, ImageName = ImageName, Color = Color, Transparent = Transparent }; }
        }

        class Looks
        {
            readonly Forge game;
            readonly Dictionary<ulong, Thing> near = new Dictionary<ulong, Thing>();
            readonly Dictionary<ulong, Look> done = new Dictionary<ulong, Look>();
            readonly HashSet<string> names = new HashSet<string>();

            public Looks(Forge game, List<Thing> things) { this.game = game; Keep(things); }

            void Keep(List<Thing> things) { foreach (var t in things) if (!near.ContainsKey(t.Id)) near[t.Id] = t; }

            // Shown only at times, such as bandages on a wounded soldier or the player's own emblem.
            static readonly Regex Extra = new Regex("Body_[LR]_Bandages|EyeSowet|EyesSowet|EyesShadow|EyeShadow|EyeReflection|^BAS_DEC_.*(-Normal|_Roughness)$|-ShadowMat-|Locator|LootFeedback|^TP_Generic_Patch", RegexOptions.IgnoreCase);

            Thing Get(ulong id, uint kind)
            {
                Thing thing = null;
                Place place;
                if (!near.TryGetValue(id, out thing) && id > 0xFFFF && (!game.places.TryGetValue(id, out place) || place.Kind == kind))
                {
                    try { Keep(game.places.ContainsKey(id) ? game.Open(id) : game.OpenShared(id)); }
                    catch (Exception e) { if (!Damaged(e)) throw; }
                    near.TryGetValue(id, out thing);
                }
                return thing != null && thing.Kind == kind ? thing : null;
            }

            public Look Get(ulong id)
            {
                Look look;
                if (done.TryGetValue(id, out look)) return look;
                done[id] = look = new Look { Name = "Material " + (done.Count + 1) };
                var thing = Get(id, MaterialKind);
                if (thing == null) return look;
                look.Name = thing.Name;
                for (int n = 2; !names.Add(look.Name); n++) look.Name = thing.Name + " " + n;
                try { Fill(look, thing); }
                catch (Exception e) { if (!Damaged(e)) throw; }
                return look;
            }

            void Fill(Look look, Thing thing)
            {
                var d = thing.Data;
                int flags = Find(d, Drawing, 0);
                int mix = flags < 0 ? 0 : d[flags + 5], cut = flags >= 0 && d[flags + 36] != 0 ? d[flags + 13] : 0;
                bool glass = mix == 10 || mix == 8 || mix == 6;
                if (Regex.IsMatch(thing.Name, "Invisible", RegexOptions.IgnoreCase)) { look.Hide = true; return; }
                look.Extra = Extra.IsMatch(thing.Name);
                var picture = Picture(d);
                if (Regex.IsMatch(thing.Name, "FlowingWater|Waterfall|OceanWater", RegexOptions.IgnoreCase))
                {
                    look.Color = Color.FromArgb(120, 0x6E, 0x8F, 0x96);
                    look.Transparent = true;
                    return;
                }
                if (glass)
                {
                    look.Color = Color.FromArgb(90, 0x9F, 0xB4, 0xBC);
                    look.Transparent = true;
                    return;
                }
                var mask = InSet(d, 7);
                var image = picture == null ? null : game.Texture(picture, Largest);
                if (image == null || Has(d, Paint)) { image = mask == null ? null : Painted(d, mask, InSet(d, 8)); picture = mask; }
                else if (Has(d, Dyes) && mask != null) Dye(image, d, game.Texture(mask, 1024));
                else if (Has(d, Hair)) Strands(image, d);
                else if (thing.Name.IndexOf("Lights_Chrome", StringComparison.OrdinalIgnoreCase) >= 0) Chrome(image);
                else if (Value(d, Plastic) != null) Fit(image, Value(d, Plastic));
                else Tint(image, d, picture.Name.StartsWith("RAW_Metal", StringComparison.OrdinalIgnoreCase));
                if (image == null)
                {
                    var plain = Plain.Select(n => Value(d, n)).FirstOrDefault(v => v != null && v.Sum() > 0);
                    if (plain != null) look.Color = Color.FromRgb(Curve[(int)(Math.Min(1, plain[0]) * 4096)], Curve[(int)(Math.Min(1, plain[1]) * 4096)], Curve[(int)(Math.Min(1, plain[2]) * 4096)]);
                    return;
                }
                var p = image.Pixels;
                bool see = false;
                for (int i = 3; i < p.Length; i += 4)
                {
                    p[i] = mix == 4 ? p[i] : cut > 0 ? (byte)(p[i] >= cut ? 255 : 0) : (byte)255;
                    if (p[i] < 255) see = true;
                }
                look.Transparent = see;
                look.Image = Images.Make(image.Width, image.Height, p);
                look.ImageName = picture.Name;
            }

            // ---- Colours ----

            // A material's colours are told apart by numbers that stand for their names.
            static readonly uint[] Dyes = { 0x99B1A320, 0x4F6F8576, 0x8AC8BBF8, 0x2CBFB04C, 0xE9188EC2 },   // in the order of the greys in the mask: 0, 64, 128, 192, 255
                Paint = { 0x9A0B152B, 0x74057407, 0xED0C25BD, 0x03024491, 0x9D66D132 },   // everything else, then where the mask is red, green, blue, see-through
                Hair = { 0x08B613CA, 0x24250F0D, 0x7A71A207 };

            const uint Plastic = 0xA9FED9B7;
            static readonly uint[] Tints = { 0x464FE350, 0x8AC3CF1A, 0xD883BD20, 0xE6901085, 0xB45E4422 }, Metals = { 0x29B81732, 0x53E99DBE }, Plain = { 0x4468705F, 0x4801E6CF, 0x464FE350 };

            // From brightness to the values in a picture.
            static readonly byte[] Curve = Enumerable.Range(0, 4097).Select(i => Clip(255 * (i < 13 ? i / 4096.0 * 12.92 : 1.055 * Math.Pow(i / 4096.0, 1 / 2.4) - .055))).ToArray();

            static double[] Value(byte[] d, uint name)
            {
                var key = new byte[16];
                BitConverter.GetBytes(name).CopyTo(key, 0);
                key[10] = 13;
                int at = Find(d, key, 34);
                if (at < 0 || at + 28 > d.Length) return null;
                var v = new double[3];
                for (int i = 0; i < 3; i++) { v[i] = BitConverter.ToSingle(d, at + 16 + 4 * i); if (!(v[i] >= 0 && v[i] <= 4)) return null; }
                return v;
            }

            static bool Has(byte[] d, uint[] names) { return names.All(n => Value(d, n) != null); }

            Thing InSet(byte[] d, int slot)
            {
                var set = Get(BitConverter.ToUInt64(d, 26), SetKind);
                return set == null || set.Data.Length < 24 + 10 * slot ? null : Get(BitConverter.ToUInt64(set.Data, 16 + 10 * slot), PictureKind);
            }

            static byte Clip(double v) { return v <= 0 ? (byte)0 : v >= 255 ? (byte)255 : (byte)(v + .5); }

            // Clothes have a light grey picture; a second one says which of five colours goes where.
            static void Dye(Picture image, byte[] d, Picture mask)
            {
                if (mask == null) return;
                var colors = Dyes.Select(n => Value(d, n)).ToArray();
                var p = image.Pixels;
                for (int y = 0, i = 0; y < image.Height; y++)
                {
                    int row = y * mask.Height / image.Height * mask.Width;
                    for (int x = 0; x < image.Width; x++, i += 4)
                    {
                        var c = colors[(mask.Pixels[(row + x * mask.Width / image.Width) * 4 + 3] + 32) / 64];
                        for (int k = 0; k < 3; k++) p[i + k] = Clip(p[i + k] * c[2 - k] * 1.25);
                    }
                }
            }

            // Hair has a picture of single hairs: green is light and dark, alpha the shape.
            static void Strands(Picture image, byte[] d)
            {
                var tip = Value(d, Hair[0]);
                var root = Value(d, Hair[1]);
                var middle = Value(d, Hair[2]);
                var p = image.Pixels;
                for (int i = 0; i < p.Length; i += 4)
                {
                    double light = p[i + 2] / 255.0;
                    for (int k = 0; k < 3; k++) p[i + k] = Clip(255 * (light < .5 ? root[2 - k] + (middle[2 - k] - root[2 - k]) * light * 2 : middle[2 - k] + (tip[2 - k] - middle[2 - k]) * (light * 2 - 1)));
                }
            }

            static readonly double[] Light = Enumerable.Range(0, 256).Select(i => i < 11 ? i / 255.0 / 12.92 : Math.Pow((i / 255.0 + .055) / 1.055, 2.4)).ToArray();

            // Many materials share a picture and give it a colour of their own; bare metal has one apart.
            static void Tint(Picture image, byte[] d, bool metal)
            {
                var color = (metal ? Metals : Tints).Select(n => Value(d, n)).FirstOrDefault(v => v != null);
                if (color == null) return;
                double usual = metal ? .67 : 1;
                if (color.All(v => Math.Abs(v - usual) < .02)) return;
                var p = image.Pixels;
                for (int k = 0; k < 3; k++)
                {
                    var map = Light.Select(v => Curve[(int)(Math.Min(1, v * color[2 - k] / usual) * 4096)]).ToArray();
                    for (int i = k; i < p.Length; i += 4) p[i] = map[p[i]];
                }
            }

            // Inside a lamp, green says how bright the metal is.
            static void Chrome(Picture image)
            {
                var p = image.Pixels;
                for (int i = 0; i < p.Length; i += 4) p[i] = p[i + 1] = p[i + 2] = (byte)(p[i + 1] * 3 / 4);
            }

            // On weapons, what isn't metal is left black in the picture and gets the material's own colour.
            static void Fit(Picture image, double[] color)
            {
                var p = image.Pixels;
                for (int i = 0; i < p.Length; i += 4)
                    if (p[i + 3] < 128)
                        for (int k = 0; k < 3; k++) p[i + k] = Math.Max(p[i + k], Curve[(int)(Math.Min(1, color[2 - k]) * 4096)]);
            }

            // Vehicles and drones have no colour picture: paint, and where it is worn off.
            Picture Painted(byte[] d, Thing where, Thing worn)
            {
                if (!Has(d, Paint)) return null;
                var mask = game.Texture(where, 1024);
                var wear = worn == null ? null : game.Texture(worn, 1024);
                if (mask == null) return null;
                var colors = Paint.Select(n => Value(d, n)).ToArray();
                if (colors[4][0] == 1 && colors[4][1] == 0 && colors[4][2] == 0) colors[4] = colors[0];   // never set
                var image = wear != null && wear.Width > mask.Width ? new Picture { Width = wear.Width, Height = wear.Height, Pixels = new byte[wear.Pixels.Length] } : new Picture { Width = mask.Width, Height = mask.Height, Pixels = new byte[mask.Pixels.Length] };
                for (int y = 0, i = 0; y < image.Height; y++)
                    for (int x = 0; x < image.Width; x++, i += 4)
                    {
                        int m = (y * mask.Height / image.Height * mask.Width + x * mask.Width / image.Width) * 4;
                        double red = mask.Pixels[m + 2] / 255.0, green = mask.Pixels[m + 1] / 255.0, blue = mask.Pixels[m] / 255.0, alpha = mask.Pixels[m + 3] / 255.0, scratch = 0;
                        if (wear != null) scratch = wear.Pixels[(y * wear.Height / image.Height * wear.Width + x * wear.Width / image.Width) * 4] / 255.0 * .3;
                        for (int k = 0; k < 3; k++)
                        {
                            double v = colors[0][k];
                            v += (colors[4][k] - v) * alpha;
                            v += (colors[1][k] - v) * red;
                            v += (colors[2][k] - v) * green;
                            v += (colors[3][k] - v) * blue;
                            v += (.3 - v) * scratch;
                            image.Pixels[i + 2 - k] = Curve[(int)(Math.Min(1, v) * 4096)];
                        }
                        image.Pixels[i + 3] = 255;
                    }
                return image;
            }

            // The colour picture: the first in the material's set, or else the first that it names itself.
            Thing Picture(byte[] d)
            {
                var set = Get(BitConverter.ToUInt64(d, 26), SetKind);
                if (set != null && set.Data.Length >= 24 && set.Data[14] == 1)
                {
                    var first = Get(BitConverter.ToUInt64(set.Data, 16), PictureKind);
                    if (first != null) return first;
                }
                for (int i = 34; i + 8 <= d.Length; i++)
                {
                    ulong id = BitConverter.ToUInt64(d, i);
                    if (id > 0xFFFF && Known(id)) { var t = Get(id, PictureKind); if (t != null && Regex.IsMatch(t.Name, "Diffuse|Albedo|BaseColor", RegexOptions.IgnoreCase)) return t; }
                }
                return null;
            }

            bool Known(ulong id) { Place place; return game.places.TryGetValue(id, out place) && place.Kind == PictureKind; }
        }

        // ---- Pictures ----

        // The larger versions of a picture are in files of their own.
        Picture Texture(Thing thing, int limit)
        {
            var d = thing.Data;
            int width = BitConverter.ToInt32(d, 14), height = BitConverter.ToInt32(d, 18), format = BitConverter.ToInt32(d, 26), more = BitConverter.ToInt32(d, 52);
            if (width < 1 || height < 1 || width > 16384 || height > 16384 || more < 0 || more > 8) return null;
            string kind = format == 2 || format == 3 ? "DXT1" : format == 5 || format == 8 ? "DXT5" : format == 10 || format == 11 || format == 12 ? "BC7" : null;
            if (kind == null) return null;
            byte[] data = null;
            int start = 0, length = 0, w = width, h = height;
            for (int i = 0; i < more && data == null; i++)
            {
                w = Math.Max(1, width >> i);
                h = Math.Max(1, height >> i);
                if (Math.Max(w, h) > limit) continue;
                try
                {
                    var detail = Open(BitConverter.ToUInt64(d, 57 + 9 * i)).FirstOrDefault(t => t.Kind == DetailKind);
                    if (detail == null) continue;
                    data = detail.Data;
                    start = 18;
                    length = BitConverter.ToInt32(data, 14);
                }
                catch (Exception e) { if (!Damaged(e)) throw; data = null; }
            }
            if (data == null)
            {
                int at = Find(d, Data, 53);
                if (at < 0) return null;
                data = d;
                w = Math.Max(1, width >> more);
                h = Math.Max(1, height >> more);
                start = at + 60;
                length = BitConverter.ToInt32(d, at + 56);
            }
            int need = checked((w + 3) / 4 * ((h + 3) / 4) * (kind == "DXT1" ? 8 : 16));
            if (length < need || start + (long)need > data.Length) throw new InvalidDataException();
            var picture = new Picture { Width = w, Height = h, Pixels = new byte[w * h * 4] };
            if (kind == "BC7") Bc7.Decode(data, start, w, h, picture.Pixels);
            else Dds.Blocks(data, start, w, h, kind, picture.Pixels);
            while (Math.Max(picture.Width, picture.Height) > limit) picture = picture.Halve();
            return picture;
        }
    }
}
