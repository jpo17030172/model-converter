using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media.Media3D;

namespace ModelConverter
{
    // War Thunder's .grp packs (Dagor engine). A pack holds many resources; the ones listed as models are its "dynModels".
    // Shapes are in the pack, materials in the nearest dynModelDesc.bin, and textures in .dxp.bin packs all over the game.
    public class WarThunder
    {
        const uint ModelClass = 0xB4B7D9C4, SkeletonClass = 0x56F81B6D;

        class Resource
        {
            public string File, Name;
            public uint Class, Start, End;

            public byte[] Read()
            {
                using (var stream = OpenShared(File))
                {
                    if (End > stream.Length || End < Start) throw new InvalidDataException("The pack is incomplete.");
                    stream.Position = Start;
                    return ReadBytes(stream, (int)(End - Start));
                }
            }
        }

        readonly ConcurrentDictionary<string, Resource> models = new ConcurrentDictionary<string, Resource>(StringComparer.OrdinalIgnoreCase);      // by file|name
        readonly ConcurrentDictionary<string, Resource> skeletons = new ConcurrentDictionary<string, Resource>(StringComparer.OrdinalIgnoreCase);
        readonly Dictionary<string, Materials> materials = new Dictionary<string, Materials>(StringComparer.OrdinalIgnoreCase);
        Task<WarThunderTextures> textures;

        internal static FileStream OpenShared(string file) { return new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete); }

        internal static byte[] ReadBytes(Stream stream, int count)
        {
            if (count < 0 || count > stream.Length - stream.Position) throw new InvalidDataException("The file is incomplete.");
            var data = new byte[count];
            for (int done = 0; done < count;)
            {
                int got = stream.Read(data, done, count - done);
                if (got == 0) throw new EndOfStreamException();
                done += got;
            }
            return data;
        }

        // ---- Listing ----

        // Reads each pack's index and returns the models in it.
        public List<ModelEntry> List(IEnumerable<VFile> packs, CancellationToken cancel)
        {
            var found = new ConcurrentBag<ModelEntry>();
            Parallel.ForEach(packs, new ParallelOptions { MaxDegreeOfParallelism = 6, CancellationToken = cancel }, pack =>
            {
                List<Resource> index;
                try { index = Index(pack.DiskPath); }
                catch (Exception) { return; }   // damaged, or another game's .grp
                string folder = pack.Path.Substring(0, pack.Path.Length - 4);
                foreach (var r in index)
                    if (r.Class == SkeletonClass) { skeletons[r.File + "|" + r.Name] = r; skeletons.TryAdd(r.Name, r); }
                    else if (models.TryAdd(r.File + "|" + r.Name, r)) found.Add(new ModelEntry { File = pack, Item = r.Name, Name = r.Name, Folder = folder });
            });
            return found.ToList();
        }

        static List<Resource> Index(string file)
        {
            byte[] b;
            using (var stream = OpenShared(file))
            {
                b = ReadBytes(stream, 16);
                string label = Encoding.ASCII.GetString(b, 0, 4);
                if (label != "GRP2" && label != "GRP3") throw new InvalidDataException();
                stream.Position = 0;
                b = ReadBytes(stream, checked(16 + BitConverter.ToInt32(b, 8)));
            }
            var d = new Dump(b, 0);
            int names = d.Int(0x10), table = d.Int(0x20), count = d.Int(0x24);
            var all = new List<Resource>();
            for (int i = 0; i < count; i++)
                all.Add(new Resource { File = file, Class = d.UInt(table + 12 * i), Start = d.UInt(table + 12 * i + 4), Name = d.Text(d.Int(names + 4 * d.UShort(table + 12 * i + 8))) });
            uint end = (uint)new FileInfo(file).Length;
            foreach (var r in all.OrderByDescending(r => r.Start).ToList())   // a resource runs up to the next one
            {
                r.End = end;
                end = r.Start;
            }
            return all.Where(r => r.Class == ModelClass || r.Class == SkeletonClass).ToList();
        }

