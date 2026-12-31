using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media.Media3D;
using System.Windows.Threading;

namespace ModelConverter
{
    // The model window for one game: folders, searchable list, 3D view and export.
    public class Browser
    {
        readonly App app;
        readonly Game game;
        readonly Window window;
        readonly ModelView view;
        readonly DispatcherTimer searchDelay = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(150) };

        Library library;
        CancellationTokenSource scan, export;
        string destination, folder = "";
        int preview;          // counts up, so a slow load can't replace a newer one
        bool bulk;            // many ticks are changing at once

        public Browser(App app, Game game, string destination)
        {
            this.app = app;
            this.game = game;
            window = App.LoadWindow("Browser.xaml");
            window.Title = game.name + " models";
            Get<TextBlock>("GameName").Text = game.name + " models";
            view = new ModelView(Get<Border>("Viewport"));
            SetDestination(destination);

            OnClick("SourceButton", ChooseSource);
            OnClick("OpenButton", () => app.Open(window, this.destination));
            OnClick("DestinationButton", () => { var chosen = app.PickDestination(window, game); if (chosen != null) SetDestination(chosen); });
            OnClick("ResetButton", view.Reset);
            OnClick("AllButton", () => Tick(Shown(), true));
            OnClick("ClearButton", () => { if (library != null) Tick(library.Models, false); });
            OnClick("ExportButton", Export);
            OnClick("CancelButton", () => { if (export != null) export.Cancel(); });

            var search = Get<TextBox>("Search");
            search.TextChanged += (s, e) =>
            {
                Get<UIElement>("SearchHint").Visibility = App.Shown(search.Text == "");
                searchDelay.Stop();
                searchDelay.Start();
            };
            searchDelay.Tick += (s, e) => { searchDelay.Stop(); Filter(); };
            Get<TreeView>("Folders").SelectedItemChanged += (s, e) =>
            {
                var item = e.NewValue as TreeViewItem;
                if (item != null) { folder = (string)item.Tag; Filter(); }
            };
            var list = Get<ListBox>("Models");
            list.SelectionChanged += (s, e) => { var entry = list.SelectedItem as ModelEntry; if (entry != null) Preview(entry); UpdateExport(); };
            list.PreviewKeyDown += (s, e) =>
            {
                var entry = list.SelectedItem as ModelEntry;
                if (e.Key != Key.Space || entry == null) return;
                entry.Chosen = !entry.Chosen;
                e.Handled = true;
            };
            window.PreviewKeyDown += (s, e) =>
            {
                if (e.Key != Key.F || Keyboard.Modifiers != ModifierKeys.Control) return;
                search.Focus();
                search.SelectAll();
                e.Handled = true;
            };
            window.Closed += (s, e) =>
            {
                searchDelay.Stop();
                if (scan != null) scan.Cancel();
                if (export != null) export.Cancel();
                if (library != null) library.Dispose();
                library = null;
            };

            window.Show();
            string source = app.GameFolder(game);
            if (source != null) Scan(source);
            else
            {
                Get<TextBlock>("SourcePath").Text = "The game wasn't found automatically.";
                Get<Button>("SourceButton").Content = "Choose game folder";
                Get<TextBlock>("ListMessage").Text = "Choose the folder where " + game.name + " or its models are, and every model in it will be listed here.";
            }
        }

        T Get<T>(string name) where T : class { return (T)window.FindName(name); }
        void OnClick(string button, Action action) { Get<Button>(button).Click += (s, e) => action(); }
        static string Plural(int count) { return count.ToString("N0") + (count == 1 ? " model" : " models"); }

        void SetDestination(string path)
        {
            destination = path;
            Get<TextBlock>("SaveTo").Text = path;
            Get<TextBlock>("SaveTo").ToolTip = path;   // it is cut short when it doesn't fit
            Get<TextBlock>("Status").Text = "";   // it was about the last folder
        }

        // ---- Finding models ----

        void ChooseSource()
        {
            string chosen = FolderPicker.Show(new WindowInteropHelper(window).Handle, "Where are the " + game.name + " models?", app.GameFolder(game));
            if (chosen == null) return;
            app.RememberGameFolder(game, chosen);
            Scan(chosen);
        }

