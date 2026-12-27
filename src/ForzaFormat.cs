using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Media.Media3D;

namespace ModelConverter
{
    // The cars of Forza Horizon 5 and Forza Motorsport. Each is a zip in media\Cars: a .carbin lists the parts and where they go,
    // .modelbin files hold the shapes and .swatchbin files the pictures. Materials and tyres are shared, in media\Cars\_library.
    // Motorsport splits its media into "pcfamily" (cars, pictures) and "base" (materials, tyres).
    public class Forza
    {
        static readonly Dictionary<string, string> Makers = MakeMakers();

        static Dictionary<string, string> MakeMakers()
        {
            var makers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var pair in ("ACU Acura|ALF Alfa Romeo|AMC AMC|APO Apollo|ARI Ariel|ASC Ascari|AST Aston Martin|ATS ATS|AUD Audi|BAC BAC|BEN Bentley|BMW BMW|BUG Bugatti|BUI Buick|" +
                "CAD Cadillac|CAT Caterham|CHE Chevrolet|CHR Chrysler|CIT Citroen|CUP Cupra|CZI Czinger|DAT Datsun|DEL DeLorean|DOD Dodge|DON Donkervoort|ELM Elemental|EXO Exomotive|FER Ferrari|FIA Fiat|" +
                "FOR Ford|FUN Funco|GIN Ginetta|GMA Gordon Murray|GMC GMC|GTA GTA|HEN Hennessey|HOL Holden|HON Honda|HOT Hot Wheels|HUM Hummer|HYU Hyundai|INF Infiniti|INT International|ITA Italdesign|JAG Jaguar|" +
                "JEE Jeep|JIM Jimco|KIA Kia|KOE Koenigsegg|KTM KTM|LAM Lamborghini|LAN Lancia|LEX Lexus|LIN Lincoln|LOC Local Motors|LOL Lola|LOT Lotus|LR Land Rover|LUC Lucid|LYN Lynk & Co|MAS Maserati|" +
                "MAZ Mazda|MCL McLaren|MER Mercedes|MEY Meyers|MG MG|MIN MINI|MIT Mitsubishi|MOR Morgan|MOS Mosler|NAP Napier|NIO NIO|NIS Nissan|NOB Noble|OLD Oldsmobile|OPE Opel|PAG Pagani|PEE Peel|PEN Penhall|" +
                "PEU Peugeot|PIN Pininfarina|PLY Plymouth|POL Polaris|PON Pontiac|POR Porsche|RAD Radical|RAM Ram|REL Reliant|REN Renault|RIM Rimac|RIV Rivian|RJ RJ Anderson|SAL Saleen|SHE Shelby|SIE Sierra Cars|" +
                "SUB Subaru|TOY Toyota|TVR TVR|ULT Ultima|VAU Vauxhall|VOL Volvo|VUH Vuhl|VW Volkswagen|WUL Wuling|XPE Xpeng|ZEN Zenvo").Split('|'))
                makers[pair.Substring(0, pair.IndexOf(' '))] = pair.Substring(pair.IndexOf(' ') + 1);
            return makers;
        }

        public List<ModelEntry> List(IEnumerable<VFile> zips, CancellationToken cancel)
        {
            var entries = new List<ModelEntry>();
            foreach (var zip in zips)   // the game has thousands of other zips
            {
                cancel.ThrowIfCancellationRequested();
                if (!Path.GetFileName(Path.GetDirectoryName(zip.DiskPath)).Equals("Cars", StringComparison.OrdinalIgnoreCase)) continue;
                string name = Path.GetFileNameWithoutExtension(zip.Path), maker, code = name.Split('_')[0];
                if (name.StartsWith("NUL_", StringComparison.OrdinalIgnoreCase)) continue;   // a stand-in with nothing in it
                if (name == name.ToLowerInvariant()) name = name.ToUpperInvariant();   // as Horizon 5 writes them
                entries.Add(new ModelEntry { File = zip, Name = name, Folder = "Cars/" + (Makers.TryGetValue(code, out maker) ? maker : "Other") });
            }
            return entries;
        }

        // ---- Files ----

        // A zip that stays open while a car loads. Windows' own reader doesn't know the packing Forza Motorsport uses,
        // or check that what comes out of a zip is what went in, and a damaged shape can look like a real one.
        class Pack : IDisposable
        {
            class Entry { public int Method; public uint Sum; public long Packed, Size, Header; }

            readonly Stream stream;
            readonly Dictionary<string, Entry> entries = new Dictionary<string, Entry>(StringComparer.OrdinalIgnoreCase);
            readonly bool check;

            public Pack(string file, bool check)
            {
                this.check = check;
                stream = WarThunder.OpenShared(file);
                try { List(); }
                catch { stream.Dispose(); throw; }
            }

