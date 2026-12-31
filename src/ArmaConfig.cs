using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Xml;

namespace ModelConverter
{
    // Arma 3's settings (config.bin). Every pack adds to one big tree of classes, where a class can build on another.
    class ArmaClass
    {
        public string Name, Base; public ArmaClass Outer;
        public readonly Dictionary<string, object> Values = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);   // text, a number, or a list of them
        public readonly Dictionary<string, ArmaClass> Classes = new Dictionary<string, ArmaClass>(StringComparer.OrdinalIgnoreCase);

        ArmaClass Parent()
        {
            if (string.IsNullOrEmpty(Base)) return null;
            for (var o = Outer; o != null; o = o.Outer)
            {
                ArmaClass found; if (o.Classes.TryGetValue(Base, out found) && found != this) return found;
                int depth = 0; for (var p = o.Parent(); p != null && depth < 40; p = p.Parent(), depth++) if (p.Classes.TryGetValue(Base, out found) && found != this) return found;
            }
            return null;
        }

        public object Get(string name)
        {
            object v; int depth = 0;
            for (var c = this; c != null && depth < 60; c = c.Parent(), depth++) if (c.Values.TryGetValue(name, out v)) return v;
            return null;
        }
        public ArmaClass Inner(string name)
        {
            ArmaClass v; int depth = 0;
            for (var c = this; c != null && depth < 60; c = c.Parent(), depth++) if (c.Classes.TryGetValue(name, out v)) return v;
            return null;
        }
        public bool Is(string name)
        {
            int depth = 0; for (var c = this; c != null && depth < 60; c = c.Parent(), depth++) if (string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }
        public string Text(string name) { var v = Get(name); return v as string ?? ""; }
        public double Number(string name) { var v = Get(name); double n; return v is double ? (double)v : v is string && double.TryParse((string)v, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out n) ? n : 0; }
        public string[] Words(string name) { var v = Get(name) as List<object>; return v == null ? new string[0] : v.Select(x => x as string ?? "").ToArray(); }

        // Adds what another pack says about the same class.
        public void Add(ArmaClass other)
        {
            if (!string.IsNullOrEmpty(other.Base)) Base = other.Base;
            foreach (var v in other.Values) Values[v.Key] = v.Value;
            foreach (var c in other.Classes)
            {
                ArmaClass mine; if (!Classes.TryGetValue(c.Key, out mine)) { c.Value.Outer = this; Classes[c.Key] = c.Value; } else mine.Add(c.Value);
            }
        }

        public static ArmaClass Read(byte[] d)
        {
            if (d.Length < 16 || d[0] != 0 || d[1] != 'r' || d[2] != 'a' || d[3] != 'P') return null;
            var top = new ArmaClass { Name = "" }; Body(new ArmaReader(d) { P = 16 }, top, 0); return top;
        }

        static int Small(ArmaReader r) { int v = 0, shift = 0; while (true) { int b = r.B(); v |= (b & 127) << shift; if (b < 128) return v; shift += 7; if (shift > 28) throw ArmaReader.Bad(); } }

        static object Value(ArmaReader r, int kind, int depth)
        {
            if (kind == 0 || kind == 4) return r.S(); if (kind == 1) return (double)r.F(); if (kind == 2) return (double)r.I();
            if (kind != 3 || depth > 20) throw ArmaReader.Bad();
            var list = new List<object>(); for (int n = Small(r); n > 0; n--) list.Add(Value(r, r.B(), depth + 1)); return list;
        }

        static void Body(ArmaReader r, ArmaClass c, int depth)
        {
            if (depth > 60) throw ArmaReader.Bad();
            c.Base = r.S(); var later = new List<KeyValuePair<ArmaClass, int>>();
            for (int n = Small(r); n > 0; n--)
            {
                int kind = r.B();
                if (kind == 0) { var k = new ArmaClass { Name = r.S(), Outer = c }; int at = r.I(); if (at < 16) throw ArmaReader.Bad(); later.Add(new KeyValuePair<ArmaClass, int>(k, at)); c.Classes[k.Name] = k; }
                else if (kind == 1) { int sub = r.B(); string name = r.S(); c.Values[name] = Value(r, sub, 0); }
                else if (kind == 2) { string name = r.S(); c.Values[name] = Value(r, 3, 0); }
                else if (kind == 3 || kind == 4) r.S();
                else if (kind == 5) { r.I(); string name = r.S(); var v = Value(r, 3, 0); if (!c.Values.ContainsKey(name)) c.Values[name] = v; }
                else throw ArmaReader.Bad();
            }
            foreach (var k in later) { r.P = k.Value; Body(r, k.Key, depth + 1); }
        }

        // The English words of a stringtable.xml.
        public static void English(byte[] d, Dictionary<string, string> words)
        {
            var found = new Dictionary<string, string>();
            try
            {
                using (var x = XmlReader.Create(new MemoryStream(d), new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore, IgnoreComments = true, IgnoreWhitespace = true, CheckCharacters = false }))
                {
                    string key = null, original = null; bool more = x.Read();
                    while (more)
                    {
                        if (x.NodeType == XmlNodeType.Element && x.Name == "Key") { key = x.GetAttribute("ID"); original = null; }
                        else if (x.NodeType == XmlNodeType.Element && key != null && (x.Name == "Original" || x.Name == "English"))
                        {
                            bool best = x.Name == "English"; string text = x.ReadElementContentAsString();
                            if (best || original == null) found[key.ToLowerInvariant()] = original = text;
                            if (best) key = null;
                            continue;   // the reader has moved on already
                        }
                        more = x.Read();
                    }
                }
            }
            catch (XmlException) { }
            lock (words) foreach (var f in found) words[f.Key] = f.Value;
        }
    }
}
