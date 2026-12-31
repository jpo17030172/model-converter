using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace ModelConverter
{
    // The files of World of Tanks: .pkg packages (plain, uncompressed .zip files), settings in BigWorld's packed XML, and the translated names (.mo).
    partial class WorldOfTanks
    {
        class Place { public string Package; public long At; public int Size; }

        readonly Dictionary<string, Place> files = new Dictionary<string, Place>(StringComparer.OrdinalIgnoreCase);
        string texts;   // the folder with the translated names

        static ModelException Bad() { return new ModelException("This model's file is damaged, or is a kind that Model Converter doesn't know."); }

        static bool Damaged(Exception e)
        {
            return e is ModelException || e is IOException || e is InvalidDataException || e is ArgumentException || e is IndexOutOfRangeException || e is OverflowException
                || e is FormatException || e is NullReferenceException || e is InvalidOperationException || e is KeyNotFoundException || e is NotSupportedException;
        }

        static bool Useful(string path)
        {
            if (path.StartsWith("gui/", StringComparison.OrdinalIgnoreCase) || path.StartsWith("spaces/", StringComparison.OrdinalIgnoreCase)) return false;
            switch (System.IO.Path.GetExtension(path).ToLowerInvariant())
            {
                case ".visual_processed": case ".primitives_processed": case ".dds": case ".png": case ".srt": return path.IndexOf("/lod", StringComparison.OrdinalIgnoreCase) < 0 || path.IndexOf("/lod0/", StringComparison.OrdinalIgnoreCase) >= 0;   // the coarser copies are for far away
                case ".xml": return path.IndexOf("item_defs/", StringComparison.OrdinalIgnoreCase) >= 0;
                default: return false;
            }
        }

        // The game itself may be a folder or two further down: Steam puts it in "eu", for example.
        static string Home(string root)
        {
            var look = new List<string> { root.TrimEnd('\\') };
            for (int depth = 0; depth < 3; depth++)
            {
                foreach (var f in look) if (Directory.Exists(f + @"\res\packages") && Directory.EnumerateFiles(f + @"\res\packages", "*.pkg").Any()) return f;
                var next = new List<string>();
                foreach (var f in look) try { next.AddRange(Directory.GetDirectories(f)); } catch (UnauthorizedAccessException) { } catch (IOException) { }
                look = next;
            }
            return null;
        }

        void Open(string home, CancellationToken cancel)
        {
            texts = home + @"\res\text\lc_messages\";
            var packages = Directory.GetFiles(home + @"\res\packages", "*.pkg").OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToArray();
            var lists = new List<KeyValuePair<string, Place>>[packages.Length];
            Parallel.For(0, packages.Length, new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = cancel }, i =>
            {
                try { lists[i] = List(packages[i]); } catch (Exception e) { if (!Damaged(e) && !(e is UnauthorizedAccessException)) throw; }
            });
            foreach (var l in lists) if (l != null) foreach (var x in l) files[x.Key] = x.Value;
        }

        static FileStream Share(string file) { return new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16); }

        static byte[] Take(Stream s, long at, long size)
        {
            if (at < 0 || size < 0 || at + size > s.Length || size > int.MaxValue) throw new InvalidDataException();
            s.Position = at; var d = new byte[size]; int n = 0;
            while (n < size) { int k = s.Read(d, n, (int)size - n); if (k <= 0) throw new InvalidDataException(); n += k; }
            return d;
        }

        // The table of contents at the end of a .zip file.
        static List<KeyValuePair<string, Place>> List(string package)
        {
            var found = new List<KeyValuePair<string, Place>>();
            using (var s = Share(package))
            {
                int tail = (int)Math.Min(s.Length, 66000); var d = Take(s, s.Length - tail, tail); int p = tail - 22;
                while (p >= 0 && BitConverter.ToUInt32(d, p) != 0x06054B50) p--;
                if (p < 0) return found;
                long size = BitConverter.ToUInt32(d, p + 12), at = BitConverter.ToUInt32(d, p + 16);
                if (p >= 20 && BitConverter.ToUInt32(d, p - 20) == 0x07064B50 && (at == 0xFFFFFFFF || size == 0xFFFFFFFF || BitConverter.ToUInt16(d, p + 10) == 0xFFFF))
                {
                    var big = Take(s, BitConverter.ToInt64(d, p - 12), 56); size = BitConverter.ToInt64(big, 40); at = BitConverter.ToInt64(big, 48);
                }
                d = Take(s, at, size);
                for (p = 0; p + 46 <= d.Length && BitConverter.ToUInt32(d, p) == 0x02014B50;)
                {
                    int n = BitConverter.ToUInt16(d, p + 28), extra = BitConverter.ToUInt16(d, p + 30), note = BitConverter.ToUInt16(d, p + 32); if (p + 46 + n > d.Length) break;
                    long packed = BitConverter.ToUInt32(d, p + 20), full = BitConverter.ToUInt32(d, p + 24), start = BitConverter.ToUInt32(d, p + 42);
                    string name = Encoding.UTF8.GetString(d, p + 46, n);
                    if (full > 0 && packed == full && full < int.MaxValue && start != 0xFFFFFFFF && BitConverter.ToUInt16(d, p + 10) == 0 && (d[p + 8] & 1) == 0 && Useful(name))
                        found.Add(new KeyValuePair<string, Place>(name, new Place { Package = package, At = start, Size = (int)full }));
                    p += 46 + n + extra + note;
                }
            }
            return found;
        }

        byte[] Read(string path)
        {
            Place x; if (!files.TryGetValue(path, out x)) return null;
            using (var s = Share(x.Package))
            {
                var h = Take(s, x.At, 30); if (BitConverter.ToUInt32(h, 0) != 0x04034B50) throw new InvalidDataException();
                return Take(s, x.At + 30 + BitConverter.ToUInt16(h, 26) + BitConverter.ToUInt16(h, 28), x.Size);
            }
        }

        // ---- Packed XML ----

        class Node
        {
            public string Name = ""; public string Text = ""; public double[] Numbers; public readonly List<Node> Kids = new List<Node>();
            public Node this[string name] { get { return Kids.FirstOrDefault(k => k.Name == name); } }
            public string Get(string name) { var k = this[name]; return k == null ? "" : k.Text; }
            public Node Down(params string[] path) { var n = this; foreach (var p in path) { if (n == null) return null; n = n[p]; } return n; }

            public double[] Row()
            {
                if (Numbers != null) return Numbers;
                var row = new List<double>(); double v;
                foreach (var t in Text.Split(new[] { ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)) if (double.TryParse(t, NumberStyles.Float, CultureInfo.InvariantCulture, out v)) row.Add(v);
                return row.ToArray();
            }
        }

        Node Xml(string path) { var d = Read(path); return d == null ? null : Xml(d); }

        static Node Xml(byte[] d)
        {
            if (d.Length < 12 || BitConverter.ToUInt32(d, 0) != 0x62A14E45) throw Bad();
            int p = 5; var names = new List<string>();
            while (d[p] != 0) { int e = Array.IndexOf(d, (byte)0, p); if (e < 0) throw Bad(); names.Add(Encoding.UTF8.GetString(d, p, e - p)); p = e + 1; }
            var top = new Node(); Element(d, p + 1, d.Length, names, top, 0); return top;
        }

        static void Element(byte[] d, int at, int end, List<string> names, Node node, int depth)
        {
            if (depth > 60 || at + 6 > end) throw Bad();
            int count = BitConverter.ToUInt16(d, at), own = BitConverter.ToInt32(d, at + 2), data = at + 6 + 6 * count, from = own & 0xFFFFFFF; if (data + from > end) throw Bad();
            Value(d, data, data + from, own >> 28 & 15, names, node, depth);
            for (int i = 0; i < count; i++)
            {
                int q = at + 6 + 6 * i, name = BitConverter.ToUInt16(d, q), what = BitConverter.ToInt32(d, q + 2), to = what & 0xFFFFFFF; if (to < from || data + to > end || name >= names.Count) throw Bad();
                var kid = new Node { Name = names[name] }; Value(d, data + from, data + to, what >> 28 & 15, names, kid, depth + 1); node.Kids.Add(kid); from = to;
            }
        }

        static void Value(byte[] d, int at, int end, int kind, List<string> names, Node node, int depth)
        {
            int n = end - at;
            switch (kind)
            {
                case 0: if (n > 0) Element(d, at, end, names, node, depth); break;
                case 1: node.Text = Encoding.UTF8.GetString(d, at, n); break;
                case 2:
                    long v = n == 0 ? 0 : n == 1 ? (sbyte)d[at] : n == 2 ? BitConverter.ToInt16(d, at) : n == 4 ? BitConverter.ToInt32(d, at) : n == 8 ? BitConverter.ToInt64(d, at) : 0;
                    node.Text = v.ToString(CultureInfo.InvariantCulture); node.Numbers = new double[] { v }; break;
                case 3:
                    node.Numbers = new double[n / 4]; for (int i = 0; i < n / 4; i++) node.Numbers[i] = BitConverter.ToSingle(d, at + 4 * i);
                    node.Text = string.Join(" ", node.Numbers.Select(x => x.ToString("0.######", CultureInfo.InvariantCulture))); break;
                case 4: node.Text = n > 0 ? "true" : "false"; break;
                case 5: node.Text = Convert.ToBase64String(d, at, n); break;   // words that happen to look like base 64 are stored this way
                default: throw Bad();
            }
        }

        // ---- Names ----

        readonly Dictionary<string, Dictionary<string, string>> books = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);

        // "#germany_vehicles:G04_PzVI_Tiger_I" is the text G04_PzVI_Tiger_I in germany_vehicles.mo. Null if there is none.
        string Say(string key)
        {
            int cut = key.IndexOf(':'); if (!key.StartsWith("#") || cut < 0) return key == "" ? null : key;
            string book = key.Substring(1, cut - 1), text; Dictionary<string, string> words;
            lock (books)
                if (!books.TryGetValue(book, out words))
                {
                    words = new Dictionary<string, string>();
                    try { if (book.IndexOfAny(System.IO.Path.GetInvalidFileNameChars()) < 0 && File.Exists(texts + book + ".mo")) words = Book(File.ReadAllBytes(texts + book + ".mo")); }
                    catch (Exception e) { if (!Damaged(e) && !(e is UnauthorizedAccessException)) throw; }
                    books[book] = words;
                }
            if (!words.TryGetValue(key.Substring(cut + 1), out text)) return null;
            text = string.Join(" ", text.Split(new[] { ' ', '\r', '\n', '\t', '\u00A0' }, StringSplitOptions.RemoveEmptyEntries)); return text == "" || text == "?empty?" ? null : text;
        }

        static Dictionary<string, string> Book(byte[] d)
        {
            var words = new Dictionary<string, string>(); if (BitConverter.ToUInt32(d, 0) != 0x950412DE) return words;
            int count = BitConverter.ToInt32(d, 8), a = BitConverter.ToInt32(d, 12), b = BitConverter.ToInt32(d, 16);
            for (int i = 0; i < count; i++)
                words[Encoding.UTF8.GetString(d, BitConverter.ToInt32(d, a + 8 * i + 4), BitConverter.ToInt32(d, a + 8 * i))] = Encoding.UTF8.GetString(d, BitConverter.ToInt32(d, b + 8 * i + 4), BitConverter.ToInt32(d, b + 8 * i));
            return words;
        }
    }
}