            void List()
            {
                if (stream.Length < 22) throw new InvalidDataException();
                var end = new byte[Math.Min(stream.Length, 65557)];
                stream.Position = stream.Length - end.Length;
                WarThunder.ReadBytes(stream, end.Length).CopyTo(end, 0);
                int at = end.Length - 22;
                while (at >= 0 && BitConverter.ToUInt32(end, at) != 0x06054B50) at--;
                if (at < 0) throw new InvalidDataException();
                stream.Position = Math.Min(stream.Length, BitConverter.ToUInt32(end, at + 16));
                var list = WarThunder.ReadBytes(stream, (int)Math.Min(stream.Length - stream.Position, BitConverter.ToUInt32(end, at + 12)));
                for (int i = 0; i + 46 <= list.Length && BitConverter.ToUInt32(list, i) == 0x02014B50;)
                {
                    int name = BitConverter.ToUInt16(list, i + 28);
                    entries[Encoding.UTF8.GetString(list, i + 46, name).Replace('\\', '/')] = new Entry
                    {
                        Method = BitConverter.ToUInt16(list, i + 10), Sum = BitConverter.ToUInt32(list, i + 16), Packed = BitConverter.ToUInt32(list, i + 20),
                        Size = BitConverter.ToUInt32(list, i + 24), Header = BitConverter.ToUInt32(list, i + 42)
                    };
                    i += 46 + name + BitConverter.ToUInt16(list, i + 30) + BitConverter.ToUInt16(list, i + 32);
                }
            }

            static readonly uint[] Table = Enumerable.Range(0, 256).Select(i => { uint v = (uint)i; for (int k = 0; k < 8; k++) v = (v & 1) != 0 ? v >> 1 ^ 0xEDB88320 : v >> 1; return v; }).ToArray();

            static uint Checksum(byte[] data)
            {
                uint sum = 0xFFFFFFFF;
                var table = Table;
                foreach (byte b in data) sum = sum >> 8 ^ table[(sum ^ b) & 255];
                return ~sum;
            }

            public IEnumerable<string> Names { get { return entries.Keys; } }
            public bool Has(string name) { return entries.ContainsKey(name); }

            public byte[] Read(string name)
            {
                Entry entry;
                if (!entries.TryGetValue(name, out entry)) return null;
                // Nothing packs to less than a thousandth or so of its size, except long runs of one value.
                if (entry.Header + 30 > stream.Length || entry.Size > int.MaxValue / 4 || entry.Size > 40000 * (entry.Packed + 1)) throw new InvalidDataException();
                stream.Position = entry.Header;
                var head = WarThunder.ReadBytes(stream, 30);
                if (BitConverter.ToUInt32(head, 0) != 0x04034B50) throw new InvalidDataException();
                stream.Position += BitConverter.ToUInt16(head, 26) + BitConverter.ToUInt16(head, 28);
                if (entry.Packed > stream.Length - stream.Position) throw new InvalidDataException();
                var data = WarThunder.ReadBytes(stream, (int)entry.Packed);
                if (entry.Method == 21) data = Lzx.Unpack(data, (int)entry.Size, 17);
                else if (entry.Method == 8)
                {
                    using (var from = new DeflateStream(new MemoryStream(data), CompressionMode.Decompress))
                    using (var to = new MemoryStream())
                    {
                        from.CopyTo(to);
                        data = to.ToArray();
                    }
                }
                else if (entry.Method != 0) throw new InvalidDataException();
                if (data.Length != entry.Size || (check && entry.Sum != Checksum(data))) throw new InvalidDataException();
                return data;
            }

            public void Dispose() { stream.Dispose(); }
        }
        // Forza's own container: a list of blobs, each with a few named notes.
        class Blob
        {
            public string Kind;
            public byte[] Data;
            public int Start, Length, Version;
            public readonly Dictionary<string, KeyValuePair<int, int>> Notes = new Dictionary<string, KeyValuePair<int, int>>();   // place and size

            public int Id { get { KeyValuePair<int, int> n; return Notes.TryGetValue("Id  ", out n) ? BitConverter.ToInt32(Data, n.Key) : -1; } }
            public string Name { get { KeyValuePair<int, int> n; return Notes.TryGetValue("Name", out n) ? Encoding.UTF8.GetString(Data, n.Key, n.Value) : ""; } }
            public Reader Read() { return new Reader { Data = Data, At = Start, End = Start + Length }; }
        }

        static List<Blob> Bundle(byte[] data, int start)
        {
            var blobs = new List<Blob>();
            if (Tag(data, start) != "Grub") throw new InvalidDataException();
            int count = BitConverter.ToInt32(data, start + 16);
            for (int i = 0; i < count; i++)
            {
                int at = start + 20 + 24 * i, notes = BitConverter.ToUInt16(data, at + 6), note = start + BitConverter.ToInt32(data, at + 8);
                var blob = new Blob { Kind = Tag(data, at), Version = data[at + 5], Data = data, Start = start + BitConverter.ToInt32(data, at + 12), Length = BitConverter.ToInt32(data, at + 20) };
                if (blob.Length < 0 || blob.Start < 0 || blob.Start > data.Length - blob.Length) throw new InvalidDataException();
                for (int k = 0; k < notes; k++, note += 8)
                    blob.Notes[Tag(data, note)] = new KeyValuePair<int, int>(note + BitConverter.ToUInt16(data, note + 6), BitConverter.ToUInt16(data, note + 4) >> 4);
                blobs.Add(blob);
            }
            return blobs;
        }

