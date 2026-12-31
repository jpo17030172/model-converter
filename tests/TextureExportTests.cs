using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Media.Media3D;
using ModelConverter;

class TextureExportTests
{
    static void Check(bool ok, string name)
    {
        if (!ok) throw new Exception("FAIL: " + name);
        Console.WriteLine("OK: " + name);
    }

    static Part Triangle(string name, byte[] pixel, bool transparent = false)
    {
        var part = new Part { Material = name, ImageName = "same_name", Image = Images.Make(1, 1, pixel), Transparent = transparent };
        part.AddFace(new[] { new Point3D(0, 0, 0), new Point3D(1, 0, 0), new Point3D(0, 1, 0) },
            new[] { new Point(0, 0), new Point(1, 0), new Point(0, 1) }, null);
        return part;
    }

    [STAThread]
    static void Main()
    {
        string work = Path.Combine(Path.GetTempPath(), "ModelConverter-textures-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);
        try
        {
            byte[] red = { 0, 0, 255, 128 }, blue = { 255, 0, 0, 255 };
            var model = new ModelData();
            var a = Triangle("body", red, true);
            a.TextureMaps.Add(new MaterialTexture { Role = "roughness", Name = "mask", Image = Images.Make(1, 1, new byte[] { 60, 60, 60, 255 }) });
            a.TextureMaps.Add(new MaterialTexture { Role = "normal", Name = "normal", Image = Images.Make(1, 1, new byte[] { 255, 127, 127, 255 }) });
            a.TextureMaps.Add(new MaterialTexture { Role = "metallic", Name = "metallic", Image = Images.Make(1, 1, new byte[] { 220, 220, 220, 255 }) });
            a.TextureMaps.Add(new MaterialTexture { Role = "emissive", Name = "emissive", Image = Images.Make(1, 1, new byte[] { 80, 120, 200, 255 }) });
            a.TextureMaps.Add(new MaterialTexture { Role = "source:RainGrimeSnowMasks", Name = "weather", Image = Images.Make(1, 1, new byte[] { 25, 50, 75, 255 }) });
            model.Parts.Add(a); model.Parts.Add(Triangle("trim", blue));
            var maps = ObjFormat.Write(model, Path.Combine(work, "first.obj"));
            Check(maps["body"]["baseColor"] != maps["trim"]["baseColor"], "same-name different textures get distinct paths");
            foreach (var material in maps.Values) foreach (var relative in material.Values)
                Check(File.Exists(Path.Combine(work, relative.Replace('/', '\\'))), "texture manifest path exists");
            string redPath = Path.Combine(work, maps["body"]["baseColor"].Replace('/', '\\'));
            Check(Images.Pixels(Images.Load(File.ReadAllBytes(redPath))).SequenceEqual(red), "base colour and alpha");
            Check(Images.Pixels(Images.Load(File.ReadAllBytes(Path.Combine(work, maps["body"]["opacity"].Replace('/', '\\'))))).SequenceEqual(new byte[] { 128, 128, 128, 255 }), "opacity map contains actual alpha");
            string mtl = File.ReadAllText(Path.Combine(work, "first.mtl"));
            Check(mtl.Contains("norm " + maps["body"]["normal"]) && mtl.Contains("map_Pr " + maps["body"]["roughness"]), "normal and roughness MTL links");
            Check(mtl.Contains("map_Pm " + maps["body"]["metallic"]) && mtl.Contains("map_Ke " + maps["body"]["emissive"]), "metallic and emissive MTL links");
            Check(maps["body"].ContainsKey("source:RainGrimeSnowMasks"), "additional source map retained without assigning it a shader role");
            var next = new ModelData(); next.Parts.Add(Triangle("another", blue)); 
            ObjFormat.Write(next, Path.Combine(work, "next.obj"));
            Check(Images.Pixels(Images.Load(File.ReadAllBytes(redPath))).SequenceEqual(red), "batch export never replaces another model's texture");
            ObjFormat.Write(next, Path.Combine(work, "name with spaces.obj"));
            ObjFormat.Write(next, Path.Combine(work, "name_with_spaces.obj"));
            Check(File.ReadAllLines(Path.Combine(work, "name with spaces.obj"))[1] != File.ReadAllLines(Path.Combine(work, "name_with_spaces.obj"))[1], "material library names do not collide");
            string longFolder = string.Join("/", Enumerable.Repeat("A_very_long_game_asset_folder", 20));
            string deep = Exporter.Target(new ModelEntry { Name = "same_model", Folder = longFolder }, work, ".obj");
            string other = Exporter.Target(new ModelEntry { Name = "same_model", Folder = longFolder + "/different" }, work, ".obj");
            Check(deep.Length < 248 && deep != other, "long asset paths are shortened without collisions");
            var deepMaps = ObjFormat.Write(model, deep);
            Check(deepMaps.Values.SelectMany(map => map.Values).All(p => File.Exists(Path.Combine(Path.GetDirectoryName(deep), p.Replace('/', '\\')))), "deep asset export keeps all relative texture links valid");
            var block = new byte[16]; block[0] = 160; block[8] = 96;
            var normal = new byte[4]; Bc7.Normal(block, 0, 1, 1, normal);
            Check(normal[2] == 160 && normal[1] == 96 && normal[0] > 240 && normal[3] == 255, "BC5 normal preserves both channels and reconstructs Z");
        }
        finally { Directory.Delete(work, true); }
    }
}
