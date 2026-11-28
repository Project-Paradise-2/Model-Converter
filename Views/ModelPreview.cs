using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Media.Media3D;
using Tdu1ToTdu2.Core.IO;
using Tdu1ToTdu2.Core.Model;

namespace Tdu1ToTdu2.Views
{
    /// <summary>3D-Vorschau eines TDU1-Modells (Viewport3D, Orbit mit linker Maustaste, Zoom mit dem Mausrad).</summary>
    public sealed class ModelPreview : Border
    {
        readonly Viewport3D _vp = new Viewport3D();
        readonly PerspectiveCamera _cam = new PerspectiveCamera { FieldOfView = 45, NearPlaneDistance = 0.05, FarPlaneDistance = 500 };
        readonly ModelVisual3D _content = new ModelVisual3D();
        readonly TextBlock _hint = new TextBlock();
        double _yaw = 215, _pitch = 18, _dist = 7;
        Point3D _target = new Point3D(0, 0.6, 0);
        Point _last;
        bool _drag;

        public ModelPreview()
        {
            Background = new SolidColorBrush(Color.FromRgb(0x0F, 0x12, 0x16));
            CornerRadius = new CornerRadius(8);
            ClipToBounds = true;
            var grid = new Grid();
            _vp.Camera = _cam;
            var lights = new Model3DGroup();
            lights.Children.Add(new AmbientLight(Color.FromRgb(90, 90, 96)));
            lights.Children.Add(new DirectionalLight(Color.FromRgb(210, 210, 205), new Vector3D(-0.5, -1, -0.6)));
            lights.Children.Add(new DirectionalLight(Color.FromRgb(90, 95, 110), new Vector3D(0.6, -0.3, 0.8)));
            _vp.Children.Add(new ModelVisual3D { Content = lights });
            _vp.Children.Add(_content);
            grid.Children.Add(_vp);
            _hint.Foreground = new SolidColorBrush(Color.FromRgb(0x6B, 0x76, 0x84));
            _hint.Margin = new Thickness(10, 8, 10, 8);
            _hint.FontSize = 11.5;
            _hint.VerticalAlignment = VerticalAlignment.Bottom;
            _hint.Text = "No model loaded";
            grid.Children.Add(_hint);
            Child = grid;
            UpdateCamera();

            MouseLeftButtonDown += (s, e) => { _drag = true; _last = e.GetPosition(this); CaptureMouse(); };
            MouseLeftButtonUp += (s, e) => { _drag = false; ReleaseMouseCapture(); };
            MouseMove += (s, e) =>
            {
                if (!_drag) return;
                var p = e.GetPosition(this);
                _yaw += (p.X - _last.X) * 0.4;
                _pitch = Math.Clamp(_pitch + (p.Y - _last.Y) * 0.3, -85, 85);
                _last = p;
                UpdateCamera();
            };
            MouseWheel += (s, e) => { _dist = Math.Clamp(_dist * (e.Delta > 0 ? 0.9 : 1.1), 0.5, 80); UpdateCamera(); };
        }

        void UpdateCamera()
        {
            double y = _yaw * Math.PI / 180, p = _pitch * Math.PI / 180;
            var dir = new Vector3D(Math.Cos(p) * Math.Sin(y), Math.Sin(p), Math.Cos(p) * Math.Cos(y));
            _cam.Position = _target + dir * _dist;
            _cam.LookDirection = -dir;
            _cam.UpDirection = new Vector3D(0, 1, 0);
        }

        public void Clear(string hint = "No model loaded")
        {
            _content.Content = null;
            _hint.Text = hint;
        }