        static string Tag(byte[] data, int at) { return new string(new[] { (char)data[at + 3], (char)data[at + 2], (char)data[at + 1], (char)data[at] }); }

        class Reader
        {
            public byte[] Data;
            public int At, End;

            public int Skip(long bytes) { if (bytes < 0 || bytes > End - At) throw new InvalidDataException(); int from = At; At += (int)bytes; return from; }
            public byte Byte() { return Data[Skip(1)]; }
            public int Short() { return BitConverter.ToInt16(Data, Skip(2)); }
            public int Int() { return BitConverter.ToInt32(Data, Skip(4)); }
            public float Float() { return BitConverter.ToSingle(Data, Skip(4)); }
            public string Text(int length) { return Encoding.UTF8.GetString(Data, Skip(length), length); }

            public Matrix3D Matrix()
            {
                var m = new double[16];
                for (int i = 0; i < 16; i++) m[i] = Float();
                return new Matrix3D(m[0], m[1], m[2], m[3], m[4], m[5], m[6], m[7], m[8], m[9], m[10], m[11], m[12], m[13], m[14], m[15]);
            }

            public string ShortText() { int length = Byte(); if (length > 127) length = length & 127 | Byte() << 7; return Text(length); }
        }

        // ---- The list of parts ----

        class Fitting
        {
            public string File, Bone;   // the file's path from media\Cars
            public Matrix3D Place;
            public int Detail;          // which levels of detail use it
            public bool Stock = true;   // false: an upgrade that isn't on the car to begin with
        }

        static List<Fitting> Fittings(byte[] d)
        {
            // Upgradable parts come in sections, each headed by the versions there are.
            var sections = new List<KeyValuePair<int, List<int[]>>>();
            for (int i = 0; i + 12 < d.Length; i++)
            {
                if ((d[i] != 3 && d[i] != 4) || d[i + 1] != 0 || d[i + 3] != 0 || d[i + 4] != 0 || d[i + 5] != 0 || d[i + 6] == 0 || d[i + 7] != 0 || d[i + 8] != 0 || d[i + 9] != 0) continue;
                var versions = new List<int[]>();
                for (int k = 0, at = i + 10; k < d[i + 6] && at + 45 <= d.Length && d[at] == d[i] && d[at + 1] == 0 && d[at + 3] < 2; k++, at += 45)
                    versions.Add(new[] { BitConverter.ToInt32(d, at + 4), d[at + 3] != 0 && d[at + 12] != 0 ? 1 : 0 });
                if (versions.Count == d[i + 6]) sections.Add(new KeyValuePair<int, List<int[]>>(i, versions));
            }

            var fittings = new List<Fitting>();
            for (int i = 0; i + 6 < d.Length; i++)
            {
                if (d[i + 1] != 0 || d[i + 3] != 0 || d[i + 4] != 0 || d[i + 5] != 0 || d[i + 2] < 16) continue;
                int length = d[i + 2];
                if ((d[i] != 0x12 && d[i] != 0x15) || i + 6 + length + 70 > d.Length || (d[i + 6] | 32) != 'g' || d[i + 10] != ':') continue;
                string path = Encoding.UTF8.GetString(d, i + 6, length).Replace('\\', '/');
                int cars = path.IndexOf("/cars/", StringComparison.OrdinalIgnoreCase);
                if (cars < 0 || !path.EndsWith(".modelbin", StringComparison.OrdinalIgnoreCase)) continue;
                var r = new Reader { Data = d, At = i + 6 + length, End = d.Length };
                var fitting = new Fitting { File = path.Substring(cars + 6), Place = r.Matrix(), Detail = r.Short() };
                fitting.Bone = r.Text(r.Int());

                // Just before the part: which versions it belongs to.
                var section = sections.LastOrDefault(s => s.Key < i);
                if (section.Value != null)
                {
                    var known = section.Value;
                    for (int count = 1; count < 60 && i - 4 * count - 4 > section.Key; count++)
                    {
                        if (BitConverter.ToInt32(d, i - 4 * count - 4) != count) continue;
                        var ids = Enumerable.Range(1, count).Select(k => BitConverter.ToInt32(d, i - 4 * k)).ToList();
                        if (ids.Any(id => id / 1000 != known[0][0] / 1000)) continue;
                        fitting.Stock = known.Any(v => v[1] == 1 && ids.Contains(v[0]));
                        break;
                    }
                }
                fittings.Add(fitting);
            }
            return fittings;
        }

        // ---- Shapes ----

