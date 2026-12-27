using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Markup;
using System.Windows.Media;

namespace ModelConverter
{
    public class App
    {
        readonly Config config;
        readonly State state;
        readonly string statePath, logPath, configPath, imageFolder;
        readonly Window window;
        readonly Dictionary<Requirement, TextBlock> requirementLabels = new Dictionary<Requirement, TextBlock>();

        Process installer;
        bool stopInstalling;
        Requirement failed;

        // Options for testing: --config <file> and --data <folder>.
        [STAThread]
        public static void Main(string[] args)
        {
            string home = AppDomain.CurrentDomain.BaseDirectory;
            string configPath = Option(args, "--config") ?? Path.Combine(home, "config.json");
            string data = Option(args, "--data") ?? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ModelConverter");
            Config config;
            try { config = Config.Load(configPath); }
            catch (Exception e)
            {
                MessageBox.Show("Model Converter can't read its settings file:\n" + configPath + "\n\n" + e.Message, "Model Converter");
                return;
            }
            var application = new Application { Resources = (ResourceDictionary)LoadXaml("Styles.xaml") };
            var app = new App(config, configPath, data, Path.Combine(home, "images"));
            application.Run(app.window);
        }

        static object LoadXaml(string name)
        {
            using (var xaml = Assembly.GetExecutingAssembly().GetManifestResourceStream(name)) return XamlReader.Load(xaml);
        }

        public static Window LoadWindow(string name) { return (Window)LoadXaml(name); }

        static string Option(string[] args, string name)
        {
            int i = Array.IndexOf(args, name);
            return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
        }

        App(Config config, string configPath, string data, string imageFolder)
        {
            this.config = config;
            this.configPath = configPath;
            this.imageFolder = imageFolder;
            statePath = Path.Combine(data, "state.json");
            logPath = Path.Combine(data, "install.log");
            state = State.Load(statePath);
            window = LoadWindow("Main.xaml");

            // By name, with numbers in counting order: Battlefield 6 comes before Battlefield 2042.
            foreach (var g in config.games.OrderBy(g => Regex.Replace(g.name, @"\d+", n => n.Value.PadLeft(9, '0')), StringComparer.CurrentCultureIgnoreCase))
                Get<Panel>("GameGrid").Children.Add(Card(g));
            Get<TextBox>("GameSearch").TextChanged += (s, e) => FilterGames();
            foreach (var r in config.requirements) Get<Panel>("RequirementList").Children.Add(RequirementRow(r));

            OnClick("DonateButton", Donate);
            OnClick("InstallMissingButton", RunSetup);
            OnClick("RetryButton", RunSetup);
            OnClick("WebsiteButton", () => Open(window, failed.website));
            OnClick("SkipButton", () => { StopInstaller(); FinishSetup(); });
            window.Closing += (s, e) => StopInstaller();
            window.Activated += (s, e) => ShowMissing();   // it may have been installed meanwhile
            window.SizeChanged += (s, e) => Get<System.Windows.Controls.Primitives.UniformGrid>("GameGrid").Columns = window.ActualWidth < 920 ? 2 : 3;

            if (!state.setupFinished && Missing().Any()) window.Loaded += (s, e) => RunSetup();
            else ShowWelcome();
        }

        T Get<T>(string name) where T : class { return (T)window.FindName(name); }
        void OnClick(string button, Action action) { Get<Button>(button).Click += (s, e) => action(); }
        public static Visibility Shown(bool yes) { return yes ? Visibility.Visible : Visibility.Collapsed; }

        void Show(string view)
        {
            foreach (var name in new[] { "SetupView", "WelcomeView" })
                Get<UIElement>(name).Visibility = Shown(name == view);
        }

        // ---- First-start setup ----

        List<Requirement> Missing() { return config.requirements.Where(r => r.Find() == null).ToList(); }

        UIElement RequirementRow(Requirement r)
        {
            var row = new DockPanel { Margin = new Thickness(0, 0, 0, 10) };
            var label = new TextBlock { FontWeight = FontWeights.SemiBold, Margin = new Thickness(16, 0, 0, 0) };
            DockPanel.SetDock(label, Dock.Right);
            requirementLabels[r] = label;
            row.Children.Add(label);
            var text = new StackPanel();
            text.Children.Add(new TextBlock { Text = r.name, FontWeight = FontWeights.SemiBold });
            text.Children.Add(new TextBlock { Text = r.why, Foreground = (Brush)window.FindResource("Muted"), TextWrapping = TextWrapping.Wrap });
            row.Children.Add(text);
            return row;
        }

        async void RunSetup()
        {
            Show("SetupView");
            stopInstalling = false;
            failed = null;
            Get<Button>("RetryButton").Visibility = Get<Button>("WebsiteButton").Visibility = Visibility.Collapsed;
            var progress = Get<ProgressBar>("SetupProgress");
            progress.IsIndeterminate = true;

            foreach (var r in config.requirements)
                requirementLabels[r].Text = r.Find() == null ? "Waiting" : "Already installed";

            foreach (var r in config.requirements)
            {
                if (r.Find() != null) continue;   // checked again each time: it may have arrived since setup began
                requirementLabels[r].Text = "Installing…";
                SetStatus("Downloading and installing " + r.name + ". This can take several minutes.");
                string problem = null;
                try
                {
                    int code = await Task.Run(() => r.Install(config.wingetPath, logPath, p => { installer = p; if (stopInstalling) StopInstaller(); }));
                    if (r.Find() == null)
                        problem = code == 0
                            ? r.name + " was installed, but Model Converter can't find it."
                            : r.name + " couldn't be installed (code 0x" + code.ToString("X8") + "). Check your internet connection, and choose Yes if Windows asks for permission.\nDetails: " + logPath;
                }
                catch (Win32Exception)
                {
                    problem = "Windows Package Manager isn't available on this PC, so " + r.name + " has to be installed by hand. Install it, then choose Try again.";
                }
                installer = null;
                if (stopInstalling) return;
                if (problem != null)
                {
                    failed = r;
                    requirementLabels[r].Text = "Not installed";
                    progress.IsIndeterminate = false;
                    SetStatus(problem);
                    Get<Button>("RetryButton").Visibility = Visibility.Visible;
                    Get<Button>("WebsiteButton").Visibility = Shown(!string.IsNullOrEmpty(r.website));
                    return;
                }
                requirementLabels[r].Text = "Installed";
            }
            FinishSetup();
        }