        // Textures take a while to find, so look for them before they are needed.
        public void FindTextures(string near, CancellationToken cancel)
        {
            string root = near;
            for (string up = near; up != null; up = Path.GetDirectoryName(up))
                if (Directory.Exists(Path.Combine(up, "content")) || Directory.Exists(Path.Combine(up, "content.hq"))) { root = up; break; }
            textures = Task.Run(() => new WarThunderTextures(root, cancel));
        }

        // ---- Reading one model ----

        class Element { public int Lod, Node, Material, Vertices, FirstIndex, Faces, BaseVertex; public bool Skinned; }

        public ModelData Load(ModelEntry entry)
        {
            Resource resource;
            if (!models.TryGetValue(entry.File.DiskPath + "|" + entry.Item, out resource)) throw new ModelException("This model isn't in the pack any more. Choose the game folder again to refresh the list.");
            try { return Load(resource); }
            catch (Exception e)
            {
                if (e is IndexOutOfRangeException || e is ArgumentException || e is OverflowException || e is InvalidDataException || e is EndOfStreamException)
                    throw new ModelException("This model is damaged, or stored in a way Model Converter doesn't know. War Thunder may have been updated.");
                throw;
            }
        }

        ModelData Load(Resource resource)
        {
            var d = new Dump(resource.Read(), 0);
            int size = d.Int(0), at = 4;
            if (d.Int(4) != -1) throw new ModelException("This model keeps its materials in an older way that Model Converter can't read yet.");
            var rigidBuffers = Buffers(d, ref at);

            // Detail levels, then the size of the model. Packed positions are fractions of that size.
            int lods = d.Int(at), lodCount = d.Int(at + 4);
            bool packed = size >= 16 + 16 * lodCount + 56;
            var scale = new Vector3D(1, 1, 1);
            var offset = new Vector3D();
            if (packed) { offset = d.Vector(at + 40); scale = d.Vector(at + 56); }
            var lodSizes = Enumerable.Range(0, lodCount).Select(i => d.Int(at + lods + 16 * i)).ToArray();
            at += size;

            var nodes = NodeNames(d, at + 4);
            at += 4 + d.Int(at);

            var elements = new List<Element>();
            var skins = new int[lodCount];
            for (int lod = 0; lod < lodCount; lod++)
            {
                int start = at, rigids = start + d.Int(start), count = d.Int(start + 4);
                skins[lod] = d.Int(start + 20);
                at += lodSizes[lod];
                for (int i = 0; i < count; i++)
                {
                    AddElements(elements, d, at, at, lod, d.Int(rigids + 32 * i + 24), false);
                    at += d.Int(rigids + 32 * i);
                }
            }
            Buffer[] skinBuffers = null;
            if (skins.Sum() > 0)
            {
                at += 8 + 8 * d.Int(at);
                skinBuffers = Buffers(d, ref at);
                var s = new Dump(Inflate(d.Data, at), 0);
                int p = 0;
                for (int lod = 0; lod < lodCount; lod++)
                {
                    int list = p;
                    p += 12 * skins[lod];
                    for (int i = 0; i < skins[lod]; i++)
                    {
                        AddElements(elements, s, p, p + 56, lod, s.Int(list + 4 * i), true);
                        p += s.Int(list + 4 * skins[lod] + 8 * i) & 0x3FFFFFFF;
                    }
                }
            }
            if (elements.Count == 0) throw new ModelException("This model has no shape in it.");

            var best = elements.Where(e => e.Lod == elements.Min(x => x.Lod)).ToList();
            // Leave out damaged copies of parts, and spinning copies of propellers, when the ordinary one is there too.
            var present = new HashSet<string>(best.Where(e => nodes.ContainsKey(e.Node)).Select(e => nodes[e.Node]));
            best.RemoveAll(e =>
            {
                string node, ordinary = null;
                if (!nodes.TryGetValue(e.Node, out node)) return false;
                if (node.EndsWith("_dmg")) ordinary = node.Substring(0, node.Length - 4);
                else if (node.StartsWith("prop02_") || node.StartsWith("prop03_")) ordinary = "prop01_" + node.Substring(7);
                return ordinary != null && present.Contains(ordinary);
            });
            var look = MaterialsFor(resource);
            var visible = best.Where(e => !look.Get(resource.Name, e.Skinned, e.Material).IsEffect).ToList();
            if (visible.Count > 0) best = visible;

            var skeleton = Skeleton(resource);
            var model = new ModelData();
            foreach (var group in best.GroupBy(e => look.Get(resource.Name, e.Skinned, e.Material)))
            {
                var part = MakePart(model, group.Key);
                foreach (var e in group)
                {
                    var place = Matrix3D.Identity;
                    string node;
                    if (!e.Skinned && nodes.TryGetValue(e.Node, out node) && !skeleton.TryGetValue(node, out place)) place = Matrix3D.Identity;
                    (e.Skinned ? skinBuffers : rigidBuffers)[e.Vertices].AddTo(part, e.FirstIndex, e.Faces, e.BaseVertex, scale, offset, place);
                }
            }
            model.Parts.RemoveAll(p => p.Faces.Count == 0);
            if (model.Parts.Count == 0) throw new ModelException("This model has no shape in it.");
            return model;
        }