        class Buffer { public byte[] Data; public int Start, Count, Stride; }
        class Field { public string Name; public int Index, Slot, Format, Offset; }

        class Mesh
        {
            public string Name;
            public int Material, Bone, Detail, FirstIndex, BaseVertex, IndexCount, Layout, PointsStart, PointsStride, ExtrasStart;
            public Buffer Points, Extras, Morphs;
            public double[] Scale, Move, UvScale;   // UvScale: for each of five sets, start and size across, then down
        }

        class Shape
        {
            public Buffer Indices;
            public readonly List<Mesh> Meshes = new List<Mesh>();
            public readonly Dictionary<int, Blob> Materials = new Dictionary<int, Blob>();
            public readonly Dictionary<int, List<Field>> Layouts = new Dictionary<int, List<Field>>();
            public readonly List<Matrix3D> Bones = new List<Matrix3D>();
            public readonly List<string> BoneNames = new List<string>();

            public Shape(byte[] data)
            {
                var blobs = Bundle(data, 0);
                var corners = new Dictionary<int, Buffer>();
                var morphs = new Dictionary<int, Buffer>();
                foreach (var b in blobs)
                    switch (b.Kind)
                    {
                        case "IndB": Indices = ReadBuffer(b); break;
                        case "VerB": corners[b.Id] = ReadBuffer(b); break;
                        case "MBuf": morphs[b.Id] = ReadBuffer(b); break;
                        case "VLay": Layouts[b.Id] = ReadLayout(b.Read()); break;
                        case "MatI": if (b.Length > 20) Materials[b.Id] = b; break;
                        case "Skel": ReadBones(b.Read()); break;
                    }
                foreach (var b in blobs.Where(b => b.Kind == "Mesh"))
                {
                    var mesh = ReadMesh(b, corners, morphs);
                    if (mesh != null) Meshes.Add(mesh);
                }
            }

            static Buffer ReadBuffer(Blob b)
            {
                var r = b.Read();
                int count = r.Int(), size = r.Int(), stride = r.Short();
                r.Skip(6);
                if (count < 0 || size < 0 || size > r.End - r.At || (long)count * stride > size) throw new InvalidDataException();
                return new Buffer { Data = b.Data, Start = r.At, Count = count, Stride = stride };
            }

            static List<Field> ReadLayout(Reader r)
            {
                var names = Enumerable.Range(0, r.Short()).Select(i => r.Text(r.Int())).ToList();
                var fields = new List<Field>();
                var used = new int[16];
                for (int i = r.Short(); i > 0; i--)
                {
                    var f = new Field { Name = names[r.Short()], Index = r.Short(), Slot = r.Short() };
                    r.Skip(2);
                    f.Format = r.Int();
                    r.Skip(8);
                    if (f.Slot < 0 || f.Slot > 15) throw new InvalidDataException();
                    f.Offset = used[f.Slot];
                    used[f.Slot] += f.Format == 2 ? 16 : f.Format == 6 ? 12 : f.Format == 10 || f.Format == 11 || f.Format == 13 || f.Format == 16 ? 8 : 4;
                    fields.Add(f);
                }
                return fields;
            }

            void ReadBones(Reader r)
            {
                for (int i = r.Short(); i > 0; i--)
                {
                    BoneNames.Add(r.Text(r.Int()));
                    int parent = r.Short();
                    r.Skip(4);
                    var place = r.Matrix();
                    Bones.Add(parent >= 0 && parent < Bones.Count ? place * Bones[parent] : place);
                }
            }

            static Mesh ReadMesh(Blob b, Dictionary<int, Buffer> corners, Dictionary<int, Buffer> morphs)
            {
                var r = b.Read();
                if (b.Version > 8) r.Skip(2);
                var m = new Mesh { Name = b.Name, Material = r.Short() };
                if (b.Version > 8) r.Skip(4);
                m.Bone = r.Short();
                m.Detail = r.Short();
                r.Skip(15);
                int start = r.Int();
                m.FirstIndex = start + r.Int();
                m.BaseVertex = r.Int();
                m.IndexCount = r.Int();
                r.Skip(12);
                m.Layout = r.Int();
                for (int i = r.Int(); i > 0; i--)
                {
                    int id = r.Int(), slot = r.Int(), stride = r.Int(), from = r.Int();
                    Buffer buffer;
                    if (!corners.TryGetValue(id, out buffer)) return null;
                    if (slot == 0) { m.Points = buffer; m.PointsStart = from; m.PointsStride = stride; }
                    else if (slot == 1) { m.Extras = buffer; m.ExtrasStart = from; morphs.TryGetValue(id, out m.Morphs); }
                    else return null;   // only drawn as a shadow
                }
                if (m.Points == null) return null;
                r.At = b.Start + b.Length - 112;
                m.UvScale = Enumerable.Range(0, 20).Select(i => (double)r.Float()).ToArray();
                m.Scale = Enumerable.Range(0, 4).Select(i => (double)r.Float()).ToArray();
                m.Move = Enumerable.Range(0, 4).Select(i => (double)r.Float()).ToArray();
                return m;
            }

