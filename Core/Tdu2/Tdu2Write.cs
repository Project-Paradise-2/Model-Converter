using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Tdu1ToTdu2.Core.Formats;
using Tdu1ToTdu2.Core.IO;
using Tdu1ToTdu2.Core.Model;

namespace Tdu1ToTdu2.Core.Tdu2
{
    /// <summary>Segment-Konstanten (+4) wie sie der TDU2-Exporter schreibt; aus dem Spender gelernt.</summary>
    public sealed class Tdu2Conventions
    {
        public Dictionary<string, uint> Geo = new Dictionary<string, uint>();
        public Dictionary<string, uint> Scene = new Dictionary<string, uint>();
        public Dictionary<string, uint> Mat = new Dictionary<string, uint>();
        public Dictionary<string, uint> Tex = new Dictionary<string, uint>();
        public ushort HieMarker = 0x4150;
        /// <summary>28 Flag-Bytes eines DXVB des Spenders (Vorlage für Slot-Typen).</summary>
        public byte[] VbFlagTemplate;

        public static uint Get(Dictionary<string, uint> d, string tag, uint def = 0) => d != null && d.TryGetValue(tag, out var v) ? v : def;
    }

    public static class Tdu2Write
    {
        // ================================================================== 2DB

        public static byte[] Texture(TextureInfo t, Tdu2Conventions conv)
        {
            uint fmt; byte layout; uint bpp;
            switch (t.Format)
            {
                case TexFormat.Dxt1: fmt = 132; layout = 0x33; bpp = 1024; break;
                case TexFormat.Dxt3: fmt = 136; layout = 0x35; bpp = 2048; break; // TDU2 schreibt 136, +60 unterscheidet
                case TexFormat.Dxt5: fmt = 136; layout = 0x37; bpp = 2048; break;
                default: fmt = 144; layout = 0x1d; bpp = 8192; break;
            }
            if (t.IsCube) fmt |= 0x40;
            int dataLen = t.Pixels.Length;
            int bmapPayload = 48 + Bin.Align(dataLen, 16);
            var w = new ByteWriter();
            w.U16(2); w.U16(0); w.U32(0); w.U32(0); w.Tag(".2DB");
            w.Tag("BMAP"); w.U32(Tdu2Conventions.Get(conv?.Tex, "BMAP")); w.U32((uint)(16 + bmapPayload)); w.U32((uint)(16 + bmapPayload));
            w.U64(t.Key);
            w.U16((ushort)t.Width); w.U16((ushort)t.Height);
            w.U16((ushort)(t.IsCube ? 6 : 1));
            w.U8((byte)t.Mips); w.U8((byte)t.Mips);
            w.U32(fmt);
            w.Zeros(8);
            w.U8(layout); w.Zeros(3);
            w.U32(bpp);
            w.Zeros(12);
            w.Bytes(t.Pixels);
            w.PadTo(16);
            w.PatchU32(8, (uint)w.Length);
            return w.ToArray();
        }

        // ================================================================== 3DG

        sealed class PreparedPrim
        {
            public Primitive Src;
            public VertexSignature Sig;
            public Vector3[] Pos, Nrm, Bin;
            public Vector4[] Tan;
            public uint[] Col;
            public List<Vector2[]> Uv;
            public Vector2[] Corners;
            public List<int> Strip;
        }

