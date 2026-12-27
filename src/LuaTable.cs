using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;

namespace ModelConverter
{
    // Reads the table a Lua file returns, without running any of it. Anything that would need running is left out.
    public class LuaTable
    {
        public readonly Dictionary<string, object> Named = new Dictionary<string, object>();
        public readonly List<object> Items = new List<object>();   // text, double, bool, LuaTable or null

        public LuaTable Table(string name) { return Value(name) as LuaTable; }
        public string Text(string name) { return Value(name) as string; }
        public double Number(string name, double otherwise) { var v = Value(name); return v is double ? (double)v : otherwise; }
        public bool Flag(string name) { var v = Value(name); return v is bool && (bool)v; }
        object Value(string name) { object v; return Named.TryGetValue(name, out v) ? v : null; }
        public IEnumerable<LuaTable> Tables { get { return Items.OfType<LuaTable>(); } }
        public double[] Numbers { get { return Items.OfType<double>().ToArray(); } }

        // The table given back by "function data() return { ... } end".
        public static LuaTable Read(string text)
        {
            int at = text.IndexOf("function data", StringComparison.Ordinal);
            at = at < 0 ? -1 : text.IndexOf("return", at, StringComparison.Ordinal);
            if (at < 0) throw new InvalidDataException();
            var table = new Parser(text, at + 6).Value() as LuaTable;
            if (table == null) throw new InvalidDataException();
            return table;
        }

        class Parser
        {
            readonly string s;
            int at, depth;
            // The current word: its kind is a letter for name, text, number and end; otherwise the sign itself.
            char kind;
            string word;
            double number;

            public Parser(string text, int start) { s = text; at = start; Next(); }

            void Next()
            {
                while (at < s.Length)
                {
                    if (char.IsWhiteSpace(s[at])) { at++; continue; }
                    if (s[at] != '-' || at + 1 >= s.Length || s[at + 1] != '-') break;
                    bool block = string.CompareOrdinal(s, at, "--[[", 0, 4) == 0;
                    int end = s.IndexOf(block ? "]]" : "\n", at, StringComparison.Ordinal);
                    at = end < 0 ? s.Length : end + (block ? 2 : 1);
                }
                if (at >= s.Length) { kind = 'e'; return; }
                char c = s[at];
                int from = at;
                if (c == '"' || c == '\'')
                {
                    for (at++; at < s.Length && s[at] != c; at++) if (s[at] == '\\') at++;
                    if (at >= s.Length) throw new InvalidDataException();
                    word = s.Substring(from + 1, at - from - 1);
                    at++;
                    kind = 't';
                }
                else if (char.IsDigit(c) || ((c == '-' || c == '.') && at + 1 < s.Length && (char.IsDigit(s[at + 1]) || (c == '-' && s[at + 1] == '.'))))
                {
                    at++;
                    while (at < s.Length && (char.IsLetterOrDigit(s[at]) || s[at] == '.' || ((s[at] == '-' || s[at] == '+') && (s[at - 1] == 'e' || s[at - 1] == 'E')))) at++;
                    double.TryParse(s.Substring(from, at - from), NumberStyles.Float, CultureInfo.InvariantCulture, out number);
                    kind = 'd';
                }
                else if (char.IsLetter(c) || c == '_')
                {
                    while (at < s.Length && (char.IsLetterOrDigit(s[at]) || s[at] == '_')) at++;
                    word = s.Substring(from, at - from);
                    kind = 'w';
                }
                else { at++; kind = c; }
            }

            bool AtEnd { get { return kind == ',' || kind == ';' || kind == '}' || kind == 'e' || (kind == 'w' && word == "end"); } }

            public object Value()
            {
                object value = null;
                if (kind == '{') value = Table();
                else if (kind == 't') { value = word; Next(); }
                else if (kind == 'd') { value = number; Next(); }
                else if (kind == 'w' && (word == "true" || word == "false")) { value = word == "true"; Next(); }
                if (AtEnd && value != null) return value;
                // A sum, a function call and so on: skip to the end of it.
                for (int open = 0; kind != 'e'; Next())
                {
                    if (open == 0 && (kind == ',' || kind == ';' || kind == '}')) break;
                    if (kind == '{' || kind == '(' || kind == '[' || (kind == 'w' && (word == "function" || word == "if" || word == "do"))) open++;
                    else if (kind == '}' || kind == ')' || kind == ']' || (kind == 'w' && word == "end")) { if (open == 0) break; open--; }
                }
                return null;
            }

            LuaTable Table()
            {
                if (++depth > 200) throw new InvalidDataException();
                var table = new LuaTable();
                Next();
                while (kind != '}')
                {
                    if (kind == 'e') throw new InvalidDataException();
                    int back = at;
                    if (kind == 'w')
                    {
                        string name = word;
                        Next();
                        if (kind == '=' && at < s.Length && s[at] != '=') { Next(); table.Named[name] = Value(); }
                        else { at = back; kind = 'w'; word = name; table.Items.Add(Value()); }
                    }
                    else if (kind == '[')
                    {
                        Next();
                        string name = kind == 't' ? word : kind == 'd' ? number.ToString(CultureInfo.InvariantCulture) : null;
                        while (kind != ']' && kind != 'e') Next();
                        Next();
                        if (kind != '=') throw new InvalidDataException();
                        Next();
                        var value = Value();
                        if (name != null) table.Named[name] = value;
                    }
                    else table.Items.Add(Value());
                    if (kind == ',' || kind == ';') Next();
                    else if (kind != '}') throw new InvalidDataException();
                }
                Next();
                depth--;
                return table;
            }
        }
    }
}