            // The corners a mesh uses, numbered from zero.
            public Piece Read(Mesh m, double[] morphBy, int uvSet)
            {
                if (Indices == null || !Layouts.ContainsKey(m.Layout) || m.IndexCount < 3) return null;
                if (m.FirstIndex < 0 || m.FirstIndex > Indices.Count - m.IndexCount || (Indices.Stride != 2 && Indices.Stride != 4)) throw new InvalidDataException();
                var fields = Layouts[m.Layout];
                var normal = fields.FirstOrDefault(f => f.Name == "NORMAL" && f.Slot == 1 && f.Format == 37);
                var uv = fields.FirstOrDefault(f => f.Name == "TEXCOORD" && f.Index == uvSet && f.Slot == 1 && f.Format == 35);
                var renumber = new Dictionary<int, int>();
                var order = new List<int>();
                var piece = new Piece { Indices = new int[m.IndexCount / 3 * 3] };
                for (int i = 0; i < piece.Indices.Length; i++)
                {
                    int at = Indices.Start + (m.FirstIndex + i) * Indices.Stride, corner = m.BaseVertex + (Indices.Stride == 4 ? BitConverter.ToInt32(Indices.Data, at) : BitConverter.ToUInt16(Indices.Data, at)), number;
                    if (!renumber.TryGetValue(corner, out number)) { renumber[corner] = number = order.Count; order.Add(corner); }
                    piece.Indices[i] = number;
                }
                piece.Points = new Point3D[order.Count];
                piece.Normals = new Vector3D[order.Count];
                piece.Uvs = new Point[order.Count];
                for (int i = 0; i < order.Count; i++)
                {
                    int at = Place(m.Points, m.PointsStart, order[i], 8);
                    var d = m.Points.Data;
                    Func<int, double> s = n => BitConverter.ToInt16(d, at + 2 * n) / 32767.0;
                    piece.Points[i] = new Point3D(s(0) * m.Scale[0] + m.Move[0], s(1) * m.Scale[1] + m.Move[1], s(2) * m.Scale[2] + m.Move[2]);
                    if (m.Extras == null) continue;
                    var e = m.Extras.Data;
                    int extra = Place(m.Extras, m.ExtrasStart, order[i], m.Extras.Stride);
                    if (normal != null) piece.Normals[i] = new Vector3D(s(3), BitConverter.ToInt16(e, extra + normal.Offset) / 32767.0, BitConverter.ToInt16(e, extra + normal.Offset + 2) / 32767.0);
                    if (uv != null)
                    {
                        double u = BitConverter.ToUInt16(e, extra + uv.Offset) / 65535.0, v = BitConverter.ToUInt16(e, extra + uv.Offset + 2) / 65535.0;
                        piece.Uvs[i] = new Point(u * m.UvScale[uvSet * 4 + 1] + m.UvScale[uvSet * 4], v * m.UvScale[uvSet * 4 + 3] + m.UvScale[uvSet * 4 + 2]);
                    }
                    if (morphBy == null || m.Morphs == null) continue;
                    int row = Place(m.Extras, m.ExtrasStart, order[i], 0) - m.Extras.Start;   // the same corner in the list of changes
                    row = m.Morphs.Start + row / m.Extras.Stride * m.Morphs.Stride;
                    for (int k = 0; k < morphBy.Length && (k + 1) * 8 <= m.Morphs.Stride; k++)
                        if (morphBy[k] != 0)
                            piece.Points[i] += new Vector3D(Half(m.Morphs.Data, row + 8 * k), Half(m.Morphs.Data, row + 8 * k + 2), Half(m.Morphs.Data, row + 8 * k + 4)) * morphBy[k];
                }
                return piece;
            }

            static int Place(Buffer b, int from, int corner, int size)
            {
                long at = from + (long)corner * b.Stride;
                if (at < 0 || at + size > (long)b.Count * b.Stride) throw new InvalidDataException();
                return b.Start + (int)at;
            }

            static double Half(byte[] d, int at)
            {
                int bits = BitConverter.ToUInt16(d, at), power = bits >> 10 & 31, rest = bits & 1023;
                double value = power == 0 ? rest * Math.Pow(2, -24) : (rest + 1024) * Math.Pow(2, power - 25);
                return (bits & 0x8000) != 0 ? -value : value;
            }
        }

        class Piece
        {
            public Point3D[] Points;
            public Vector3D[] Normals;
            public Point[] Uvs;
            public int[] Indices;

            public void Transform(Matrix3D place)
            {
                place.Transform(Points);
                place.Transform(Normals);
                if (place.Determinant < 0) for (int i = 0; i < Indices.Length; i += 3) { int swap = Indices[i]; Indices[i] = Indices[i + 1]; Indices[i + 1] = swap; }
            }
        }

        // ---- Loading ----