        static void AddElements(List<Element> elements, Dump d, int origin, int mesh, int lod, int node, bool skinned)
        {
            int start = origin + d.Int(mesh), count = d.Int(mesh + 4);
            for (int i = 0; i < count; i++, start += 48)
                elements.Add(new Element { Lod = lod, Node = node, Skinned = skinned, Material = d.Int(start + 8), Vertices = d.Int(start + 16),
                    FirstIndex = d.Int(start + 36), Faces = d.Int(start + 40), BaseVertex = d.Int(start + 44) });
        }

        static Dictionary<int, string> NodeNames(Dump d, int at)
        {
            var names = new Dictionary<int, string>();
            int text = at + d.Int(at), count = d.Int(at + 4), ids = at + d.Int(at + 16);
            for (int i = 0; i < count; i++) names[d.UShort(ids + 2 * i)] = d.Text(at + d.Int(text + 8 * i));
            return names;
        }

        static byte[] Inflate(byte[] data, int at)
        {
            using (var from = new DeflateStream(new MemoryStream(data, at + 2, data.Length - at - 2), CompressionMode.Decompress))   // after the two-byte zlib header
            using (var to = new MemoryStream()) { from.CopyTo(to); return to.ToArray(); }
        }

        // Where each named part of the model sits.
        Dictionary<string, Matrix3D> Skeleton(Resource model)
        {
            var nodes = new Dictionary<string, Matrix3D>();
            Resource r;
            if (!skeletons.TryGetValue(model.File + "|" + model.Name + "_skeleton", out r) && !skeletons.TryGetValue(model.Name + "_skeleton", out r)) return nodes;
            var d = new Dump(r.Read(), 8);
            int count = new Dump(d.Data, 0).Int(4);
            for (int i = 0; i < count; i++)
            {
                int m = i * 0xA0 + 64;
                nodes[d.Text(d.Int(m + 0x58))] = new Matrix3D(
                    d.Float(m), d.Float(m + 4), d.Float(m + 8), 0, d.Float(m + 16), d.Float(m + 20), d.Float(m + 24), 0,
                    d.Float(m + 32), d.Float(m + 36), d.Float(m + 40), 0, d.Float(m + 48), d.Float(m + 52), d.Float(m + 56), 1);
            }
            return nodes;
        }

        // ---- Vertices and triangles ----

        static Buffer[] Buffers(Dump d, ref int at)
        {
            uint header = d.UInt(at + 12);
            at += 16;
            byte[] data;
            bool block = (header & 0xE0000000) == 0xC0000000;
            int size = (int)(header & 0x1FFFFFFF);
            if (block)
            {
                uint tag = d.UInt(at);
                int length = (int)(tag & 0x3FFFFFFF);
                at += 4;
                if (length > d.Data.Length - at) throw new InvalidDataException();
                if (tag >> 30 == 2) data = Oodle.Unpack(d.Data, at + 4, length - 4, d.Int(at));
                else if (tag >> 30 == 1) data = Zstd.Unpack(d.Data, at, length);
                else data = d.Data.Skip(at).Take(length).ToArray();
                at += length;
            }
            else if ((header & 0xE0000000) != 0) throw new InvalidDataException();
            else data = d.Data.Skip(at).ToArray();   // not compressed, and followed by the rest of the model

            var h = new Dump(data, 0);
            int table = h.Int(16), count = h.Int(20), p = size;
            var buffers = new Buffer[count];
            for (int i = 0; i < count; i++) buffers[i] = new Buffer(h, table + 32 * i, ref p);
            if (!block) at += p;
            return buffers;
        }

