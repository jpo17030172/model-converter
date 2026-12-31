using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;

namespace ModelConverter
{
    // A problem worth explaining to the user in plain words.
    public class ModelException : Exception
    {
        public ModelException(string message) : base(message) { }
    }

    // One file in the game folder, or inside a .jar/.zip in it. Paths use forward slashes.
    public class VFile
    {
        public Source Source;
        public string Path;
        public byte[] Read() { return Source.Read(Path); }
        public string Extension { get { return System.IO.Path.GetExtension(Path).ToLowerInvariant(); } }
        public string DiskPath { get { return Source.IsArchive ? null : System.IO.Path.Combine(Source.Root, Path.Replace('/', '\\')); } }
    }

    // The game folder itself, or one archive in it.
    public class Source : IDisposable
    {
        public string Root, Label;
        public readonly Dictionary<string, VFile> Files = new Dictionary<string, VFile>(StringComparer.OrdinalIgnoreCase);
        ZipArchive zip;
        Dictionary<string, ZipArchiveEntry> entries;

        public bool IsArchive { get { return zip != null; } }

        public static Source Folder(string root) { return new Source { Root = root, Label = "" }; }

        public static Source Archive(string file, string label, Func<string, bool> useful)
        {
            // Shared access, so the game can still use or update the file.
            var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            try
            {
                var source = new Source { Root = file, Label = label, zip = new ZipArchive(stream, ZipArchiveMode.Read) };
                source.entries = new Dictionary<string, ZipArchiveEntry>(StringComparer.OrdinalIgnoreCase);
                foreach (var e in source.zip.Entries)
                {
                    string path = e.FullName.Replace('\\', '/');
                    if (!useful(path)) continue;
                    source.entries[path] = e;
                    source.Add(path);
                }
                return source;
            }
            catch { stream.Dispose(); throw; }
        }

        public void Add(string path) { Files[path] = new VFile { Source = this, Path = path }; }

        public byte[] Read(string path)
        {
            if (zip == null) return File.ReadAllBytes(System.IO.Path.Combine(Root, path.Replace('/', '\\')));
            lock (zip)
                using (var from = entries[path].Open())
                using (var to = new MemoryStream()) { from.CopyTo(to); return to.ToArray(); }
        }

        public void Dispose() { if (zip != null) lock (zip) zip.Dispose(); }
    }

    // One row in the model list.
    public class ModelEntry : INotifyPropertyChanged
    {
        bool chosen;
        public VFile File;
        public string Item;   // which model, when the file holds several
        public string Name { get; set; }
        public string Folder { get; set; }
        public event PropertyChangedEventHandler PropertyChanged;

        public bool Chosen
        {
            get { return chosen; }
            set
            {
                if (chosen == value) return;
                chosen = value;
                if (PropertyChanged != null) PropertyChanged(this, new PropertyChangedEventArgs("Chosen"));
            }
        }

        public bool InFolder(string folder)
        {
            return folder == "" || Folder.Equals(folder, StringComparison.OrdinalIgnoreCase)
                || Folder.StartsWith(folder + "/", StringComparison.OrdinalIgnoreCase);
        }

        public bool Matches(string[] words)
        {
            return words.All(w => Name.IndexOf(w, StringComparison.OrdinalIgnoreCase) >= 0
                               || Folder.IndexOf(w, StringComparison.OrdinalIgnoreCase) >= 0);
        }
    }

    // Every model found in a game's folder.
    public class Library : IDisposable
    {
        static readonly HashSet<string> Support = new HashSet<string> { ".json", ".png", ".mcmeta", ".obj", ".mtl", ".jpg", ".jpeg", ".bmp" };
        static readonly HashSet<string> LockedArchives = new HashSet<string> { ".bsa", ".ba2", ".rpf", ".vpk", ".gma" };
        static readonly Regex MinecraftModel = new Regex(@"^(.*?)(?:^|/)?assets/([^/]+)/models/(.+)\.json$", RegexOptions.IgnoreCase);