        static bool Damaged(Exception e) { return e is InvalidDataException || e is EndOfStreamException || e is IndexOutOfRangeException || e is ArgumentException || e is OverflowException; }

        public ModelData Load(ModelEntry entry)
        {
            try
            {
                using (var car = new Pack(entry.File.DiskPath, true))
                using (var shared = new Shared(Path.Combine(Path.GetDirectoryName(entry.File.DiskPath), "_library")))
                    return new Builder(car, shared, Path.GetFileNameWithoutExtension(entry.File.DiskPath)).Build();
            }
            catch (Exception e)
            {
                if (Damaged(e))
                    throw new ModelException("This model is damaged, or stored in a way Model Converter doesn't know.");
                throw;
            }
        }

        // The files all cars share. Any that are missing just mean plainer colours.
        class Shared : IDisposable
        {
            readonly List<string> folders = new List<string>();
            readonly Dictionary<string, List<Pack>> packs = new Dictionary<string, List<Pack>>();

            public Shared(string folder)
            {
                folders.Add(folder);
                string family = Path.GetDirectoryName(Path.GetDirectoryName(folder));
                if (family != null && Path.GetFileName(family).Equals("pcfamily", StringComparison.OrdinalIgnoreCase))
                    folders.Add(Path.Combine(Path.GetDirectoryName(family), @"base\cars\_library"));
            }

            public byte[] Read(string kind, string name)
            {
                List<Pack> group;
                if (!packs.TryGetValue(kind, out group))
                {
                    packs[kind] = group = new List<Pack>();
                    foreach (var folder in folders.Where(Directory.Exists))
                        foreach (var file in Directory.GetFiles(folder, kind + "*.zip").OrderByDescending(f => f.Length))   // later additions first
                            try { group.Add(new Pack(file, false)); }
                            catch (InvalidDataException) { }
                            catch (IOException) { }
                }
                return group.Select(p => p.Read(name)).FirstOrDefault(d => d != null);
            }

            public byte[] Tyre()
            {
                string file = folders.Select(f => Path.Combine(f, @"scene\tires\tire_c.zip")).FirstOrDefault(File.Exists);
                if (file == null) return null;
                using (var pack = new Pack(file, false)) return pack.Read(pack.Names.FirstOrDefault(n => n.EndsWith(".modelbin", StringComparison.OrdinalIgnoreCase)) ?? "");
            }

            public void Dispose() { foreach (var p in packs.Values.SelectMany(g => g)) p.Dispose(); }
        }

        class Builder
        {
            readonly Pack car;
            readonly Shared shared;
            readonly string name;
            readonly ModelData model = new ModelData();
            readonly Dictionary<string, Part> parts = new Dictionary<string, Part>();
            readonly Dictionary<string, Shape> shapes = new Dictionary<string, Shape>(StringComparer.OrdinalIgnoreCase);
            readonly ForzaPaint paint;

            public Builder(Pack car, Shared shared, string name)
            {
                this.car = car;
                this.shared = shared;
                this.name = name;
                paint = new ForzaPaint((kind, path) => shared.Read(kind, path), path => car.Read(InCar(path) ?? path));
            }

            // "FER_F40_87/scene/..." is in the car's own zip.
            string InCar(string path)
            {
                int slash = path.IndexOf('/');
                return slash > 0 && path.Substring(0, slash).Equals(name, StringComparison.OrdinalIgnoreCase) ? path.Substring(slash + 1) : null;
            }

            Shape Find(string file)
            {
                Shape shape;
                if (shapes.TryGetValue(file, out shape)) return shape;
                // One damaged part shouldn't lose the whole car.
                try
                {
                    var data = car.Read(InCar(file) ?? file.Substring(file.IndexOf('/') + 1));
                    shape = data == null || data.Length == 0 ? null : new Shape(data);
                }
                catch (Exception e)
                {
                    if (!Damaged(e)) throw;
                    model.Missing++;
                }
                return shapes[file] = shape;
            }

            static bool In(Fitting f, string folder) { return f.File.IndexOf("/" + folder + "/", StringComparison.OrdinalIgnoreCase) >= 0; }

