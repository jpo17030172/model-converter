using System;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace ModelConverter
{
    // The picture for a game: images\<id>.png or .jpg if there is one, otherwise a drawn low-poly scene.
    public static class Artwork
    {
        const double W = 640, H = 360, Cell = 38;
        const int N = 9;

        public static Brush For(Game game, string imageFolder)
        {
            foreach (var ext in new[] { ".png", ".jpg", ".jpeg" })
            {
                string file = Path.Combine(imageFolder, game.id + ext);
                if (!File.Exists(file)) continue;
                try
                {
                    var image = new BitmapImage();
                    image.BeginInit();
                    image.CacheOption = BitmapCacheOption.OnLoad;
                    image.DecodePixelWidth = 1000;
                    image.UriSource = new Uri(file);
                    image.EndInit();
                    return new ImageBrush(image) { Stretch = Stretch.UniformToFill };
                }
                catch (Exception) { }   // unreadable picture: fall back to the drawn one
            }
            return new DrawingBrush(Draw(game))
            {
                Stretch = Stretch.UniformToFill,
                Viewbox = new Rect(0, 0, W, H),
                ViewboxUnits = BrushMappingMode.Absolute
            };
        }

        static Drawing Draw(Game game)
        {
            Color main;
            try { main = (Color)ColorConverter.ConvertFromString(game.color); }
            catch (Exception) { main = Color.FromRgb(0x6B, 0x7F, 0x76); }

            int seed = 7;
            foreach (char c in game.id) seed = unchecked(seed * 31 + c);
            var random = new Random(seed);
            var group = new DrawingGroup();
            using (var dc = group.Open())
            {
                dc.DrawRectangle(new SolidColorBrush(Mix(main, Colors.White, 0.72)), null, new Rect(0, 0, W, H));
                dc.DrawEllipse(new SolidColorBrush(Mix(main, Colors.White, 0.88)), null, new Point(W * 0.74, 92), 54, 54);
                // Back to front, so nearer shapes cover farther ones.
                for (int sum = 0; sum <= 2 * (N - 1); sum++)
                    for (int x = 0; x < N; x++)
                    {
                        int y = sum - x;
                        if (y >= 0 && y < N) DrawCell(dc, game.scene, x, y, main, random);
                    }
            }
            group.Freeze();
            return group;
        }

        static void DrawCell(DrawingContext dc, string scene, int x, int y, Color main, Random r)
        {
            double roll = r.NextDouble(), size = r.NextDouble();
            Color ground = Mix(main, Colors.White, 0.38), dark = Mix(main, Colors.Black, 0.35), pale = Mix(main, Colors.White, 0.8);
            if (scene == "blocks")
            {
                double h = Math.Round(1.8 + 1.6 * Math.Sin(x * 0.8) * Math.Cos(y * 0.7) + size * 0.7) * 0.6;
                Box(dc, x, y, 0, 1, h, h < 0.9 ? Color.FromRgb(0x5A, 0x92, 0xC4) : main);
                if (h > 1.5 && roll > 0.8) { Box(dc, x, y, h, 0.35, 0.8, Color.FromRgb(0x7A, 0x58, 0x3A)); Box(dc, x, y, h + 0.8, 0.95, 0.9, dark); }
                return;
            }
            Box(dc, x, y, -0.25, 1, 0.25, ground);
            switch (scene)
            {
                case "mountains":
                    if (x + y < 9 && roll > 0.35) Pyramid(dc, x, y, 0, 1.5, 1.6 + size * 2.4, x + y < 6 ? pale : main);
                    else if (roll > 0.45) Pyramid(dc, x, y, 0, 0.55, 1.1 + size * 0.6, dark);
                    break;
                case "city":
                    if (x % 3 != 1 && y % 3 != 1) Box(dc, x, y, 0, 0.82, 0.8 + size * (x + y < 9 ? 4.2 : 1.6), roll > 0.6 ? pale : roll > 0.3 ? main : dark);
                    break;
                case "neon":   // dark towers with lit bands
                    if (x % 3 == 1 || y % 3 == 1) break;
                    double top = 0.7 + size * (x + y < 9 ? 4.4 : 1.5);
                    Color side = Color.FromRgb(0x2C, 0x30, 0x42), lit = roll > 0.66 ? main : roll > 0.33 ? Color.FromRgb(0x28, 0xC4, 0xD4) : Color.FromRgb(0xE0, 0x3C, 0x8C);
                    Box(dc, x, y, 0, 0.82, top * 0.6, side);
                    Box(dc, x, y, top * 0.6, 0.84, 0.12, lit);
                    Box(dc, x, y, top * 0.6 + 0.12, 0.7, top * 0.4, side);
                    if (roll > 0.5) Box(dc, x, y, top + 0.12, 0.3, 0.1, lit);
                    break;
                case "ruins":
                    if (roll > 0.72) Box(dc, x, y, 0, 0.85, 0.6 + size * 2.6, dark);
                    else if (roll > 0.52) { Box(dc, x, y, 0, 0.12, 1.6, dark); Box(dc, x, y, 1.2, 0.5, 0.1, dark); }
                    else if (roll > 0.38) Box(dc, x, y, 0, 0.5, 0.25, main);
                    break;
                case "outpost":   // low clay houses, tall poles and a landed ship on the sand
                    if (x == 5 && y == 5) { Box(dc, x, y, 0.15, 1.7, 0.22, Color.FromRgb(0xC9, 0xCC, 0xD0)); Box(dc, x, y, 0.37, 0.7, 0.26, Color.FromRgb(0x8E, 0x96, 0xA0)); Box(dc, x, y, 0.63, 0.3, 0.1, Color.FromRgb(0xC8, 0x4A, 0x3A)); }
                    else if (x > 3 && y > 3 && x < 7 && y < 7) break;
                    else if (x % 3 == 1 && y % 3 == 1) { Box(dc, x, y, 0, 1.2, 0.7, pale); Box(dc, x, y, 0.7, 0.8, 0.3, pale); Box(dc, x, y, 1, 0.4, 0.16, main); }
                    else if (roll > 0.82) { Box(dc, x, y, 0, 0.12, 1.5 + size, dark); Box(dc, x, y, 1.1, 0.3, 0.1, dark); }
                    else if (roll < 0.14) Box(dc, x, y, 0, 0.4, 0.3, dark);
                    break;
                case "houses":
                    if (x % 3 == 1 && y % 3 == 1) { Box(dc, x, y, 0, 1.15, 1.0, pale); Pyramid(dc, x, y, 1.0, 1.5, 0.95, roll > 0.5 ? Color.FromRgb(0xD9, 0x6C, 0x4A) : dark); }
                    else if (roll > 0.72 && (x % 3 == 2 || y % 3 == 2)) { Box(dc, x, y, 0, 0.12, 0.4, dark); Pyramid(dc, x, y, 0.35, 0.6, 1.1, main); }
                    break;
                case "tanks":
                    if (x % 3 == 1 && y % 3 == 1)
                    {
                        Color hull = roll > 0.5 ? main : dark;
                        Box(dc, x, y, 0, 1.35, 0.3, Color.FromRgb(0x3A, 0x3D, 0x38));
                        Box(dc, x, y, 0.3, 1.2, 0.3, hull);
                        Box(dc, x, y, 0.6, 0.66, 0.34, Mix(hull, Colors.White, 0.12));
                        dc.DrawLine(new Pen(new SolidColorBrush(Mix(hull, Colors.Black, 0.4)), 5), Iso(x + 0.5, y + 0.8, 0.8), Iso(x + 0.5, y + 1.75, 0.88));
                    }
                    else if (roll > 0.82) Pyramid(dc, x, y, 0, 0.5, 0.9 + size * 0.5, dark);
                    break;
                case "railway":
                    if (y == 3)
                    {
                        Box(dc, x, y, -0.02, 1, 0.04, Color.FromRgb(0x8C, 0x7E, 0x6E));
                        dc.DrawLine(new Pen(new SolidColorBrush(Color.FromRgb(0x4A, 0x46, 0x42)), 3), Iso(x, y + 0.3, 0.06), Iso(x + 1, y + 0.3, 0.06));
                        dc.DrawLine(new Pen(new SolidColorBrush(Color.FromRgb(0x4A, 0x46, 0x42)), 3), Iso(x, y + 0.7, 0.06), Iso(x + 1, y + 0.7, 0.06));
                        if (x > 1 && x < 7)
                        {
                            Box(dc, x, y, 0.08, 0.86, 0.42, x == 6 ? Color.FromRgb(0xC8, 0x4A, 0x3A) : main);
                            Box(dc, x, y, 0.5, 0.78, 0.08, dark);
                        }
                    }
                    else if (y == 2 && x > 2 && x < 6) Box(dc, x, y, 0, 0.9, 0.6 + (x == 4 ? 0.5 : 0), x == 4 ? pale : Color.FromRgb(0xB8, 0x74, 0x52));
                    else if (roll > 0.5) Pyramid(dc, x, y, 0, 0.6, 0.9 + size * 0.7, Color.FromRgb(0x4E, 0x7A, 0x4C));
                    break;
                case "fleet":
                    Box(dc, x, y, -0.04, 1, 0.04 + size * 0.03, Mix(Color.FromRgb(0x3E, 0x78, 0x8C), Colors.White, roll * 0.12));
                    if ((x + 2 * y) % 5 == 2 && y > 0 && y < 7)
                    {
                        Box(dc, x, y, 0.04, 0.8, 0.26, Color.FromRgb(0x6E, 0x4A, 0x32));
                        Box(dc, x, y, 0.3, 0.84, 0.06, main);
                        Box(dc, x, y, 0.36, 0.08, 1.5, Color.FromRgb(0x4E, 0x38, 0x28));
                        Box(dc, x, y, 0.55, 0.56, 0.5, Color.FromRgb(0xEE, 0xE4, 0xCC));
                        Box(dc, x, y, 1.12, 0.42, 0.4, Color.FromRgb(0xEE, 0xE4, 0xCC));
                        Box(dc, x, y, 1.86, 0.2, 0.12, main);
                    }
                    break;
                case "army":
                    if (y == 1 && x % 3 == 1)
                    {
                        Box(dc, x, y, 0.08, 0.6, 0.2, Color.FromRgb(0x6E, 0x4A, 0x32));
                        Box(dc, x, y, 0.28, 0.3, 0.22, Color.FromRgb(0x3A, 0x3C, 0x40));
                    }
                    else if (y > 1 && y < 6 && y != 4 && x > 0 && x < 7)
                    {
                        Box(dc, x, y, 0, 0.26, 0.34, Color.FromRgb(0xE6, 0xE2, 0xD8));
                        Box(dc, x, y, 0.34, 0.36, 0.4, main);
                        Box(dc, x, y, 0.74, 0.2, 0.16, Color.FromRgb(0xE0, 0xB4, 0x92));
                        Box(dc, x, y, 0.9, 0.26, 0.24, Color.FromRgb(0x2A, 0x2A, 0x30));
                        if (x == 4 && y == 3)
                        {
                            Box(dc, x, y, 1.14, 0.06, 0.9, Color.FromRgb(0x6E, 0x4A, 0x32));
                            Box(dc, x, y, 1.7, 0.5, 0.34, Color.FromRgb(0xC8, 0x4A, 0x3A));
                        }
                    }
                    else if (roll > 0.72) Pyramid(dc, x, y, 0, 0.6, 0.8 + size * 0.6, Color.FromRgb(0x4E, 0x7A, 0x4C));
                    break;
                case "highway":
                    if (x == 4 || x == 3)
                    {
                        Box(dc, x, y, -0.02, 1, 0.03, Color.FromRgb(0x4A, 0x4D, 0x50));
                        if (y % 3 == 1)
                        {
                            Color paint = y == 4 ? pale : x == 4 ? main : dark;
                            Box(dc, x, y, 0.06, 0.74, 0.22, paint);
                            Box(dc, x, y, 0.28, 0.42, 0.18, Color.FromRgb(0x2E, 0x36, 0x3C));
                        }
                    }
                    else if (x < 2) Pyramid(dc, x, y, 0, 1.1, 0.9 + size * 1.3, Mix(Color.FromRgb(0xC9, 0x8A, 0x52), Colors.Black, roll * 0.25));
                    else if (roll > 0.55)
                    {
                        Box(dc, x, y, 0, 0.2, 0.7 + size * 0.5, Color.FromRgb(0x4E, 0x7A, 0x4C));
                        Box(dc, x, y, 0.35, 0.46, 0.14, Color.FromRgb(0x5B, 0x8C, 0x58));
                    }
                    break;
                case "mansion":   // a dark house with a few lit windows, among bare trees
                    bool house = y == 2 && x > 1 && x < 7;
                    if (house)
                    {
                        double tall = x == 4 ? 2.3 : x == 2 || x == 6 ? 1.9 : 1.4;
                        Box(dc, x, y, 0, 1, tall, Color.FromRgb(0x4B, 0x47, 0x4F));
                        dc.DrawRectangle(new SolidColorBrush(x % 2 == 0 ? Color.FromRgb(0xF2, 0xC1, 0x5A) : Color.FromRgb(0x2C, 0x2A, 0x30)), null, new Rect(Iso(x + 0.45, y + 1, tall * 0.68), new Size(9, 14)));
                        Pyramid(dc, x, y, tall, 1.08, x == 4 ? 1.2 : 0.8, dark);
                    }
                    else if (y == 5 && x != 4) { Box(dc, x, y, 0, 0.1, 0.7, Color.FromRgb(0x2C, 0x2A, 0x30)); Box(dc, x, y, 0.3, 0.9, 0.06, Color.FromRgb(0x2C, 0x2A, 0x30)); }
                    else if (x == 4 && y > 2) Box(dc, x, y, -0.02, 0.7, 0.04, Mix(ground, Colors.White, 0.35));
                    else if (roll > 0.66) { Box(dc, x, y, 0, 0.12, 0.8 + size * 0.5, Color.FromRgb(0x3A, 0x31, 0x2E)); Box(dc, x, y, 0.7 + size * 0.4, 0.55, 0.08, Color.FromRgb(0x3A, 0x31, 0x2E)); }
                    else if (roll < 0.16) Box(dc, x, y, 0, 0.3, 0.4, Color.FromRgb(0xA9, 0xA6, 0xAC));
                    break;
                case "pits":
                    if (y == 1)   // garages
                    {
                        Box(dc, x, y, 0, 1, 0.9, x % 2 == 0 ? Colors.White : pale);
                        Box(dc, x, y, 0.9, 1, 0.16, x % 2 == 0 ? main : dark);
                    }
                    else if (y > 1 && y < 6)
                    {
                        Box(dc, x, y, -0.02, 1, 0.03, Color.FromRgb(0x4A, 0x4D, 0x50));
                        if ((y == 3 && x % 2 == 1) || (y == 5 && x % 4 == 2))
                        {
                            Color shell = y == 5 ? Color.FromRgb(0xE0, 0xA2, 0x3B) : x % 4 == 1 ? main : Color.FromRgb(0xD0, 0x4A, 0x3E);
                            Box(dc, x, y, 0.06, 0.78, 0.22, shell);
                            Box(dc, x, y, 0.28, 0.42, 0.18, Color.FromRgb(0x2E, 0x36, 0x3C));
                        }
                    }
                    else if (y == 6) Box(dc, x, y, 0, 1, 0.12, x % 2 == 0 ? main : Colors.White);
                    else if (roll > 0.5) Pyramid(dc, x, y, 0, 0.6, 0.9 + size * 0.7, Color.FromRgb(0x4E, 0x7A, 0x4C));
                    break;
                case "race":
                    bool road = y == 3 || y == 4;
                    if (road)
                    {
                        Box(dc, x, y, -0.02, 1, 0.03, Color.FromRgb(0x4A, 0x4D, 0x50));
                        if (x % 3 == 1)
                        {
                            Color body = x == 4 ? pale : y == 3 ? main : dark;
                            Box(dc, x, y, 0.06, 0.74, 0.24, body);
                            Box(dc, x, y, 0.3, 0.42, 0.2, Color.FromRgb(0x2E, 0x36, 0x3C));
                        }
                    }
                    else if (y == 2 || y == 5) Box(dc, x, y, 0, 1, 0.1, x % 2 == 0 ? Color.FromRgb(0xC8, 0x3C, 0x32) : Colors.White);
                    else if (y == 0 && x < 7) Box(dc, x, y, 0, 0.95, 0.9 + (x % 2) * 0.35, x % 2 == 0 ? pale : dark);
                    else if (roll > 0.6) Pyramid(dc, x, y, 0, 0.6, 1 + size * 0.7, Color.FromRgb(0x4E, 0x7A, 0x4C));
                    break;
                default:   // "crates"
                    if (roll > 0.55)
                    {
                        Color c = size > 0.6 ? Color.FromRgb(0xE0, 0xA2, 0x3B) : main;
                        Box(dc, x, y, 0, 0.8, 0.8, c);
                        if (roll > 0.75) Box(dc, x, y, 0.8, 0.7, 0.7, size > 0.4 ? pale : dark);
                        if (roll > 0.92) Box(dc, x, y, 1.5, 0.55, 0.55, c);
                    }
                    break;
            }
        }

        static Point Iso(double x, double y, double z)
        {
            return new Point(W / 2 + (x - y) * Cell, 92 + (x + y) * Cell / 2 - z * Cell);
        }

        static void Box(DrawingContext dc, int cx, int cy, double z, double size, double h, Color c)
        {
            double a = 0.5 - size / 2, b = 0.5 + size / 2, t = z + h;
            Face(dc, c, 0.16, Iso(cx + a, cy + a, t), Iso(cx + b, cy + a, t), Iso(cx + b, cy + b, t), Iso(cx + a, cy + b, t));
            Face(dc, c, 0, Iso(cx + a, cy + b, t), Iso(cx + b, cy + b, t), Iso(cx + b, cy + b, z), Iso(cx + a, cy + b, z));
            Face(dc, c, -0.24, Iso(cx + b, cy + a, t), Iso(cx + b, cy + b, t), Iso(cx + b, cy + b, z), Iso(cx + b, cy + a, z));
        }

        static void Pyramid(DrawingContext dc, int cx, int cy, double z, double size, double h, Color c)
        {
            double a = 0.5 - size / 2, b = 0.5 + size / 2;
            Point top = Iso(cx + 0.5, cy + 0.5, z + h);
            Face(dc, c, 0.12, Iso(cx + a, cy + b, z), Iso(cx + b, cy + b, z), top);
            Face(dc, c, -0.2, Iso(cx + b, cy + a, z), Iso(cx + b, cy + b, z), top);
        }

        static void Face(DrawingContext dc, Color c, double light, params Point[] points)
        {
            var brush = new SolidColorBrush(light >= 0 ? Mix(c, Colors.White, light) : Mix(c, Colors.Black, -light));
            var shape = new StreamGeometry();
            using (var g = shape.Open())
            {
                g.BeginFigure(points[0], true, true);
                for (int i = 1; i < points.Length; i++) g.LineTo(points[i], true, false);
            }
            dc.DrawGeometry(brush, new Pen(brush, 0.6), shape);   // thin outline hides seams between faces
        }

        static Color Mix(Color a, Color b, double t)
        {
            return Color.FromRgb((byte)(a.R + (b.R - a.R) * t), (byte)(a.G + (b.G - a.G) * t), (byte)(a.B + (b.B - a.B) * t));
        }
    }
}