        /// <summary>
        /// Schreibt eine TDU2-.3dg (v3.4). sigOf liefert pro Primitiv das Vertex-Layout, das sein Material erwartet.
        /// </summary>
        public static byte[] Geometry(IList<Group> groups, Func<Group, Primitive, VertexSignature> sigOf, uint defaultColor,
                                      Tdu2Conventions conv, Logger log, Action<double> progress = null)
        {
            var geoNodes = new List<(ulong key, EdenNode node)>();
            var vba = new EdenNode("VBA.", Tdu2Conventions.Get(conv?.Geo, "VBA."));
            var iba = new EdenNode("IBA.", Tdu2Conventions.Get(conv?.Geo, "IBA."));
            int totalPrims = groups.Sum(g => g.Primitives.Count), done = 0;
            var seen = new HashSet<ulong>();

            foreach (var g in groups)
            {
                if (!seen.Add(g.Key)) { log?.Warn($"Geometry group {g.Name} exists twice – second copy dropped."); continue; }
                var geom = new EdenNode("GEOM", Tdu2Conventions.Get(conv?.Geo, "GEOM"));
                foreach (var src in g.Primitives)
                {
                    var sig = sigOf(g, src) ?? new VertexSignature();
                    foreach (var pp in Prepare(g, src, sig, defaultColor, log))
                    {
                        var vb = new EdenNode("DXVB", Tdu2Conventions.Get(conv?.Geo, "DXVB")) { Payload = VertexBuffer(pp, conv) };
                        var ib = new EdenNode("DXIB", Tdu2Conventions.Get(conv?.Geo, "DXIB")) { Payload = IndexBuffer(pp.Strip) };
                        vba.Add(vb); iba.Add(ib);
                        var pw = new ByteWriter();
                        pw.U32(0); pw.U32(0);         // +0 IB, +4 VB (Zeiger)
                        pw.Zeros(8);
                        pw.U16((ushort)src.MaterialSlot);
                        pw.U8(4); pw.U8(0);           // Primitivart, Bone-Palette
                        pw.U32(0);                    // BONE
                        pw.U32(0);
                        pw.U32((uint)pp.Pos.Length);
                        pw.Zeros(8);
                        pw.U32((uint)pp.Strip.Count);
                        pw.Zeros(12);
                        pw.Zeros(8);                  // grobe Bounding-Sphere: 0 (wie 225 Originalprimitive)
                        var prim = new EdenNode("PRIM", Tdu2Conventions.Get(conv?.Geo, "PRIM")) { Payload = pw.ToArray() };
                        prim.Ptr(0, EdenPtr.ToSegment(ib));
                        prim.Ptr(4, EdenPtr.ToSegment(vb));
                        geom.Add(prim);
                    }
                    progress?.Invoke(++done / (double)Math.Max(1, totalPrims));
                }
                if (geom.Children.Count == 0) { log?.Warn($"Geometry group {g.Name} ended up empty – kept as empty group."); }
                geoNodes.Add((g.Key, geom));
            }

            var geoa = new EdenNode("GEOA", Tdu2Conventions.Get(conv?.Geo, "GEOA"));
            var hash = new EdenNode("HASH", Tdu2Conventions.Get(conv?.Geo, "HASH"));
            var sorted = geoNodes.OrderBy(x => x.key).ToList();
            var hp = new ByteWriter();
            for (int i = 0; i < sorted.Count; i++) { hp.U64(sorted[i].key); hp.U32(0); hp.U32(0); }
            hash.Payload = hp.ToArray();
            for (int i = 0; i < sorted.Count; i++) hash.Ptr(i * 16 + 8, EdenPtr.ToSegment(sorted[i].node));
            geoa.Add(hash);
            foreach (var (_, node) in geoNodes) geoa.Add(node);

            var w = new EdenWriter(".3DG", 3, 4) { RealField4 = Tdu2Conventions.Get(conv?.Geo, "REAL") };
            w.Top.Add(geoa);
            w.Top.Add(vba);
            w.Top.Add(iba);
            w.Top.Add(new EdenNode("MORA", Tdu2Conventions.Get(conv?.Geo, "MORA")));
            return w.Build();
        }

