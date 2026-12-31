using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Media.Media3D;

namespace ModelConverter
{
    // A model in memory, whichever format it came from. Y is up; texture V runs from the top of the picture.
    public class ModelData
    {
        public readonly List<Part> Parts = new List<Part>();
        public int Missing;   // pieces left out because their files are damaged
        public int MissingTextures;   // texture references that could not be decoded during export

        public Part PartFor(string material, Func<Part> create)
        {
            var part = Parts.FirstOrDefault(p => p.Material == material);
            if (part == null) { part = create(); part.Material = material; Parts.Add(part); }
            return part;
        }

        // Where most of the model is. Tracks have scenery many kilometres away, which would make the rest a dot.
        public Rect3D Focus()
        {
            int step = Parts.Sum(p => p.Points.Count) / 200000 + 1;
            var points = Parts.SelectMany(p => p.Points.Where((x, i) => i % step == 0)).ToList();
            if (points.Count == 0) return Rect3D.Empty;
            Func<Func<Point3D, double>, double[]> range = axis =>
            {
                var v = points.Select(axis).OrderBy(x => x).ToArray();
                double low = v[v.Length / 50], high = v[v.Length - 1 - v.Length / 50];
                return new[] { v[0], v[v.Length - 1], low, high };
            };
            double[] a = range(p => p.X), b = range(p => p.Y), c = range(p => p.Z);
            Func<int, double> size = i => new Vector3D(a[i + 1] - a[i], b[i + 1] - b[i], c[i + 1] - c[i]).Length;
            int use = size(2) > 0 && size(0) > 3 * size(2) ? 2 : 0;
            return new Rect3D(a[use], b[use], c[use], a[use + 1] - a[use], b[use + 1] - b[use], c[use + 1] - c[use]);
        }

        public int FaceCount { get { return Parts.Sum(p => p.Faces.Count); } }
    }

    // All the faces that share one material.
    public class MaterialTexture
    {
        public string Role, Name;
        public BitmapSource Image;
    }

    public class Part
    {
        public string Material;
        public BitmapSource Image;   // null: plain colour
        public string ImageName;     // descriptive source name; the exporter also fingerprints the actual image contents
        public readonly List<MaterialTexture> TextureMaps = new List<MaterialTexture>();
        public bool Transparent;
        public Color Color = Color.FromRgb(0xC9, 0xCF, 0xCA);
        public readonly List<Point3D> Points = new List<Point3D>();
        public readonly List<Vector3D> Normals = new List<Vector3D>();
        public readonly List<Point> Uvs = new List<Point>();
        public readonly List<int[]> Faces = new List<int[]>();

        // Corners run anticlockwise seen from the front.
        public void AddFace(Point3D[] points, Point[] uvs, Vector3D[] normals)
        {
            Vector3D flat = new Vector3D();
            if (normals == null)
            {
                for (int i = 0; i < points.Length; i++)   // Newell's method: works for any polygon
                {
                    Point3D a = points[i], b = points[(i + 1) % points.Length];
                    flat += new Vector3D((a.Y - b.Y) * (a.Z + b.Z), (a.Z - b.Z) * (a.X + b.X), (a.X - b.X) * (a.Y + b.Y));
                }
                if (flat.Length > 0) flat.Normalize();
            }
            int first = Points.Count;
            for (int i = 0; i < points.Length; i++)
            {
                Points.Add(points[i]);
                Uvs.Add(uvs == null ? new Point() : uvs[i]);
                Normals.Add(normals == null ? flat : normals[i]);
            }
            Faces.Add(Enumerable.Range(first, points.Length).ToArray());
        }
    }

    public static class Images
    {
        // Decodes a picture to 32-bit colour, safe to use from any thread.
        public static BitmapSource Load(byte[] bytes)
        {
            var frame = BitmapDecoder.Create(new MemoryStream(bytes), BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad).Frames[0];
            var image = new FormatConvertedBitmap(frame, PixelFormats.Bgra32, null, 0);
            return Make(image.PixelWidth, image.PixelHeight, Pixels(image));
        }

        public static byte[] Pixels(BitmapSource image)
        {
            var pixels = new byte[image.PixelWidth * image.PixelHeight * 4];
            image.CopyPixels(pixels, image.PixelWidth * 4, 0);
            return pixels;
        }

        public static BitmapSource Make(int width, int height, byte[] pixels)
        {
            var image = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, width * 4);
            image.Freeze();
            return image;
        }

        public static bool HasTransparency(BitmapSource image)
        {
            var pixels = Pixels(image);
            for (int i = 3; i < pixels.Length; i += 4) if (pixels[i] < 255) return true;
            return false;
        }

        // Enlarges small pixel art with hard edges, so the viewport doesn't blur it.
        public static BitmapSource Sharpen(BitmapSource image)
        {
            int w = image.PixelWidth, h = image.PixelHeight, scale = 512 / Math.Max(w, h);
            if (scale < 2 || Math.Max(w, h) > 128) return image;
            byte[] from = Pixels(image), to = new byte[w * scale * h * scale * 4];
            for (int y = 0; y < h * scale; y++)
                for (int x = 0; x < w * scale; x++)
                    Buffer.BlockCopy(from, (y / scale * w + x / scale) * 4, to, (y * w * scale + x) * 4, 4);
            return Make(w * scale, h * scale, to);
        }
    }
}