        class Buffer
        {
            readonly Dump data;
            readonly int count, stride, start, position = -1, normal = -1, uv = -1;
            readonly bool floatPosition, floatUv;
            readonly uint[] indices;

            public Buffer(Dump d, int at, ref int p)
            {
                data = d;
                uint sizes = d.UInt(at + 4), indexSizes = d.UInt(at + 8), flags = d.UInt(at + 12);
                int channels = d.Int(at + 16), channelCount = d.Int(at + 20), indexBytes = (int)(indexSizes & 0x0FFFFFFF), offset = 0;
                bool packedIndices = (flags & 0x200) != 0;
                count = d.Int(at);
                stride = (int)(sizes & 0xFF);
                for (int i = 0; i < channelCount; i++)
                {
                    int type = d.Int(channels + 12 * i), use = d.Int(channels + 12 * i + 4), number = d.UShort(channels + 12 * i + 8);
                    if (use == 0) { position = offset; floatPosition = type == 0x20000; if (type != 0x20000 && type != 0xA0000) throw new InvalidDataException(); }
                    else if (use == 1 && type == 0x40000) normal = offset;
                    else if (use == 3 && number == 0 && (type == 0x60000 || type == 0x10000)) { uv = offset; floatUv = type == 0x10000; }
                    offset += type == 0x20000 ? 12 : type == 0xA0000 || type == 0x10000 ? 8 : type == 0x30000 ? 16 : 4;
                }
                if (position < 0 || offset != stride || count < 0) throw new InvalidDataException();
                start = p;
                p = checked(p + count * stride);
                int width = (flags & 0x40) != 0 || (count > 65536 && (flags & 0x20) == 0) ? 4 : 2;
                int length = packedIndices ? (int)((sizes >> 8) | (indexSizes >> 28 << 24)) : indexBytes;
                if (p > d.Data.Length || length > d.Data.Length - p) throw new InvalidDataException();
                indices = new uint[indexBytes / width];
                if (packedIndices) Unpack(d.Data, p, indices);
                else for (int i = 0; i < indices.Length; i++) indices[i] = width == 4 ? d.UInt(p + 4 * i) : (uint)d.UShort(p + 2 * i);
                p += length;
            }

            // The "index sequence" coding from meshoptimizer: each index is the step from one of the two before it.
            static void Unpack(byte[] b, int p, uint[] output)
            {
                if ((b[p++] & 0xF0) != 0xD0) throw new InvalidDataException();
                var last = new uint[2];
                for (int i = 0; i < output.Length; i++)
                {
                    uint value = 0;
                    byte next;
                    int shift = 0;
                    do { next = b[p++]; value |= (uint)(next & 127) << shift; shift += 7; } while (next >= 128);
                    uint which = value & 1, step = value >> 1;
                    output[i] = last[which] = unchecked(last[which] + ((step >> 1) ^ (uint)-(int)(step & 1)));
                }
            }