        static IEnumerable<PreparedPrim> Prepare(Group g, Primitive src, VertexSignature sig, uint defaultColor, Logger log)
        {
            var tris = src.ToTriangleList();
            int n = src.VertexCount;
            if (n == 0 || tris.Count == 0) { log?.Warn($"{g.Name}: empty primitive skipped."); yield break; }

            var nrm = src.Normals ?? MeshUtil.ComputeNormals(src.Positions, tris);
            var uvs = new List<Vector2[]>(src.UVs);
            int want = Math.Max(sig.Billboard ? 1 : 0, sig.UvCount);
            if (uvs.Count == 0 && want > 0) uvs.Add(new Vector2[n]);
            while (uvs.Count < want) uvs.Add(uvs[0]);             // fehlende UV-Sätze mit UV0 füllen
            if (uvs.Count > want) uvs.RemoveRange(want, uvs.Count - want);

            Vector4[] tan = src.Tangents;
            Vector3[] bin = src.Binormals;
            if ((sig.Tangent || sig.Binormal) && (tan == null || bin == null))
            {
                MeshUtil.ComputeTangents(src.Positions, nrm, uvs.Count > 0 ? uvs[0] : null, tris, out var ct, out var cb);
                tan ??= ct;
                bin ??= cb;
            }
            var col = src.Colors;
            if (col == null && sig.Color) { col = new uint[n]; for (int i = 0; i < n; i++) col[i] = defaultColor; }

            if (n <= 65535)
            {
                var pp = new PreparedPrim { Src = src, Sig = sig, Pos = src.Positions, Nrm = nrm, Tan = tan, Bin = bin, Col = col, Uv = uvs, Corners = src.BillboardCorners };
                pp.Strip = src.IsStrip && src.Indices.Length >= 3 ? src.Indices.ToList() : MeshUtil.ListToStrip(tris);
                yield return pp;
                yield break;
            }

            // Aufteilen (16-Bit-Indizes)
            log?.Detail($"{g.Name}: primitive with {n} vertices split into 16-bit chunks.");
            int ti = 0;
            while (ti < tris.Count)
            {
                var map = new Dictionary<int, int>();
                var local = new List<int>();
                while (ti < tris.Count && map.Count < 65000)
                {
                    for (int k = 0; k < 3; k++)
                    {
                        int v = tris[ti + k];
                        if (!map.TryGetValue(v, out int lv)) { lv = map.Count; map[v] = lv; }
                        local.Add(lv);
                    }
                    ti += 3;
                }
                var back = new int[map.Count];
                foreach (var kv in map) back[kv.Value] = kv.Key;
                T[] Pick<T>(T[] a) => a == null ? null : back.Select(i => a[i]).ToArray();
                yield return new PreparedPrim
                {
                    Src = src, Sig = sig,
                    Pos = Pick(src.Positions), Nrm = Pick(nrm), Tan = Pick(tan), Bin = Pick(bin), Col = Pick(col),
                    Uv = uvs.Select(u => Pick(u)).ToList(), Corners = Pick(src.BillboardCorners),
                    Strip = MeshUtil.ListToStrip(local),
                };
            }
        }

        static void Half4(ByteWriter w, Vector3 v, float wv = 0)
        {
            w.U16(IO.Bin.ToHalf(v.X)); w.U16(IO.Bin.ToHalf(v.Y)); w.U16(IO.Bin.ToHalf(v.Z)); w.U16(IO.Bin.ToHalf(wv));
        }

