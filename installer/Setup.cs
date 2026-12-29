using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Markup;
using Microsoft.Win32;

[assembly: AssemblyTitle("Model Converter Setup")]
[assembly: AssemblyProduct("Model Converter")]
[assembly: AssemblyVersion("1.2.0.0")]

namespace ModelConverter
{
    // Installs Model Converter for the current user. The same code, built without the app packed inside it, is the uninstaller.
    // Options for testing: --folder, --desktop and --menu <folder>, --key <name>, --data <folder>, and --quiet to show no window.
    public class Setup
    {
        const string Name = "Model Converter", Program = "ModelConverter.exe", Uninstaller = "Uninstall.exe", ListName = "installed-files.txt";
        const string Uninstalls = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\";

        static string[] options;
        string folder;
        readonly string desktop, menu, key, data;
        Window window;
        bool done, busy;

        [STAThread]
        public static int Main(string[] args)
        {
            options = args;
            bool installing = Assembly.GetExecutingAssembly().GetManifestResourceNames().Contains("app.zip");
            string home = AppDomain.CurrentDomain.BaseDirectory.TrimEnd('\\');
            if (!installing && Option("--from") == null)
            {
                // A program can't delete itself, so a copy in the temporary folder does the work.
                string copy = Path.Combine(Path.GetTempPath(), "ModelConverter-uninstall-" + Guid.NewGuid().ToString("N") + ".exe");
                File.Copy(Assembly.GetExecutingAssembly().Location, copy);
                Process.Start(new ProcessStartInfo(copy, string.Join(" ", args.Concat(new[] { "--from", home }).Select(Quoted))) { UseShellExecute = false });   // not waited for: this file has to be closed to be removed
                return 0;
            }
            var setup = new Setup(installing);
            int result = 0;
            if (args.Contains("--quiet"))
            {
                try { if (installing) setup.Install(true); else setup.Uninstall(); }
                catch (Exception e) { Console.Error.WriteLine(e.Message); result = 1; }
            }
            else setup.Show(installing);
            if (!installing)   // the temporary copy removes itself once it has closed
                Process.Start(new ProcessStartInfo("cmd.exe", "/c ping -n 3 127.0.0.1 >nul & del \"" + Assembly.GetExecutingAssembly().Location + "\"") { CreateNoWindow = true, UseShellExecute = false });
            return result;
        }

        static string Quoted(string text) { return "\"" + text + "\""; }

        static string Option(string name)
        {
            int i = Array.IndexOf(options, name);
            return i >= 0 && i + 1 < options.Length ? options[i + 1] : null;
        }

        Setup(bool installing)
        {
            string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            key = Option("--key") ?? "ModelConverter";
            desktop = Option("--desktop") ?? Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            menu = Option("--menu") ?? Environment.GetFolderPath(Environment.SpecialFolder.Programs);
            data = Option("--data") ?? Path.Combine(local, "ModelConverter");
            folder = installing ? Option("--folder") ?? Before() ?? Path.Combine(local, "Programs", Name) : Option("--from");
        }

        // Where it was installed last time, so a newer version replaces it.
        string Before()
        {
            using (var entry = Registry.CurrentUser.OpenSubKey(Uninstalls + key))
            {
                var path = entry == null ? null : entry.GetValue("InstallLocation") as string;
                return path != null && File.Exists(Path.Combine(path, ListName)) ? path : null;
            }
        }

        // ---- Installing ----

        void Install(bool onDesktop)
        {
            Directory.CreateDirectory(folder);
            CheckClosed();
            var files = new List<string>();
            using (var packed = Assembly.GetExecutingAssembly().GetManifestResourceStream("app.zip"))
            using (var zip = new ZipArchive(packed))
                foreach (var entry in zip.Entries)
                {
                    string target = Path.Combine(folder, entry.FullName.Replace('/', '\\'));
                    Directory.CreateDirectory(Path.GetDirectoryName(target));
                    using (var from = entry.Open())
                    using (var to = File.Create(target)) from.CopyTo(to);
                    files.Add(entry.FullName.Replace('/', '\\'));
                }
            File.WriteAllLines(Path.Combine(folder, ListName), files);

            string program = Path.Combine(folder, Program), uninstaller = Path.Combine(folder, Uninstaller);
            Shortcut(menu, program);
            if (onDesktop) Shortcut(desktop, program);
            using (var entry = Registry.CurrentUser.CreateSubKey(Uninstalls + key))
            {
                entry.SetValue("DisplayName", Name);
                entry.SetValue("DisplayVersion", "1.2");
                entry.SetValue("DisplayIcon", program);
                entry.SetValue("InstallLocation", folder);
                entry.SetValue("UninstallString", Quoted(uninstaller));
                entry.SetValue("NoModify", 1);
                entry.SetValue("NoRepair", 1);
                entry.SetValue("EstimatedSize", (int)(files.Sum(f => new FileInfo(Path.Combine(folder, f)).Length) / 1024));
            }
        }

