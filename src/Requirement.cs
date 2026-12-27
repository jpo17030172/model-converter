using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using Microsoft.Win32;

namespace ModelConverter
{
    public class Requirement
    {
        public string name { get; set; }
        public string why { get; set; }
        public string wingetId { get; set; }
        public string website { get; set; }
        public List<string> detect { get; set; }
        public string program { get; set; }   // its .exe, to find a copy installed somewhere unusual

        // Full path of the installed program, or null. Patterns may use %VARIABLES% and * in any folder name.
        // One inside a Steam library is looked for in every Steam library.
        public string Find() { return Search(detect, true) ?? FindRegistered(); }

        // Looks where Windows keeps track of programs: the installed apps list, registered apps, and PATH.
        string FindRegistered()
        {
            if (string.IsNullOrEmpty(program)) return null;
            var folders = new List<string>();
            string store = null;
            foreach (var hive in new[] { RegistryHive.LocalMachine, RegistryHive.CurrentUser })
                foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
                {
                    ReadKeys(hive, view, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall", (id, key) =>
                    {
                        string title = key.GetValue("DisplayName") as string ?? "";
                        if (title.StartsWith(name, StringComparison.OrdinalIgnoreCase)) folders.Add(key.GetValue("InstallLocation") as string);
                    });
                    ReadKeys(hive, view, @"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths", (id, key) =>
                    {
                        if (!id.StartsWith(Path.GetFileNameWithoutExtension(program), StringComparison.OrdinalIgnoreCase)) return;
                        string path = (key.GetValue("") as string ?? "").Trim('"');
                        if (path.IndexOf(@"\WindowsApps\", StringComparison.OrdinalIgnoreCase) >= 0)
                        {
                            // Windows won't let other programs start a Microsoft Store app's own .exe, only the launcher it registers.
                            string launcher = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"Microsoft\WindowsApps", id);
                            if (File.Exists(launcher)) store = launcher;
                            return;
                        }
                        try { folders.Add(Path.GetDirectoryName(path)); } catch (ArgumentException) { }
                    });
                }
            folders.AddRange((Environment.GetEnvironmentVariable("PATH") ?? "").Split(';'));
            foreach (var folder in folders)
            {
                if (string.IsNullOrWhiteSpace(folder)) continue;
                try
                {
                    string file = Path.Combine(folder.Trim().Trim('"'), program);
                    if (Path.IsPathRooted(file) && File.Exists(file)) return file;
                }
                catch (ArgumentException) { }   // not a real path
            }
            return store;
        }

        static void ReadKeys(RegistryHive hive, RegistryView view, string path, Action<string, RegistryKey> read)
        {
            try
            {
                using (var root = RegistryKey.OpenBaseKey(hive, view))
                using (var list = root.OpenSubKey(path))
                    foreach (var id in list == null ? new string[0] : list.GetSubKeyNames())
                        using (var key = list.OpenSubKey(id)) if (key != null) read(id, key);
            }
            catch (Exception e) { if (!(e is System.Security.SecurityException || e is UnauthorizedAccessException || e is IOException)) throw; }
        }

        public static string Search(List<string> patterns, bool file)
        {
            foreach (var pattern in (patterns ?? new List<string>()).Select(Environment.ExpandEnvironmentVariables).SelectMany(Steam.Everywhere))
            {
                var parts = pattern.Split('\\');
                IEnumerable<string> found = new[] { parts[0] + "\\" };
                for (int i = 1; i < parts.Length; i++)
                {
                    string part = parts[i];
                    bool last = file && i == parts.Length - 1;
                    found = found.SelectMany(dir => Matches(dir, part, last)).ToList();
                }
                var hit = found.OrderByDescending(p => p, StringComparer.OrdinalIgnoreCase).FirstOrDefault();
                if (hit != null) return hit;
            }
            return null;
        }

        static string[] Matches(string dir, string part, bool file)
        {
            try
            {
                if (!Directory.Exists(dir)) return new string[0];
                return file ? Directory.GetFiles(dir, part) : Directory.GetDirectories(dir, part);
            }
            catch (Exception) { return new string[0]; }
        }

        // Runs winget and returns its exit code. Blocks, so call it from a background thread.
        public int Install(string wingetPath, string logPath, Action<Process> started)
        {
            var info = new ProcessStartInfo
            {
                FileName = string.IsNullOrEmpty(wingetPath) ? "winget" : wingetPath,
                Arguments = "install --id \"" + wingetId + "\" --exact --source winget --silent --disable-interactivity"
                          + " --accept-package-agreements --accept-source-agreements",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };
            var output = new StringBuilder();
            using (var process = new Process { StartInfo = info })
            {
                DataReceivedEventHandler collect = (s, e) => { if (e.Data != null) lock (output) output.AppendLine(e.Data); };
                process.OutputDataReceived += collect;
                process.ErrorDataReceived += collect;
                process.Start();
                started(process);
                process.BeginOutputReadLine();
                process.BeginErrorReadLine();
                process.WaitForExit();
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(logPath));
                    lock (output) File.AppendAllText(logPath, DateTime.Now + "  " + name + "  exit " + process.ExitCode + "\r\n" + output + "\r\n");
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
                return process.ExitCode;
            }
        }
    }
}