        static byte[] VertexBuffer(PreparedPrim p, Tdu2Conventions conv)
        {
            var s = p.Sig;
            int n = p.Pos.Length;
            bool billboard = s.Billboard && p.Corners != null;
            bool hasN = billboard || s.Normal;
            bool hasC = s.Color && p.Col != null;
            bool hasT = s.Tangent && p.Tan != null;
            bool hasB = s.Binormal && p.Bin != null;
            int uvCount = p.Uv.Count;
            ushort layout = billboard ? (ushort)0x0840 : (s.LayoutWord == 0x1040 ? (ushort)0x1040 : (ushort)0x0140);

            var w = new ByteWriter();
            w.U32((uint)n);
            var flags = new byte[28];
            if (conv?.VbFlagTemplate != null && conv.VbFlagTemplate.Length == 28) Buffer.BlockCopy(conv.VbFlagTemplate, 0, flags, 0, 28);
            else { flags[1] = 0x00; flags[3] = 0x0b; flags[5] = 0x02; flags[9] = 0x0c; flags[11] = 0x17; flags[13] = 0x0b; flags[15] = 0x11; flags[17] = 0x12; }
            flags[0] = 1; flags[1] = 0x00;
            flags[2] = (byte)(hasN ? 1 : 0); flags[3] = 0x0b;
            flags[4] = (byte)(hasC ? 1 : 0); flags[5] = 0x02;
            flags[6] = 0; flags[7] = 0;
            flags[8] = (byte)uvCount; flags[9] = 0x0c;
            flags[10] = (byte)(hasT ? 1 : 0); flags[11] = 0x17;
            flags[12] = (byte)(hasB ? 1 : 0); flags[13] = 0x0b;
            flags[14] = 0; flags[16] = 0;            // keine Knochen
            for (int i = 18; i < 28; i++) flags[i] = 0;
            flags[24] = (byte)layout; flags[25] = (byte)(layout >> 8);
            w.Bytes(flags);

            bool handedInNormal = hasT && !hasB;
            if (billboard)
            {
                // Strom 0: Mittelpunkt, Eckoffset (Normal-Slot), UVs, Tangente, Binormale; Strom 1: Farbe
                for (int i = 0; i < n; i++)
                {
                    var q = p.Pos[i];
                    w.F32(q.X); w.F32(q.Y); w.F32(q.Z);
                    var c = p.Corners[i];
                    w.U16(IO.Bin.ToHalf(c.X)); w.U16(IO.Bin.ToHalf(c.Y)); w.U16(0); w.U16(0);
                    foreach (var uv in p.Uv) { w.F32(uv[i].X); w.F32(uv[i].Y); }
                    if (hasT) Half4(w, new Vector3(p.Tan[i].X, p.Tan[i].Y, p.Tan[i].Z));
                    if (hasB) Half4(w, p.Bin[i]);
                }
                if (hasC) for (int i = 0; i < n; i++) w.U32(p.Col[i]);
                return w.ToArray();
            }

            bool uvInFloat = layout == 0x1040;
            // Float-Strom
            for (int i = 0; i < n; i++)
            {
                var q = p.Pos[i];
                w.F32(q.X); w.F32(q.Y); w.F32(q.Z);
                if (uvInFloat) foreach (var uv in p.Uv) { w.F32(uv[i].X); w.F32(uv[i].Y); }
            }
            // Haupt-Strom
            for (int i = 0; i < n; i++)
            {
                if (hasN) Half4(w, p.Nrm[i], handedInNormal ? p.Tan[i].W : 0);
                if (hasC) w.U32(p.Col[i]);
                if (!uvInFloat) foreach (var uv in p.Uv) { w.F32(uv[i].X); w.F32(uv[i].Y); }
                if (hasT) Half4(w, new Vector3(p.Tan[i].X, p.Tan[i].Y, p.Tan[i].Z));
                if (hasB) Half4(w, p.Bin[i]);
            }
            return w.ToArray();
        }

        static byte[] IndexBuffer(List<int> strip)
        {
            var w = new ByteWriter();
            w.U32((uint)strip.Count);
            w.U32(1);
            w.U64(0);
            foreach (int i in strip) w.U16((ushort)i);
            return w.ToArray();
        }

        // ================================================================== 3DD