        // A program that's running can't be replaced or removed.
        void CheckClosed()
        {
            string program = Path.Combine(folder, Program);
            if (!File.Exists(program)) return;
            try { using (File.Open(program, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { } }
            catch (IOException) { throw new IOException(Name + " is open. Close it, then try again."); }
        }

        static string LinkIn(string place) { return Path.Combine(place, Name + ".lnk"); }

        static void Shortcut(string place, string program)
        {
            Directory.CreateDirectory(place);
            dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell"));
            dynamic link = shell.CreateShortcut(LinkIn(place));
            link.TargetPath = program;
            link.WorkingDirectory = Path.GetDirectoryName(program);
            link.Description = "Convert 3D models from games";
            link.Save();
        }

        // ---- Uninstalling ----

        // Removes only what was installed. Anything else in the folder stays.
        void Uninstall()
        {
            string list = Path.Combine(folder, ListName), inside = Path.GetFullPath(folder).TrimEnd('\\') + "\\";
            if (!File.Exists(list)) throw new IOException(Name + " isn't installed in " + folder + ".");
            CheckClosed();
            var places = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var file in File.ReadAllLines(list).Where(f => f != ""))
            {
                string path = Path.GetFullPath(Path.Combine(folder, file));
                if (!path.StartsWith(inside, StringComparison.OrdinalIgnoreCase)) continue;
                Delete(path);
                places.Add(Path.GetDirectoryName(path));
            }
            Delete(list);
            foreach (var place in places.OrderByDescending(p => p.Length)) RemoveIfEmpty(place);
            RemoveIfEmpty(folder);
            foreach (var place in new[] { menu, desktop }) if (LinksHere(place, inside)) Delete(LinkIn(place));
            foreach (var file in new[] { "state.json", "install.log" }) Delete(Path.Combine(data, file));
            RemoveIfEmpty(data);
            Registry.CurrentUser.DeleteSubKeyTree(Uninstalls + key, false);
        }

        static bool LinksHere(string place, string inside)
        {
            if (!File.Exists(LinkIn(place))) return false;
            dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell"));
            string target = shell.CreateShortcut(LinkIn(place)).TargetPath;
            return target.StartsWith(inside, StringComparison.OrdinalIgnoreCase);
        }

        static void Delete(string file)
        {
            for (int tries = 0; ; tries++)
                try { if (File.Exists(file)) File.Delete(file); return; }
                catch (UnauthorizedAccessException) { if (tries == 20) throw; System.Threading.Thread.Sleep(150); }   // the uninstaller itself may still be closing
                catch (IOException) { if (tries == 20) throw; System.Threading.Thread.Sleep(150); }
        }

        static void RemoveIfEmpty(string place)
        {
            if (Directory.Exists(place) && !Directory.EnumerateFileSystemEntries(place).Any()) Directory.Delete(place);
        }

        // ---- Window ----

        T Get<T>(string name) where T : class { return (T)window.FindName(name); }

        static object LoadXaml(string name)
        {
            using (var xaml = Assembly.GetExecutingAssembly().GetManifestResourceStream(name)) return XamlReader.Load(xaml);
        }

        void Say(string heading, string message)
        {
            Get<TextBlock>("Heading").Text = heading;
            Get<TextBlock>("Message").Text = message;
        }

        void Show(bool installing)
        {
            var application = new Application { Resources = (ResourceDictionary)LoadXaml("Styles.xaml") };
            window = (Window)LoadXaml("Setup.xaml");
            var main = Get<Button>("MainButton");
            var close = Get<Button>("CloseButton");
            window.Title = installing ? Name + " Setup" : "Uninstall " + Name;
            window.Closing += (s, e) => e.Cancel = busy;
            close.Click += (s, e) => window.Close();
            if (installing) Say("Install " + Name, "It turns 3D models from your games into OBJ and Blender files.");
            else Say("Uninstall " + Name + "?", "This removes the app, its shortcuts and its settings. Models you exported are kept.");
            main.Content = installing ? "Install" : "Uninstall";
            Get<UIElement>("Options").Visibility = installing ? Visibility.Visible : Visibility.Collapsed;
            ShowFolder();
            Get<Button>("ChangeButton").Click += (s, e) =>
            {
                string chosen = FolderPicker.Show(new WindowInteropHelper(window).Handle, "Choose where to install " + Name, Path.GetDirectoryName(folder));
                if (chosen == null) return;
                // Always a folder of its own.
                folder = string.Equals(Path.GetFileName(chosen), Name, StringComparison.OrdinalIgnoreCase) ? chosen : Path.Combine(chosen, Name);
                ShowFolder();
            };
            main.Click += async (s, e) =>
            {
                if (done)
                {
                    Process.Start(new ProcessStartInfo(Path.Combine(folder, Program)) { WorkingDirectory = folder });
                    window.Close();
                    return;
                }
                bool onDesktop = Get<CheckBox>("DesktopBox").IsChecked == true;
                string problem = null;
                busy = true;
                main.IsEnabled = close.IsEnabled = Get<UIElement>("Options").IsEnabled = false;
                main.Content = installing ? "Installing…" : "Removing…";
                try { await Task.Run(() => { if (installing) Install(onDesktop); else Uninstall(); }); }
                catch (Exception x) { problem = x is UnauthorizedAccessException ? "Windows doesn't allow changes in that folder. Choose a different one." : x.Message; }
                busy = false;
                main.IsEnabled = close.IsEnabled = Get<UIElement>("Options").IsEnabled = true;
                if (problem != null)
                {
                    Say(installing ? "It couldn't be installed" : "It couldn't be uninstalled", problem);
                    main.Content = "Try again";
                    return;
                }
                close.Content = "Close";
                Get<UIElement>("Options").Visibility = Visibility.Collapsed;
                if (installing)
                {
                    done = true;
                    Say(Name + " is installed", "You can open it from the Start menu" + (onDesktop ? " or the desktop" : "") + ". The first time, it installs Blender if this PC doesn't have it.");
                    main.Content = "Open " + Name;
                }
                else
                {
                    Say(Name + " is uninstalled", Directory.Exists(folder) ? "Some files that weren't part of the app were left in " + folder + "." : "Everything it installed has been removed.");
                    main.Visibility = Visibility.Collapsed;
                }
            };
            application.Run(window);
        }

        void ShowFolder()
        {
            Get<TextBlock>("FolderText").Text = folder;
            Get<TextBlock>("FolderText").ToolTip = folder;
        }
    }
}