        readonly List<Source> sources = new List<Source>();
        readonly Dictionary<string, VFile> assets = new Dictionary<string, VFile>(StringComparer.OrdinalIgnoreCase);
        readonly WarThunder warThunder = new WarThunder();
        readonly AssettoCorsa assettoCorsa = new AssettoCorsa();
        readonly Forza forza = new Forza();
        readonly TransportFever transportFever = new TransportFever();
        readonly TotalWar totalWar = new TotalWar();
        readonly ResidentEvil residentEvil = new ResidentEvil();
        readonly Battlefield battlefield = new Battlefield();
        Battlefield6 battlefield6;   // only when that is the game
        readonly Cyberpunk cyberpunk = new Cyberpunk();
        readonly Unreal unreal = new Unreal();
        readonly Forge forge = new Forge();
        readonly Ego ego = new Ego();
        readonly Arkham arkham = new Arkham();
        readonly CallOfDuty callOfDuty = new CallOfDuty();
        CallOfDutyWw2 callOfDutyWw2;   // only when that is the game
        Arma arma;   // only when that is the game
        Unity unity;   // only when that is the game
        Unity4 unity4;   // only when that is the game
        RailWorks railWorks;   // only when that is the game
        Trainz trainz;         // the same
        WorldOfTanks worldOfTanks;   // the same
        IsleOfMan isleOfMan;   // the same
        bool engine;   // the .pak files are from the Unreal engine
        bool trainSimWorld;
        readonly CancellationTokenSource closed = new CancellationTokenSource();
        public readonly List<ModelEntry> Models = new List<ModelEntry>();
        public readonly SortedDictionary<string, int> UnreadArchives = new SortedDictionary<string, int>();

        public int ProtectedModels;   // left out, because their makers locked them

        public static bool IsUseful(string path) { return Support.Contains(System.IO.Path.GetExtension(path).ToLowerInvariant()); }

        public static Library Scan(string root, Game game, CancellationToken cancel)
        {
            var library = new Library();
            try { library.ScanFolder(root, game, cancel); return library; }
            catch { library.Dispose(); throw; }
        }

