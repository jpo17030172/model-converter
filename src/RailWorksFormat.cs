using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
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
    // Train Simulator Classic (RailWorks). Shapes are .GeoPcDx files and pictures .TgPcDx files, loose or in .ap packages, which are zip files.
    // Both hold a tree of named things, written as numbers ("SERZ"). In many add-ons the makers scrambled the points and faces to protect them:
    // those are left alone, and aren't listed.
    class RailWorks
    {
        // One thing in the tree: a group with more things in it, or a value.
        class Node
        {
            public string Name; public uint Id; public object Value;
            public int At, Size;   // where its raw data is
            public readonly List<Node> Kids = new List<Node>();
            public Node this[string name] { get { foreach (var k in Kids) if (k.Name == name) return k; return null; } }
            public string Text(string name) { var k = this[name]; return k == null ? "" : k.Value as string ?? ""; }
            public double Number(string name, double other = 0) { var k = this[name]; return k != null && k.Value is double ? (double)k.Value : other; }
            public int Whole(string name, int other = 0) { return (int)Math.Max(int.MinValue, Math.Min(int.MaxValue, Number(name, other))); }
            public Node Blob { get { foreach (var k in Kids) if (k.Size > 0) return k; return null; } }
        }

        static InvalidDataException Bad() { return new InvalidDataException(); }

        static Node Parse(byte[] d)
        {
            if (d.Length < 8 || d[0] != 'S' || d[1] != 'E' || d[2] != 'R' || d[3] != 'Z') throw Bad();
            int p = 8, line = 0; var texts = new List<string>();
            // The last 255 kinds of line can be used again by their number.
            var kinds = new byte[255]; var names = new string[255]; var types = new string[255];
            Func<string> text = () =>
            {
                int i = BitConverter.ToUInt16(d, p); p += 2; if (i != 0xFFFF) return texts[i];
                int n = BitConverter.ToInt32(d, p); p += 4; if (n < 0 || n > d.Length - p) throw Bad();
                string s = Encoding.GetEncoding(1252).GetString(d, p, n); p += n; texts.Add(s); return s;
            };
            Func<string, object> value = type =>
            {
                switch (type)
                {
                    case "cDeltaString": return text();
                    case "sFloat32": p += 4; return (double)BitConverter.ToSingle(d, p - 4);
                    case "sFloat64": p += 8; return BitConverter.ToDouble(d, p - 8);
                    case "sInt32": p += 4; return (double)BitConverter.ToInt32(d, p - 4);
                    case "sUInt32": p += 4; return (double)BitConverter.ToUInt32(d, p - 4);
                    case "sInt16": p += 2; return (double)BitConverter.ToInt16(d, p - 2);
                    case "sUInt16": p += 2; return (double)BitConverter.ToUInt16(d, p - 2);
                    case "sInt8": case "sUInt8": case "bool": return (double)d[p++];
                    case "sInt64": case "sUInt64": p += 8; return (double)BitConverter.ToInt64(d, p - 8);
                    default: throw Bad();
                }
            };
            var root = new Node { Name = "" }; var open = new Stack<Node>(); open.Push(root);
            while (p < d.Length)
            {
                int use = d[p++];
                if (use == 255)
                {
                    use = line++ % 255; kinds[use] = d[p++]; names[use] = types[use] = null;
                    if (kinds[use] == 0x50 || kinds[use] == 0x70 || kinds[use] == 0x56 || kinds[use] == 0x41 || kinds[use] == 0x52) names[use] = text();
                    if (kinds[use] == 0x56 || kinds[use] == 0x41) types[use] = text();
                }
                var at = open.Peek();
                switch (kinds[use])
                {
                    case 0x50: var made = new Node { Name = names[use], Id = BitConverter.ToUInt32(d, p) }; p += 8; at.Kids.Add(made); open.Push(made); if (open.Count > 200) throw Bad(); break;
                    case 0x70: if (open.Count < 2) throw Bad(); open.Pop(); break;
                    case 0x56: at.Kids.Add(new Node { Name = names[use], Value = value(types[use]) }); break;
                    case 0x41: int count = d[p++]; var list = new double[count]; for (int i = 0; i < count; i++) { var v = value(types[use]); list[i] = v is double ? (double)v : 0; } at.Kids.Add(new Node { Name = names[use], Value = list }); break;
                    case 0x52: at.Kids.Add(new Node { Name = names[use], Id = BitConverter.ToUInt32(d, p) }); p += 4; break;
                    case 0x43: p += 5; break;
                    case 0x42: int size = BitConverter.ToInt32(d, p); p += 4; if (size < 0 || size > d.Length - p) throw Bad(); at.Kids.Add(new Node { Name = "", At = p, Size = size }); p += size; break;
                    case 0x4E: break;
                    default: throw Bad();
                }
            }
            if (root.Kids.Count == 0) throw Bad();
            return root.Kids[0];
        }

        static bool Damaged(Exception e)
        {
            return e is InvalidDataException || e is ArgumentException || e is IndexOutOfRangeException || e is IOException || e is UnauthorizedAccessException || e is OverflowException
                || e is NullReferenceException || e is InvalidCastException || e is OutOfMemoryException || e is FormatException || e is NotSupportedException;
        }

        // ---- Finding models ----

        readonly Dictionary<string, VFile> files = new Dictionary<string, VFile>(StringComparer.OrdinalIgnoreCase);   // by the path below Assets
        readonly Dictionary<string, List<string>> named = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);   // pictures by their file name
        public int Locked;

        // Markers and helpers of the route editor, skies, and what the game loads for itself.
        static readonly Regex Useless = new Regex(@"/(Audio|AudioMarkers|Editor|Environment|OcclusionVolumes|Cameras|PreLoad|RouteMarkers|TimeOfDay|Weather|Particles|InputMappers|System/Gizmos?|Lights)/|gizmo|/(icon|marker)_[^/]*$|_shadow\.|_shad\.|stencilshadow", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        const string Shape = ".GeoPcDx", Drawing = ".TgPcDx";

        static bool Useful(string path) { return path.EndsWith(Shape, StringComparison.OrdinalIgnoreCase) || path.EndsWith(Drawing, StringComparison.OrdinalIgnoreCase); }

        public List<ModelEntry> Scan(string root, List<Source> sources, CancellationToken cancel)
        {
            var entries = new List<ModelEntry>(); string assets = Path.Combine(root, "Assets") + "\\"; if (!Directory.Exists(assets)) return entries;
            var home = Source.Folder(root); sources.Add(home);
            var folders = new Stack<string>(); folders.Push(assets); var packs = new List<string>();
            while (folders.Count > 0)
            {
                cancel.ThrowIfCancellationRequested(); FileSystemInfo[] items;
                try { items = new DirectoryInfo(folders.Pop()).GetFileSystemInfos(); } catch (Exception e) { if (!Damaged(e)) throw; continue; }
                foreach (var item in items)
                {
                    if (item is DirectoryInfo) { if ((item.Attributes & FileAttributes.ReparsePoint) == 0) folders.Push(item.FullName); continue; }
                    if (item.Extension.Equals(".ap", StringComparison.OrdinalIgnoreCase)) { packs.Add(item.FullName); continue; }
                    if (!Useful(item.Name)) continue;
                    string path = item.FullName.Substring(root.Length).Replace('\\', '/'); home.Add(path); files[item.FullName.Substring(assets.Length).Replace('\\', '/')] = home.Files[path];
                }
            }
            foreach (string pack in packs.OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
            {
                cancel.ThrowIfCancellationRequested();
                try
                {
                    var source = Source.Archive(pack, pack.Substring(root.Length).Replace('\\', '/'), Useful); sources.Add(source);
                    string place = pack.Substring(assets.Length).Replace('\\', '/'); place = place.Substring(0, place.LastIndexOf('/') + 1);
                    foreach (var f in source.Files.Values) if (!files.ContainsKey(place + f.Path)) files[place + f.Path] = f;   // the game prefers loose files
                }
                catch (Exception e) { if (!Damaged(e)) throw; }
            }
            foreach (string path in files.Keys)
            {
                if (!path.EndsWith(Drawing, StringComparison.OrdinalIgnoreCase)) continue;
                string name = path.Substring(path.LastIndexOf('/') + 1); List<string> same; if (!named.TryGetValue(name, out same)) named[name] = same = new List<string>(); same.Add(path);
            }

            // Every shape is read once, to see whether it is stored openly and has something to show.
            var jobs = files.Where(f => f.Key.EndsWith(Shape, StringComparison.OrdinalIgnoreCase) && !Useless.IsMatch("/" + f.Key)).GroupBy(f => f.Value.Source)
                .SelectMany(g => g.OrderBy(f => f.Key, StringComparer.OrdinalIgnoreCase).Select((f, i) => new { f, i }).GroupBy(x => x.i / 60).Select(x => x.Select(y => y.f).ToList())).ToList();
            var found = new ConcurrentBag<KeyValuePair<string, VFile>>();
            var options = new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, Math.Min(12, Environment.ProcessorCount - 2)), CancellationToken = cancel };
            Parallel.ForEach(Partitioner.Create(jobs, EnumerablePartitionerOptions.NoBuffering), options, job =>
            {
                // Its own handle on the package, so that several can be read at once.
                Source own = null;
                try
                {
                    if (job[0].Value.Source.IsArchive) { var wanted = new HashSet<string>(job.Select(f => f.Value.Path), StringComparer.OrdinalIgnoreCase); own = Source.Archive(job[0].Value.Source.Root, "", wanted.Contains); }
                    foreach (var f in job)
                    {
                        cancel.ThrowIfCancellationRequested();
                        try
                        {
                            var d = own != null ? own.Read(f.Value.Path) : f.Value.Read(); var tree = Parse(d); var shape = new Reading(d, tree);
                            if (!shape.Open()) Interlocked.Increment(ref Locked); else if (shape.Sets.Any(s => !Hidden(s.Material))) found.Add(f);
                        }
                        catch (Exception e) { if (!Damaged(e)) throw; }
                    }
                }
                catch (Exception e) { if (!Damaged(e)) throw; }
                finally { if (own != null) own.Dispose(); }
            });
            foreach (var f in found)
            {
                string path = f.Key.Substring(0, f.Key.Length - Shape.Length), folder = path.Contains("/") ? path.Substring(0, path.LastIndexOf('/')) : "";
                entries.Add(new ModelEntry { File = f.Value, Item = f.Key, Name = path.Substring(path.LastIndexOf('/') + 1), Folder = Place(folder) });
            }
            return entries;
        }

        // "Kuju/RailSimulator/RailVehicles/Diesel/BR294/Blue/Engine" -> "Trains/Kuju RailSimulator/Diesel/BR294/Blue/Engine"
        static string Place(string folder)
        {
            var parts = folder.Split('/').ToList(); string kind = "Other";
            for (int i = 1; i < parts.Count; i++)
            {
                string p = parts[i].ToLowerInvariant();
                kind = p == "railvehicles" || p == "elloks" || p == "frachtw" || p == "personenw" || p == "kupplung" ? "Trains" : p == "railnetwork" ? "Track and signals" : p == "stations" || p == "station" ? "Stations" : p == "scenery" || p == "vegetation" ? "Scenery" : null;
                if (kind != null) { if (p != "elloks" && p != "frachtw" && p != "personenw" && p != "kupplung" && p != "vegetation") parts.RemoveAt(i); break; }
                kind = "Other";
            }
            if (parts[0].Equals("DT", StringComparison.OrdinalIgnoreCase)) kind = "Trains";
            string maker = parts.Count > 1 ? parts[0] + " " + parts[1] : parts[0];
            return string.Join("/", new[] { kind, maker }.Concat(parts.Skip(2)).Where(x => x != ""));
        }

        // ---- Reading models ----

        class Set { public Node Material; public int Transform = -1, Base, Start, Count, Low, Range; public bool List; public Buffer3 Points; public int[] Bones; }
        class Buffer3 { public int At, Stride, Count, Normal = -1, Uv = -1, Aside = -1, Weights = -1, Bones = -1; public uint Type; }

        // A shape that has been read as a tree: which faces it draws, with what.
        class Reading
        {
            public readonly List<Set> Sets = new List<Set>();
            public readonly byte[] D;
            readonly List<Buffer3> buffers = new List<Buffer3>();
            readonly Dictionary<uint, Node> materials = new Dictionary<uint, Node>();
            readonly double[][] own; readonly int[] parents;
            int faces, faceCount;

            public Reading(byte[] d, Node tree)
            {
                D = d; if (tree.Name != "cHcGeometry") throw Bad();
                var all = tree["Material"]; if (all != null) foreach (var m in all.Kids) materials[m.Id] = m.Name == "cHcAnimatedMaterial" ? Still(m) : m;
                own = tree["SourceLToPTransform"] == null ? new double[0][] : tree["SourceLToPTransform"].Kids.Select(k => k.Value as double[]).ToArray();
                parents = tree["TransformDependency"] == null ? new int[0] : tree["TransformDependency"].Kids.Select(k => k.Value is double ? (int)(double)k.Value : -1).ToArray();
                var data = tree["VertexData"].Kids[0]; var types = new Dictionary<uint, Buffer3>();
                foreach (var b in data["VertexBuffer"].Kids)
                {
                    var blob = b.Blob; if (blob == null) continue; int n = b.Whole("NumVertices"); if (n <= 0) continue;
                    var made = new Buffer3 { At = blob.At, Count = n, Stride = blob.Size / n }; var kind = b["VertexType"]; if (kind == null) continue;
                    if (kind.Kids.Count > 0) { Layout(kind.Kids[0], made); made.Type = kind.Kids[0].Id; types[made.Type] = made; }
                    else { made.Type = kind.Id; Buffer3 like; if (!types.TryGetValue(kind.Id, out like)) continue; made.Normal = like.Normal; made.Uv = like.Uv; made.Aside = like.Aside; made.Weights = like.Weights; made.Bones = like.Bones; }
                    if (made.Stride < 12 || made.Normal + 12 > made.Stride && made.Normal >= 0 || made.Uv + 8 > made.Stride && made.Uv >= 0) throw Bad();
                    buffers.Add(made);
                }
                var index = data["IndexBuffer"].Kids[0]; var raw = index.Blob; if (raw == null || index.Whole("BytesPerIndex", 2) != 2) throw Bad(); faces = raw.At; faceCount = raw.Size / 2;
                var root = tree["Root"]; if (root != null) foreach (var k in root.Kids) Walk(k, null, -1, 0);
            }

            // One that changes over time is shown as it starts.
            static Node Still(Node m)
            {
                foreach (var k in m.Kids) foreach (var x in k.Kids) if (x["ShaderName"] != null) return x;
                return m;
            }

            static readonly Dictionary<string, int> Sizes = new Dictionary<string, int> { { "FLOAT1", 4 }, { "FLOAT2", 8 }, { "FLOAT3", 12 }, { "FLOAT4", 16 }, { "D3DCOLOR", 4 }, { "UBYTE4", 4 }, { "UBYTE4N", 4 }, { "SHORT2", 4 }, { "SHORT4", 8 }, { "FLOAT16_2", 4 }, { "FLOAT16_4", 8 } };

            static void Layout(Node type, Buffer3 b)
            {
                if (type["FVF"] != null)
                {
                    int f = type.Whole("FVF"), at = 12; if ((f & 0x10) != 0) { b.Normal = at; at += 12; } if ((f & 0x40) != 0) at += 4; if ((f & 0x80) != 0) at += 4;
                    if ((f >> 8 & 15) > 0) b.Uv = at;
                    if ((f & 0xE) != 2)   // with weights before the normal
                    { int extra = ((f & 0xE) - 4) * 2; if (extra > 0) { if (b.Normal >= 0) b.Normal += extra; if (b.Uv >= 0) b.Uv += extra; } }
                    return;
                }
                int next = 0;
                foreach (var e in type["Element"].Kids)
                {
                    if (e.Whole("StreamIndex") != 0) continue; string use = e.Text("Usage"); int size;
                    if (!Sizes.TryGetValue(e.Text("Type").Replace("D3DDECLTYPE_", ""), out size)) throw Bad();
                    if (use == "D3DDECLUSAGE_NORMAL" && size == 12 && b.Normal < 0) b.Normal = next;
                    if (use == "D3DDECLUSAGE_TEXCOORD" && size >= 8 && e.Whole("UsageIndex") == 0) b.Uv = next;
                    if (use == "D3DDECLUSAGE_TEXCOORD" && size == 8 && e.Whole("UsageIndex") == 1) b.Aside = next;
                    if (use == "D3DDECLUSAGE_BLENDWEIGHT" && size == 16) b.Weights = next;
                    if (use == "D3DDECLUSAGE_BLENDINDICES" && size == 16) b.Bones = next;
                    next += size;
                }
            }

            int[] bones;
            void Walk(Node n, Node material, int transform, int depth)
            {
                if (depth > 100) throw Bad();
                Node link;
                if ((link = n["TransformID"]) != null && link.Value is double) transform = (int)(double)link.Value;
                if ((link = n["PrimaryTransformID"]) != null && link.Value is double) transform = (int)(double)link.Value;
                if (n.Name == "cHcSGNodeMaterial" && (link = n["Material"]) != null) materials.TryGetValue(link.Id, out material);
                if (n.Name == "cHcSGNodeBlendTransforms") { transform = -1; bones = n["TransformID"] == null ? null : n["TransformID"].Kids.Select(k => k.Value is double ? (int)(double)k.Value : -1).ToArray(); }
                var sets = n["PrimitiveSetByDesc"];
                if (sets != null)
                    foreach (var s in sets.Kids)
                    {
                        string kind = s.Text("PrimitiveType"); int count = s.Whole("NumPrimitives"); if (count <= 0 || kind != "PRIMTYPE_TRIANGLESTRIP" && kind != "PRIMTYPE_TRIANGLELIST") continue;
                        var set = new Set { Material = material, Transform = transform, Bones = transform == -1 ? bones : null, Base = s.Whole("VertexIndexBase"), Start = s.Whole("IndexArrayStart"), Low = s.Whole("VertexIndexMin"), Range = s.Whole("VertexIndexRange"), List = kind == "PRIMTYPE_TRIANGLELIST" };
                        if (count > faceCount) throw Bad(); set.Count = set.List ? 3 * count : count + 2; if (set.Start < 0 || set.Start > faceCount - set.Count) throw Bad();
                        // The material says which kind of points it takes.
                        uint type = material != null && material["VertexType"] != null ? material["VertexType"].Id : 0;
                        set.Points = buffers.FirstOrDefault(b => b.Type == type) ?? (buffers.Count == 1 ? buffers[0] : null); if (set.Points == null) continue;
                        Sets.Add(set);
                    }
                var child = n["Child"]; if (child == null) return;
                // The first of several levels of detail is the finest.
                foreach (var k in n.Name == "cHcSGNodeLODSelector" ? child.Kids.Take(1) : child.Kids) Walk(k, material, transform, depth + 1);
            }

            public int Index(int i) { return BitConverter.ToUInt16(D, faces + 2 * i); }

            // Whether the faces and points are stored as they are. If they're scrambled, the faces lead nowhere.
            public bool Open()
            {
                long wrong = 0, all = 0;
                foreach (var s in Sets)
                {
                    for (int i = 0; i < s.Count; i++, all++) { int v = Index(s.Start + i); if (v < s.Low || v >= s.Low + s.Range) wrong++; }
                    int step = Math.Max(1, s.Range / 200);
                    for (int i = 0; i < s.Range; i += step, all++)
                    {
                        long v = (long)s.Base + s.Low + i; if (v < 0 || v >= s.Points.Count) { wrong++; continue; }
                        for (int a = 0; a < 3; a++) { float f = BitConverter.ToSingle(D, s.Points.At + (int)v * s.Points.Stride + 4 * a); if (!(Math.Abs(f) < 1e6f) || f != 0 && Math.Abs(f) < 1e-30f) { wrong++; break; } }
                    }
                }
                return all == 0 || wrong * 20 < all;
            }

            // People and animals: up to four bones move each point.
            public Matrix3D Pose(Set s, int at)
            {
                var m = new Matrix3D(0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 1); double all = 0;
                for (int k = 0; k < 4; k++)
                {
                    float share = BitConverter.ToSingle(D, at + s.Points.Weights + 4 * k), bone = BitConverter.ToSingle(D, at + s.Points.Bones + 4 * k);
                    if (!(share > 0 && share < 2) || !(bone >= 0 && bone < s.Bones.Length)) continue;
                    var b = World(s.Bones[(int)bone]); all += share;
                    m.M11 += share * b.M11; m.M12 += share * b.M12; m.M13 += share * b.M13; m.M21 += share * b.M21; m.M22 += share * b.M22; m.M23 += share * b.M23; m.M31 += share * b.M31; m.M32 += share * b.M32; m.M33 += share * b.M33;
                    m.OffsetX += share * b.OffsetX; m.OffsetY += share * b.OffsetY; m.OffsetZ += share * b.OffsetZ;
                }
                if (all < .01) return Matrix3D.Identity;
                m.M11 /= all; m.M12 /= all; m.M13 /= all; m.M21 /= all; m.M22 /= all; m.M23 /= all; m.M31 /= all; m.M32 /= all; m.M33 /= all; m.OffsetX /= all; m.OffsetY /= all; m.OffsetZ /= all; return m;
            }
            readonly Dictionary<int, Matrix3D> worlds = new Dictionary<int, Matrix3D>();
            public Matrix3D World(int i)
            {
                Matrix3D m; if (worlds.TryGetValue(i, out m)) return m; m = Matrix3D.Identity;
                for (int t = i, steps = 0; t >= 0 && t < own.Length && steps < 100; t = t < parents.Length ? parents[t] : -1, steps++)
                {
                    var v = own[t]; if (v == null || v.Length != 16) break;
                    m.Append(new Matrix3D(v[0], v[1], v[2], 0, v[4], v[5], v[6], 0, v[8], v[9], v[10], 0, v[12], v[13], v[14], 1));
                }
                return worlds[i] = m;
            }
        }

        // Shadows, glows around lamps, and what can only be bumped into.
        static bool Hidden(Node m)
        {
            if (m == null) return true; string shader = m.Text("ShaderName"), mix = m.Text("FrameAlphaMode");
            return shader == "Invisible" || shader.StartsWith("StencilShadow") || shader.StartsWith("TrainShadowOnly") || shader.StartsWith("PrelitViewSpaceOffset") || shader.StartsWith("PrelitPerpAxis") || shader.StartsWith("TrainSkyDome") || shader.StartsWith("Stars")
                || mix == "ALPHA_MODE_ADD" || mix == "ALPHA_MODE_SUBTRACT";
        }

        static bool Finite(Point3D p) { double s = p.X + p.Y + p.Z; return !double.IsNaN(s) && !double.IsInfinity(s) && Math.Abs(p.X) < 1e6 && Math.Abs(p.Y) < 1e6 && Math.Abs(p.Z) < 1e6; }

        public ModelData Load(ModelEntry entry)
        {
            var model = new ModelData();
            try
            {
                var d = entry.File.Read(); var shape = new Reading(d, Parse(d)); if (!shape.Open()) throw Bad();
                var parts = new Dictionary<Node, Part>(); var images = new Dictionary<string, BitmapSource>(StringComparer.OrdinalIgnoreCase);
                foreach (var s in shape.Sets)
                {
                    if (Hidden(s.Material)) continue;
                    Part part; if (!parts.TryGetValue(s.Material, out part)) { parts[s.Material] = part = Paint(entry.Item, s.Material, images); string name = part.Material; int again = 2; while (model.Parts.Any(p => p.Material == name)) name = part.Material + "_" + again++; part.Material = name; model.Parts.Add(part); }
                    // Leaves and lit windows that always turn to the viewer become two crossed cards, which can be seen from all around.
                    if (s.Points.Aside >= 0 && s.Material.Text("ShaderName").Contains("ViewFacingFlora")) { Add(shape, s, part, new Vector3D(1, 0, 0)); Add(shape, s, part, new Vector3D(0, 0, 1)); }
                    else Add(shape, s, part, new Vector3D());
                }
                model.Parts.RemoveAll(p => p.Faces.Count == 0);
            }
            catch (Exception e) { if (!Damaged(e)) throw; throw new ModelException("This model's file is damaged, or is a kind that Model Converter doesn't know."); }
            if (model.FaceCount == 0) throw new ModelException("There is nothing to show in this one: the game only uses it for effects, shadows or bumping into.");
            return model;
        }

        static void Add(Reading shape, Set s, Part part, Vector3D aside)
        {
            var d = shape.D; var b = s.Points; var world = shape.World(s.Transform); bool posed = s.Bones != null && b.Weights >= 0 && b.Bones >= 0, card = aside.LengthSquared > 0, flip = world.Determinant < 0; var moved = new Dictionary<int, int>();
            // The game's X runs the other way. Turning it round also turns the faces the way that is wanted here.
            Func<int, int> point = index =>
            {
                int to; if (moved.TryGetValue(index, out to)) return to; long v = (long)s.Base + index; if (v < 0 || v >= b.Count) return moved[index] = -1;
                int at = b.At + (int)v * b.Stride; if (posed) world = shape.Pose(s, at); var p = world.Transform(new Point3D(BitConverter.ToSingle(d, at), BitConverter.ToSingle(d, at + 4), BitConverter.ToSingle(d, at + 8))); if (!Finite(p)) return moved[index] = -1;
                if (card) { double right = BitConverter.ToSingle(d, at + b.Aside), up = BitConverter.ToSingle(d, at + b.Aside + 4); if (!(Math.Abs(right) < 1e4) || !(Math.Abs(up) < 1e4)) return moved[index] = -1; p += aside * right + new Vector3D(0, up, 0); }
                var n = b.Normal < 0 ? new Vector3D(0, 1, 0) : world.Transform(new Vector3D(BitConverter.ToSingle(d, at + b.Normal), BitConverter.ToSingle(d, at + b.Normal + 4), BitConverter.ToSingle(d, at + b.Normal + 8)));
                if (card) n = new Vector3D(aside.Z * .8, .6, -aside.X * .8);
                if (n.LengthSquared > 1e-12 && n.LengthSquared < 1e12) n.Normalize(); else n = new Vector3D(0, 1, 0);
                double x = b.Uv < 0 ? 0 : BitConverter.ToSingle(d, at + b.Uv), y = b.Uv < 0 ? 0 : BitConverter.ToSingle(d, at + b.Uv + 4); if (!(Math.Abs(x) < 1e5)) x = 0; if (!(Math.Abs(y) < 1e5)) y = 0;
                part.Points.Add(new Point3D(-p.X, p.Y, p.Z)); part.Normals.Add(new Vector3D(-n.X, n.Y, n.Z)); part.Uvs.Add(new Point(x, y)); return moved[index] = part.Points.Count - 1;
            };
            for (int i = 0; i + 2 < s.Count; i += s.List ? 3 : 1)
            {
                int a = shape.Index(s.Start + i), c = shape.Index(s.Start + i + 1), e = shape.Index(s.Start + i + 2); if (a == c || c == e || a == e) continue;
                int p = point(a), q = point(c), r = point(e); if (p < 0 || q < 0 || r < 0) continue;
                part.Faces.Add(flip != (!s.List && (i & 1) != 0) ? new[] { p, r, q } : new[] { p, q, r });
            }
        }

        // ---- Pictures ----

        static readonly Regex Flags = new Regex(@"^\[[0-9a-f]{2}\]", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        VFile Picture(string near, string link)
        {
            var parts = near.Split('/').ToList(); parts.RemoveAt(parts.Count - 1); var tail = new List<string>();
            foreach (string piece in link.Replace('\\', '/').Split('/'))
            {
                if (piece == "" || piece == ".") continue;
                if (piece == "..") { if (parts.Count > 0) parts.RemoveAt(parts.Count - 1); continue; }
                string p = Flags.Replace(piece, ""); parts.Add(p); tail.Add(p);
            }
            VFile found; if (files.TryGetValue(string.Join("/", parts) + Drawing, out found)) return found;
            // Some lead one folder too far up. Then the picture is the one with the same name whose path ends most alike, from the same maker.
            List<string> same; if (tail.Count == 0 || !named.TryGetValue(tail.Last() + Drawing, out same)) return null;
            string end = "/" + string.Join("/", tail) + Drawing, maker = near.Split('/')[0] + "/"; string best = same.OrderByDescending(x => x.StartsWith(maker, StringComparison.OrdinalIgnoreCase)).ThenBy(x => x, StringComparer.OrdinalIgnoreCase).FirstOrDefault(x => ("/" + x).EndsWith(end, StringComparison.OrdinalIgnoreCase));
            return best == null ? null : files[best];
        }

        Part Paint(string near, Node m, Dictionary<string, BitmapSource> images)
        {
            string shader = m.Text("ShaderName"), mix = m.Text("FrameAlphaMode"), test = m.Text("AlphaTestType"); var links = m["TextureByName"]; string link = links == null ? null : links.Kids.Select(k => k.Value as string).FirstOrDefault(x => !string.IsNullOrEmpty(x));
            bool glass = shader.StartsWith("TrainGlass"), soft = mix == "ALPHA_MODE_BLEND" || glass || shader.StartsWith("TrainDecal"), cut = !soft && (test == "HC_ALPHATEST_GREATER" || test == "HC_ALPHATEST_GREATEREQUAL");
            int edge = m.Whole("AlphaRef", 127);
            string name = link == null ? m.Text("Name") : Flags.Replace(link.Substring(link.LastIndexOfAny(new[] { '\\', '/' }) + 1), ""); if (name == "") name = "Material";
            var part = new Part { Material = name, Transparent = soft }; var file = link == null ? null : Picture(near, link);
            if (file != null)
            {
                string key = file.Source.Root + "|" + file.Path + "|" + (soft ? "s" : cut ? "c" + edge : ""); BitmapSource image; if (!images.TryGetValue(key, out image)) images[key] = image = Draw(file, soft, cut, edge);
                part.Image = image; if (image != null) { part.ImageName = name; if (cut && Images.HasTransparency(image)) part.Transparent = true; }
            }
            if (part.Image == null)
            {
                var c = m["DiffuseAsVec"] == null ? null : m["DiffuseAsVec"].Value as double[]; Func<int, byte> level = i => (byte)Math.Max(0, Math.Min(255, c[i] * 200));
                part.Color = glass ? Color.FromArgb(0x5A, 0xBC, 0xCB, 0xCE) : shader.StartsWith("Water") ? Color.FromRgb(0x4A, 0x66, 0x70) : c != null && c.Length >= 3 ? Color.FromRgb(level(0), level(1), level(2)) : Color.FromRgb(0xB4, 0xB8, 0xB6);
            }
            return part;
        }

        static BitmapSource Draw(VFile file, bool soft, bool cut, int edge)
        {
            try
            {
                var d = file.Read(); var tree = Parse(d); if (tree.Name != "cHcTextureGroup") return null;
                var levels = tree["Texture"].Kids[0]["Data"].Kids[0]["Mip"].Kids; Picture made = null; bool plain = false;
                foreach (var level in levels)
                {
                    int w = level.Whole("Width"), h = level.Whole("Height"); var blob = level.Blob; if (w < 1 || h < 1 || w > 8192 || h > 8192 || blob == null) return null;
                    if (Math.Max(w, h) > 2048 && level != levels.Last()) continue;
                    string format = level.Text("Format").Replace("HC_IMAGE_FORMAT_", ""), kind = format == "COMPRESSED" ? "DXT1" : format == "COMPRESSED_EXPL_ALPHA" ? "DXT3" : format == "COMPRESSED_INTERP_ALPHA" ? "DXT5" : null;
                    made = new Picture { Width = w, Height = h, Pixels = new byte[4 * w * h] };
                    if (kind != null) { if (blob.Size < (w + 3) / 4 * ((h + 3) / 4) * (kind == "DXT1" ? 8 : 16)) return null; Dds.Blocks(d, blob.At, w, h, kind, made.Pixels); }
                    else if (format == "COLA8888" || format == "COL888") { if (blob.Size < 4 * w * h) return null; Buffer.BlockCopy(d, blob.At, made.Pixels, 0, 4 * w * h); plain = format == "COL888"; }
                    else return null;
                    break;
                }
                if (made == null) return null;
                while (Math.Max(made.Width, made.Height) > 2048) made = made.Halve();
                var x = made.Pixels; if (!soft || plain) for (int i = 3; i < x.Length; i += 4) x[i] = !cut || plain || x[i] > edge ? (byte)255 : (byte)0;
                return Images.Make(made.Width, made.Height, x);
            }
            catch (Exception e) { if (!Damaged(e)) throw; return null; }
        }
    }
}