            public ModelData Build()
            {
                string list = car.Names.FirstOrDefault(n => n.EndsWith(".carbin", StringComparison.OrdinalIgnoreCase));
                if (list == null) throw new ModelException("This file doesn't have a car in it.");
                var parts = car.Read(list);
                paint.Motorsport = parts.Length > 0 && parts[0] > 8;
                paint.UseColours(car.Read("ManufacturerColors.bin"));
                var fittings = Fittings(parts).Where(f => f.Stock && (f.Detail & 2) != 0 && !In(f, "InteriorLOD") && !In(f, "InteriorWindows")).ToList();
                var wheels = fittings.Where(f => In(f, "Wheels")).ToList();
                var body = new List<Point3D>();
                var brakes = fittings.Where(f => In(f, "Calipers") || In(f, "Rotors")).ToList();
                foreach (var f in fittings.Except(wheels).Except(brakes))
                {
                    var place = f.Place;
                    if (f.Bone.StartsWith("controlArm_", StringComparison.OrdinalIgnoreCase) && f.Place.IsIdentity)
                    {
                        var hub = fittings.FirstOrDefault(r => In(r, "Rotors") && Corner(r) == Corner(f)) ?? wheels.FirstOrDefault(w => Corner(w) == Corner(f));
                        if (hub != null) place.Translate(new Vector3D(hub.Place.OffsetX, hub.Place.OffsetY, hub.Place.OffsetZ));
                    }
                    var shape = Find(f.File);
                    if (shape == null) continue;
                    bool outside = In(f, "Exterior") && !new[] { "Engine", "Windows", "Chassis", "Plate", "PrimaryLights", "SecondaryLights" }.Any(x => In(f, x));
                    AddShape(shape, place, null, outside ? body : null);
                }
                double drop = AddWheels(wheels, brakes, body);
                foreach (var f in brakes)
                {
                    var shape = Find(f.File);
                    var place = f.Place;
                    place.Translate(new Vector3D(0, -drop, 0));
                    if (shape != null) AddShape(shape, place, null, null);
                }
                foreach (var part in model.Parts) part.Faces.TrimExcess();
                model.Parts.RemoveAll(p => p.Faces.Count == 0);
                if (model.Parts.Count == 0) throw model.Missing > 0 ? new InvalidDataException() : (Exception)new ModelException("This model has no visible shape in it.");
                return model;
            }

            static string Corner(Fitting f) { return f.Bone.Length < 2 ? "" : f.Bone.Substring(f.Bone.Length - 2).ToUpperInvariant(); }

            void AddShape(Shape shape, Matrix3D place, double[] morph, List<Point3D> points)
            {
                foreach (var mesh in shape.Meshes)
                {
                    if ((mesh.Detail & 2) == 0 || mesh.Name == "Shadow" || mesh.Name.StartsWith("blur", StringComparison.OrdinalIgnoreCase)) continue;
                    Blob material;
                    ForzaPaint.Look look = null;
                    if (shape.Materials.TryGetValue(mesh.Material, out material)) look = paint.For(material.Name, Bundle(material.Data, material.Start).Select(b => new ForzaPaint.Source { Kind = b.Kind, Data = b.Data, Start = b.Start, Length = b.Length }));
                    var piece = shape.Read(mesh, morph, look == null ? 0 : look.UvSet);
                    if (piece == null || (look != null && look.Hidden)) continue;
                    var whole = mesh.Bone >= 0 && mesh.Bone < shape.Bones.Count ? shape.Bones[mesh.Bone] * place : place;
                    piece.Transform(whole);
                    if (points != null) points.AddRange(piece.Points);
                    Add(look ?? ForzaPaint.Plain, piece);
                }
            }

            void Add(ForzaPaint.Look look, Piece piece)
            {
                Part part;
                if (!parts.TryGetValue(look.Key, out part))
                {
                    parts[look.Key] = part = new Part { Material = look.Name, Color = look.Colour, Image = look.Image, ImageName = look.ImageName, Transparent = look.Transparent };
                    model.Parts.Add(part);
                }
                int first = part.Points.Count;
                for (int i = 0; i < piece.Points.Length; i++)
                {
                    // Forza's left and right are the other way round.
                    var p = piece.Points[i];
                    var n = piece.Normals[i];
                    if (n.LengthSquared > 0) n.Normalize();
                    part.Points.Add(new Point3D(-p.X, p.Y, p.Z));
                    part.Normals.Add(new Vector3D(-n.X, n.Y, n.Z));
                    part.Uvs.Add(new Point(piece.Uvs[i].X * look.RepeatX, piece.Uvs[i].Y * look.RepeatY));
                }
                for (int i = 0; i < piece.Indices.Length; i += 3)
                {
                    int a = piece.Indices[i], b = piece.Indices[i + 1], c = piece.Indices[i + 2];
                    if (a != b && b != c && a != c) part.Faces.Add(new[] { first + a, first + c, first + b });
                }
            }

            // ---- Wheels ----

