using System;
using System.Collections.Generic;
using System.Numerics;
using Tdu1ToTdu2.Core.IO;

namespace Tdu1ToTdu2.Core.Model
{
    /// <summary>Spielunabhängiges Primitiv (ein Draw-Call).</summary>
    public sealed class Primitive
    {
        public int MaterialSlot;
        public int VertexCount => Positions?.Length ?? 0;
        public Vector3[] Positions;
        public Vector3[] Normals;
        public Vector4[] Tangents;     // w = Händigkeit
        public Vector3[] Binormals;
        /// <summary>D3DCOLOR (B,G,R,A im Speicher), als uint gepackt.</summary>
        public uint[] Colors;
        public List<Vector2[]> UVs = new List<Vector2[]>();
        /// <summary>Indizes, entweder als Triangle-Strip (<see cref="IsStrip"/>) oder Dreiecksliste.</summary>
        public int[] Indices = Array.Empty<int>();
        public bool IsStrip;
        public bool WasSkinned;
        /// <summary>Billboard (Lampen-Flares FA_*): Eckoffset pro Vertex.</summary>
        public Vector2[] BillboardCorners;
        public string SourceInfo;

        public int TriangleCount => IsStrip ? Math.Max(0, Indices.Length - 2) : Indices.Length / 3;

        /// <summary>Dreiecksliste (degenerierte Dreiecke entfernt, Wicklung wie D3D-Strip).</summary>
        public List<int> ToTriangleList()
        {
            var r = new List<int>(Indices.Length * 3);
            if (!IsStrip)
            {
                for (int i = 0; i + 2 < Indices.Length; i += 3) { r.Add(Indices[i]); r.Add(Indices[i + 1]); r.Add(Indices[i + 2]); }
                return r;
            }
            for (int i = 0; i + 2 < Indices.Length; i++)
            {
                int a = Indices[i], b = Indices[i + 1], c = Indices[i + 2];
                if (a == b || b == c || a == c) continue;
                if ((i & 1) == 0) { r.Add(a); r.Add(b); r.Add(c); }
                else { r.Add(b); r.Add(a); r.Add(c); }
            }
            return r;
        }
    }

    /// <summary>Geometriegruppe (.3dg GEOM), benannt per Key8.</summary>
    public sealed class Group
    {
        public ulong Key;
        public string Name => Key8.ToName(Key);
        public readonly List<Primitive> Primitives = new List<Primitive>();
    }

    public sealed class SceneObject
    {
        public ulong Key;
        public int PrimitiveCount;
        public Vector4 Sphere;
    }

    public sealed class LodLevel
    {
        public ulong ObjectKey;
        public float Distance;
    }

    public sealed class SceneInstance
    {
        public ulong Key;              // Instanzname (aus INSA-HASH), 0 = unbenannt
        public float[] Matrix = Identity();
        public int MaterialBank = -1;  // Index in Scene.MaterialBanks, -1 = Pivot
        public readonly List<LodLevel> Lods = new List<LodLevel>();
        public uint Flags;
        public string Name => Key8.ToName(Key);

        public static float[] Identity() => new float[] { 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1 };
        public Vector3 Translation => new Vector3(Matrix[12], Matrix[13], Matrix[14]);
    }

    public sealed class HierarchyNode
    {
        public ulong Key;
        public int Instance;           // Index in Scene.Instances
        public HierarchyNode Parent;
        public readonly List<HierarchyNode> Children = new List<HierarchyNode>();
    }

    public sealed class Scene
    {
        public readonly List<List<ulong>> MaterialBanks = new List<List<ulong>>();
        public readonly List<SceneObject> Objects = new List<SceneObject>();
        public readonly List<SceneInstance> Instances = new List<SceneInstance>();
        public readonly List<HierarchyNode> Roots = new List<HierarchyNode>();

        public IEnumerable<HierarchyNode> Walk()
        {
            var st = new Stack<HierarchyNode>();
            for (int i = Roots.Count - 1; i >= 0; i--) st.Push(Roots[i]);
            while (st.Count > 0)
            {
                var n = st.Pop();
                yield return n;
                for (int i = n.Children.Count - 1; i >= 0; i--) st.Push(n.Children[i]);
            }
        }

        public HierarchyNode FindNode(ulong key)
        {
            foreach (var n in Walk()) if (n.Key == key) return n;
            return null;
        }

        public HierarchyNode FindNode(string name) => FindNode(Key8.FromName(name));

        /// <summary>Weltmatrix eines Knotens (Zeilenvektoren: world = local · parentWorld).</summary>
        public Matrix4x4 World(HierarchyNode n)
        {
            var m = ToMatrix(Instances[n.Instance].Matrix);
            var p = n.Parent;
            int guard = 0;
            while (p != null && guard++ < 64)
            {
                m = m * ToMatrix(Instances[p.Instance].Matrix);
                p = p.Parent;
            }
            return m;
        }