        void ScanFolder(string root, Game game, CancellationToken cancel)
        {
            bool minecraft = game.format == ".json";
            root = System.IO.Path.GetFullPath(root).TrimEnd('\\') + "\\";
            if (game.format == ".mdl" || game.format == ".pack")
            {
                Models.AddRange(game.format == ".mdl" ? transportFever.Scan(root, sources, cancel) : totalWar.Scan(root, sources, cancel));
                SortModels();
                return;
            }
            trainSimWorld = game.id == "train-sim-world-7" || game.id == "train-sim-world-6";
            if (game.format == ".pak" && !trainSimWorld && Unreal.Paks(root) == null)
            {
                Models.AddRange(residentEvil.Scan(root, sources, cancel));
                if (residentEvil.Locked > 0) UnreadArchives["encrypted .pak"] = residentEvil.Locked;
                SortModels();
                return;
            }
            if (game.format == ".assets" && Unity4.Is(root))
            {
                unity4 = new Unity4();
                Models.AddRange(unity4.Scan(root, sources, cancel));
                SortModels();
                return;
            }
            if (game.format == ".assets")
            {
                unity = new Unity();
                Models.AddRange(unity.Scan(root, sources, cancel));
                SortModels();
                return;
            }
            if (game.format == ".geopcdx")
            {
                railWorks = new RailWorks();
                Models.AddRange(railWorks.Scan(root, sources, cancel));
                ProtectedModels = railWorks.Locked;
                SortModels();
                return;
            }
            if (game.format == ".tzarc" || game.format == ".ja")
            {
                trainz = new Trainz();
                Models.AddRange(trainz.Scan(root, sources, cancel)); ProtectedModels = trainz.Locked;
                SortModels();
                return;
            }
            if (game.format == ".pkg" && IsleOfMan.Is(root))
            {
                isleOfMan = new IsleOfMan();
                Models.AddRange(isleOfMan.Scan(root, sources, cancel));
                SortModels();
                return;
            }
            if (game.format == ".pkg")
            {
                worldOfTanks = new WorldOfTanks();
                Models.AddRange(worldOfTanks.Scan(root, sources, cancel));
                SortModels();
                return;
            }
            if (game.format == ".pbo")
            {
                arma = new Arma();
                Models.AddRange(arma.Scan(root, sources, cancel));
                SortModels();
                return;
            }
            if (game.format == ".archive")
            {
                Models.AddRange(cyberpunk.Scan(root, sources, cancel));
                SortModels();
                return;
            }
            if (game.format == ".forge")
            {
                Models.AddRange(forge.Scan(root, sources, cancel, closed.Token));
                SortModels();
                return;
            }
            if (game.format == ".erp")
            {
                Models.AddRange(ego.Scan(root, sources, cancel));
                SortModels();
                return;
            }
            if (game.format == ".upk")
            {
                Models.AddRange(arkham.Scan(root, sources, cancel));
                SortModels();
                return;
            }
            if (game.format == ".ff")
            {
                if (CallOfDutyWw2.IsHere(root)) callOfDutyWw2 = new CallOfDutyWw2();
                Models.AddRange(callOfDutyWw2 != null ? callOfDutyWw2.Scan(root, sources, cancel) : callOfDuty.Scan(root, sources, cancel));
                SortModels();
                return;
            }
            if (game.format == ".utoc" || game.format == ".pak")
            {
                Models.AddRange(unreal.Scan(root, sources, cancel, trainSimWorld ? TrainSimWorldFormat.PakFiles(root) : null));
                if (unreal.Locked > 0) UnreadArchives["encrypted " + game.format] = unreal.Locked;
                engine = true;
                SortModels();
                return;
            }
            if (game.format == ".cas")
            {
                if (Battlefield6.IsHere(root)) battlefield6 = new Battlefield6();
                Models.AddRange(battlefield6 != null ? battlefield6.Scan(root, sources, cancel, closed.Token) : battlefield.Scan(root, sources, cancel, closed.Token));
                SortModels();
                return;
            }
            var main = Source.Folder(root);
            sources.Add(main);
            var folders = new Stack<string>();
            folders.Push(root);
            while (folders.Count > 0)
            {
                cancel.ThrowIfCancellationRequested();
                FileSystemInfo[] items;
                try { items = new DirectoryInfo(folders.Pop()).GetFileSystemInfos(); }
                catch (Exception) { continue; }   // no permission: leave it out
                foreach (var item in items)
                {
                    if (item is DirectoryInfo)
                    {
                        if ((item.Attributes & FileAttributes.ReparsePoint) == 0) folders.Push(item.FullName);
                        continue;
                    }
                    string path = item.FullName.Substring(root.Length).Replace('\\', '/'), ext = item.Extension.ToLowerInvariant();
                    if (IsUseful(path) || ext == game.format) main.Add(path);
                    else if (minecraft && (ext == ".jar" || ext == ".zip"))
                    {
                        cancel.ThrowIfCancellationRequested();
                        try
                        {
                            var archive = Source.Archive(item.FullName, path, IsUseful);
                            if (archive.Files.Count > 0) sources.Add(archive); else archive.Dispose();
                        }
                        catch (Exception) { }   // damaged or not really a zip
                    }
                    else if (LockedArchives.Contains(ext))
                    {
                        int count;
                        UnreadArchives.TryGetValue(ext, out count);
                        UnreadArchives[ext] = count + 1;
                    }
                }
            }

            var packs = new List<VFile>();
            var kn5s = new List<VFile>();
            var zips = new List<VFile>();
            foreach (var source in sources)
                foreach (var file in source.Files.Values)
                {
                    int at = AssetsAt(file.Path);
                    if (at >= 0 && !assets.ContainsKey(file.Path.Substring(at))) assets[file.Path.Substring(at)] = file;
                    var match = minecraft ? MinecraftModel.Match(file.Path) : Match.Empty;
                    if (match.Success)
                        AddModel(file, Join(source.Label, match.Groups[1].Value, match.Groups[2].Value, match.Groups[3].Value));
                    else if (file.Extension == ".grp") packs.Add(file);
                    else if (file.Extension == ".kn5") kn5s.Add(file);
                    else if (file.Extension == ".zip") zips.Add(file);
                    else if (file.Extension == ".obj" || (!minecraft && file.Extension == game.format))
                        AddModel(file, Join(source.Label, file.Path.Substring(0, file.Path.Length - file.Extension.Length)));
                }
            Models.AddRange(assettoCorsa.List(kn5s, cancel));
            Models.AddRange(forza.List(zips, cancel));
            if (packs.Count > 0)
            {
                Models.AddRange(warThunder.List(packs, cancel));
                warThunder.FindTextures(root.TrimEnd('\\'), closed.Token);
            }
            SortModels();
        }