            // Wheels and tyres are stored in one size, with instructions for stretching them. The sizes are in the game's locked database,
            // so they are worked out from the room there is: the brakes have to fit inside the rim, and the tyre under the wheel arch.
            double AddWheels(List<Fitting> wheels, List<Fitting> brakeParts, List<Point3D> body)
            {
                if (wheels.Count == 0) return 0;
                double brakes = 0;
                foreach (var f in brakeParts)
                {
                    var wheel = wheels.FirstOrDefault(w => Corner(w) == Corner(f));
                    var shape = Find(f.File);
                    if (wheel == null || shape == null) continue;
                    foreach (var mesh in shape.Meshes.Where(m => (m.Detail & 2) != 0 && m.Name != "Shadow"))
                    {
                        var piece = shape.Read(mesh, null, 0);
                        if (piece == null) continue;
                        piece.Transform(mesh.Bone >= 0 && mesh.Bone < shape.Bones.Count ? shape.Bones[mesh.Bone] * f.Place : f.Place);
                        brakes = Math.Max(brakes, piece.Points.Max(p => new Vector(p.Y - wheel.Place.OffsetY, p.Z - wheel.Place.OffsetZ).Length));
                    }
                }
                double rim = brakes > 0.05 && brakes < 0.35 ? brakes + 0.022 : 0;

                var arches = wheels.ToDictionary(w => w, w => Arch(w, body, Math.Max(0.22, rim * 1.2)));
                Func<Fitting, bool> known = w => arches[w][0] < 1;
                // All tyres stand on the same ground.
                double ground = wheels.Any(known) ? wheels.Where(known).Average(w => w.Place.OffsetY - (arches[w][0] - 0.03)) : double.NaN;
                double lowest = model.Parts.SelectMany(p => p.Points).Select(p => p.Y).DefaultIfEmpty(0).Min() - 0.03;   // and hold the car clear of it
                if (ground > lowest) ground = Math.Max(lowest, ground - 0.06);
                Shape tyreShape = null;
                var tyreData = shared.Tyre();
                if (tyreData != null) tyreShape = new Shape(tyreData);

                var sizes = wheels.ToDictionary(w => w, w =>
                {
                    double radius = double.IsNaN(ground) ? 0 : w.Place.OffsetY - ground, inner = rim;
                    if (inner == 0) inner = radius > 0.2 ? radius * 0.68 : 0.216;
                    if (radius < 0.15) radius = inner * 1.47;
                    return new { Inner = inner, Radius = Math.Max(inner * 1.25, Math.Min(inner * 2.05, radius)) };
                });
                // Some cars are stored sitting low, for the game to raise on their springs: lower the wheels until the tyres clear the arches.
                double drop = Math.Min(0.09, wheels.Where(known).Select(w => sizes[w].Radius + 0.015 - arches[w][0]).DefaultIfEmpty(0).Max());
                if (drop < 0.01) drop = 0;

                foreach (var w in wheels)
                {
                    var shape = Find(w.File);
                    if (shape == null) continue;
                    double radius = sizes[w].Radius, inner = sizes[w].Inner;
                    int spindle = shape.BoneNames.IndexOf("spindle");
                    double depth = spindle < 0 ? 0.09 : Math.Max(0.04, Math.Min(0.17, shape.Bones[spindle].OffsetX));
                    double width = 0.06 + 0.6 * depth + 0.35 * radius, rimWidth = width * 0.92;

                    // Some wheels are placed by their middle instead of their face: move those out to the bodywork.
                    var place = w.Place;
                    place.OffsetY -= drop;
                    double side = Math.Sign(place.OffsetX), gap = arches[w][1] - Math.Abs(place.OffsetX);
                    if (known(w) && gap > 0.075 && gap < 0.3) place.OffsetX = side * (arches[w][1] - 0.03);

                    bool stretches = shape.Meshes.Any(m => m.Morphs != null);
                    if (stretches) AddShape(shape, place, new[] { (1 - rimWidth) / 0.9, (inner - 0.1397) / 0.1842 }, null);
                    else AddShape(shape, place, null, null);
                    if (tyreShape == null) continue;
                    var fit = Matrix3D.Identity;
                    fit.Scale(new Vector3D(width, 1, 1));
                    fit.Translate(new Vector3D((rimWidth - width) / 2, 0, 0));
                    AddShape(tyreShape, fit * place, new[] { 0, 0, 0, (inner - 0.14) / 0.1857, (radius - 0.2266) / 0.2732 }, null);
                }
                return drop;
            }

            // The smallest distance from the wheel's centre to the bodywork above it, and how far out that bodywork is. Anything nearer than "least" is inside the wheel.
            static double[] Arch(Fitting wheel, List<Point3D> body, double least)
            {
                double y = wheel.Place.OffsetY, z = wheel.Place.OffsetZ, side = Math.Sign(wheel.Place.OffsetX), face = Math.Abs(wheel.Place.OffsetX), nearest = 9, outside = 0;
                var close = body.Where(p => p.X * side > face - 0.12).Select(p => new { Out = p.X * side, Up = p.Y - y, Along = p.Z - z }).Where(p => p.Up > 0.6 * Math.Abs(p.Along) + 0.1).ToList();
                foreach (var p in close) { double d = Math.Sqrt(p.Up * p.Up + p.Along * p.Along); if (d > least && d < nearest) nearest = d; }
                if (nearest > 0.75) return new[] { 9.0, 0 };
                foreach (var p in close) { double d = Math.Sqrt(p.Up * p.Up + p.Along * p.Along); if (d < nearest + 0.06) outside = Math.Max(outside, p.Out); }
                return new[] { nearest, outside };
            }
        }
    }
}