        public static byte[] Scene(Scene sc, IList<SceneObject> objects, Tdu2Conventions conv, Logger log)
        {
            uint F(string t) => Tdu2Conventions.Get(conv?.Scene, t);
            var top = new List<EdenNode>();

            // Material-Banken
            var mbna = new EdenNode("MBNA", F("MBNA"));
            var bankNodes = new List<EdenNode>();
            foreach (var bank in sc.MaterialBanks)
            {
                var bw = new ByteWriter();
                foreach (var k in bank) { bw.U64(k); bw.U64(0); }
                var node = new EdenNode("MBNK", F("MBNK")) { Payload = bw.ToArray() };
                bankNodes.Add(node);
                mbna.Add(node);
            }
            top.Add(mbna);

            // Objekte
            EdenNode objHash = null;
            var objEntryIndex = new Dictionary<ulong, int>();
            if (objects.Count > 0)
            {
                var obja = new EdenNode("OBJA", F("OBJA"));
                objHash = new EdenNode("HASH", F("HASH"));
                var objNodes = new List<(ulong key, EdenNode node)>();
                foreach (var o in objects)
                {
                    if (objEntryIndex.ContainsKey(o.Key)) continue;
                    var ow = new ByteWriter();
                    ow.Zeros(12); ow.U32((uint)o.PrimitiveCount);
                    ow.F32(o.Sphere.X); ow.F32(o.Sphere.Y); ow.F32(o.Sphere.Z); ow.F32(o.Sphere.W);
                    var node = new EdenNode("OBJ.", F("OBJ.")) { Payload = ow.ToArray() };
                    objNodes.Add((o.Key, node));
                    objEntryIndex[o.Key] = -1;
                }
                var sorted = objNodes.OrderBy(x => x.key).ToList();
                var hw = new ByteWriter();
                for (int i = 0; i < sorted.Count; i++) { hw.U64(sorted[i].key); hw.U32(0); hw.U32(0); objEntryIndex[sorted[i].key] = i; }
                objHash.Payload = hw.ToArray();
                for (int i = 0; i < sorted.Count; i++) objHash.Ptr(i * 16 + 8, EdenPtr.ToSegment(sorted[i].node));
                obja.Add(objHash);
                foreach (var (_, node) in objNodes) obja.Add(node);
                top.Add(obja);
            }

            // Instanzen
            var insa = new EdenNode("INSA", F("INSA"));
            var insHash = new EdenNode("HASH", F("HASH"));
            insa.Add(insHash);
            var insNodes = new EdenNode[sc.Instances.Count];
            for (int i = 0; i < sc.Instances.Count; i++)
            {
                var ins = sc.Instances[i];
                var iw = new ByteWriter();
                foreach (var f in ins.Matrix) iw.F32(f);
                iw.U32(0);
                iw.U32(0);                                              // +68 MBNK
                bool banked = ins.MaterialBank >= 0 && ins.MaterialBank < bankNodes.Count;
                var lods = ins.Lods.Where(l => objEntryIndex.TryGetValue(l.ObjectKey, out int e) && e >= 0).Take(4).ToList();
                if (ins.Lods.Count != lods.Count)
                    log?.Warn($"Instance {ins.Name}: {ins.Lods.Count - lods.Count} LOD level(s) point to missing objects and were dropped.");
                iw.U32(banked ? 0xffffffffu : 0u);
                iw.U16(banked ? (ushort)0xcdcd : (ushort)0);
                iw.U16((ushort)(banked ? lods.Count : 0));
                for (int l = 0; l < 4; l++)
                {
                    iw.U32(0);
                    iw.F32(banked && l < lods.Count ? lods[l].Distance : 0f);
                    iw.Zeros(12);
                }
                var node = new EdenNode("INS.", F("INS.")) { Payload = iw.ToArray() };
                if (banked)
                {
                    node.Ptr(68, EdenPtr.ToSegment(bankNodes[ins.MaterialBank]));
                    for (int l = 0; l < lods.Count; l++)
                        node.Ptr(80 + l * 20, EdenPtr.ToPayload(objHash, objEntryIndex[lods[l].ObjectKey] * 16));
                }
                insNodes[i] = node;
                insa.Add(node);
            }
            var named = new List<(ulong key, int idx)>();
            var seenKeys = new HashSet<ulong>();
            for (int i = 0; i < sc.Instances.Count; i++)
                if (sc.Instances[i].Key != 0 && seenKeys.Add(sc.Instances[i].Key)) named.Add((sc.Instances[i].Key, i));
            named.Sort((a, b) => a.key.CompareTo(b.key));
            var ihw = new ByteWriter();
            foreach (var (k, _) in named) { ihw.U64(k); ihw.U32(0); ihw.U32(0); }
            insHash.Payload = ihw.ToArray();
            for (int i = 0; i < named.Count; i++) insHash.Ptr(i * 16 + 8, EdenPtr.ToSegment(insNodes[named[i].idx]));
            top.Add(insa);

            // Hierarchie (Tiefensuche, Nachfahren-Anzahl)
            var hiea = new EdenNode("HIEA", F("HIEA"));
            var hieHash = new EdenNode("HASH", F("HASH"));
            hiea.Add(hieHash);
            var hieNodes = new Dictionary<HierarchyNode, EdenNode>();
            var hieNamed = new List<(ulong key, EdenNode node)>();
            var hieSeen = new HashSet<ulong>();
            int Count(HierarchyNode h) { int c = 0; foreach (var ch in h.Children) c += 1 + Count(ch); return c; }
            void Emit(HierarchyNode h)
            {
                var hw2 = new ByteWriter();
                hw2.U32(0); hw2.U32(0);
                hw2.U16((ushort)Count(h)); hw2.U16(conv?.HieMarker ?? 0x4150);
                hw2.U32(0);
                var node = new EdenNode("HIE.", F("HIE.")) { Payload = hw2.ToArray() };
                node.Ptr(4, EdenPtr.ToSegment(insNodes[h.Instance]));
                if (h.Parent != null && hieNodes.TryGetValue(h.Parent, out var pn)) node.Ptr(12, EdenPtr.ToSegment(pn));
                hieNodes[h] = node;
                hiea.Add(node);
                ulong key = h.Key != 0 ? h.Key : sc.Instances[h.Instance].Key;
                if (key != 0 && hieSeen.Add(key)) hieNamed.Add((key, node));
                foreach (var ch in h.Children) Emit(ch);
            }
            foreach (var r in sc.Roots) Emit(r);
            hieNamed.Sort((a, b) => a.key.CompareTo(b.key));
            var hhw = new ByteWriter();
            foreach (var (k, _) in hieNamed) { hhw.U64(k); hhw.U32(0); hhw.U32(0); }
            hieHash.Payload = hhw.ToArray();
            for (int i = 0; i < hieNamed.Count; i++) hieHash.Ptr(i * 16 + 8, EdenPtr.ToSegment(hieNamed[i].node));
            top.Add(hiea);

            var w = new EdenWriter(".3DD", 2, 0) { RealField4 = F("REAL") };
            w.Top.AddRange(top);
            return w.Build();
        }