            // The game's coordinates are left-handed, so everything is mirrored in Z and the triangles turned round.
            public void AddTo(Part part, int first, int faces, int baseVertex, Vector3D scale, Vector3D offset, Matrix3D place)
            {
                var known = new Dictionary<uint, int>();
                for (int f = 0; f < faces; f++)
                {
                    var face = new int[3];
                    for (int c = 0; c < 3; c++)
                    {
                        uint v = checked((uint)(indices[first + 3 * f + c] + baseVertex));
                        if (v >= count) throw new InvalidDataException();
                        int index;
                        if (!known.TryGetValue(v, out index))
                        {
                            known[v] = index = part.Points.Count;
                            int at = start + (int)v * stride, p = at + position, n = at + normal, t = at + uv;
                            var point = floatPosition ? (Point3D)data.Vector(p) : new Point3D(
                                data.Short(p) / 32767.0 * scale.X + offset.X, data.Short(p + 2) / 32767.0 * scale.Y + offset.Y, data.Short(p + 4) / 32767.0 * scale.Z + offset.Z);
                            point = place.Transform(point);
                            var direction = normal < 0 ? new Vector3D(0, 1, 0) : place.Transform(new Vector3D(data.Data[n + 2] / 127.5 - 1, data.Data[n + 1] / 127.5 - 1, data.Data[n] / 127.5 - 1));
                            if (direction.LengthSquared > 0) direction.Normalize();
                            part.Points.Add(new Point3D(point.X, point.Y, -point.Z));
                            part.Normals.Add(new Vector3D(direction.X, direction.Y, -direction.Z));
                            part.Uvs.Add(uv < 0 ? new Point() : floatUv ? new Point(data.Float(t), data.Float(t + 4)) : new Point(data.Short(t) / 4096.0, data.Short(t + 2) / 4096.0));
                        }
                        face[2 - c] = index;
                    }
                    if (face[0] != face[1] && face[1] != face[2] && face[0] != face[2]) part.Faces.Add(face);
                }
            }
        }

        // ---- Materials ----

        Materials MaterialsFor(Resource model)
        {
            lock (materials)
            {
                string file = null;
                for (string up = Path.GetDirectoryName(model.File); up != null; up = Path.GetDirectoryName(up))
                    if (File.Exists(Path.Combine(up, "dynModelDesc.bin"))) { file = Path.Combine(up, "dynModelDesc.bin"); break; }
                Materials found;
                if (file == null) return new Materials(null);
                if (!materials.TryGetValue(file, out found))
                {
                    try { materials[file] = found = new Materials(File.ReadAllBytes(file)); }
                    catch (InvalidDataException) { materials[file] = found = new Materials(null); }   // the shapes are still worth having
                }
                return found;
            }
        }

        Part MakePart(ModelData model, Material m)
        {
            WarThunderTextures found = null;
            if (textures != null) try { found = textures.Result; } catch (AggregateException) { }
            var made = found == null ? null : found.Paint(m);
            return model.PartFor(made == null ? m.Name : made.Name, () => made == null ? new Part() : new Part { Image = made.Image, Transparent = made.Transparent });
        }

        public class Material
        {
            public string Name, Class = "", Settings = "";
            public readonly string[] Textures = new string[2];   // colour, camouflage

            // Muzzle flashes, spinning propeller blur and the like, which the game only shows for a moment.
            public bool IsEffect
            {
                get
                {
                    return Class == "aces_weapon_fire" || Class == "dynamic_null" || Class == "water_cut_mask" || Class == "tracer_head"
                        || Class == "glass_crack" || Class == "dynamic_lightning_bolt" || Class.StartsWith("propeller_");
                }
            }

            public double Setting(string name, double otherwise)
            {
                foreach (var line in Settings.Split('\n'))
                {
                    var pair = line.Split('=');
                    double value;
                    if (pair.Length == 2 && pair[0].Trim() == name && double.TryParse(pair[1], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out value)) return value;
                }
                return otherwise;
            }
        }

        // dynModelDesc.bin: a compressed tree of named blocks, one per model.
        class Materials
        {
            readonly string[] names = new string[0];
            readonly Dictionary<string, int> models = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            readonly Dictionary<string, Material> made = new Dictionary<string, Material>(StringComparer.OrdinalIgnoreCase);
            readonly byte[] b;
            readonly int values, texts;
            readonly int[] name, firstValue, valueCount, children, firstChild;

