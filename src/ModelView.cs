using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Media3D;

namespace ModelConverter
{
    // The 3D viewport. Drag to turn, right-drag to move, wheel to zoom; or arrow keys and + / -.
    public class ModelView
    {
        readonly Border surface;
        readonly Viewport3D viewport = new Viewport3D { ClipToBounds = true };
        readonly PerspectiveCamera camera = new PerspectiveCamera { FieldOfView = 40 };
        readonly ModelVisual3D content = new ModelVisual3D();
        Point3D target, centre;
        Point last;
        double radius = 1;
        public double Yaw, Pitch, Distance;

        public ModelView(Border surface)
        {
            this.surface = surface;
            surface.Child = viewport;
            viewport.Camera = camera;
            var lights = new Model3DGroup();
            lights.Children.Add(new AmbientLight(Color.FromRgb(0x78, 0x78, 0x78)));
            lights.Children.Add(new DirectionalLight(Color.FromRgb(0x90, 0x90, 0x90), new Vector3D(-0.5, -1, -0.8)));
            lights.Children.Add(new DirectionalLight(Color.FromRgb(0x38, 0x38, 0x38), new Vector3D(0.8, 0.3, 0.6)));
            viewport.Children.Add(new ModelVisual3D { Content = lights });
            viewport.Children.Add(content);

            surface.MouseDown += (s, e) => { surface.Focus(); last = e.GetPosition(surface); surface.CaptureMouse(); };
            surface.MouseUp += (s, e) => { if (e.LeftButton == MouseButtonState.Released && e.RightButton == MouseButtonState.Released) surface.ReleaseMouseCapture(); };
            surface.MouseMove += (s, e) =>
            {
                if (!surface.IsMouseCaptured) return;
                Point now = e.GetPosition(surface);
                Vector move = now - last;
                last = now;
                if (e.LeftButton == MouseButtonState.Pressed) Turn(-move.X * 0.5, move.Y * 0.5);
                else Pan(move);
            };
            surface.MouseWheel += (s, e) => Zoom(Math.Pow(0.999, e.Delta));
            surface.KeyDown += (s, e) =>
            {
                switch (e.Key)
                {
                    case Key.Left: Turn(10, 0); break;
                    case Key.Right: Turn(-10, 0); break;
                    case Key.Up: Turn(0, 10); break;
                    case Key.Down: Turn(0, -10); break;
                    case Key.Add: case Key.OemPlus: Zoom(0.85); break;
                    case Key.Subtract: case Key.OemMinus: Zoom(1.18); break;
                    default: return;
                }
                e.Handled = true;
            };
        }

        public void Turn(double yaw, double pitch) { Yaw += yaw; Pitch = Math.Max(-89, Math.Min(89, Pitch + pitch)); Aim(); }
        public void Zoom(double factor) { Distance = Math.Max(radius * 0.005, Math.Min(radius * 40, Distance * factor)); Aim(); }

        void Pan(Vector move)
        {
            Vector3D look = camera.LookDirection, right = Vector3D.CrossProduct(look, camera.UpDirection);
            look.Normalize();
            right.Normalize();
            Vector3D up = Vector3D.CrossProduct(right, look);
            double perPixel = 2 * Distance * Math.Tan(camera.FieldOfView * Math.PI / 360) / Math.Max(1, surface.ActualWidth);
            target += (-right * move.X + up * move.Y) * perPixel;
            Aim();
        }

        public void Reset()
        {
            target = centre;
            Yaw = 35;
            Pitch = 25;
            Distance = radius / Math.Sin(camera.FieldOfView * Math.PI / 360) * 1.15;
            Aim();
        }

        void Aim()
        {
            double yaw = Yaw * Math.PI / 180, pitch = Pitch * Math.PI / 180;
            var offset = new Vector3D(Math.Sin(yaw) * Math.Cos(pitch), Math.Sin(pitch), Math.Cos(yaw) * Math.Cos(pitch)) * Distance;
            camera.Position = target + offset;
            camera.LookDirection = -offset;
            camera.UpDirection = new Vector3D(0, 1, 0);
            camera.NearPlaneDistance = Distance / 500;
            camera.FarPlaneDistance = Distance + radius * 100;
        }

        public void Clear() { content.Content = null; }

        public void Show(Model3D model, Rect3D box)
        {
            centre = new Point3D(box.X + box.SizeX / 2, box.Y + box.SizeY / 2, box.Z + box.SizeZ / 2);
            radius = Math.Max(1e-4, new Vector3D(box.SizeX, box.SizeY, box.SizeZ).Length / 2);
            var scene = new Model3DGroup();
            scene.Children.Add(Floor(centre, box.Y - radius * 0.002, radius));
            scene.Children.Add(model);
            content.Content = scene;
            Reset();
        }

        // Turns a model into something WPF can draw. Frozen, so it can be made on a background thread.
        public static Model3D Build(ModelData data)
        {
            var group = new Model3DGroup();
            foreach (var part in data.Parts.OrderBy(p => p.Transparent))   // see-through parts are drawn last
            {
                Brush brush;
                if (part.Image == null) brush = new SolidColorBrush(part.Color);
                else brush = new ImageBrush(Images.Sharpen(part.Image))
                {
                    TileMode = TileMode.Tile,
                    ViewportUnits = BrushMappingMode.Absolute,
                    Viewport = new Rect(0, 0, 1, 1)
                };
                var triangles = new Int32Collection();
                foreach (var face in part.Faces)
                    for (int i = 2; i < face.Length; i++) { triangles.Add(face[0]); triangles.Add(face[i - 1]); triangles.Add(face[i]); }
                var material = new DiffuseMaterial(brush);
                group.Children.Add(new GeometryModel3D
                {
                    Geometry = new MeshGeometry3D
                    {
                        Positions = new Point3DCollection(part.Points),
                        Normals = new Vector3DCollection(part.Normals),
                        TextureCoordinates = new PointCollection(part.Uvs),
                        TriangleIndices = triangles
                    },
                    Material = material,
                    BackMaterial = material
                });
            }
            group.Freeze();
            return group;
        }

        static Model3D Floor(Point3D middle, double y, double radius)
        {
            double step = Math.Pow(10, Math.Floor(Math.Log10(radius * 2))), width = radius * 0.005;
            int count = 1 + (int)Math.Ceiling(radius * 2 / step);
            var mesh = new MeshGeometry3D();
            double cx = Math.Round(middle.X / step) * step, cz = Math.Round(middle.Z / step) * step, half = count * step;
            for (int i = -count; i <= count; i++)
            {
                Strip(mesh, cx + i * step - width, cx + i * step + width, cz - half, cz + half, y);
                Strip(mesh, cx - half, cx + half, cz + i * step - width, cz + i * step + width, y);
            }
            var material = new EmissiveMaterial(new SolidColorBrush(Color.FromRgb(0x5A, 0x6A, 0x63)));
            var both = new MaterialGroup();
            both.Children.Add(new DiffuseMaterial(Brushes.Black));
            both.Children.Add(material);
            return new GeometryModel3D(mesh, both) { BackMaterial = both };
        }

        static void Strip(MeshGeometry3D mesh, double x0, double x1, double z0, double z1, double y)
        {
            int n = mesh.Positions.Count;
            mesh.Positions.Add(new Point3D(x0, y, z0));
            mesh.Positions.Add(new Point3D(x0, y, z1));
            mesh.Positions.Add(new Point3D(x1, y, z1));
            mesh.Positions.Add(new Point3D(x1, y, z0));
            foreach (int i in new[] { 0, 1, 2, 0, 2, 3 }) mesh.TriangleIndices.Add(n + i);
        }
    }
}
