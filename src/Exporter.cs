using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;

namespace ModelConverter
{
    // Saves chosen models as .obj, or as .blend by running Blender in the background.
    public class Exporter
    {
        public int Saved, Incomplete, MissingTextures;
        public readonly List<string> Problems = new List<string>();

        readonly Library library;
        readonly string destination;
        readonly Action<string> report;
        readonly CancellationToken cancel;

        public Exporter(Library library, string destination, Action<string> report, CancellationToken cancel)
        {
            this.library = library;
            this.destination = destination;
            this.report = report;
            this.cancel = cancel;
        }

        // Exports keep the folder layout shown in the explorer, so models with the same name don't collide.
        public static string Target(ModelEntry entry, string destination, string extension)
        {
            string root = Path.GetFullPath(destination);
            var parts = (entry.Folder ?? "").Split('/').Where(p => p != "").Select(SafeName).ToArray();
            string folder = parts.Length == 0 ? root : Path.Combine(root, string.Join("\\", parts));
            bool shortened = folder.Length > 200 || parts.Any(p => p.Length > 100);
            if (shortened)
            {
                // Keep a stable group for the original folder when there is room. Otherwise
                // write directly in the destination, with its original path hashed into the name.
                string group = Path.Combine(root, ExportPaths.Compact("models", 38, entry.Folder ?? ""));
                folder = group.Length <= 200 ? group : root;
            }
            string name = SafeName(entry.Name ?? "model");
            string distinct = shortened || name != entry.Name ? (entry.Folder + "/" + entry.Name) : null;
            int limit = Math.Min(80, ExportPaths.NameLimit(folder, extension == ".obj" ? ".textures.json" : extension));
            return Path.Combine(folder, ExportPaths.Compact(name, limit, distinct)) + extension;
        }

        // Archive entries can be called anything, including "..".
        static string SafeName(string name)
        {
            name = Regex.Replace(name, "[<>:\"|?*\\\\\\x00-\\x1f]", "_").TrimEnd('.', ' ');
            return name == "" || Regex.IsMatch(name, @"^(con|prn|aux|nul|com\d|lpt\d)(\.|$)", RegexOptions.IgnoreCase) ? "_" + name : name;
        }

        ModelData Load(ModelEntry entry)
        {
            var model = library.Load(entry, true);
            if (model.Missing > 0) Incomplete++;
            MissingTextures += model.MissingTextures;
            return model;
        }

        public void ToObj(IList<ModelEntry> entries)
        {
            for (int i = 0; i < entries.Count; i++)
            {
                cancel.ThrowIfCancellationRequested();
                report("Exporting " + (i + 1) + " of " + entries.Count + ": " + entries[i].Name);
                var entry = entries[i];
                Try(entry, () =>
                {
                    string target = Target(entry, destination, ".obj");
                    string original = entry.File.DiskPath;
                    if (original != null && Path.GetDirectoryName(Path.GetFullPath(original)).Equals(Path.GetDirectoryName(Path.GetFullPath(target)), StringComparison.OrdinalIgnoreCase))
                        throw new ModelException("The destination is the folder this model came from. Choose a different one.");
                    ObjFormat.Write(Load(entry), target);
                    Saved++;
                });
            }
        }

        public void ToBlend(IList<ModelEntry> entries, string blender)
        {
            string work = Path.Combine(Path.GetTempPath(), "ModelConverter-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(work);
            try
            {
                var jobs = new List<Dictionary<string, object>>();
                var ready = new List<ModelEntry>();
                for (int i = 0; i < entries.Count; i++)
                {
                    cancel.ThrowIfCancellationRequested();
                    report("Preparing " + (i + 1) + " of " + entries.Count + ": " + entries[i].Name);
                    var entry = entries[i];
                    Try(entry, () =>
                    {
                        // Named after the model, because Blender names the object after the file's contents.
                        string obj = Target(new ModelEntry { Name = entry.Name, Folder = "" }, Path.Combine(work, ready.Count.ToString()), ".obj");
                        var textures = ObjFormat.Write(Load(entry), obj);
                        jobs.Add(new Dictionary<string, object> { { "obj", obj }, { "blend", Path.Combine(work, ready.Count + ".blend") }, { "textures", textures } });
                        ready.Add(entry);
                    });
                }
                if (ready.Count == 0) return;

                string script = Path.Combine(work, "export.py"), list = Path.Combine(work, "jobs.json");
                File.WriteAllText(script, Script);
                File.WriteAllText(list, new JavaScriptSerializer { MaxJsonLength = int.MaxValue }.Serialize(jobs));
                report("Starting Blender…");
                string log = RunBlender(blender, script, list, ready);

                for (int i = 0; i < ready.Count; i++)
                {
                    string made = (string)jobs[i]["blend"];
                    var entry = ready[i];
                    Try(entry, () =>
                    {
                        if (!File.Exists(made)) throw new ModelException("Blender couldn't save it. " + LastError(log));
                        string target = Target(entry, destination, ".blend");
                        Directory.CreateDirectory(Path.GetDirectoryName(target));
                        File.Copy(made, target, true);
                        Saved++;
                    });
                }
            }
            finally
            {
                try { Directory.Delete(work, true); } catch (Exception) { }   // Windows clears its temp folder eventually
            }
        }

        string RunBlender(string blender, string script, string list, List<ModelEntry> entries)
        {
            var info = new ProcessStartInfo
            {
                FileName = blender,
                Arguments = "--background --factory-startup --python \"" + script + "\" -- \"" + list + "\"",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };
            var log = new StringBuilder();
            using (var process = new Process { StartInfo = info })
            {
                DataReceivedEventHandler collect = (s, e) =>
                {
                    if (e.Data == null) return;
                    lock (log) log.AppendLine(e.Data);
                    int i;
                    if (e.Data.StartsWith("SAVING ") && int.TryParse(e.Data.Substring(7), out i) && i < entries.Count)
                        report("Saving " + (i + 1) + " of " + entries.Count + " with Blender: " + entries[i].Name);
                };
                process.OutputDataReceived += collect;
                process.ErrorDataReceived += collect;
                process.Start();
                process.BeginOutputReadLine();
                process.BeginErrorReadLine();
                while (!process.WaitForExit(150))
                    if (cancel.IsCancellationRequested)
                    {
                        Stop(process);
                        cancel.ThrowIfCancellationRequested();
                    }
                process.WaitForExit();   // lets the last output arrive
            }
            lock (log) return log.ToString();
        }

        // Stops the process and any it started: the Microsoft Store's Blender runs behind a launcher.
        static void Stop(Process process)
        {
            try
            {
                var info = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "taskkill.exe"), "/T /F /PID " + process.Id) { UseShellExecute = false, CreateNoWindow = true };
                using (var kill = Process.Start(info)) kill.WaitForExit(5000);
                if (!process.WaitForExit(3000)) process.Kill();
            }
            catch (Exception) { }   // it had already finished
        }