        /// <summary>Baut die Vorschau aus einem oder mehreren Modellen (Weltmatrizen aus der Hierarchie).</summary>
        public void Show(params ModelSet[] models)
        {
            var root = new Model3DGroup();
            var texCache = new Dictionary<ulong, Brush>();
            int tris = 0, parts = 0;
            var bounds = Rect3D.Empty;
            foreach (var m in models)
            {
                if (m == null) continue;
                var groups = m.Groups.ToDictionary(g => g.Key, g => g);
                foreach (var node in m.Scene.Walk())
                {
                    var ins = m.Scene.Instances[node.Instance];
                    if (ins.Lods.Count == 0 || ins.MaterialBank < 0) continue;
                    string nm = Key8.ToName(node.Key != 0 ? node.Key : ins.Key);
                    if (nm.EndsWith("_MR", StringComparison.OrdinalIgnoreCase) || nm.EndsWith("_LR", StringComparison.OrdinalIgnoreCase) ||
                        nm.StartsWith("FA_", StringComparison.OrdinalIgnoreCase) || nm.StartsWith("D_SHADOW", StringComparison.OrdinalIgnoreCase)) continue;
                    if (!groups.TryGetValue(ins.Lods[0].ObjectKey, out var g)) continue;
                    var gname = g.Name;
                    if (gname.EndsWith("_MR", StringComparison.OrdinalIgnoreCase) || gname.EndsWith("_LR", StringComparison.OrdinalIgnoreCase)) continue;
                    var w = Scene.ToMatrix(ins.Matrix);
                    var world = m.Scene.World(node);
                    var mt = new MatrixTransform3D(new Matrix3D(world.M11, world.M12, world.M13, world.M14, world.M21, world.M22, world.M23, world.M24,
                                                                world.M31, world.M32, world.M33, world.M34, world.M41, world.M42, world.M43, world.M44));
                    var bank = m.Scene.MaterialBanks[ins.MaterialBank];
                    var part = new Model3DGroup { Transform = mt };
                    foreach (var p in g.Primitives)
                    {
                        if (p.Positions == null) continue;
                        var mesh = new MeshGeometry3D();
                        var pos = new Point3DCollection(p.VertexCount);
                        foreach (var v in p.Positions) pos.Add(new Point3D(v.X, v.Y, v.Z));
                        mesh.Positions = pos;
                        if (p.Normals != null)
                        {
                            var nc = new Vector3DCollection(p.VertexCount);
                            foreach (var n in p.Normals) nc.Add(new Vector3D(n.X, n.Y, n.Z));
                            mesh.Normals = nc;
                        }
                        if (p.UVs.Count > 0)
                        {
                            var tc = new PointCollection(p.VertexCount);
                            foreach (var t in p.UVs[0]) tc.Add(new Point(t.X, t.Y));
                            mesh.TextureCoordinates = tc;
                        }
                        var idx = p.ToTriangleList();
                        var ti = new Int32Collection(idx.Count);
                        foreach (var i in idx) ti.Add(i);
                        mesh.TriangleIndices = ti;
                        mesh.Freeze();
                        tris += idx.Count / 3;
                        var mat = MaterialFor(m, p.MaterialSlot < bank.Count ? bank[p.MaterialSlot] : 0, texCache);
                        var gm = new GeometryModel3D(mesh, mat) { BackMaterial = mat };
                        part.Children.Add(gm);
                    }
                    if (part.Children.Count == 0) continue;
                    parts++;
                    root.Children.Add(part);
                    var b = part.Bounds;
                    if (!b.IsEmpty) bounds.Union(b);
                }
            }
            // D3D (links-händig) -> WPF (rechts-händig): X spiegeln
            root.Transform = new ScaleTransform3D(-1, 1, 1);
            root.Freeze();
            _content.Content = root;
            if (!bounds.IsEmpty)
            {
                _target = new Point3D(-(bounds.X + bounds.SizeX / 2), bounds.Y + bounds.SizeY / 2, bounds.Z + bounds.SizeZ / 2);
                _dist = Math.Max(2, Math.Max(bounds.SizeX, Math.Max(bounds.SizeY, bounds.SizeZ)) * 1.4);
            }
            UpdateCamera();
            _hint.Text = $"{parts} parts · {tris:N0} triangles · drag to orbit, wheel to zoom";
        }

        static Material MaterialFor(ModelSet m, ulong key, Dictionary<ulong, Brush> cache)
        {
            var mi = m.FindMaterial(key);
            Brush brush = null;
            if (mi != null)
            {
                var layer = mi.Layers.FirstOrDefault(l => l.TypeName.Equals("COLOR", StringComparison.OrdinalIgnoreCase) && l.Texture != 0)
                         ?? mi.Layers.FirstOrDefault(l => l.Texture != 0 && !l.TypeName.StartsWith("NORMAL", StringComparison.OrdinalIgnoreCase) &&
                                                          !l.TypeName.StartsWith("REFLEC", StringComparison.OrdinalIgnoreCase));
                if (layer != null)
                {
                    if (!cache.TryGetValue(layer.Texture, out brush))
                    {
                        var t = m.FindTexture(layer.Texture);
                        if (t != null && !t.IsCube && t.Width > 0 && t.Height > 0)
                        {
                            try
                            {
                                var px = Dxt.DecodeTop(t, out int w, out int h);
                                var bmp = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgra32, null, px, w * 4);
                                bmp.Freeze();
                                brush = new ImageBrush(bmp) { ViewportUnits = BrushMappingMode.Absolute, TileMode = TileMode.Tile, Viewport = new Rect(0, 0, 1, 1) };
                                brush.Freeze();
                            }
                            catch { brush = null; }
                        }
                        cache[layer.Texture] = brush;
                    }
                }
                if (brush == null)
                {
                    var c = mi.Diffuse;
                    string n = (mi.DisplayName ?? "").ToUpperInvariant();
                    if (n.StartsWith("PAINT")) c = new System.Numerics.Vector4(0.75f, 0.1f, 0.1f, 1);
                    brush = new SolidColorBrush(Color.FromArgb(255, (byte)(Math.Clamp(c.X, 0, 1) * 255), (byte)(Math.Clamp(c.Y, 0, 1) * 255), (byte)(Math.Clamp(c.Z, 0, 1) * 255)));
                    brush.Freeze();
                }
                if (mi.IsBlended && brush is SolidColorBrush sb)
                {
                    brush = new SolidColorBrush(Color.FromArgb(90, sb.Color.R, sb.Color.G, sb.Color.B));
                    brush.Freeze();
                }
            }
            brush ??= new SolidColorBrush(Color.FromRgb(160, 160, 165));
            var mg = new MaterialGroup();
            mg.Children.Add(new DiffuseMaterial(brush));
            mg.Children.Add(new SpecularMaterial(new SolidColorBrush(Color.FromArgb(70, 255, 255, 255)), 40));
            mg.Freeze();
            return mg;
        }
    }
}