        async void Scan(string path)
        {
            if (scan != null) scan.Cancel();
            var mine = scan = new CancellationTokenSource();
            Get<TextBlock>("SourcePath").Text = path;
            Get<Button>("SourceButton").Content = "Change game folder";
            if (library != null) library.Dispose();
            library = null;
            folder = "";
            ClearView("Choose a model from the list to see it here.");
            Get<TreeView>("Folders").Items.Clear();
            Filter();
            Get<UIElement>("Protected").Visibility = Visibility.Collapsed;
            Get<TextBlock>("ListMessage").Text = "Looking for models…";

            Library found;
            try { found = await Task.Run(() => Library.Scan(path, game, mine.Token)); }
            catch (OperationCanceledException) { return; }
            catch (Exception e) { if (scan == mine) Get<TextBlock>("ListMessage").Text = "This folder can't be read. " + e.Message; return; }
            if (scan != mine || mine.IsCancellationRequested) { found.Dispose(); return; }

            library = found;
            foreach (var entry in found.Models) entry.PropertyChanged += (s, e) => { if (!bulk) UpdateExport(); };
            BuildFolders();
            Filter();
            // When nothing at all is listed, the message in the empty list says it.
            Get<UIElement>("Protected").Visibility = App.Shown(found.ProtectedModels > 0 && found.Models.Count > 0);
            Get<TextBlock>("ProtectedText").Text = Plural(found.ProtectedModels) + (found.ProtectedModels == 1 ? " is" : " are") + " left out. The makers of some add-ons protected their models, so they can't be opened here.";
        }

        void BuildFolders()
        {
            var root = new Node { Name = "All models", Path = "" };
            foreach (var path in library.Models.Select(m => m.Folder).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                var node = root;
                foreach (var part in path.Split('/').Where(p => p != ""))
                {
                    Node next;
                    if (!node.Children.TryGetValue(part, out next))
                        node.Children[part] = next = new Node { Name = part, Path = node.Path == "" ? part : node.Path + "/" + part };
                    node = next;
                }
                node.HasModels = true;
            }
            var top = root.Item();
            top.IsExpanded = true;
            top.IsSelected = true;
            Get<TreeView>("Folders").Items.Add(top);
        }

        class Node
        {
            public string Name, Path;
            public bool HasModels;
            public readonly SortedDictionary<string, Node> Children = new SortedDictionary<string, Node>(StringComparer.OrdinalIgnoreCase);

            public TreeViewItem Item()
            {
                var node = this;
                string label = Name;
                while (Path != "" && node.Children.Count == 1 && !node.HasModels)   // show a/b/c as one row when nothing else is in a or b
                {
                    node = node.Children.Values.First();
                    label += "/" + node.Name;
                }
                var item = new TreeViewItem { Header = new TextBlock { Text = label }, Tag = node.Path, Padding = new Thickness(4, 3, 4, 3) };
                System.Windows.Automation.AutomationProperties.SetName(item, label);
                foreach (var child in node.Children.Values) item.Items.Add(child.Item());
                return item;
            }
        }

        // ---- List and search ----

        List<ModelEntry> Shown() { return Get<ListBox>("Models").ItemsSource as List<ModelEntry> ?? new List<ModelEntry>(); }

        void Filter()
        {
            var list = Get<ListBox>("Models");
            var all = library == null ? new List<ModelEntry>() : library.Models;
            var words = Get<TextBox>("Search").Text.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            var selected = list.SelectedItem;
            var shown = all.Where(m => m.InFolder(folder) && m.Matches(words)).ToList();
            list.ItemsSource = shown;
            if (selected != null && shown.Contains(selected)) list.SelectedItem = selected;

            Get<TextBlock>("Count").Text = shown.Count == all.Count ? Plural(all.Count) : shown.Count.ToString("N0") + " of " + Plural(all.Count);
            string message = "";
            if (library != null && all.Count == 0)
            {
                message = "No " + (game.format == ".json" ? "" : game.format + " or .obj ") + "models were found in this folder.";
                if (library.ProtectedModels > 0) message = Plural(library.ProtectedModels) + (library.ProtectedModels == 1 ? " was" : " were") + " found in this folder, but the makers protected " + (library.ProtectedModels == 1 ? "it" : "them") + ", so there is nothing that can be opened here.";
                else if (library.UnreadArchives.Count > 0)
                    message += "\n\nIt has " + string.Join(" and ", library.UnreadArchives.Select(a => a.Value + " " + a.Key + (a.Value == 1 ? " archive" : " archives")))
                             + ", which Model Converter can't open yet. Unpack them first, then choose the unpacked folder.";
            }
            else if (shown.Count == 0 && all.Count > 0) message = "No models match your search" + (folder == "" ? "." : " in this folder.");
            Get<TextBlock>("ListMessage").Text = message;
            UpdateExport();
        }

        void Tick(IEnumerable<ModelEntry> entries, bool on)
        {
            bulk = true;
            foreach (var entry in entries) entry.Chosen = on;
            bulk = false;
            UpdateExport();
        }

        // ---- 3D view ----

        void ClearView(string message)
        {
            preview++;
            view.Clear();
            Get<TextBlock>("ViewTitle").Text = "";
            Get<TextBlock>("ViewMessage").Text = message;
            Get<UIElement>("ResetButton").Visibility = Get<UIElement>("ViewHelp").Visibility = Visibility.Collapsed;
        }