        public static Matrix4x4 ToMatrix(float[] a) => new Matrix4x4(
            a[0], a[1], a[2], a[3], a[4], a[5], a[6], a[7], a[8], a[9], a[10], a[11], a[12], a[13], a[14], a[15]);

        public static float[] FromMatrix(Matrix4x4 m) => new[]
        {
            m.M11, m.M12, m.M13, m.M14, m.M21, m.M22, m.M23, m.M24,
            m.M31, m.M32, m.M33, m.M34, m.M41, m.M42, m.M43, m.M44,
        };
    }

    public sealed class MaterialLayer
    {
        public ulong Type;     // COLOR, NORMAL, ...
        public ulong Texture;  // Key8 eines .2db-Stammnamens
        public byte AddressU = 1, AddressV = 1; // TDU2: 1 wrap, 2 clamp, 3 mirror
        public string TypeName => Key8.ToName(Type);
        public string TextureName => Key8.ToName(Texture);
    }

    /// <summary>Neutrales Material (aus TDU1 gelesen).</summary>
    public sealed class MaterialInfo
    {
        public ulong Key;
        public string Name;
        public ulong ShaderGuid;
        /// <summary>12 Render-State-Bytes: DepthTest, DepthWrite, AlphaSource, Cull, Fill, AlphaTest, MatrixParam,
        /// AlphaRef, SrcBlend, DstBlend, BlendOp, ColorWriteMask (in TDU1 und TDU2 identisch).</summary>
        public byte[] RenderState = new byte[12];
        public Vector4 Ambient = Vector4.One, Diffuse = Vector4.One, Specular = new Vector4(0, 0, 0, 1), Emissive = new Vector4(0, 0, 0, 1);
        public readonly List<MaterialLayer> Layers = new List<MaterialLayer>();
        /// <summary>TDU1 Shader-Konstanten (Register -> Werte).</summary>
        public readonly List<(uint register, bool vs, float[] values)> Constants = new List<(uint, bool, float[])>();
        public string DisplayName => !string.IsNullOrEmpty(Name) ? Name : Key8.ToName(Key);

        public bool IsBlended => RenderState[10] != 6;
        public bool IsAlphaTested => RenderState[5] == 0;
        public bool TwoSided => RenderState[3] == 3 || RenderState[3] == 1;
    }

    public enum TexFormat { Unknown, Dxt1, Dxt3, Dxt5, Argb8 }

    public sealed class TextureInfo
    {
        public ulong Key;
        public string Name;
        public int Width, Height, Faces = 1, Mips = 1;
        public TexFormat Format;
        /// <summary>Pixel im TDU2-Layout: je Fläche die Mipkette (größte zuerst), kleine DXT-Stufen als ganze 4x4-Blöcke.</summary>
        public byte[] Pixels;
        public string SourcePath;
        public bool IsCube => Faces == 6;

        public static int LevelSize(TexFormat f, int w, int h)
        {
            switch (f)
            {
                case TexFormat.Dxt1: return Math.Max(1, (w + 3) / 4) * Math.Max(1, (h + 3) / 4) * 8;
                case TexFormat.Dxt3:
                case TexFormat.Dxt5: return Math.Max(1, (w + 3) / 4) * Math.Max(1, (h + 3) / 4) * 16;
                case TexFormat.Argb8: return w * h * 4;
                default: return 0;
            }
        }

        public int ChainSize(int mips)
        {
            int s = 0, w = Width, h = Height;
            for (int i = 0; i < mips; i++) { s += LevelSize(Format, w, h); w = Math.Max(1, w / 2); h = Math.Max(1, h / 2); }
            return s;
        }
    }

    /// <summary>Ein Modell = .3dg + .3dd + .2dm (+ Texturen).</summary>
    public sealed class ModelSet
    {
        public string Stem;
        public readonly List<Group> Groups = new List<Group>();
        public Scene Scene = new Scene();
        public readonly List<MaterialInfo> Materials = new List<MaterialInfo>();
        public readonly List<TextureInfo> Textures = new List<TextureInfo>();

        public Group FindGroup(ulong key)
        {
            foreach (var g in Groups) if (g.Key == key) return g;
            return null;
        }

        public MaterialInfo FindMaterial(ulong key)
        {
            foreach (var m in Materials) if (m.Key == key) return m;
            return null;
        }

        public TextureInfo FindTexture(ulong key)
        {
            foreach (var t in Textures) if (t.Key == key) return t;
            return null;
        }
    }
}
