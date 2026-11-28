using System;
using System.Collections.Generic;
using System.Numerics;
using Tdu1ToTdu2.Core.Formats;
using Tdu1ToTdu2.Core.IO;
using Tdu1ToTdu2.Core.Model;

namespace Tdu1ToTdu2.Core.Tdu2
{
    /// <summary>Vertex-Layout, das ein TDU2-Material von seinem Mesh erwartet (aus dem Spender abgeleitet).</summary>
    public sealed class VertexSignature
    {
        public int UvCount = 1;
        public bool Normal = true, Color = true, Tangent = true, Binormal = true;
        public ushort LayoutWord = 0x0140;
        public bool Billboard;
        public override string ToString() =>
            $"uv={UvCount}{(Normal ? " N" : "")}{(Color ? " C" : "")}{(Tangent ? " T" : "")}{(Binormal ? " B" : "")} layout=0x{LayoutWord:x4}{(Billboard ? " billboard" : "")}";
    }

    /// <summary>MAT.-Datensatz einer TDU2-.2dm (roh, als Vorlage).</summary>
    public sealed class Tdu2Material
    {
        public ulong Key;
        public string Name;
        public byte[] Payload;          // MAT.-Payload ohne Segmentkopf
        public ulong ShaderGuid => Payload.Length >= 776 ? BitConverter.ToUInt64(Payload, 768) : 0;
        public int LayerCount => Payload.Length >= 254 ? BitConverter.ToUInt16(Payload, 252) : 0;
        public string SourceFile;
        public VertexSignature Signature;   // vom Spender-Mesh

        public IEnumerable<(int slot, ulong type, ulong tex)> Layers()
        {
            int n = Math.Min(16, LayerCount);
            for (int i = 0; i < n; i++)
            {
                int p = 256 + i * 32;
                yield return (i, BitConverter.ToUInt64(Payload, p), BitConverter.ToUInt64(Payload, p + 8));
            }
        }

        public string DisplayName => !string.IsNullOrEmpty(Name) ? Name : Key8.ToName(Key);
        public override string ToString() => DisplayName;
    }

    /// <summary>Leser für TDU2-Dateien des Spenders.</summary>
    public static class Tdu2Read
    {
        /// <summary>Feld +4 je Segment-Tag (wie der Exporter es schreibt).</summary>
        public static Dictionary<string, uint> SegmentField4(EdenFile f)
        {
            var r = new Dictionary<string, uint>();
            void Walk(List<EdenSection> list) { foreach (var s in list) { if (!r.ContainsKey(s.Tag)) r[s.Tag] = s.Field4; Walk(s.Children); } }
            Walk(f.Sections);
            return r;
        }

        public static List<Tdu2Material> ReadMaterials(EdenFile f, string source)
        {
            var list = new List<Tdu2Material>();
            var mata = f.Top("MATA");
            if (mata == null) return list;
            var d = f.Data;
            foreach (var ms in mata.ChildrenTagged("MAT."))
            {
                if (ms.PayloadLength < 832) continue;
                var payload = new byte[ms.PayloadLength];
                Buffer.BlockCopy(d, ms.PayloadOffset, payload, 0, payload.Length);
                list.Add(new Tdu2Material
                {
                    Key = Bin.U64(d, ms.PayloadOffset),
                    Name = Bin.CString(d, ms.PayloadOffset + 16, 16),
                    Payload = payload,
                    SourceFile = source,
                });
            }
            return list;
        }

        public sealed class Tdu2Prim
        {
            public int MaterialSlot;
            public VertexSignature Signature;
            public int VertexCount;
        }

