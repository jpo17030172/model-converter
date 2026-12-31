using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace ModelConverter
{
    // Train Sim World installs its base game and DLC in separate folders beneath TS2Prototype.
    public static class TrainSimWorldFormat
    {
        // Shapes that only the game itself needs: for sound, for bumping into, for the sky, and bare bodies that are always worn under clothes.
        // The drivers of two add-ons are in the files with nothing in them.
        public static readonly Regex Useless = new Regex(@"/Audio/|/UCX_|_AO\.uasset$|occlu|collision|/Gizmos?/|/Content/Editor/|BlurVolume|/TOD/|/VFX/|ArtPlaceholder|Placeholder_Asset|Mannequin|FlatFace|/Characters(_MH)?/(Male/|Female/|Shared/)?Rig/|_Rig(_M|_\d+)?\.uasset$|/Characters/(Fe)?male/Bodies/|/TADAMI/Body/|_Torso\.uasset$|/GWRC(43|166)_[FM]_Driver\d", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        // Early stand-ins for buildings wear nothing but the grid that the engine gives to everything new.
        public static bool Unpainted(string path, string[] names)
        {
            string own = Path.GetFileNameWithoutExtension(path);
            return names.Contains("/Engine/EngineMaterials/WorldGridMaterial") && !names.Any(n => n.StartsWith("/") && !n.StartsWith("/Script/") && !n.StartsWith("/Engine/") && !n.EndsWith("/" + own, StringComparison.OrdinalIgnoreCase) && !Regex.IsMatch(n, "_(Skeleton|PhysicsAsset)$|/(SKEL|PHYS)_"));
        }

        // "TS2Prototype/Plugins/DLC/LPC_LMS_Jubilee/Content/View/Models/Exterior" -> "Trains/LPC_LMS_Jubilee/Exterior"
        public static string Place(string folder, HashSet<string> routes)
        {
            var m = Regex.Match(folder, "^[^/]+/Plugins/DLC/([^/]+)(/Content)?(/|$)(.*)$", RegexOptions.IgnoreCase); if (!m.Success) return folder == "" ? "Other" : "Base game/" + Regex.Replace(folder, "^[^/]+/Plugins/([^/]+)/Content(?=/|$)", "$1");
            string pack = m.Groups[1].Value, rest = m.Groups[4].Value; if (Regex.IsMatch(pack, "Gameplay(Pack)?$", RegexOptions.IgnoreCase)) return ("Extras/" + pack + "/" + rest).TrimEnd('/');
            bool route = routes.Contains(pack) || Regex.IsMatch(pack, "Content_?Pack$", RegexOptions.IgnoreCase); if (!route) rest = Regex.Replace(Regex.Replace(rest, "^View(_([^/]+))?(?=/|$)", "$2"), "(^|/)Models(?=/|$)", "");
            return ((route ? "Routes/" : "Trains/") + pack + "/" + rest.Trim('/')).TrimEnd('/');
        }

        public static string[] PakFolders(string root)
        {
            var content = new[] {
                Path.Combine(root, @"WindowsNoEditor\TS2Prototype\Content"),
                Path.Combine(root, @"TS2Prototype\Content"),
                Path.Combine(root, "Content"),
                root
            };
            foreach (var folder in content)
            {
                var found = new[] { Path.Combine(folder, "Paks"), Path.Combine(folder, "DLC") }
                    .Where(Directory.Exists).ToArray();
                if (found.Length != 0) return found;
            }
            return new string[0];
        }

        public static IEnumerable<string> PakFiles(string root)
        {
            return PakFolders(root).SelectMany(folder => Directory.GetFiles(folder, "*.pak", SearchOption.AllDirectories)
                .OrderBy(file => file, StringComparer.OrdinalIgnoreCase));
        }
    }
}
