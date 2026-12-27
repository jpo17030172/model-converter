using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace ModelConverter
{
    // The folders Steam installs games in, on any drive.
    public static class Steam
    {
        const string Common = @"\steamapps\common\";

        public static List<string> Libraries()
        {
            var found = new List<string>();
            try
            {
                using (var key = Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam"))
                {
                    string home = key == null ? null : key.GetValue("SteamPath") as string;
                    if (home == null) return found;
                    found.Add(Path.GetFullPath(home));
                    foreach (Match m in Regex.Matches(File.ReadAllText(Path.Combine(home, @"steamapps\libraryfolders.vdf")), "\"path\"\\s+\"([^\"]+)\""))
                        found.Add(Path.GetFullPath(m.Groups[1].Value.Replace(@"\\", @"\")));
                }
            }
            catch (Exception) { }   // no Steam, or its list can't be read
            return found.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        }

        // A path in one Steam library, followed by the same path in the others.
        public static IEnumerable<string> Everywhere(string path)
        {
            yield return path;
            int at = path.IndexOf(Common, StringComparison.OrdinalIgnoreCase);
            if (at < 0) yield break;
            foreach (var library in Libraries()) yield return library.TrimEnd('\\') + path.Substring(at);
        }

        public static IEnumerable<string> Games()
        {
            return Libraries().Select(l => l.TrimEnd('\\') + Common).Where(Directory.Exists).SelectMany(Folders);
        }

        public static string[] Folders(string path)
        {
            try { return Directory.GetDirectories(path); } catch (Exception) { return new string[0]; }
        }
    }

    // Oodle is a commercial compressor that can't be shipped with this app. Many games include a copy, so one of those is used.
    public static class Oodle
    {
        [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern IntPtr LoadLibraryEx(string file, IntPtr reserved, uint flags);
        [DllImport("kernel32", CharSet = CharSet.Ansi)]
        static extern IntPtr GetProcAddress(IntPtr module, string name);

        delegate IntPtr Decompress(byte[] from, IntPtr fromSize, byte[] to, IntPtr toSize, int fuzzSafe, int checkCrc, int verbosity,
            IntPtr window, IntPtr windowSize, IntPtr callback, IntPtr callbackData, IntPtr memory, IntPtr memorySize, int threadPhase);

        static readonly object Gate = new object();
        static Decompress decompress;
        public static string Library { get; private set; }
        public static string Beside;   // the folder of the game being read

        public static byte[] Unpack(byte[] data, int start, int count, int size)
        {
            Load();
            if (size < 0 || size > 1 << 30) throw new InvalidDataException("The compressed data is damaged.");
            var from = new byte[count];
            Buffer.BlockCopy(data, start, from, 0, count);
            var to = new byte[size + 64];   // some versions write a little past the end
            long made = decompress(from, (IntPtr)count, to, (IntPtr)size, 1, 0, 0, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 3).ToInt64();
            if (made != size) throw new InvalidDataException("The compressed data is damaged.");
            Array.Resize(ref to, size);
            return to;
        }

        // The same, between buffers that are used again and again. "to" is made bigger if it has to be.
        public static void Unpack(byte[] from, int count, ref byte[] to, int size)
        {
            Load();
            if (size < 0 || size > 1 << 30) throw new InvalidDataException("The compressed data is damaged.");
            if (to.Length < size + 64) to = new byte[size + size / 2 + 64];
            if (decompress(from, (IntPtr)count, to, (IntPtr)size, 1, 0, 0, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 3).ToInt64() != size)
                throw new InvalidDataException("The compressed data is damaged.");
        }

        static void Load()
        {
            lock (Gate)
            {
                if (decompress != null) return;
                foreach (var file in Candidates())
                {
                    IntPtr module = LoadLibraryEx(file, IntPtr.Zero, 0x100 | 0x800);   // only this folder and Windows' own, for anything it needs
                    IntPtr address = module == IntPtr.Zero ? IntPtr.Zero : GetProcAddress(module, "OodleLZ_Decompress");
                    if (address == IntPtr.Zero) continue;   // made for another kind of processor
                    decompress = (Decompress)Marshal.GetDelegateForFunctionPointer(address, typeof(Decompress));
                    Library = file;
                    return;
                }
            }
            throw new ModelException("This game packs its models with Oodle, and no copy of it was found on this PC.\n\n"
                + "Many other games include one: a file named like oo2core_8_win64.dll. Copy it into this folder, then try again:\n" + AppDomain.CurrentDomain.BaseDirectory);
        }

        // Beside this app first, then in the game itself, then in other installed Steam games, newest version first.
        static IEnumerable<string> Candidates()
        {
            var version = new Regex(@"^oo2(?:core|ext)_(\d+)_win64\.dll$", RegexOptions.IgnoreCase);
            Func<IEnumerable<string>, IEnumerable<string>> inside = folders => folders
                .SelectMany(f => { try { return Directory.GetFiles(f, "oo2*_win64.dll"); } catch (Exception) { return new string[0]; } })
                .Where(f => version.IsMatch(Path.GetFileName(f)))
                .OrderByDescending(f => int.Parse(version.Match(Path.GetFileName(f)).Groups[1].Value));
            foreach (var file in inside(new[] { AppDomain.CurrentDomain.BaseDirectory })) yield return file;
            if (Beside != null) foreach (var file in inside(new[] { Beside })) yield return file;
            var games = Steam.Games().ToList();
            foreach (var file in inside(games)) yield return file;
            var deeper = games.SelectMany(Steam.Folders).ToList();
            foreach (var file in inside(deeper.Concat(deeper.SelectMany(Steam.Folders)))) yield return file;
        }
    }
}