        async void Preview(ModelEntry entry)
        {
            ClearView("Loading…");
            int mine = preview;
            var from = library;
            int faces = 0, missing = 0;
            Model3D model = null;
            var focus = Rect3D.Empty;
            string problem = null;
            try
            {
                model = await Task.Run(() => { var data = from.Load(entry); faces = data.FaceCount; missing = data.Missing; focus = data.Focus(); return ModelView.Build(data); });
            }
            catch (ModelException e) { problem = e.Message; }
            catch (Exception e) { problem = "This model couldn't be opened. " + e.Message; }
            if (mine != preview || library == null) return;
            Get<TextBlock>("ViewTitle").Text = entry.Name + (problem == null ? "  ·  " + faces.ToString("N0") + (faces == 1 ? " face" : " faces")
                + (missing == 0 ? "" : "  ·  " + missing + (missing == 1 ? " damaged part" : " damaged parts") + " left out") : "");
            Get<TextBlock>("ViewMessage").Text = problem ?? "";
            if (problem != null) return;
            view.Show(model, focus);
            Get<UIElement>("ResetButton").Visibility = Get<UIElement>("ViewHelp").Visibility = Visibility.Visible;
        }

        // ---- Export: every ticked model, or the one being viewed if none are ticked ----

        List<ModelEntry> ToExport()
        {
            if (library == null) return new List<ModelEntry>();
            var chosen = library.Models.Where(m => m.Chosen).ToList();
            var viewed = Get<ListBox>("Models").SelectedItem as ModelEntry;
            if (chosen.Count == 0 && viewed != null) chosen.Add(viewed);
            return chosen;
        }

        void UpdateExport()
        {
            int count = ToExport().Count;
            var button = Get<Button>("ExportButton");
            button.Content = count == 0 ? "Export" : "Export " + Plural(count);
            button.IsEnabled = count > 0;
        }

        async void Export()
        {
            var entries = ToExport();
            bool blend = Get<ComboBox>("Format").SelectedIndex == 1;
            string blender = blend ? app.FindBlender() : null;
            if (blend && blender == null)
            {
                MessageBox.Show(window, "Blender isn't installed, and only Blender can make .blend files.\n\nChoose \"Install now\" on the welcome screen, or export as OBJ, which Blender can open.", "Blender is needed");
                return;
            }
            string extension = blend ? ".blend" : ".obj";
            int existing = entries.Count(m => File.Exists(Exporter.Target(m, destination, extension)));
            if (existing > 0 && MessageBox.Show(window, existing + (existing == 1 ? " file" : " files") + " with the same name will be replaced in:\n" + destination + "\n\nReplace?",
                "Replace files?", MessageBoxButton.OKCancel, MessageBoxImage.Warning, MessageBoxResult.Cancel) != MessageBoxResult.OK) return;

            export = new CancellationTokenSource();
            SetExporting(true);
            var status = Get<TextBlock>("Status");
            var exporter = new Exporter(library, destination, text => window.Dispatcher.BeginInvoke(new Action(() => { if (export != null) status.Text = text; })), export.Token);
            string result;
            try
            {
                await Task.Run(() => { if (blend) exporter.ToBlend(entries, blender); else exporter.ToObj(entries); });
                result = "Exported " + Plural(exporter.Saved) + ".";
            }
            catch (OperationCanceledException) { result = "Cancelled. " + Plural(exporter.Saved) + " exported."; }
            catch (Exception e) { result = "Export stopped: " + e.Message; }
            export = null;
            if (library == null) return;   // the window was closed
            SetExporting(false);
            if (exporter.Incomplete > 0) result += " " + Plural(exporter.Incomplete) + " had damaged parts, which were left out.";
            if (exporter.MissingTextures > 0) result += " " + exporter.MissingTextures.ToString("N0") + " texture reference(s) could not be read.";
            if (exporter.Problems.Count > 0) result += " " + Plural(exporter.Problems.Count) + " couldn't be exported.";
            status.Text = result;
            if (exporter.Problems.Count > 0)
                MessageBox.Show(window, result + "\n\n" + string.Join("\n", exporter.Problems.Take(10))
                    + (exporter.Problems.Count > 10 ? "\nand " + (exporter.Problems.Count - 10) + " more" : ""), "Some models weren't exported");
        }

        void SetExporting(bool on)
        {
            Get<UIElement>("ExportButton").Visibility = App.Shown(!on);
            Get<UIElement>("CancelButton").Visibility = App.Shown(on);
            foreach (var name in new[] { "SourceButton", "DestinationButton", "Format" }) Get<UIElement>(name).IsEnabled = !on;
        }
    }
}