        /// <summary>Gruppen-Key -> Primitive (nur Layout-Informationen).</summary>
        public static Dictionary<ulong, List<Tdu2Prim>> ReadGeometryLayout(EdenFile f)
        {
            var r = new Dictionary<ulong, List<Tdu2Prim>>();
            var d = f.Data;
            var geoa = f.Top("GEOA");
            if (geoa == null) return r;
            foreach (var (key, target, _) in f.ReadHash(geoa.Child("HASH")))
            {
                var geom = f.At(target);
                if (geom == null) continue;
                var prims = new List<Tdu2Prim>();
                foreach (var ps in geom.ChildrenTagged("PRIM"))
                {
                    int p = ps.PayloadOffset;
                    int vb = (int)Bin.U32(d, p + 4);
                    var pr = new Tdu2Prim { MaterialSlot = Bin.U16(d, p + 16), VertexCount = (int)Bin.U32(d, p + 28) };
                    if (Bin.TagIs(d, vb, "DXVB"))
                    {
                        int dec = vb + 20;
                        ushort layout = Bin.U16(d, vb + 44);
                        pr.Signature = new VertexSignature
                        {
                            Normal = d[dec + 2] != 0,
                            Color = d[dec + 4] != 0,
                            UvCount = d[dec + 8],
                            Tangent = d[dec + 10] != 0,
                            Binormal = d[dec + 12] != 0,
                            LayoutWord = layout,
                            Billboard = (layout & 0x0800) != 0,
                        };
                    }
                    prims.Add(pr);
                }
                r[key] = prims;
            }
            return r;
        }

        public sealed class Tdu2Node
        {
            public ulong Key;
            public ulong ParentKey;
            public float[] Matrix;
            public bool HasObject;
            public List<ulong> Bank;           // Material-Keys der Instanz
            public List<ulong> LodObjects = new List<ulong>();
        }

        /// <summary>Szene des Spenders (für Dummy-Knoten und Material-Zuordnung).</summary>
        public static List<Tdu2Node> ReadScene(EdenFile f)
        {
            var d = f.Data;
            var nodes = new List<Tdu2Node>();
            var banks = new Dictionary<int, List<ulong>>();
            var mbna = f.Top("MBNA");
            if (mbna != null)
                foreach (var mb in mbna.ChildrenTagged("MBNK"))
                {
                    var l = new List<ulong>();
                    for (int p = mb.PayloadOffset; p + 16 <= mb.PayloadEnd; p += 16) l.Add(Bin.U64(d, p));
                    banks[mb.Offset] = l;
                }
            var insKey = new Dictionary<int, ulong>();
            var insa = f.Top("INSA");
            if (insa == null) return nodes;
            foreach (var (key, target, _) in f.ReadHash(insa.Child("HASH"))) if (!insKey.ContainsKey(target)) insKey[target] = key;
            var byIns = new Dictionary<int, Tdu2Node>();
            foreach (var s in insa.ChildrenTagged("INS."))
            {
                int p = s.PayloadOffset;
                var n = new Tdu2Node { Key = insKey.TryGetValue(s.Offset, out var k) ? k : 0, Matrix = new float[16] };
                for (int i = 0; i < 16; i++) n.Matrix[i] = Bin.F32(d, p + i * 4);
                int bank = (int)Bin.U32(d, p + 68);
                n.Bank = bank != 0 && banks.TryGetValue(bank, out var bl) ? bl : null;
                int nl = Math.Min(4, (int)Bin.U16(d, p + 78));
                for (int l = 0; l < nl; l++)
                {
                    int ptr = (int)Bin.U32(d, p + 80 + l * 20);
                    if (ptr > 0 && ptr + 8 <= d.Length) n.LodObjects.Add(Bin.U64(d, ptr));
                }
                n.HasObject = n.LodObjects.Count > 0;
                byIns[s.Offset] = n;
                nodes.Add(n);
            }
            var hiea = f.Top("HIEA");
            if (hiea != null)
            {
                var hieIns = new Dictionary<int, int>();
                foreach (var s in hiea.ChildrenTagged("HIE.")) hieIns[s.Offset] = (int)Bin.U32(d, s.PayloadOffset + 4);
                foreach (var s in hiea.ChildrenTagged("HIE."))
                {
                    int ins = (int)Bin.U32(d, s.PayloadOffset + 4);
                    int parent = (int)Bin.U32(d, s.PayloadOffset + 12);
                    if (byIns.TryGetValue(ins, out var n) && parent != 0 && hieIns.TryGetValue(parent, out int pins) && byIns.TryGetValue(pins, out var pn))
                        n.ParentKey = pn.Key;
                }
            }
            return nodes;
        }
    }
}
