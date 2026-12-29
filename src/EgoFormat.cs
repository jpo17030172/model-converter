using System;
using System.Collections.Generic;
using System.Globalization;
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
    // F1 25 (Codemasters' EGO engine). Everything is in .erp files: a list of named things, then their data, packed with Zstandard.
    // A model names its meshes, a mesh names its buffers and materials, a list of looks gives each material name a real material,
    // and that names its pictures. The larger versions of a picture are in .mipmaps files of their own, packed with LZ4.
    // GRID (2019) has the same files in an older form: packed with zlib, and without saying what each number of a point is for.
    public class Ego
    {
        class Piece { public long At, Packed, Size; public int Packing; }
        class Thing { public string Name, Kind; public Piece[] Pieces; }
        struct Place { public int Store; public int At; }   // where in which file's list

        const string ModelKind = "GfxModelRes", MeshKind = "GfxMeshRes", LookKind = "GfxMatBindRes", MaterialKind = "GfxMaterialRes", PictureKind = "GfxSurfaceRes";
        const int Older = 4;   // the version GRID (2019)'s files give
        static readonly int Largest = 2048;   // the biggest picture to load, in pixels across

        // Shapes for shadows, bumping into or special effects, and menu graphics.
        static readonly Regex Hidden = new Regex(@"^(ui|vfx|shader|ego|animation)_package/|/prox(y|ies)/|_proxy(_|\b)|_shadow(s|_caster|_proxy)?(\b|_\d)|collision|occlu|_chunk_\d+|sky_?dome|/sky/|rainblock|_billboard\b|/ui/|light_?probe|_blocker", RegexOptions.IgnoreCase);
        // Undressed base figures, which the game only uses under clothes.
        static readonly Regex Bare = new Regex(@"/body_template/|_body_template|(fe)?male_(body|template|torso|arms?|legs?)(_[a-z]+)*(_v?\d+)?\.idf", RegexOptions.IgnoreCase);
        // Pieces of a dressed driver, which are shown as part of the drivers and not by themselves.
        static readonly Regex Helper = new Regex(@"/condition_scene/|/(drivers|team_livery)/.*(_(body|glove)_logos(_(fe)?male)?|_helmet_attachments)\.idf", RegexOptions.IgnoreCase);

        readonly List<string> stores = new List<string>();
        readonly Dictionary<ulong, Place> places = new Dictionary<ulong, Place>();
        readonly Dictionary<string, int> models = new Dictionary<string, int>();
        readonly Dictionary<string, List<string>> looks = new Dictionary<string, List<string>>();   // a model's looks, by the name of the file they are in
        string root;
        bool older;

        static bool Damaged(Exception e) { return e is InvalidDataException || e is EndOfStreamException || e is IndexOutOfRangeException || e is ArgumentException || e is OverflowException; }

        // ---- Lists ----

        class Found
        {
            public int Size;
            public bool Older;
            public readonly List<string> Models = new List<string>(), Looks = new List<string>();
            public readonly List<KeyValuePair<ulong, int>> Things = new List<KeyValuePair<ulong, int>>();
        }

        public List<ModelEntry> Scan(string folder, List<Source> sources, CancellationToken cancel)
        {
            root = folder;
            var source = Source.Folder(root);
            sources.Add(source);
            stores.AddRange(Directory.GetFiles(root, "*.erp", SearchOption.AllDirectories)
                .Where(f => !Regex.IsMatch(f, @"\\(ui_package|shader_package[^\\]*|ai|probes)\\", RegexOptions.IgnoreCase)).OrderBy(f => f, StringComparer.OrdinalIgnoreCase));
            var lists = new Found[stores.Count];
            Parallel.For(0, stores.Count, new ParallelOptions { MaxDegreeOfParallelism = Math.Min(6, Environment.ProcessorCount), CancellationToken = cancel }, i =>
            {
                try { lists[i] = ReadList(stores[i]); }
                catch (Exception e) { if (!Damaged(e) && !(e is IOException) && !(e is UnauthorizedAccessException)) throw; }
            });
            var sizes = new Dictionary<string, int>();
            for (int i = 0; i < lists.Length; i++)
            {
                if (lists[i] == null) continue;
                older |= lists[i].Older;
                foreach (var t in lists[i].Things) if (!places.ContainsKey(t.Key)) places[t.Key] = new Place { Store = i, At = t.Value };
                foreach (var name in lists[i].Looks)
                {
                    int q = name.IndexOf('?');
                    if (q < 0) continue;
                    List<string> list;
                    if (!looks.TryGetValue(name.Substring(0, q), out list)) looks[name.Substring(0, q)] = list = new List<string>();
                    if (!list.Contains(name)) list.Add(name);
                }
                // The same model can be in many files; the one with the shortest list opens fastest.
                foreach (var name in lists[i].Models)
                {
                    int size;
                    if (sizes.TryGetValue(name, out size) && size <= lists[i].Size) continue;
                    sizes[name] = lists[i].Size;
                    models[name] = i;
                }
            }
            var entries = new List<ModelEntry>();
            if (models.Count == 0) return entries;
            string first = stores[0].Substring(root.Length).Replace('\\', '/');
            source.Add(first);
            foreach (var name in models.Keys)
            {
                if (older) { AddOlder(entries, source.Files[first], name); continue; }
                if (Helper.IsMatch(name)) continue;
                string path = name.Substring(0, name.Length - 6).Replace("eaid://", ""), shown = Regex.Replace(path.Substring(path.LastIndexOf('/') + 1), @"\.idf", "", RegexOptions.IgnoreCase);
                entries.Add(new ModelEntry { File = source.Files[first], Item = name, Name = shown, Folder = FolderOf(path) });
            }
            // The same driver in two seasons, and the like: the names get the part of the path that tells them apart.
            foreach (var same in entries.GroupBy(e => e.Folder + "/" + e.Name, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1).ToList())
            {
                var paths = same.Select(e => e.Item.Split('/')).ToList();
                int depth = Enumerable.Range(0, paths.Min(p => p.Length)).FirstOrDefault(i => paths.Select(p => p[i]).Distinct().Count() == paths.Count);
                int n = 0;
                foreach (var e in same.OrderBy(e => e.Item, StringComparer.Ordinal))
                {
                    n++;
                    string own = "_" + e.Name;
                    e.Name += " (" + (depth > 0 && depth < e.Item.Split('/').Length - 1 ? e.Item.Split('/')[depth].Replace("_vehicle_package", "").Replace("_package", "").Replace(own, "") : n.ToString(CultureInfo.InvariantCulture)) + ")";
                }
            }
            return entries;
        }

        static ulong Hash(byte[] d, int at, int length)
        {
            ulong h = 14695981039346656037;
            unchecked { for (int i = at; i < at + length; i++) h = (h ^ d[i]) * 1099511628211; }
            return h;
        }

        static ulong Hash(string name) { var b = Encoding.UTF8.GetBytes(name); return Hash(b, 0, b.Length); }

        static byte[] ListOf(Stream stream, out long data, out int extra)
        {
            var head = WarThunder.ReadBytes(stream, 48);
            if (BitConverter.ToUInt32(head, 0) != 0x4B505245) throw new InvalidDataException();
            long at = BitConverter.ToInt64(head, 16), size = BitConverter.ToInt64(head, 24);
            data = BitConverter.ToInt64(head, 32);
            extra = Extra(head);
            if (at < 48 || size < 8 || size > 1 << 28 || at + size > stream.Length) throw new InvalidDataException();
            stream.Position = at;
            return WarThunder.ReadBytes(stream, (int)size);
        }

        // Things have two more bytes before their pieces in the older form.
        static int Extra(byte[] head) { return BitConverter.ToInt32(head, 4) == Older ? 2 : 0; }

        static Found ReadList(string file)
        {
            var found = new Found();
            var meshes = new HashSet<ulong>();
            using (var stream = WarThunder.OpenShared(file))
            {
                long data;
                int extra;
                var d = ListOf(stream, out data, out extra);
                found.Older = extra > 0;
                found.Size = d.Length;
                int count = BitConverter.ToInt32(d, 0);
                for (int i = 0, p = 8; i < count; i++)
                {
                    int length = BitConverter.ToInt32(d, p), name = BitConverter.ToUInt16(d, p + 4), kind = p + 6 + name;
                    if (length < 0 || kind + 21 > d.Length) throw new InvalidDataException();
                    while (name > 0 && d[p + 5 + name] == 0) name--;
                    if (d[kind] == 'G' && d[kind + 1] == 'f' && d[kind + 2] == 'x')
                    {
                        char a = (char)d[kind + 3], b = (char)d[kind + 4], c = (char)d[kind + 5];
                        if (a == 'M' && b == 'e')
                        {
                            int q = Array.IndexOf(d, (byte)'?', p + 6, name);
                            if (q > 0) meshes.Add(Hash(d, p + 6, q - p - 6));
                        }
                        else if (a == 'M' && b == 'o')
                        {
                            var text = Encoding.UTF8.GetString(d, p + 6, name);
                            if (text.EndsWith("?model") && text.IndexOf('&') < 0 && !Hidden.IsMatch(text.Replace("eaid://", "")) && !Bare.IsMatch(text) && (extra == 0 || !text.Contains(".idf-"))) found.Models.Add(text);
                        }
                        else if (a == 'M' && c == 't' && d[kind + 6] == 'B') { found.Looks.Add(Encoding.UTF8.GetString(d, p + 6, name)); found.Things.Add(new KeyValuePair<ulong, int>(Hash(d, p + 6, name), p)); }
                        else if ((a == 'M' && c == 't') || (a == 'S' && b == 'u')) found.Things.Add(new KeyValuePair<ulong, int>(Hash(d, p + 6, name), p));
                    }
                    p += 4 + length;
                }
            }
            found.Models.RemoveAll(m => !meshes.Contains(Hash(m.Substring(0, m.Length - 6))));
            return found;
        }

        static Thing ReadThing(byte[] d, int p, long data, int extra)
        {
            int name = BitConverter.ToUInt16(d, p + 4), kind = p + 6 + name;
            var thing = new Thing { Name = Encoding.UTF8.GetString(d, p + 6, name).TrimEnd('\0'), Kind = Encoding.ASCII.GetString(d, kind, 16).TrimEnd('\0'), Pieces = new Piece[d[kind + 20 + extra]] };
            for (int i = 0, q = kind + 21 + extra; i < thing.Pieces.Length; i++, q += 33)
                thing.Pieces[i] = new Piece { At = data + BitConverter.ToInt64(d, q + 4), Size = BitConverter.ToInt64(d, q + 12), Packing = d[q + 24], Packed = BitConverter.ToInt64(d, q + 25) };
            return thing;
        }

        // The game's names for the teams are from years ago.
        static readonly Dictionary<string, string> Teams = new Dictionary<string, string> { { "force_india", "Aston Martin" }, { "lotus", "Alpine" }, { "redbull", "Red Bull" }, { "toro_rosso", "Racing Bulls" }, { "mclaren", "McLaren" }, { "fom_car", "F1 show car" } };

        static string Nice(string word)
        {
            string team;
            if (Teams.TryGetValue(word, out team)) return team;
            word = word.Replace('_', ' ').Trim();
            return word == "" ? "" : word.Length <= 2 && char.IsLetter(word[0]) ? word.ToUpperInvariant() : char.ToUpperInvariant(word[0]) + word.Substring(1);
        }

        // GRID (2019) calls its cars by three letters.
        static readonly Dictionary<string, string> Cars = (
            "13u=Nissan Silvia S13 Hammerhead,155=Alfa Romeo 155 BTCC,15d=Nissan Silvia S15 Formula Drift,15u=Nissan Silvia S15 Time Attack,17i=Porsche 917-30," +
            "24u=Datsun 240Z,33i=Ferrari 330 P4,352=Nissan 350Z Group 2,370=Nissan 370Z Formula Drift,48g=Ferrari 488 GTE," +
            "59i=Ferrari 599XX Evo,850=Volvo 850 Estate BTCC,91g=Porsche 911 RSR,91i=Porsche 911 Carrera RSR 3.0,997=Porsche 997 GT4," +
            "acg=Acura DPi,alm=Renault Alpine A110,amg=Aston Martin Vantage GT4,auh=Audi S1 Quattro Super Hatch,aut=Audi RS3 LMS TCR," +
            "bra=Brabham BT62,bru=Subaru BRZ Modified,bug=Bugatti Veyron,c7d=Chevrolet Corvette C7.R Drift,cag=Cadillac DPi-V.R," +
            "cai=Ford Capri Turbo Group 5,cc4=Chevrolet Camaro GT4.R,civ=Honda Civic FD2 5Zigen,clh=Renault Clio Super Hatch,cog=Chevrolet Corvette C7.R," +
            "coi=Ford Sierra BTCC,cot=Holden ZB Commodore Supercar,cru=Honda CRX Mighty Mouse,csm=Chevrolet Camaro SSX Concept,cst=Chevrolet Camaro Super Tourer," +
            "czm=Chevrolet Camaro Z28,dcm=Dodge Challenger SRT Modified,del=Lancia Delta HF Integrale,e3t=BMW M3 E30 BTCC,e6u=Mitsubishi Lancer Evo 6 Time Attack," +
            "e9u=Mitsubishi Lancer Evo 9 Time Attack,fat=Ford Falcon FG X Supercar,fc2=Ford Focus TC2,fdi=Ferrari 365 GTB-4,fei=Ferrari 512 BB LM," +
            "ffi=Ferrari F430 Challenge,fgg=Ford GT LM GTE,fmj=Jedi F1000,fxi=Ferrari FXX-K Evo,fxx=Ferrari FXX," +
            "g40=Ford GT40,gt5=Nissan GT500 Super,gth=Ford GT Heritage,hct=Honda Civic Type R TCR,koa=Koenigsegg Agera RS," +
            "koj=Koenigsegg Jesko,m1i=BMW M1 Turbo Group 5,ma2=Ford Mustang Mk1 Modified,mci=McLaren M8D,mgt=Ford Mustang GT4 Modified," +
            "mih=Mini JCW Hatch,min=Mini Miglia Challenge,nst=Honda NSX-GT,pfb=Pontiac Firebird Trans Am,pk1=Pickup Truck," +
            "plm=Plymouth Cuda AAR Modified,poi=Porsche 935-78 Moby Dick,r26=Renault R26,r32=Nissan Skyline R32 Auto Gallery,r3b=Nissan Skyline R32 GT-R Group A," +
            "r8u=Audi R8 1-1,rc2=Renault Megane TC2,rx2=Mazda RX-7 Panspeed,s2m=Honda S2000 Modified,sc2=Subaru WRX STI TC2," +
            "sku=Nissan Skyline 2000 GT-R Modified,smo=Jupiter San Marino Oval Stock,srs=Ford Sierra Group A,stk=Jupiter Eagleray Mk5,stt=Lancia Stratos Turbo," +
            "trk=Racing Truck,vag=Aston Martin Vantage GTE,vgt=Volkswagen Golf GTI TCR,vig=SRT Viper GTS-R,vpd=SRT Viper GTS Drift," +
            "vul=Aston Martin Vulcan AMR Pro,vwi=Volkswagen Fun Cup,wrx=Subaru Impreza WRX Tomei Cusco,zon=Pagani Zonda Revolucion,zxu=Nissan 300ZX Modified").Split(',').Select(c => c.Trim().Split('=')).ToDictionary(c => c[0], c => c[1]);

        void AddOlder(List<ModelEntry> entries, VFile file, string name)
        {
            string path = name.Substring(0, name.Length - 6).Replace("eaid://", ""), shown = Regex.Replace(path.Substring(path.LastIndexOf('/') + 1), @"\.idf", "", RegexOptions.IgnoreCase);
            var car = Regex.Match(path, @"^vehicle_package/cars/([^/]+)/idf/(int_)?\1\.idf$");
            if (!car.Success)
            {
                var words = path.Split('/');
                string at = words[0] == "track_package" && words.Length > 3 ? (words[1] == "frontend_scene" ? "Menu scene" : "Tracks/" + Nice(words[1]) + "/" + Nice(words[2])) : words[0] == "crowd_package" ? "People/Props" : path.Contains("/condition_scene/") || path.Contains("/helmets/") ? "People/Drivers" : FolderOf(path);
                entries.Add(new ModelEntry { File = file, Item = name, Name = shown, Folder = at });
                return;
            }
            string known, code = car.Groups[1].Value;
            if (!Cars.TryGetValue(code, out known)) known = code.ToUpperInvariant();
            string folder = "Cars/" + (Regex.Match(known, "^(Alfa Romeo|Aston Martin)").Success ? known.Substring(0, known.IndexOf(' ', 6)).Trim() : known.Split(' ')[0]);
            if (car.Groups[2].Success) { entries.Add(new ModelEntry { File = file, Item = name, Name = known + " - interior", Folder = folder }); return; }
            entries.Add(new ModelEntry { File = file, Item = name, Name = known, Folder = folder });
            List<string> list;
            if (!looks.TryGetValue(name.Replace(".idf?model", ".emb"), out list)) return;
            foreach (var look in list.Select(l => Regex.Match(l, @"\?context=(\d+)$")).Where(l => l.Success).Select(l => l.Groups[1].Value)
                .Where(l => places.ContainsKey(Hash("eaid://vehicle_package/cars/" + code + "/materials/" + l + "/paint.material"))).OrderBy(l => l, StringComparer.Ordinal))
                entries.Add(new ModelEntry { File = file, Item = name + "|" + look, Name = known + " - livery " + look, Folder = folder });
        }

        static string FolderOf(string path)
        {
            var words = path.Split('/').Where(w => !w.Equals("idf", StringComparison.OrdinalIgnoreCase)).ToList();
            string name = words[words.Count - 1];
            words.RemoveAt(words.Count - 1);
            if (words.Count == 0) return "Other";
            var car = Regex.Match(words[0], @"^(f\d)_(\d{4})_(story_)?vehicle_package$");
            if (car.Success)
                return "Cars/" + car.Groups[1].Value.ToUpperInvariant() + " " + car.Groups[2].Value + (car.Groups[3].Success ? " story" : "") + (words.Count > 2 && words[1] == "teams" ? "/" + Nice(words[2]) : words.Count > 1 ? "/Shared parts" : "");
            bool boards = Regex.IsMatch(name, "sponsor", RegexOptions.IgnoreCase);
            string second = words.Count > 1 ? words[1] : "";
            if (words[0] == "environment_package")
            {
                if (second == "tracks" && words.Count > 2)
                    return "Tracks/" + Nice(words[2]) + "/" + (boards ? "Sponsor boards" : words.Count > 3 ? Nice(words[3]) : "Other");
                string top = second == "core_assets" ? (words.Count > 2 && Regex.IsMatch(words[2], "tree|groundcover") ? "Plants" : "Scenery") : second == "second_world" ? "Places" : second == "cinematics" ? "Film scenes" : Nice(second);
                return string.Join("/", new[] { top }.Concat(words.Skip(2).Where(w => w != "objects").Take(2).Select(Nice)));
            }
            if (words[0] == "character_package" || words[0] == "character_package_shared")
                return string.Join("/", new[] { "People" }.Concat(words.Skip(1).Take(2).Select(w => w == "kitpart_assets" ? "Clothes" : w == "team_livery" ? "Team clothes" : Nice(w))));
            if (words[0] == "livery_package") return string.Join("/", new[] { "Liveries" }.Concat(words.Skip(1).Take(1).Select(Nice)));
            return string.Join("/", words.Take(3).Select(w => Nice(w.Replace("_package", ""))));
        }

        // ---- Files ----

        static byte[] Read(Stream stream, Piece piece)
        {
            if (piece.At < 0 || piece.Packed < 0 || piece.Packed > 1 << 30 || piece.Size < 0 || piece.Size > 1 << 30 || piece.At + piece.Packed > stream.Length) throw new InvalidDataException();
            stream.Position = piece.At;
            var d = WarThunder.ReadBytes(stream, (int)piece.Packed);
            if (piece.Packing == 1) d = Inflate(d, (int)piece.Size);
            else if ((piece.Packing & 0x80) == 0) d = Zstd.Unpack(d, 0, d.Length);
            if (d.Length != piece.Size) throw new InvalidDataException();
            return d;
        }

        static byte[] Inflate(byte[] d, int size)
        {
            var to = new byte[size];
            if (d.Length < 2) throw new InvalidDataException();
            using (var stream = new System.IO.Compression.DeflateStream(new MemoryStream(d, 2, d.Length - 2), System.IO.Compression.CompressionMode.Decompress))
                for (int n = 0, got; n < size; n += got) if ((got = stream.Read(to, n, size - n)) <= 0) throw new InvalidDataException();
            return to;
        }

        // Something shared, from whichever file has it. "Which" says which of its pieces to read.
        byte[][] Open(string name, string kind, int most = 9)
        {
            Place place;
            if (!places.TryGetValue(Hash(name), out place)) return null;
            using (var stream = WarThunder.OpenShared(stores[place.Store]))
            {
                var head = WarThunder.ReadBytes(stream, 48);
                long list = BitConverter.ToInt64(head, 16), data = BitConverter.ToInt64(head, 32);
                stream.Position = list + place.At;
                int length = BitConverter.ToInt32(WarThunder.ReadBytes(stream, 4), 0);
                if (length < 27 || length > 1 << 20) throw new InvalidDataException();
                stream.Position = list + place.At;
                var thing = ReadThing(WarThunder.ReadBytes(stream, 4 + length), 0, data, Extra(head));
                if (thing.Kind != kind || thing.Name != name) return null;
                return thing.Pieces.Take(most).Select(p => Read(stream, p)).ToArray();
            }
        }

        static string Text(byte[] d, int at)
        {
            int end = Array.IndexOf(d, (byte)0, at);
            if (end < 0) throw new InvalidDataException();
            return Encoding.UTF8.GetString(d, at, end - at);
        }

        // One file of the game, with its list, while a model is being read from it.
        class Store : IDisposable
        {
            readonly Stream stream;
            readonly byte[] list;
            readonly long data;
            readonly int extra;
            public bool Older { get { return extra > 0; } }
            readonly Dictionary<ulong, int> at = new Dictionary<ulong, int>();
            readonly Dictionary<string, byte[]> opened = new Dictionary<string, byte[]>();

            public Store(string file)
            {
                stream = WarThunder.OpenShared(file);
                try
                {
                    list = ListOf(stream, out data, out extra);
                    int count = BitConverter.ToInt32(list, 0);
                    for (int i = 0, p = 8; i < count; i++)
                    {
                        int length = BitConverter.ToInt32(list, p), name = BitConverter.ToUInt16(list, p + 4);
                        if (length < 0) throw new InvalidDataException();
                        while (name > 0 && list[p + 5 + name] == 0) name--;
                        at[Hash(list, p + 6, name)] = p;
                        p += 4 + length;
                    }
                }
                catch { stream.Dispose(); throw; }
            }

            public byte[] Get(string name, int piece = 0)
            {
                byte[] d;
                int p;
                if (opened.TryGetValue(name + "|" + piece, out d)) return d;
                if (!at.TryGetValue(Hash(name), out p)) return null;
                var thing = ReadThing(list, p, data, extra);
                if (piece >= thing.Pieces.Length) throw new InvalidDataException();
                return opened[name + "|" + piece] = Read(stream, thing.Pieces[piece]);
            }

            public void Dispose() { stream.Dispose(); }
        }

        // ---- Shapes ----

        class Slice { public int Start, Corners, FirstPoint, Node; public int[] Streams; public string Material; public Field[] Fields; }   // Fields: one for each meaning, in the older form
        class Field { public int Stream, Offset, Meaning, Number, Format; }
        class Shape { public bool Wide; public string[] Buffers; public string Corners; public readonly List<Slice> Slices = new List<Slice>(); public Field[][] Fields; }

        static Shape ReadShape(byte[] d)
        {
            int slices = BitConverter.ToInt32(d, 0), buffers = BitConverter.ToInt32(d, 4), fields = BitConverter.ToInt32(d, 36), start = 76;
            Func<int, int> offset = i => { int v = BitConverter.ToInt32(d, 20 + 4 * i); if (v < 0 || v > d.Length - start) throw new InvalidDataException(); return start + v; };
            if (slices < 0 || slices > 10000 || buffers < 0 || buffers > 10000 || fields < 0 || fields > 10000) throw new InvalidDataException();
            int names = offset(2), table = offset(3), layout = offset(5), streams = offset(6);
            var shape = new Shape { Buffers = new string[buffers] };
            int p = offset(0);
            for (int i = 0; i < buffers; i++) { shape.Buffers[i] = Text(d, p); p += Encoding.UTF8.GetByteCount(shape.Buffers[i]) + 1; }
            shape.Corners = Text(d, offset(1));
            for (int i = 0; i < slices; i++)
            {
                p = start + 88 * i;
                int used = BitConverter.ToInt32(d, p);
                if (used < 0 || used > 8) throw new InvalidDataException();
                if (BitConverter.ToInt32(d, p + 4) != 4 || BitConverter.ToInt32(d, p + 8) != 2) continue;   // not plain triangles
                shape.Slices.Add(new Slice { Start = BitConverter.ToInt32(d, p + 12), Corners = BitConverter.ToInt32(d, p + 16), FirstPoint = BitConverter.ToInt32(d, p + 20),
                    Node = BitConverter.ToInt32(d, table + BitConverter.ToInt32(d, p + 40)), Material = Text(d, names + BitConverter.ToInt32(d, p + 48)),
                    Streams = Enumerable.Range(0, used).Select(k => BitConverter.ToInt32(d, p + 56 + 4 * k)).ToArray() });
            }
            var all = Enumerable.Range(0, fields).Select(i => layout + 20 * i).Select(q => new Field { Offset = BitConverter.ToInt32(d, q + 4), Meaning = BitConverter.ToInt32(d, q + 8), Number = BitConverter.ToInt32(d, q + 12), Format = BitConverter.ToInt32(d, q + 16) }).ToArray();
            shape.Fields = Enumerable.Range(0, buffers).Select(i => all.Skip(BitConverter.ToInt32(d, streams + 8 * i + 4)).Take(BitConverter.ToInt32(d, streams + 8 * i)).ToArray()).ToArray();
            return shape;
        }

        static Shape ReadOlderShape(byte[] d)
        {
            int slices = BitConverter.ToInt32(d, 0), start = 36;
            if (slices < 0 || slices > 10000) throw new InvalidDataException();
            Func<int, int> offset = i => { int v = BitConverter.ToInt32(d, 20 + 4 * i); if (v < 0 || v > d.Length - start) throw new InvalidDataException(); return start + v; };
            int buffers = offset(0), names = offset(2), table = offset(3);
            var shape = new Shape { Corners = Text(d, offset(1)) };
            var known = new List<string>();
            for (int i = 0; i < slices; i++)
            {
                int p = start + 88 * i, used = BitConverter.ToInt32(d, p);
                if (used < 0 || used > 8) throw new InvalidDataException();
                if (BitConverter.ToInt32(d, p + 4) != 4 || BitConverter.ToInt32(d, p + 8) != 2) continue;
                var slice = new Slice { Start = BitConverter.ToInt32(d, p + 12), Corners = BitConverter.ToInt32(d, p + 16), FirstPoint = BitConverter.ToInt32(d, p + 20),
                    Node = BitConverter.ToInt32(d, table + BitConverter.ToInt32(d, p + 40)), Material = Text(d, names + BitConverter.ToInt32(d, p + 48)), Streams = new int[used] };
                for (int k = 0; k < used; k++)
                {
                    string name = Text(d, buffers + BitConverter.ToInt32(d, p + 56 + 4 * k));
                    if (!known.Contains(name)) known.Add(name);
                    slice.Streams[k] = known.IndexOf(name);
                }
                shape.Slices.Add(slice);
            }
            shape.Buffers = known.ToArray();
            return shape;
        }

        // What the numbers of a point are for, told from how many bytes there are. In order: place, normal, tangent, places on pictures, others, joints, how much each joint pulls.
        static Field[] Guess(Store file, Shape shape, Slice slice, int joints, byte[] corners)
        {
            const int Floats = 47, Halves = 29, FourHalves = 35, Bytes = 13, Shares = 14;
            var none = new Field[0];
            var wide = new int[slice.Streams.Length];
            for (int i = 0; i < wide.Length; i++)
            {
                var head = file.Get(shape.Buffers[slice.Streams[i]]);
                if (head == null) throw new InvalidDataException();
                wide[i] = BitConverter.ToInt32(head, 4);
            }
            if (wide.Length == 0) return none;
            Func<int, int, int, int, Field> field = (stream, at, meaning, format) => new Field { Stream = stream, Offset = at, Meaning = meaning, Format = format };
            if (wide.Length == 1)
                switch (wide[0])
                {
                    case 48: return new[] { field(0, 0, 1, Floats), field(0, 12, 2, Floats), field(0, 24, 5, Halves) };
                    case 36: return new[] { field(0, 0, 1, Halves), field(0, 8, 2, Halves), field(0, 24, 5, Halves), field(0, 28, 7, Bytes), field(0, 32, 8, Shares) };
                    case 32: return new[] { field(0, 0, 1, Floats), field(0, 12, 2, Halves), field(0, 28, 5, Halves) };
                    case 16: return new[] { field(0, 0, 1, Halves), field(0, 8, 9, Halves), field(0, 12, 5, Halves) };   // a card with a tree on it: its foot, and how far each corner is from there
                    case 24: return new[] { field(0, 0, 1, Floats), field(0, 12, 2, Halves), field(0, 20, 5, Halves) };
                    default: return none;
                }
            if (wide[0] != 12) return none;
            var list = new List<Field> { field(0, 0, 1, Floats) };
            int next = 1;
            if (wide[1] == 8) { list.Add(field(1, 0, 2, Halves)); next = 2; if (wide.Length > 2 && wide[2] == 8) next = 3; }
            else while (next + 1 < wide.Length && wide[next] == 4 && wide[next + 1] != 1) next++;   // flags have their movements first
            if (next < wide.Length && (wide[next] == 8 || wide[next] == 4)) { list.Add(field(next, 0, 5, wide[next] == 8 ? FourHalves : Halves)); next++; }
            var rest = Enumerable.Range(next, wide.Length - next).Where(i => wide[i] == 4).ToList();
            if (joints == 0 || rest.Count == 0) return list.ToArray();
            int last = rest[rest.Count - 1];
            var d = file.Get(shape.Buffers[slice.Streams[last]], 1);
            bool shares = rest.Count > 1, single = true;
            var pulled = shares ? file.Get(shape.Buffers[slice.Streams[rest[rest.Count - 2]]], 1) : null;
            for (int c = 0; c < slice.Corners; c++)
            {
                int at = checked(4 * (slice.FirstPoint + BitConverter.ToUInt16(corners, 2 * (slice.Start + c))));
                int sum = d[at] + d[at + 1] + d[at + 2] + d[at + 3];
                if (shares && (sum < 252 || sum > 258 || d[at] < d[at + 1] || d[at] < d[at + 2] || d[at] == d[at + 3] || Enumerable.Range(0, 4).Any(k => d[at + k] > 0 && pulled[at + k] >= joints))) shares = false;
                if (d[at] >= joints) single = false;
            }
            if (shares) { list.Add(field(rest[rest.Count - 2], 0, 7, Bytes)); list.Add(field(last, 0, 8, Shares)); }
            else if (single) list.Add(field(last, 0, 7, Bytes));
            return list.ToArray();
        }

        class Skeleton { public string[] Versions, Names; public Matrix3D[] Worlds, Skins; public int[] Joints; }

        static Skeleton ReadSkeleton(byte[] d, bool older)
        {
            int levels = BitConverter.ToInt32(d, 0), nodes = BitConverter.ToUInt16(d, 4), joints = BitConverter.ToUInt16(d, 6), at = (older ? 64 : 60) + 8 * levels;
            if (levels < 0 || levels > 100 || at + 120L * nodes + 4 + 2 * joints > d.Length) throw new InvalidDataException();
            var s = new Skeleton { Worlds = new Matrix3D[nodes], Skins = new Matrix3D[nodes], Joints = new int[joints] };
            for (int i = 0; i < nodes; i++)
            {
                int p = at + 120 * i, parent = BitConverter.ToInt32(d, p + 8);
                Func<int, double> f = k => BitConverter.ToSingle(d, p + 12 + 4 * k);
                var m = Matrix3D.Identity;
                m.Scale(new Vector3D(f(7), f(8), f(9)));
                var turn = new Quaternion(f(3), f(4), f(5), f(6));
                if (Math.Abs(turn.X) + Math.Abs(turn.Y) + Math.Abs(turn.Z) > 1e-7) { turn.Normalize(); m.Rotate(turn); }
                m.Translate(new Vector3D(f(0), f(1), f(2)));
                if (parent >= 0 && parent < i) m.Append(s.Worlds[parent]);
                s.Worlds[i] = m;
                s.Skins[i] = Matrix3D.Multiply(new Matrix3D(f(10), f(11), f(12), f(13), f(14), f(15), f(16), f(17), f(18), f(19), f(20), f(21), f(22), f(23), f(24), f(25)), m);
            }
            int q = at + 120 * nodes + 4;
            for (int i = 0; i < joints; i++) { s.Joints[i] = BitConverter.ToUInt16(d, q + 2 * i); if (s.Joints[i] >= nodes) throw new InvalidDataException(); }
            q += 2 * joints;
            var versions = new List<string>();
            while (q + 7 < d.Length && Encoding.ASCII.GetString(d, q, 7) == "eaid://") { var name = Text(d, q); versions.Add(name); q += Encoding.UTF8.GetByteCount(name) + 1; }
            s.Versions = versions.ToArray();
            s.Names = Enumerable.Range(0, nodes).Select(i => Text(d, checked(q + BitConverter.ToInt32(d, at + 120 * i + 4)))).ToArray();
            return s;
        }

        public ModelData Load(ModelEntry entry)
        {
            var asked = entry.Item.Split('|');   // the model, and for some the look
            if (!models.ContainsKey(asked[0])) throw new ModelException("This model isn't in the game's files any more.");
            var model = new ModelData();
            var wheels = new Dictionary<string, Matrix3D>();   // where a car's wheels are, by corner
            bool damaged = false;
            foreach (var piece in older ? new[] { new[] { asked[0], asked.Length > 1 ? asked[1] : null, null } } : PiecesOf(entry.Item))
            {
                try { foreach (var part in LoadPiece(piece[0], piece[1], piece[2], wheels)) model.Parts.Add(part); }
                catch (Exception e) { if (!Damaged(e) && !(e is NullReferenceException)) throw; if (piece[0] == asked[0]) { damaged = true; break; } }
            }
            if (!damaged && model.Parts.Count > 0) return model;
            throw new ModelException(damaged ? "This model's data is damaged. In Steam, verifying the game's files may repair it." : "There is nothing to show in this one: the game only uses it for effects, shadows or bumping into.");
        }

        // The model itself, and for a driver or a team's clothes the shared race suit, gloves and helmet, each with the look made for them: model, look, materials to use.
        IEnumerable<string[]> PiecesOf(string item)
        {
            yield return new[] { item, null, null };
            var car = Regex.Match(item, @"^(eaid://f\d_\d{4}_(story_)?vehicle_package/)teams/");
            if (car.Success)
            {
                string tyres = car.Groups[1].Value + "shared/tyres/idf/tyres.idf?model";
                if (models.ContainsKey(tyres)) yield return new[] { tyres, null, "tread|wall" };
                yield break;
            }
            var who = Regex.Match(item, @"^(eaid://character_package/)(drivers/(male|female)/([^/]+)/idf/|team_livery/([^/]+)/idf/)([^/]+)\.idf\?model$");
            if (!who.Success || Helper.IsMatch(item)) yield break;
            string start = who.Groups[1].Value, folder = start + who.Groups[2].Value, name = who.Groups[6].Value, sex = who.Groups[3].Value, look = who.Groups[4].Success ? who.Groups[4].Value : who.Groups[5].Value, end = "";
            if (sex == "")
            {
                if (!name.StartsWith(look + "_")) yield break;
                sex = name.Substring(look.Length + 1);
                if (sex != "male" && sex != "female") yield break;
                name = look;
                end = "_" + sex;
            }
            var others = new List<string[]> { new[] { start + "condition_scene/idf/driver_body_v2_" + sex, look, "livery_v2|hans_device" }, new[] { start + "condition_scene/idf/driver_gloves", look, null },
                new[] { folder + name + "_body_logos" + end, null, "logo" }, new[] { folder + name + "_glove_logos" + end, null, null }, new[] { folder + name + "_helmet_attachments", null, null } };
            foreach (var l in looks)
                if (l.Key.Contains("/generic/helmets/") && l.Value.Contains(l.Key + "?context=" + look)) { others.Add(new[] { l.Key.Substring(0, l.Key.Length - 4), look, null }); break; }
            foreach (var other in others)
            {
                other[0] += ".idf?model";
                if (models.ContainsKey(other[0])) yield return other;
            }
        }

        List<Part> LoadPiece(string item, string look, string wanted, Dictionary<string, Matrix3D> wheels)
        {
            bool damaged = false;
            using (var file = new Store(stores[models[item]]))
            {
                var skeleton = ReadSkeleton(file.Get(item), file.Older);
                var materials = new Looks(this, item, look);
                for (int i = 0; i < skeleton.Names.Length; i++)
                {
                    var corner = Regex.Match(skeleton.Names[i], "(^wheel|_tyre)_(fl|fr|bl|br)$");
                    if (!corner.Success) continue;
                    if (corner.Groups[1].Value == "wheel") { wheels[corner.Groups[2].Value] = skeleton.Worlds[i]; continue; }
                    // All tyres are at the same place: they go on the car's wheels, or side by side.
                    Matrix3D to;
                    if (!wheels.TryGetValue(corner.Groups[2].Value, out to))
                    {
                        if (wanted != null) return new List<Part>();
                        to = Matrix3D.Identity;
                        to.Translate(new Vector3D(.55 * Array.IndexOf(new[] { "fr", "fl", "br", "bl" }, corner.Groups[2].Value) - .8, 0, 0));
                    }
                    skeleton.Worlds[i] = Matrix3D.Multiply(skeleton.Worlds[i], to);
                }
                foreach (var version in file.Older ? BestFirst(file, skeleton.Versions) : skeleton.Versions)   // best first
                {
                    try
                    {
                        var model = Build(file, skeleton, version, materials, wanted);
                        if (model.Parts.Count > 0) return model.Parts;
                    }
                    catch (Exception e) { if (!Damaged(e)) throw; damaged = true; }
                }
            }
            if (damaged) throw new InvalidDataException();
            return new List<Part>();
        }

        // The first version is the best, except for some far-off walls, where it holds only the few pieces that never change.
        static IEnumerable<string> BestFirst(Store file, string[] versions)
        {
            var sizes = new Dictionary<string, long>();
            foreach (var version in versions)
                try { var d = file.Get(version); sizes[version] = d == null || d.Length < 36 ? 0 : ReadOlderShape(d).Slices.Sum(s => (long)s.Corners); }
                catch (Exception e) { if (!Damaged(e)) throw; sizes[version] = 0; }
            var most = versions.OrderByDescending(v => sizes[v]).FirstOrDefault();
            return most == null || sizes[most] < 1.5 * sizes[versions[0]] ? versions : new[] { most }.Concat(versions.Where(v => v != most));
        }

        static ModelData Build(Store file, Skeleton skeleton, string version, Looks looks, string wanted)
        {
            var model = new ModelData();
            var record = file.Get(version);
            if (record == null) return model;
            var shape = file.Older ? ReadOlderShape(record) : ReadShape(record);
            var kind = file.Get(shape.Corners);
            if (kind == null) return model;
            shape.Wide = BitConverter.ToInt32(kind, 4) == 4;
            var corners = file.Get(shape.Corners, 1);
            bool alone = wanted == null && shape.Slices.All(s => looks.Get(s.Material).Extra);
            foreach (var slice in shape.Slices)
            {
                var look = looks.Get(slice.Material);
                if (look.Extra && !alone) continue;
                if (file.Older)
                {
                    slice.Fields = Guess(file, shape, slice, skeleton.Joints.Length, corners);
                    if (slice.Fields.Length == 0) continue;
                }
                if (wanted != null && (!Regex.IsMatch(slice.Material, wanted) || slice.Material.StartsWith("incar") || slice.Material.StartsWith("livery") && shape.Slices.FindLast(s => s.Material == slice.Material) != slice)) continue;   // the last suit is the one for gloves
                var part = model.PartFor(slice.Material, look.Part);
                int first = part.Points.Count, faces = part.Faces.Count;
                AddSlice(part, file, skeleton, shape, slice, corners, look);
                if (look.Logos != null) AddLogos(model, slice.Material, part, first, faces, file, shape, slice, look);
            }
            model.Parts.RemoveAll(p => p.Faces.Count == 0);
            return model;
        }

        // Sponsors' logos are laid over the paint with places of their own, so they become a thin layer just above it, only where there are any.
        static void AddLogos(ModelData model, string name, Part part, int first, int faces, Store file, Shape shape, Slice slice, Look look)
        {
            var logos = look.Logos;
            var over = model.PartFor(name + " logos", () => new Part { Image = look.LogoImage, ImageName = look.LogoName, Color = Colors.White, Transparent = true });
            var map = new Dictionary<int, int>();
            for (int f = faces; f < part.Faces.Count; f++)
            {
                var face = part.Faces[f];
                var at = face.Select(i => look.LogoPlaces[i]).ToArray();
                double u0 = at.Min(p => p.X) * logos.Width, u1 = at.Max(p => p.X) * logos.Width, v0 = at.Min(p => p.Y) * logos.Height, v1 = at.Max(p => p.Y) * logos.Height;
                double stepU = Math.Max(1, (u1 - u0) / 32), stepV = Math.Max(1, (v1 - v0) / 32);
                bool any = false;
                for (double v = v0; v <= v1 + 1 && !any; v += stepV)
                    for (double u = u0; u <= u1 + 1 && !any; u += stepU)
                    {
                        int x = (int)(((long)Math.Floor(u) % logos.Width + logos.Width) % logos.Width), y = (int)(((long)Math.Floor(v) % logos.Height + logos.Height) % logos.Height);
                        any = logos.Pixels[4 * (y * logos.Width + x) + 3] > 16;
                    }
                if (!any) continue;
                over.Faces.Add(face.Select(i =>
                {
                    int index;
                    if (map.TryGetValue(i, out index)) return index;
                    map[i] = index = over.Points.Count;
                    over.Points.Add(part.Points[i] + part.Normals[i] * .0008);
                    over.Normals.Add(part.Normals[i]);
                    over.Uvs.Add(look.LogoPlaces[i]);
                    return index;
                }).ToArray());
            }
        }

        class Column
        {
            byte[] d;
            int stride, offset, format;

            public static Column Find(Store file, Shape shape, Slice slice, int meaning, int number)
            {
                if (slice.Fields != null)
                {
                    var one = slice.Fields.FirstOrDefault(f => f.Meaning == meaning && number == 0);
                    return one == null ? null : Of(file, shape.Buffers[slice.Streams[one.Stream]], one);
                }
                foreach (int s in slice.Streams)
                {
                    if (s < 0 || s >= shape.Buffers.Length) throw new InvalidDataException();
                    var field = shape.Fields[s].FirstOrDefault(f => f.Meaning == meaning && f.Number == number);
                    if (field == null) continue;
                    return Of(file, shape.Buffers[s], field);
                }
                return null;
            }

            static Column Of(Store file, string buffer, Field field)
            {
                var head = file.Get(buffer);
                if (head == null) throw new InvalidDataException();
                return new Column { d = file.Get(buffer, 1), stride = BitConverter.ToInt32(head, 4), offset = field.Offset, format = field.Format };
            }

            public int Count { get { return d.Length / stride; } }

            // The n-th number of a point.
            public double Get(int point, int n)
            {
                int at = checked(point * stride + offset);
                switch (format)
                {
                    case 47: case 51: case 43: return BitConverter.ToSingle(d, at + 4 * n);
                    case 35: case 29: return AssettoHalf(BitConverter.ToUInt16(d, at + 2 * n));
                    case 31: return BitConverter.ToUInt16(d, at + 2 * n);
                    case 13: return d[at + n];
                    case 14: return d[at + n] / 255.0;
                    default: throw new InvalidDataException();
                }
            }

            public bool Two { get { return format == 35; } }   // two places on a picture in one
        }

        static double AssettoHalf(int h)
        {
            int e = h >> 10 & 31, m = h & 1023;
            double v = e == 0 ? m / 16777216.0 : e == 31 ? 0 : (1 + m / 1024.0) * Math.Pow(2, e - 15);
            return (h & 0x8000) != 0 ? -v : v;
        }

        static void AddSlice(Part part, Store file, Skeleton skeleton, Shape shape, Slice slice, byte[] corners, Look look)
        {
            Column points = Column.Find(file, shape, slice, 1, 0), normals = Column.Find(file, shape, slice, 2, 0), uvs = Column.Find(file, shape, slice, 5, 0);
            if (points == null || slice.Start < 0 || slice.Corners < 0 || (shape.Wide ? 4L : 2L) * (slice.Start + (long)slice.Corners) > corners.Length) throw new InvalidDataException();
            Column[] joints = { Column.Find(file, shape, slice, 7, 0), Column.Find(file, shape, slice, 7, 1) }, weights = { Column.Find(file, shape, slice, 8, 0), Column.Find(file, shape, slice, 8, 1) };
            Column away = slice.Fields == null ? null : Column.Find(file, shape, slice, 9, 0);
            var map = new Dictionary<int, int>();
            var own = slice.Node >= 0 && slice.Node < skeleton.Worlds.Length ? skeleton.Worlds[slice.Node] : Matrix3D.Identity;
            for (int c = 0; c + 2 < slice.Corners; c += 3)
            {
                var face = new int[3];
                for (int k = 0; k < 3; k++)
                {
                    int at0 = slice.Start + c + k, corner = checked(slice.FirstPoint + (shape.Wide ? BitConverter.ToInt32(corners, 4 * at0) : BitConverter.ToUInt16(corners, 2 * at0))), index;
                    if (corner < 0 || corner >= points.Count) throw new InvalidDataException();
                    if (!map.TryGetValue(corner, out index))
                    {
                        var at = new Point3D(points.Get(corner, 0), points.Get(corner, 1), points.Get(corner, 2));
                        var normal = normals == null ? new Vector3D(0, 1, 0) : new Vector3D(normals.Get(corner, 0), normals.Get(corner, 1), normals.Get(corner, 2));
                        if (joints[0] == null || skeleton.Joints.Length == 0) { at = own.Transform(at); normal = own.Transform(normal); }
                        else if (weights[0] == null)
                        {
                            var m = Joint(skeleton, (int)joints[0].Get(corner, 0));
                            at = m.Transform(at);
                            normal = m.Transform(normal);
                        }
                        else
                        {
                            Point3D to = new Point3D();
                            Vector3D turned = new Vector3D();
                            double total = 0;
                            for (int g = 0; g < 2; g++)
                                for (int j = 0; j < 4 && joints[g] != null && weights[g] != null; j++)
                                {
                                    double w = weights[g].Get(corner, j);
                                    if (w <= 0) continue;
                                    var m = Joint(skeleton, (int)joints[g].Get(corner, j));
                                    var a = m.Transform(at);
                                    to.X += a.X * w; to.Y += a.Y * w; to.Z += a.Z * w;
                                    turned += m.Transform(normal) * w;
                                    total += w;
                                }
                            if (total > 0) { at = new Point3D(to.X / total, to.Y / total, to.Z / total); normal = turned; }
                        }
                        if (away != null)
                        {
                            // In the game the card turns to whoever looks at it; here it faces the middle of the track.
                            normal = new Vector3D(-at.X, 0, -at.Z);
                            if (normal.LengthSquared < 1e-6) normal = new Vector3D(0, 0, 1);
                            normal.Normalize();
                            at += Vector3D.CrossProduct(new Vector3D(0, 1, 0), normal) * away.Get(corner, 0) + new Vector3D(0, away.Get(corner, 1), 0);
                        }
                        if (normal.LengthSquared > 0) normal.Normalize();
                        if (look.Lift > 0) at += normal * look.Lift;
                        map[corner] = index = part.Points.Count;
                        part.Points.Add(at);
                        part.Normals.Add(normal);
                        part.Uvs.Add(uvs == null ? new Point() : look.Second && uvs.Two ? new Point(uvs.Get(corner, 2), uvs.Get(corner, 3)) : new Point(uvs.Get(corner, 0), uvs.Get(corner, 1)) + look.Shift);
                        if (look.Logos != null)
                            look.LogoPlaces.Add(uvs != null && uvs.Two ? new Point(uvs.Get(corner, 2), uvs.Get(corner, 3)) + look.LogoShift : new Point());
                    }
                    face[k] = index;
                }
                if (face[0] != face[1] && face[1] != face[2] && face[0] != face[2]) part.Faces.Add(face);
            }
            if (normals != null || slice.Fields == null) return;
            foreach (int i in map.Values) part.Normals[i] = new Vector3D();
            foreach (var face in part.Faces.Where(f => map.ContainsValue(f[0])))
            {
                var across = Vector3D.CrossProduct(part.Points[face[1]] - part.Points[face[0]], part.Points[face[2]] - part.Points[face[0]]);
                foreach (int i in face) part.Normals[i] += across;
            }
            foreach (int i in map.Values) { var n = part.Normals[i]; if (n.LengthSquared > 0) n.Normalize(); else n = new Vector3D(0, 1, 0); part.Normals[i] = n; }
        }

        static Matrix3D Joint(Skeleton skeleton, int joint)
        {
            if (joint >= skeleton.Joints.Length) throw new InvalidDataException();
            return skeleton.Skins[skeleton.Joints[joint]];
        }

        // ---- Materials ----

        class Look
        {
            public string ImageName;
            public System.Windows.Media.Imaging.BitmapSource Image;
            public Color Color = Color.FromRgb(0xB4, 0xB8, 0xB6);
            public bool Transparent, Extra;
            public double Lift;   // logos that lie exactly on what they are stuck to
            public Picture Logos;
            public System.Windows.Media.Imaging.BitmapSource LogoImage;
            public string LogoName;
            public readonly List<Point> LogoPlaces = new List<Point>();   // one for each point of the part
            public bool Second;   // uses the second place each point has on pictures
            public Vector Shift, LogoShift;
            public Part Part() { return new Part { Image = Image, ImageName = ImageName, Color = Color, Transparent = Transparent }; }
        }

        class Material
        {
            public string Shader;
            public readonly Dictionary<string, string> Pictures = new Dictionary<string, string>();
            public readonly Dictionary<string, double[]> Values = new Dictionary<string, double[]>();
            public string Picture(params string[] names) { return names.Where(n => Pictures.ContainsKey(n)).Select(n => Pictures[n]).FirstOrDefault(); }
            public double[] Value(string name) { double[] v; return Values.TryGetValue(name, out v) ? v : null; }
        }

        static Material ReadMaterial(byte[] d, bool older)
        {
            if (older) return ReadOlderMaterial(d);
            int count = BitConverter.ToInt32(d, 0), start = 32 + 36 * count;
            if (count < 0 || count > 1000) throw new InvalidDataException();
            Func<int, int> offset = i => { int v = BitConverter.ToInt32(d, 8 + 4 * i); if (v < 0 || v > d.Length - start) throw new InvalidDataException(); return start + v; };
            int names = offset(2), texts = offset(3);
            var m = new Material { Shader = Text(d, offset(1)).Replace("eaid://shader_package/", "") };
            for (int i = 0; i < count; i++)
            {
                int p = 32 + 36 * i, kind = BitConverter.ToInt32(d, p + 4), type = BitConverter.ToInt32(d, p + 8), at = BitConverter.ToInt32(d, p + 28);
                string name = Text(d, names + BitConverter.ToInt32(d, p));
                if (name.StartsWith("me_")) name = name.Substring(3);
                if (kind == 2) m.Pictures[name] = Text(d, texts + at);
                else if (kind == 1 && (type == 3 || type == 6))
                {
                    int numbers = type == 3 ? 1 : BitConverter.ToInt32(d, p + 12);
                    if (numbers > 0 && numbers <= 4 && start + at + 4 * numbers <= d.Length) m.Values[name] = Enumerable.Range(0, numbers).Select(k => (double)BitConverter.ToSingle(d, start + at + 4 * k)).ToArray();
                }
            }
            return m;
        }

        static Material ReadOlderMaterial(byte[] d)
        {
            int count = BitConverter.ToInt32(d, 0), start = 16 + 16 * count;
            if (count < 0 || count > 1000) throw new InvalidDataException();
            Func<int, int> offset = i => { int v = BitConverter.ToInt32(d, 4 + 4 * i); if (v < 0 || v > d.Length - start) throw new InvalidDataException(); return start + v; };
            int names = offset(1), texts = offset(2);
            var m = new Material { Shader = Text(d, offset(0)).Replace("eaid://shader_package/", "") };
            for (int i = 0; i < count; i++)
            {
                int p = 16 + 16 * i, kind = BitConverter.ToInt32(d, p + 4), size = BitConverter.ToInt32(d, p + 8), at = BitConverter.ToInt32(d, p + 12);
                string name = Text(d, names + BitConverter.ToInt32(d, p));
                if (name.StartsWith("me_")) name = name.Substring(3);
                if (kind == 2) m.Pictures[name] = Text(d, texts + at);
                else if (kind == 1 && size >= 4 && size <= 16 && start + at + size <= d.Length) m.Values[name] = Enumerable.Range(0, size / 4).Select(k => (double)BitConverter.ToSingle(d, start + at + 4 * k)).ToArray();
            }
            return m;
        }

        class Looks
        {
            readonly Ego game;
            readonly Dictionary<string, string> materials = new Dictionary<string, string>();
            readonly Dictionary<string, Look> done = new Dictionary<string, Look>();

            // Shown only at times: shadows, rain on the bodywork and the like.
            static readonly Regex Extra = new Regex(@"shadow|rain|_dirt_|wetness|heat_?haze|occlu", RegexOptions.IgnoreCase);

            // Numbers on the cars in 2025, for those that have one look for each.
            static readonly Dictionary<string, int> Numbers = new Dictionary<string, int> { { "ferrari", 16 }, { "mclaren", 4 }, { "mercedes", 63 }, { "redbull", 1 }, { "williams", 23 }, { "force_india", 14 }, { "lotus", 10 }, { "haas", 31 }, { "sauber", 27 }, { "toro_rosso", 6 } };

            public Looks(Ego game, string model, string look)
            {
                this.game = game;
                string stem = Regex.Split(model, @"\.idf", RegexOptions.IgnoreCase)[0];
                List<string> list;
                // Many small models can share the looks of the one they were cut from.
                if (!game.looks.TryGetValue(stem + ".emb", out list) && !game.looks.TryGetValue(Regex.Replace(stem, @"\.[^./]+$", "") + ".emb", out list)) return;
                var team = Regex.Match(model, "/teams/([^/]+)/");
                int number;
                string wanted = team.Success && Numbers.TryGetValue(team.Groups[1].Value, out number) ? "?context=" + number : "-";
                string best = list.FirstOrDefault(l => look != null && l.EndsWith("?context=" + look)) ?? list.FirstOrDefault(l => l.EndsWith("?context=default")) ?? list.FirstOrDefault(l => l.EndsWith(wanted)) ?? list.OrderBy(l => l.Length).ThenBy(l => l, StringComparer.Ordinal).First();
                var pieces = game.Open(best, LookKind);
                if (pieces == null || pieces.Length == 0) return;
                var d = pieces[0];
                int count = BitConverter.ToInt32(d, 0), texts = 12 + BitConverter.ToInt32(d, 8), names = 12 + 8 * count;
                if (count < 0 || count > 10000) throw new InvalidDataException();
                for (int i = 0; i < count; i++) materials[Text(d, names + BitConverter.ToInt32(d, 12 + 8 * i))] = Text(d, texts + BitConverter.ToInt32(d, 16 + 8 * i));
            }

            public Look Get(string name)
            {
                Look look;
                if (done.TryGetValue(name, out look)) return look;
                done[name] = look = new Look();
                string file;
                if (!materials.TryGetValue(name, out file)) return look;
                try
                {
                    var pieces = game.Open(file, MaterialKind);
                    if (pieces != null && pieces.Length > 0) Fill(look, ReadMaterial(pieces[0], game.older));
                    else if (game.older) Unlisted(look, file);
                }
                catch (Exception e) { if (!Damaged(e)) throw; }
                return look;
            }

            // A few materials of GRID (2019) are gone while their pictures are still there, under the same name.
            void Unlisted(Look look, string file)
            {
                file = Regex.Replace(file.Replace("/materials/", "/textures/"), @"\.material$", "");
                string folder = file.Substring(0, file.LastIndexOf('/') + 1), name = file.Substring(folder.Length), stem = Regex.Replace(name, @"_\d+$", "");
                foreach (string at in new[] { folder + stem + "/" + name, folder + name, folder + stem + "/" + stem, folder + stem })
                {
                    if (!game.places.ContainsKey(Hash(at + "_d.tga.image"))) continue;
                    var m = new Material { Shader = "" };
                    m.Pictures["diffuseMap"] = at + "_d.tga";
                    Fill(look, m);
                    return;
                }
            }

            // Some pictures were moved out of a folder of their own.
            string Moved(string file)
            {
                if (file == null || !game.older || game.places.ContainsKey(Hash(file + ".image"))) return file;
                var at = Regex.Match(file, "^(.*/textures/)(.*/)?([^/]+)$");
                return at.Success ? new[] { at.Groups[1].Value + Regex.Replace(at.Groups[2].Value, "[^/]+/$", ""), at.Groups[1].Value }.Select(p => p + at.Groups[3].Value).FirstOrDefault(p => game.places.ContainsKey(Hash(p + ".image"))) ?? file : file;
            }

            static readonly string[] Main = { "diffuseMap", "albedoMap", "baseDiffuseTex", "diffuseTex", "logoDiffuseTex", "albedoTex", "baseAlbedoMap", "diffuse2Map", "diffuseAlphaMap", "TDiffuseSpecMap1", "albedoSamplerTex" };

            static Vector Offset(Material m, string kind)
            {
                double[] u = m.Value("u" + kind), v = m.Value("v" + kind);
                return new Vector(u == null ? 0 : u[0], v == null ? 0 : v[0]);
            }

            void Fill(Look look, Material m)
            {
                look.Second = m.Shader.Contains("vehicle_floating_decal") || m.Shader.Contains("char_logo");
                if (m.Shader.Contains("vehicle_paint_v2/")) look.Shift = Offset(m, "PaintOffset");   // both drivers' paint can be on one picture
                look.Extra = Extra.IsMatch(game.older ? m.Shader.Replace("_dirt_blend", "") : m.Shader) || m.Shader.Contains("wheel_blur");
                if (Regex.IsMatch(m.Shader, "logo|decal", RegexOptions.IgnoreCase)) look.Lift = .001;
                if (Regex.IsMatch(m.Shader, "vehicle_(paint_v2|carbon|steering)/", RegexOptions.IgnoreCase)) Logos(look, m);
                if (m.Shader.Contains("vehicle_carbon/"))
                {
                    look.Color = Color.FromRgb(0x24, 0x25, 0x27);   // the picture is only the weave
                    return;
                }
                if (m.Shader.Contains("lcd") || m.Shader.Contains("dial_ui")) { look.Color = Color.FromRgb(0x10, 0x12, 0x14); return; }
                if (m.Shader.Contains("char_visor"))
                {
                    look.Color = Color.FromArgb(225, 0x20, 0x24, 0x2A);
                    look.Transparent = true;
                    return;
                }
                if (Regex.IsMatch(m.Shader, "car_(exterior|interior)/.*(glass|windscreen)"))
                {
                    // Glass with its edges, stickers and coloured lights.
                    string sheet = m.Picture("diffuseAlphaMap");
                    var glass = sheet == null ? null : game.Texture(sheet, Largest);
                    if (glass != null)
                    {
                        bool light = m.Shader.Contains("light_glass");
                        var g = glass.Pixels;
                        for (int i = 0; i < g.Length; i += 4)
                        {
                            int most = Math.Max(g[i], Math.Max(g[i + 1], g[i + 2])), least = Math.Min(g[i], Math.Min(g[i + 1], g[i + 2]));
                            g[i + 3] = (byte)Math.Max(g[i + 3], light ? Math.Max(20, (most - least) * 9 / 10) : 40);
                        }
                        look.Transparent = true;
                        look.Image = Images.Make(glass.Width, glass.Height, g);
                        look.ImageName = Path.GetFileNameWithoutExtension(sheet);
                        return;
                    }
                }
                if (Regex.IsMatch(m.Shader, "glass|windscreen", RegexOptions.IgnoreCase))
                {
                    look.Color = Color.FromArgb(90, 0x9F, 0xB4, 0xBC);
                    look.Transparent = true;
                    return;
                }
                string file = Moved(m.Picture(Main));
                var image = file == null ? null : game.Texture(file, Largest);
                if (image == null) return;
                var tint = m.Value("diffuseTint");
                if (tint != null && tint.Length == 3 && tint.Any(v => Math.Abs(v - 1) > .02)) Tint(image, tint);
                string dye = m.Picture("tintColourTex");
                if (dye != null) Dye(image, dye);
                // A tyre's tread has a row for each thing it can have driven through; the first is clean.
                if (m.Shader.Contains("tyre_tread") && image.Height >= 64)
                    image = new Picture { Width = image.Width, Height = image.Height / 8, Pixels = image.Pixels.Take(image.Width * (image.Height / 8) * 4).ToArray() };
                bool see = Regex.IsMatch(m.Shader, "alpha|mask|decal|billboard|logo|hair|speedtree|foliage|cutout|transparent|netting|exterior_(aerial|grill)|rope", RegexOptions.IgnoreCase);
                var p = image.Pixels;
                bool clear = false;
                for (int i = 3; i < p.Length; i += 4) { if (!see) p[i] = 255; else if (p[i] < 250) clear = true; }
                look.Transparent = clear;
                look.Image = Images.Make(image.Width, image.Height, p);
                look.ImageName = Path.GetFileNameWithoutExtension(file);
            }

            // Hair is grey, with its colour in a picture of its own.
            void Dye(Picture image, string file)
            {
                Picture dye = null;
                try { dye = game.Texture(file, 256); }
                catch (Exception e) { if (!Damaged(e)) throw; }
                if (dye == null) return;
                double[] sum = new double[3];
                double total = 0;
                for (int i = 0; i < dye.Pixels.Length; i += 4)
                {
                    double w = dye.Pixels[i + 3];
                    total += w;
                    for (int k = 0; k < 3; k++) sum[k] += w * Light[dye.Pixels[i + 2 - k]];
                }
                if (total > 0) Tint(image, sum.Select(v => v / total).ToArray());
            }

            void Logos(Look look, Material m)
            {
                string file = m.Picture("logoMap");
                var image = file == null ? null : game.Texture(file, Largest);
                if (image == null || !Enumerable.Range(0, image.Width * image.Height).Any(i => image.Pixels[4 * i + 3] > 16)) return;
                look.Logos = image;
                if (file.Contains("/f2_")) look.LogoShift = Offset(m, "Offset");
                look.LogoImage = Images.Make(image.Width, image.Height, image.Pixels);
                look.LogoName = Path.GetFileNameWithoutExtension(file);
            }

            // From brightness to the values in a picture, and back.
            static readonly byte[] Curve = Enumerable.Range(0, 4097).Select(i => Clip(255 * (i < 13 ? i / 4096.0 * 12.92 : 1.055 * Math.Pow(i / 4096.0, 1 / 2.4) - .055))).ToArray();
            static readonly double[] Light = Enumerable.Range(0, 256).Select(i => i < 11 ? i / 255.0 / 12.92 : Math.Pow((i / 255.0 + .055) / 1.055, 2.4)).ToArray();
            static byte Clip(double v) { return v <= 0 ? (byte)0 : v >= 255 ? (byte)255 : (byte)(v + .5); }

            static void Tint(Picture image, double[] color)
            {
                for (int k = 0; k < 3; k++)
                {
                    var map = Light.Select(v => Curve[(int)(Math.Max(0, Math.Min(1, v * color[2 - k])) * 4096)]).ToArray();
                    for (int i = k; i < image.Pixels.Length; i += 4) image.Pixels[i] = map[image.Pixels[i]];
                }
            }
        }

        // ---- Pictures ----

        Picture Texture(string name, int limit)
        {
            var pieces = Open(name + ".image", PictureKind);
            if (pieces == null || pieces.Length < 2) return null;
            byte[] head = pieces[0], data = pieces[1];
            int kind = BitConverter.ToInt32(head, 8), width = BitConverter.ToInt32(head, 12), height = BitConverter.ToInt32(head, 16);
            string format = kind == 52 || kind == 54 ? "DXT1" : kind == 55 || kind == 57 ? "DXT5" : kind == 69 || kind == 70 ? "BC7" : kind == 63 ? "BC4U" : kind == 65 ? "BC5U" : null;
            if (format == null || width < 1 || height < 1 || width > 16384 || height > 16384) return null;
            Func<int, int, int> size = (w, h) => checked((w + 3) / 4 * ((h + 3) / 4) * (format == "DXT1" || format == "BC4U" ? 8 : 16));
            if (pieces.Length > 2 && older) LargerOlder(pieces[2], size, limit, ref width, ref height, ref data);
            else if (pieces.Length > 2)
            {
                try { Larger(pieces[2], size, limit, ref width, ref height, ref data); }
                catch (Exception e) { if (!Damaged(e) && !(e is IOException) && !(e is UnauthorizedAccessException)) throw; }   // the small version will do
            }
            if (data.Length < size(width, height)) throw new InvalidDataException();
            int start = 0;
            while (Math.Max(width, height) > limit && start + size(width, height) + size(Math.Max(1, width / 2), Math.Max(1, height / 2)) <= data.Length)
            {
                start += size(width, height);
                width = Math.Max(1, width / 2);
                height = Math.Max(1, height / 2);
            }
            var picture = new Picture { Width = width, Height = height, Pixels = new byte[width * height * 4] };
            if (format == "BC7") Bc7.Decode(data, start, width, height, picture.Pixels);
            else if (format == "BC4U" || format == "BC5U") Bc7.Grey(data, start, width, height, format == "BC4U" ? 8 : 16, false, picture.Pixels);
            else Dds.Blocks(data, start, width, height, format, picture.Pixels);
            while (Math.Max(picture.Width, picture.Height) > limit) picture = picture.Halve();
            return picture;
        }

        // The larger versions in the older form, which can be in two files: the largest ones can be in the second, and that can be missing.
        void LargerOlder(byte[] d, Func<int, int, int> size, int limit, ref int width, ref int height, ref byte[] data)
        {
            var all = new List<Tuple<string, Piece>>();
            try
            {
                for (int at = 0; ; at++)
                {
                    string file = Encoding.UTF8.GetString(d, at + 1, d[at]);
                    at += d[at] + 1;
                    int count = BitConverter.ToInt32(d, at);
                    if (count < 1 || count > 12 || file.Contains("..") || Path.IsPathRooted(file)) return;
                    for (int i = 0; i < count; i++)
                    {
                        int p = at + 4 + 25 * i;
                        all.Insert(i, Tuple.Create(Path.Combine(root, file.Replace('/', '\\')), new Piece { Packing = d[p], At = BitConverter.ToInt64(d, p + 1), Packed = BitConverter.ToInt64(d, p + 9), Size = BitConverter.ToInt64(d, p + 17) }));
                    }
                    at += 4 + 25 * count;
                    if (d[at] != 1 || all.Count > 12) break;
                }
            }
            catch (Exception e) { if (!Damaged(e)) throw; return; }
            for (int i = 0; i < all.Count; i++)
            {
                var piece = all[i].Item2;
                long w = (long)width << (all.Count - i), h = (long)height << (all.Count - i);
                if (Math.Max(w, h) > limit) continue;
                try
                {
                    if (piece.Size != size((int)w, (int)h) || piece.Packed < 0 || piece.Packed > piece.Size + 65536 || !File.Exists(all[i].Item1)) continue;
                    byte[] raw;
                    using (var stream = WarThunder.OpenShared(all[i].Item1))
                    {
                        if (piece.At < 0 || piece.At + piece.Packed > stream.Length) continue;
                        stream.Position = piece.At;
                        raw = WarThunder.ReadBytes(stream, (int)piece.Packed);
                    }
                    if (piece.Packing == 3)
                    {
                        var whole = new byte[piece.Size];
                        Battlefield.Lz4(raw, 0, raw.Length, whole);
                        raw = whole;
                    }
                    else if (raw.Length != piece.Size) continue;
                    data = raw;
                    width = (int)w;
                    height = (int)h;
                    return;
                }
                catch (Exception e) { if (!Damaged(e) && !(e is IOException) && !(e is UnauthorizedAccessException)) throw; }   // the next one, then
            }
        }

        // The larger versions, largest first.
        void Larger(byte[] d, Func<int, int, int> size, int limit, ref int width, ref int height, ref byte[] data)
        {
            string file = Encoding.UTF8.GetString(d, 1, d[0]);
            int at = d[0] + 2, count = BitConverter.ToInt32(d, at);
            if (count < 1 || count > 10 || file.Contains("..") || Path.IsPathRooted(file)) return;
            file = Path.Combine(root, file.Replace('/', '\\'));
            if (!File.Exists(file)) return;
            for (int i = 0; i < count; i++)
            {
                int p = at + 4 + 26 * i, w = checked(width << (count - i)), h = checked(height << (count - i)), packing = d[p + 1];
                long from = BitConverter.ToInt64(d, p + 2), packed = BitConverter.ToInt64(d, p + 10), whole = BitConverter.ToInt64(d, p + 18);
                if (Math.Max(w, h) > limit) continue;
                if (whole != size(w, h) || packed < 0 || packed > whole + 65536) throw new InvalidDataException();
                byte[] raw;
                using (var stream = WarThunder.OpenShared(file))
                {
                    if (from < 0 || from + packed > stream.Length) throw new InvalidDataException();
                    stream.Position = from;
                    raw = WarThunder.ReadBytes(stream, (int)packed);
                }
                if (packing == 3)
                {
                    data = new byte[whole];
                    Battlefield.Lz4(raw, 0, raw.Length, data);
                }
                else if (packed == whole) data = raw;
                else throw new InvalidDataException();
                width = w;
                height = h;
                return;
            }
        }
    }
}