        // ================================================================== 2DM

        public static byte[] Materials(IList<(ulong key, byte[] payload)> mats, Tdu2Conventions conv)
        {
            uint F(string t) => Tdu2Conventions.Get(conv?.Mat, t);
            var mata = new EdenNode("MATA", F("MATA"));
            var hash = new EdenNode("HASH", F("HASH"));
            mata.Add(hash);
            var nodes = new List<(ulong key, EdenNode node)>();
            var seen = new HashSet<ulong>();
            foreach (var (key, payload) in mats)
            {
                var node = new EdenNode("MAT.", F("MAT.")) { Payload = payload };
                mata.Add(node);
                if (seen.Add(key)) nodes.Add((key, node));
            }
            nodes.Sort((a, b) => a.key.CompareTo(b.key));
            var hw = new ByteWriter();
            foreach (var (k, _) in nodes) { hw.U64(k); hw.U32(0); hw.U32(0); }
            hash.Payload = hw.ToArray();
            for (int i = 0; i < nodes.Count; i++) hash.Ptr(i * 16 + 8, EdenPtr.ToSegment(nodes[i].node));

            var w = new EdenWriter(".2DM", 4, 0) { RealField4 = F("REAL") };
            w.Top.Add(mata);
            w.Top.Add(new EdenNode("MTPA", F("MTPA")));
            w.Top.Add(new EdenNode("UVAA", F("UVAA")));
            return w.Build();
        }
    }
}