        void SortModels()
        {
            Models.Sort((a, b) =>
            {
                int byName = StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name);
                return byName != 0 ? byName : StringComparer.OrdinalIgnoreCase.Compare(a.Folder, b.Folder);
            });
        }

        void AddModel(VFile file, string display)
        {
            int slash = display.LastIndexOf('/');
            Models.Add(new ModelEntry { File = file, Name = display.Substring(slash + 1), Folder = slash < 0 ? "" : display.Substring(0, slash) });
        }

        static string Join(params string[] parts) { return string.Join("/", parts.Select(p => p.Trim('/')).Where(p => p != "")); }

        static int AssetsAt(string path)
        {
            if (path.StartsWith("assets/", StringComparison.OrdinalIgnoreCase)) return 0;
            int at = path.IndexOf("/assets/", StringComparison.OrdinalIgnoreCase);
            return at < 0 ? -1 : at + 1;
        }

        // Finds "assets/..." in the same pack as another file, then in any other pack (resource packs lean on the game's own files).
        public VFile FindAsset(VFile near, string path)
        {
            VFile found;
            int at = AssetsAt(near.Path);
            if (at >= 0 && near.Source.Files.TryGetValue(near.Path.Substring(0, at) + path, out found)) return found;
            return assets.TryGetValue(path, out found) ? found : null;
        }

        // Finds a file by a path relative to another file.
        public VFile FindBeside(VFile near, string relative)
        {
            var parts = near.Path.Split('/').ToList();
            parts.RemoveAt(parts.Count - 1);
            foreach (var part in relative.Trim().Replace('\\', '/').Split('/'))
            {
                if (part == "" || part == ".") continue;
                if (part != "..") parts.Add(part);
                else if (parts.Count > 0) parts.RemoveAt(parts.Count - 1);
                else return null;
            }
            VFile found;
            return near.Source.Files.TryGetValue(string.Join("/", parts), out found) ? found : null;
        }

        public ModelData Load(ModelEntry entry, bool forExport = false)
        {
            if (unity != null) return unity.Load(entry);
            if (unity4 != null) return unity4.Load(entry);
            if (arma != null) return arma.Load(entry);
            if (railWorks != null) return railWorks.Load(entry);
            if (trainz != null) return trainz.Load(entry);
            if (worldOfTanks != null) return worldOfTanks.Load(entry);
            if (isleOfMan != null) return isleOfMan.Load(entry);
            switch (entry.File.Extension)
            {
                case ".obj": return ObjFormat.Read(entry.File, this);
                case ".json": return MinecraftFormat.Read(entry.File, this);
                case ".grp": return warThunder.Load(entry);
                case ".kn5": return assettoCorsa.Load(entry);
                case ".zip": return forza.Load(entry);
                case ".mdl": return transportFever.Load(entry);
                case ".pack": return totalWar.Load(entry);
                case ".pak": return engine ? unreal.Load(entry, trainSimWorld && forExport) : residentEvil.Load(entry);
                case ".archive": return cyberpunk.Load(entry);
                case ".forge": return forge.Load(entry);
                case ".erp": return ego.Load(entry);
                case ".upk":
                case ".umap":
                case ".u": return arkham.Load(entry);
                case ".ff": return callOfDutyWw2 != null ? callOfDutyWw2.Load(entry) : callOfDuty.Load(entry);
                case ".utoc": return unreal.Load(entry);
                case ".cas": return battlefield6 != null ? battlefield6.Load(entry) : battlefield.Load(entry);
                default: throw new ModelException("Model Converter can't open " + entry.File.Extension + " models yet.");
            }
        }

        public void Dispose() { closed.Cancel(); foreach (var s in sources) s.Dispose(); if (unity != null) unity.Dispose(); if (unity4 != null) unity4.Dispose(); }
    }
}