        void SetStatus(string text) { Get<TextBlock>("SetupStatus").Text = text; }

        void StopInstaller()
        {
            stopInstalling = true;
            var p = installer;
            if (p == null) return;
            try { p.Kill(); } catch (Exception) { }   // it had already finished
        }

        void FinishSetup()
        {
            state.setupFinished = true;
            state.Save(statePath);
            ShowWelcome();
        }

        // ---- Welcome ----

        void ShowWelcome()
        {
            ShowMissing();
            Show("WelcomeView");
        }

        void ShowMissing()
        {
            var missing = Missing();
            Get<UIElement>("MissingBar").Visibility = Shown(missing.Any());
            Get<TextBlock>("MissingText").Text = string.Join(", ", missing.Select(r => r.name)) + " isn't installed. You'll need it to convert models.";
        }

        // Shows the games that have every word typed. The id counts too, so "battlefront 2" finds "Battlefront II".
        void FilterGames()
        {
            string text = Get<TextBox>("GameSearch").Text;
            var words = text.Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
            bool any = false;
            foreach (Button card in Get<Panel>("GameGrid").Children)
            {
                var g = (Game)card.Tag;
                string name = g.name + " " + g.id;
                bool match = words.All(w => name.IndexOf(w, StringComparison.CurrentCultureIgnoreCase) >= 0);
                card.Visibility = Shown(match);
                any |= match;
            }
            Get<UIElement>("GameSearchHint").Visibility = Shown(text == "");
            Get<UIElement>("NoGames").Visibility = Shown(!any);
            Get<ScrollViewer>("GameScroll").ScrollToTop();
        }

        Button Card(Game g)
        {
            var picture = new Border { Background = Artwork.For(g, imageFolder), CornerRadius = new CornerRadius(3) };
            picture.SizeChanged += (s, e) => picture.Height = Math.Round(picture.ActualWidth * 9 / 16);
            var caption = new DockPanel { Margin = new Thickness(6, 10, 6, 6) };
            var format = new TextBlock { Text = g.format, Foreground = (Brush)window.FindResource("Muted"), Margin = new Thickness(8, 0, 0, 0) };
            DockPanel.SetDock(format, Dock.Right);
            caption.Children.Add(format);
            caption.Children.Add(new TextBlock { Text = g.name, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis });
            var content = new StackPanel();
            content.Children.Add(picture);
            content.Children.Add(caption);
            var card = new Button { Style = (Style)window.FindResource("Card"), Content = content, Tag = g };
            AutomationProperties.SetName(card, g.name);
            card.Click += (s, e) => { var folder = PickDestination(window, g); if (folder != null) new Browser(this, g, folder); };
            return card;
        }

        void Donate()
        {
            var link = config.DonateLink();
            if (link != null) Open(window, link.AbsoluteUri);
            else MessageBox.Show(window, "Donations aren't set up yet.\n\nAdd a PayPal link as \"donateUrl\" in:\n" + configPath, "Donate with PayPal");
        }

        // ---- Folders ----

        public string FindBlender()
        {
            var blender = config.requirements.FirstOrDefault(r => r.name == "Blender");
            return blender == null ? null : blender.Find();
        }

        // Where the game is: the folder the user chose last time, or a usual install location. Null if neither exists.
        public string GameFolder(Game g)
        {
            string saved;
            if (state.sources.TryGetValue(g.id, out saved) && Directory.Exists(saved)) return saved;
            return Requirement.Search(g.folders, false);
        }

        public void RememberGameFolder(Game g, string path)
        {
            state.sources[g.id] = path;
            state.Save(statePath);
        }

        // Asks where to save. Returns null if the user cancels.
        public string PickDestination(Window owner, Game g)
        {
            string start, folder;
            state.folders.TryGetValue(g.id, out start);
            while (true)
            {
                string chosen = FolderPicker.Show(new WindowInteropHelper(owner).Handle, "Choose where to save exported " + g.name + " models", start);
                if (chosen == null) return null;
                if (CanWrite(chosen)) { folder = chosen; break; }
                MessageBox.Show(owner, "Model Converter can't save files in this folder:\n" + chosen + "\n\nChoose a different one.", "Can't use this folder");
                start = chosen;
            }
            state.folders[g.id] = folder;
            state.Save(statePath);
            return folder;
        }

        static bool CanWrite(string path)
        {
            try
            {
                using (File.Create(Path.Combine(path, Path.GetRandomFileName()), 1, FileOptions.DeleteOnClose)) { }
                return true;
            }
            catch (Exception) { return false; }
        }

        public void Open(Window owner, string target)
        {
            try { Process.Start(target); }
            catch (Exception e) { MessageBox.Show(owner, "Couldn't open " + target + "\n\n" + e.Message, "Model Converter"); }
        }
    }
}