            public Materials(byte[] file)
            {
                if (file == null) return;
                if (file.Length < 8 || file[0] != 2) throw new InvalidDataException();
                b = Zstd.Unpack(file, 4, file.Length - 4);
                int p = 1;
                Func<int> number = () =>
                {
                    int value = 0, shift = 0;
                    byte next;
                    do { next = b[p++]; value |= (next & 127) << shift; shift += 7; } while (next >= 128);
                    return value;
                };
                if (number() > 0)
                {
                    int size = number();
                    names = Encoding.UTF8.GetString(b, p, size).Split('\0');
                    p += size;
                }
                int blocks = number(), total = number(), textSize = number();
                texts = p;
                values = p + textSize;
                p = values + 8 * total;
                name = new int[blocks]; firstValue = new int[blocks]; valueCount = new int[blocks]; children = new int[blocks]; firstChild = new int[blocks];
                for (int i = 0, seen = 0; i < blocks; i++)
                {
                    name[i] = number() - 1;
                    valueCount[i] = number();
                    children[i] = number();
                    if (children[i] > 0) firstChild[i] = number();
                    firstValue[i] = seen;
                    seen += valueCount[i];
                }
                for (int i = 0; i < children[0]; i++) models[names[name[firstChild[0] + i]]] = firstChild[0] + i;
            }

            int Child(int block, string wanted)
            {
                for (int i = 0; i < children[block]; i++) if (names[name[firstChild[block] + i]] == wanted) return firstChild[block] + i;
                return -1;
            }

            IEnumerable<KeyValuePair<string, object>> Values(int block)
            {
                for (int i = 0; i < valueCount[block]; i++)
                {
                    int at = values + 8 * (firstValue[block] + i), key = BitConverter.ToInt32(b, at), value = BitConverter.ToInt32(b, at + 4);
                    object read = value;
                    if (key >> 24 == 1) read = value < 0 ? names[value & 0x7FFFFFFF] : new Dump(b, texts).Text(value);
                    yield return new KeyValuePair<string, object>(names[key & 0xFFFFFF], read);
                }
            }

            public Material Get(string model, bool skinned, int index)
            {
                string id = model + (skinned ? "|S" : "|R") + index;
                lock (made)
                {
                    Material m;
                    if (made.TryGetValue(id, out m)) return m;
                    made[id] = m = new Material { Name = (skinned ? "skin_" : "material_") + index };
                    int block, list;
                    if (!models.TryGetValue(model, out block) || (list = Child(block, skinned ? "matS" : "matR")) < 0 || index < 0 || index >= children[list]) return m;
                    int texturesAt = Child(block, "tex");
                    var files = texturesAt < 0 ? new string[0] : Values(texturesAt).Select(v => v.Value as string).ToArray();
                    foreach (var v in Values(firstChild[list] + index))
                    {
                        if (v.Key == "cls") m.Class = v.Value as string ?? "";
                        else if (v.Key == "par") m.Settings = v.Value as string ?? "";
                        else if ((v.Key == "t0" || v.Key == "t1") && v.Value is int && (int)v.Value >= 0 && (int)v.Value < files.Length)
                            m.Textures[v.Key == "t0" ? 0 : 1] = files[(int)v.Value];
                    }
                    return m;
                }
            }
        }
    }

    // Reads numbers and text out of a block of memory whose offsets count from a certain place.
    public class Dump
    {
        public readonly byte[] Data;
        readonly int origin;
        public Dump(byte[] data, int origin) { Data = data; this.origin = origin; }

        public int Int(int at) { return BitConverter.ToInt32(Data, origin + at); }
        public uint UInt(int at) { return BitConverter.ToUInt32(Data, origin + at); }
        public int UShort(int at) { return BitConverter.ToUInt16(Data, origin + at); }
        public int Short(int at) { return BitConverter.ToInt16(Data, origin + at); }
        public float Float(int at) { return BitConverter.ToSingle(Data, origin + at); }
        public Vector3D Vector(int at) { return new Vector3D(Float(at), Float(at + 4), Float(at + 8)); }

        public string Text(int at)
        {
            int start = origin + at, end = Array.IndexOf(Data, (byte)0, start);
            if (end < 0) throw new InvalidDataException();
            return Encoding.UTF8.GetString(Data, start, end - start);
        }
    }
}