        static string LastError(string log)
        {
            return log.Split('\n').Select(l => l.Trim()).LastOrDefault(l => l.Contains("Error")) ?? "";
        }

        void Try(ModelEntry entry, Action action)
        {
            try { action(); }
            catch (OperationCanceledException) { throw; }
            catch (Exception e) { Problems.Add(entry.Name + ": " + e.Message.Trim()); }
        }

        const string Script = @"import bpy, json, sys, traceback, os

with open(sys.argv[sys.argv.index('--') + 1], encoding='utf-8') as f:
    jobs = json.load(f)

for i, job in enumerate(jobs):
    print('SAVING %d' % i, flush=True)
    try:
        bpy.ops.wm.read_factory_settings(use_empty=True)
        bpy.context.preferences.filepaths.save_version = 0
        bpy.ops.wm.obj_import(filepath=job['obj'])
        packed_images = []
        loaded = {}
        for material_name, maps in job.get('textures', {}).items():
            material = bpy.data.materials.get(material_name)
            if material is None:
                raise RuntimeError('Exported material not found: ' + material_name)
            material.use_nodes = True
            tree = material.node_tree
            shader = next((n for n in tree.nodes if n.type == 'BSDF_PRINCIPLED'), None)
            if shader is None:
                raise RuntimeError('Missing Principled shader: ' + material_name)
            saved_maps = {}
            sockets = {'baseColor': 'Base Color', 'opacity': 'Alpha', 'roughness': 'Roughness',
                       'metallic': 'Metallic', 'emissive': 'Emission Color'}
            for role, relative in maps.items():
                path = os.path.join(os.path.dirname(job['obj']), relative)
                colour = role in ('baseColor', 'emissive')
                key = (os.path.normcase(os.path.abspath(path)), colour)
                image = loaded.get(key)
                if image is None:
                    if not os.path.isfile(path):
                        raise RuntimeError('Missing exported texture: ' + relative)
                    image = bpy.data.images.load(path, check_existing=False)
                    image.colorspace_settings.name = 'sRGB' if colour else 'Non-Color'
                    if min(image.size) < 1:
                        raise RuntimeError('Unreadable exported texture: ' + relative)
                    image.pack()
                    if not image.packed_file:
                        raise RuntimeError('Could not pack texture: ' + relative)
                    image.use_fake_user = True
                    packed_images.append(image)
                    loaded[key] = image
                saved_maps[role] = image.name
                if role not in sockets and role != 'normal':
                    continue  # AO and game-specific source masks are kept for editing
                node = tree.nodes.new('ShaderNodeTexImage')
                node.image = image
                node.label = role
                if max(image.size) <= 128:
                    node.interpolation = 'Closest'
                node.location = (-650, 300 - 260 * len(saved_maps))
                if role == 'normal':
                    normal = tree.nodes.new('ShaderNodeNormalMap')
                    normal.location = (-300, node.location.y)
                    tree.links.new(node.outputs['Color'], normal.inputs['Color'])
                    tree.links.new(normal.outputs['Normal'], shader.inputs['Normal'])
                else:
                    tree.links.new(node.outputs['Color'], shader.inputs[sockets[role]])
                    if role == 'emissive':
                        shader.inputs['Emission Strength'].default_value = 1.0
            material['ModelConverter textures'] = json.dumps(saved_maps, ensure_ascii=False)
        for material in bpy.data.materials:
            tree = material.node_tree
            if not tree:
                continue
            shader = next((n for n in tree.nodes if n.type == 'BSDF_PRINCIPLED'), None)
            for node in tree.nodes:
                if node.type != 'TEX_IMAGE' or not node.image:
                    continue
                if max(node.image.size) <= 128:
                    node.interpolation = 'Closest'  # keep pixel art sharp
                if shader and not shader.inputs['Alpha'].is_linked and any(l.to_socket == shader.inputs['Base Color'] for l in node.outputs['Color'].links):
                    tree.links.new(node.outputs['Alpha'], shader.inputs['Alpha'])
            for node in list(tree.nodes):  # the importer's separate alpha texture is no longer connected
                if node.type == 'TEX_IMAGE' and not any(s.links for s in node.outputs):
                    tree.nodes.remove(node)
        bpy.ops.file.pack_all()  # keep the textures inside the .blend
        if any(not image.packed_file for image in packed_images):
            raise RuntimeError('One or more textures were not packed')
        bpy.ops.wm.save_as_mainfile(filepath=job['blend'])
    except Exception:
        traceback.print_exc()
";
    }
}
