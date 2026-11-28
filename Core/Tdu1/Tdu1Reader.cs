using System;
using System.Collections.Generic;
using System.Numerics;
using Tdu1ToTdu2.Core.Formats;
using Tdu1ToTdu2.Core.IO;
using Tdu1ToTdu2.Core.Model;

namespace Tdu1ToTdu2.Core.Tdu1
{
    /// <summary>
    /// Leser für die TDU1-Renderdateien (Layouts aus OpenTDU: 3dg_disk.h, 3dd_disk.h, material_disk.h, 2db.h).
    /// </summary>
    public static class Tdu1Reader
    {
        // ------------------------------------------------------------------ Vertexformate (eVertexAttributeFormat)

        static readonly int[] CompSize = { 4, 2, 4, 4, 4, 2, 4, 4, 0, 4, 2, 2, 4, 2, 2, 4, 2, 4, 4, 4, 4, 4, 4, 2, 2, 2 };
        static readonly int[] CompCount = { 3, 4, 1, 1, 4, 4, 3, 4, 0, 1, 4, 4, 2, 2, 2, 1, 1, 1, 1, 2, 3, 3, 1, 4, 4, 0 };

        public static int AttributeSize(byte fmt)
        {
            if (fmt == 0x19) return 8; // TANGENT_R16G16B16A16_SNORM (LUT-Lücke im Original)
            if (fmt >= CompSize.Length) return 0;
            return CompSize[fmt] * CompCount[fmt];
        }

        static Vector3 Unpack10(uint v)
        {
            int x = ((int)(v << 22)) >> 22;
            int y = ((int)(v << 12)) >> 22;
            int z = ((int)(v << 2)) >> 22;
            float f(int c) => (c == -512 ? -511 : c) / 511f;
            return new Vector3(f(x), f(y), f(z));
        }

        static Vector3 ReadVec3(byte[] d, int o, byte fmt)
        {
            switch (fmt)
            {
                case 0x00: case 0x06: case 0x07: case 0x14: case 0x15:
                    return new Vector3(Bin.F32(d, o), Bin.F32(d, o + 4), Bin.F32(d, o + 8));
                case 0x01: case 0x0b: case 0x17:
                    return new Vector3(Bin.HalfAt(d, o), Bin.HalfAt(d, o + 2), Bin.HalfAt(d, o + 4));
                case 0x09: case 0x16:
                    return Unpack10(Bin.U32(d, o));
                case 0x18: case 0x19:
                    return new Vector3(Bin.I16(d, o) / 32767f, Bin.I16(d, o + 2) / 32767f, Bin.I16(d, o + 4) / 32767f);
                case 0x0a:
                    return new Vector3(Bin.U16(d, o) / 65535f * 2 - 1, Bin.U16(d, o + 2) / 65535f * 2 - 1, Bin.U16(d, o + 4) / 65535f * 2 - 1);
                default:
                    return Vector3.Zero;
            }
        }

        static float ReadW(byte[] d, int o, byte fmt)
        {
            switch (fmt)
            {
                case 0x07: return Bin.F32(d, o + 12);
                case 0x01: case 0x0b: case 0x17: return Bin.HalfAt(d, o + 6);
                case 0x18: case 0x19: return Bin.I16(d, o + 6) / 32767f;
                case 0x09: case 0x16: { uint v = Bin.U32(d, o) >> 30; return v == 0 ? 1 : (v == 3 ? -1 : 1); }
                default: return 1;
            }
        }

        static Vector2 ReadUv(byte[] d, int o, byte fmt)
        {
            switch (fmt)
            {
                case 0x0c: return new Vector2(Bin.F32(d, o), Bin.F32(d, o + 4));
                case 0x0d: return new Vector2(Bin.I16(d, o) / 32767f, Bin.I16(d, o + 2) / 32767f);
                case 0x0e: return new Vector2(Bin.HalfAt(d, o), Bin.HalfAt(d, o + 2));
                default: return Vector2.Zero;
            }
        }

        struct Stream { public byte Number, Format; }

        // ------------------------------------------------------------------ 3DG

        /// <summary>Puffer-Segment: TDU1 PC nutzt "DXVB"/"DXIB" (Konsolen/OpenTDU-Doku: "DLST"), Daten ab +0x50.</summary>
        static bool IsBuffer(byte[] d, int o) => Bin.TagIs(d, o, "DXVB") || Bin.TagIs(d, o, "DXIB") || Bin.TagIs(d, o, "DLST");

        public static bool IsTdu1Geometry(EdenFile f)
        {
            foreach (var s in f.Sections) if (s.Tag == "DLST") return true;
            var geoa = f.Top("GEOA");
            if (geoa == null) return false;
            foreach (var g in geoa.Children)
                foreach (var p in g.Children)
                    if (p.Tag == "PRIM") return p.PayloadLength >= 0x78;
            return false;
        }

        public static List<Group> ReadGeometry(EdenFile f, Logger log, string label)
        {
            var groups = new List<Group>();
            var d = f.Data;
            var geoa = f.Top("GEOA");
            if (geoa == null) { log?.Error($"{label}: no GEOA section found."); return groups; }
            var hash = geoa.Child("HASH");
            var keyOf = new Dictionary<int, ulong>();
            foreach (var (key, target, _) in f.ReadHash(hash)) keyOf[target] = key;

            foreach (var geom in geoa.Children)
            {
                if (geom.Tag == "HASH") continue;
                if (!keyOf.TryGetValue(geom.Offset, out ulong gkey))
                {
                    log?.Warn($"{label}: geometry group at 0x{geom.Offset:x} has no HASH entry (unnamed) – kept with a generated key.");
                    gkey = Key8.FromName("G" + geom.Offset.ToString("X7"));
                }
                var g = new Group { Key = gkey };
                int primIndex = 0;
                foreach (var ps in geom.Children)
                {
                    if (ps.Tag != "PRIM") continue;
                    try
                    {
                        var prim = ReadPrimitive(f, ps, log, $"{label}/{g.Name}#{primIndex}");
                        if (prim != null) g.Primitives.Add(prim);
                    }
                    catch (Exception ex)
                    {
                        log?.Error($"{label}/{g.Name}#{primIndex}: primitive could not be decoded ({ex.Message}).");
                    }
                    primIndex++;
                }
                groups.Add(g);
            }
            return groups;
        }

        static Primitive ReadPrimitive(EdenFile f, EdenSection ps, Logger log, string label)
        {
            var d = f.Data;
            int p = ps.PayloadOffset;
            if (ps.PayloadLength < 0x78) throw new Exception("PRIM payload too small for the TDU1 layout");
            byte type = d[p + 4];
            int pIndex = (int)Bin.U32(d, p + 8);
            int pVertex = (int)Bin.U32(d, p + 0x0C);
            byte numBones = d[p + 0x19];
            ushort material = Bin.U16(d, p + 0x1A);
            ushort indexType = Bin.U16(d, p + 0x1C);
            int numVertex = (int)Bin.U32(d, p + 0x24);
            int indexOffset = (int)Bin.U32(d, p + 0x28);
            int numIndex = (int)Bin.U32(d, p + 0x2C);

            if (type == 7) { log?.Detail($"{label}: heightmap primitive skipped."); return null; }
            if (numVertex <= 0) { log?.Warn($"{label}: primitive without vertices skipped."); return null; }

            var streams = new Stream[13];
            for (int i = 0; i < 13; i++) streams[i] = new Stream { Number = d[p + 0x30 + i * 4], Format = d[p + 0x31 + i * 4] };
            int numAttr = 0;
            for (int i = 0; i < 13; i++) numAttr += streams[i].Number;
            var offsets = new int[numAttr];
            for (int i = 0; i < numAttr; i++)
            {
                int q = p + 0x78 + i * 4;
                offsets[i] = q + 4 <= ps.PayloadEnd ? (int)Bin.U32(d, q) : 0;
            }

            if (!IsBuffer(d, pVertex)) throw new Exception($"vertex buffer pointer 0x{pVertex:x} is not a DXVB/DLST section");
            int vdata = pVertex + 0x50;
            int vend = pVertex + (int)Bin.U32(d, pVertex + 8);

            var prim = new Primitive { MaterialSlot = material == 0xffff ? 0 : material, WasSkinned = numBones > 0 };
            int attr = 0;
            int AttrBase(int k) => vdata + offsets[k];
            bool InRange(int start, int size, int count) => start >= vdata && start + size * count <= vend;

            for (int s = 0; s < 13; s++)
            {
                var st = streams[s];
                int sz = AttributeSize(st.Format);
                for (int k = 0; k < st.Number; k++, attr++)
                {
                    if (sz <= 0) continue;
                    int b = AttrBase(attr);
                    if (!InRange(b, sz, numVertex))
                    {
                        log?.Warn($"{label}: attribute stream {s}.{k} (format 0x{st.Format:x2}) lies outside its vertex buffer – ignored.");
                        continue;
                    }
                    switch (s)
                    {
                        case 0: // Position
                            if (k > 0) break;
                            if (st.Format == 0x0f) throw new Exception("height-only positions are not supported");
                            prim.Positions = new Vector3[numVertex];
                            for (int i = 0; i < numVertex; i++) prim.Positions[i] = ReadVec3(d, b + i * sz, st.Format);
                            break;
                        case 1: // Normal
                            if (k > 0) break;
                            prim.Normals = new Vector3[numVertex];
                            for (int i = 0; i < numVertex; i++)
                            {
                                var n = ReadVec3(d, b + i * sz, st.Format);
                                float len = n.Length();
                                prim.Normals[i] = len > 1e-6f && !float.IsNaN(len) ? n / len : Vector3.UnitY;
                            }
                            break;
                        case 2: // Diffuse
                            if (k > 0) break;
                            prim.Colors = new uint[numVertex];
                            for (int i = 0; i < numVertex; i++) prim.Colors[i] = Bin.U32(d, b + i * sz);
                            break;
                        case 4: // UV
                            {
                                var uv = new Vector2[numVertex];
                                for (int i = 0; i < numVertex; i++) uv[i] = ReadUv(d, b + i * sz, st.Format);
                                prim.UVs.Add(uv);
                                break;
                            }
                        case 5: // Tangent
                            if (k > 0) break;
                            prim.Tangents = new Vector4[numVertex];
                            for (int i = 0; i < numVertex; i++)
                            {
                                var t = ReadVec3(d, b + i * sz, st.Format);
                                float w = ReadW(d, b + i * sz, st.Format);
                                prim.Tangents[i] = new Vector4(t, w < 0 ? -1 : 1);
                            }
                            break;
                        case 6: // Binormal
                            if (k > 0) break;
                            prim.Binormals = new Vector3[numVertex];
                            for (int i = 0; i < numVertex; i++) prim.Binormals[i] = ReadVec3(d, b + i * sz, st.Format);
                            break;
                    }
                }
            }
            if (prim.Positions == null) throw new Exception("no position stream");

            // Indizes
            if (!IsBuffer(d, pIndex)) throw new Exception($"index buffer pointer 0x{pIndex:x} is not a DXIB/DLST section");
            int idata = pIndex + 0x50;
            int iend = pIndex + (int)Bin.U32(d, pIndex + 8);
            int isz = indexType == 0 ? 4 : 2;
            int start = idata + indexOffset * isz;
            if (start + numIndex * isz > iend)
            {
                int fit = Math.Max(0, (iend - start) / isz);
                log?.Warn($"{label}: index buffer truncated ({numIndex} declared, {fit} present).");
                numIndex = fit;
            }
            var idx = new int[numIndex];
            for (int i = 0; i < numIndex; i++) idx[i] = isz == 4 ? (int)Bin.U32(d, start + i * 4) : Bin.U16(d, start + i * 2);

            switch (type)
            {
                case 4: prim.Indices = idx; prim.IsStrip = true; break;
                case 3: prim.Indices = idx; prim.IsStrip = false; break;
                case 5:
                    {
                        var list = new List<int>();
                        for (int i = 1; i + 1 < idx.Length; i++) { list.Add(idx[0]); list.Add(idx[i]); list.Add(idx[i + 1]); }
                        prim.Indices = list.ToArray();
                        prim.IsStrip = false;
                        break;
                    }
                default:
                    log?.Warn($"{label}: primitive type {type} (points/lines) is not drawable in TDU2 – skipped.");
                    return null;
            }
            // Ungültige Indizes abfangen
            for (int i = 0; i < prim.Indices.Length; i++)
                if (prim.Indices[i] < 0 || prim.Indices[i] >= numVertex) { prim.Indices[i] = 0; }
            prim.SourceInfo = $"TDU1 type {type}, {numVertex} verts, {numIndex} idx" + (numBones > 0 ? $", {numBones} bones" : "");
            return prim;
        }

        // ------------------------------------------------------------------ 3DD

        public static Scene ReadScene(EdenFile f, Logger log, string label)
        {
            var sc = new Scene();
            var d = f.Data;
            var bankIndex = new Dictionary<int, int>();
            var mbna = f.Top("MBNA");
            if (mbna != null)
                foreach (var mb in mbna.ChildrenTagged("MBNK"))
                {
                    var list = new List<ulong>();
                    for (int p = mb.PayloadOffset; p + 16 <= mb.PayloadEnd; p += 16) list.Add(Bin.U64(d, p));
                    bankIndex[mb.Offset] = sc.MaterialBanks.Count;
                    sc.MaterialBanks.Add(list);
                }

            // Objekte: HASH-Einträge (Adresse des Eintrags wird von den LODs referenziert)
            var objByHashEntry = new Dictionary<int, ulong>();
            var obja = f.Top("OBJA");
            if (obja != null)
            {
                var keyOf = new Dictionary<int, ulong>();
                foreach (var (key, target, entry) in f.ReadHash(obja.Child("HASH")))
                {
                    keyOf[target] = key;
                    objByHashEntry[entry] = key;
                }
                foreach (var o in obja.Children)
                {
                    if (o.Tag != "OBJ.") { if (o.Tag == "HMAP") log?.Warn($"{label}: heightmap object ignored."); continue; }
                    int p = o.PayloadOffset;
                    if (!keyOf.TryGetValue(o.Offset, out ulong key)) continue;
                    sc.Objects.Add(new SceneObject
                    {
                        Key = key,
                        PrimitiveCount = (int)Bin.U32(d, p + 12),
                        Sphere = new Vector4(Bin.F32(d, p + 16), Bin.F32(d, p + 20), Bin.F32(d, p + 24), Bin.F32(d, p + 28)),
                    });
                }
            }

            var insIndex = new Dictionary<int, int>();
            var insa = f.Top("INSA");
            if (insa != null)
            {
                var keyOf = new Dictionary<int, ulong>();
                foreach (var (key, target, _) in f.ReadHash(insa.Child("HASH")))
                    if (!keyOf.ContainsKey(target)) keyOf[target] = key;
                foreach (var s in insa.ChildrenTagged("INS."))
                {
                    int p = s.PayloadOffset;
                    var ins = new SceneInstance();
                    for (int i = 0; i < 16; i++) ins.Matrix[i] = Bin.F32(d, p + i * 4);
                    ins.Flags = Bin.U32(d, p + 64);
                    int bank = (int)Bin.U32(d, p + 68);
                    ins.MaterialBank = bank != 0 && bankIndex.TryGetValue(bank, out int bi) ? bi : -1;
                    int nLod = Math.Min(4, (int)Bin.U16(d, p + 78));
                    for (int l = 0; l < nLod; l++)
                    {
                        int le = p + 80 + l * 20;
                        int ptr = (int)Bin.U32(d, le);
                        if (ptr == 0) continue;
                        ulong objKey = objByHashEntry.TryGetValue(ptr, out var k) ? k : (ptr + 8 <= d.Length ? Bin.U64(d, ptr) : 0);
                        if (objKey == 0) continue;
                        ins.Lods.Add(new LodLevel { ObjectKey = objKey, Distance = Bin.F32(d, le + 4) });
                    }
                    ins.Key = keyOf.TryGetValue(s.Offset, out ulong ik) ? ik : 0;
                    insIndex[s.Offset] = sc.Instances.Count;
                    sc.Instances.Add(ins);
                }
            }

            // Hierarchie
            var hiea = f.Top("HIEA");
            var used = new HashSet<int>();
            if (hiea != null)
            {
                var keyOf = new Dictionary<int, ulong>();
                foreach (var (key, target, _) in f.ReadHash(hiea.Child("HASH")))
                    if (!keyOf.ContainsKey(target)) keyOf[target] = key;
                var nodes = new Dictionary<int, HierarchyNode>();
                var parentOf = new Dictionary<int, int>();
                var order = new List<int>();
                foreach (var s in hiea.ChildrenTagged("HIE."))
                {
                    int p = s.PayloadOffset;
                    int insOff = (int)Bin.U32(d, p + 4);
                    if (!insIndex.TryGetValue(insOff, out int ii)) { log?.Warn($"{label}: hierarchy node without instance skipped."); continue; }
                    var n = new HierarchyNode
                    {
                        Instance = ii,
                        Key = keyOf.TryGetValue(s.Offset, out var hk) ? hk : sc.Instances[ii].Key,
                    };
                    if (n.Key != 0 && sc.Instances[ii].Key == 0) sc.Instances[ii].Key = n.Key;
                    nodes[s.Offset] = n;
                    parentOf[s.Offset] = (int)Bin.U32(d, p + 12);
                    order.Add(s.Offset);
                    used.Add(ii);
                }
                foreach (int off in order)
                {
                    var n = nodes[off];
                    int po = parentOf[off];
                    if (po != 0 && nodes.TryGetValue(po, out var parent)) { n.Parent = parent; parent.Children.Add(n); }
                    else sc.Roots.Add(n);
                }
            }
            // Instanzen ohne Hierarchie werden Wurzeln
            for (int i = 0; i < sc.Instances.Count; i++)
                if (!used.Contains(i)) sc.Roots.Add(new HierarchyNode { Instance = i, Key = sc.Instances[i].Key });
            return sc;
        }

        // ------------------------------------------------------------------ 2DM

        public static List<MaterialInfo> ReadMaterials(EdenFile f, Logger log, string label)
        {
            var list = new List<MaterialInfo>();
            var d = f.Data;
            var mata = f.Top("MATA");
            if (mata == null) { log?.Warn($"{label}: no MATA section."); return list; }
            var keyOf = new Dictionary<int, ulong>();
            foreach (var (key, target, _) in f.ReadHash(mata.Child("HASH")))
                if (!keyOf.ContainsKey(target)) keyOf[target] = key;

            foreach (var ms in mata.ChildrenTagged("MAT."))
            {
                int p = ms.PayloadOffset;
                if (ms.PayloadLength < 0xD0) { log?.Warn($"{label}: MAT. record at 0x{ms.Offset:x} too small."); continue; }
                var m = new MaterialInfo { Key = keyOf.TryGetValue(ms.Offset, out var k) ? k : 0 };
                m.Name = Key8.IsReadable(m.Key) ? Key8.ToName(m.Key) : null;
                Buffer.BlockCopy(d, p + 0x10, m.RenderState, 0, 12);
                m.Ambient = V4(d, p + 0x90); m.Diffuse = V4(d, p + 0xA0); m.Specular = V4(d, p + 0xB0); m.Emissive = V4(d, p + 0xC0);
                int numParams = Bin.U16(d, p + 2);
                for (int pi = 0; pi < numParams; pi++)
                {
                    int q = p + 0xD0 + pi * 4;
                    if (q + 4 > ms.PayloadEnd) break;
                    int parOff = (int)Bin.U32(d, q);
                    if (!Bin.TagIs(d, parOff, "PAR.")) continue;
                    int pp = parOff + 16;
                    uint type = Bin.U32(d, pp);
                    ulong guid = Bin.U64(d, pp + 8);
                    if (pi == 0) m.ShaderGuid = guid;
                    if (type == 1) { log?.Warn($"{label}/{m.DisplayName}: terrain material parameters are not supported."); continue; }
                    int numSp = (int)Bin.U32(d, pp + 0x40);
                    int layerSec = (int)Bin.U32(d, pp + 0x44);
                    int desc = pp + 0x50;
                    int data = desc + numSp * 16;
                    for (int c = 0; c < numSp && desc + c * 16 + 16 <= d.Length; c++)
                    {
                        uint reg = Bin.U32(d, desc + c * 16);
                        int size = (int)Bin.U32(d, desc + c * 16 + 8);
                        bool vs = Bin.U32(d, desc + c * 16 + 12) != 0;
                        if (size < 0 || size > 4096 || data + size > d.Length) break;
                        var vals = new float[size / 4];
                        for (int v = 0; v < vals.Length; v++) vals[v] = Bin.F32(d, data + v * 4);
                        m.Constants.Add((reg, vs, vals));
                        data += size;
                    }
                    if (pi == 0 && Bin.TagIs(d, layerSec, "LAY."))
                    {
                        int lp = layerSec + 16;
                        int numTex = Math.Min(8, (int)d[lp + 0x0C]);
                        for (int t = 0; t < 8; t++)
                        {
                            int tp = lp + 0x10 + t * 0x20;
                            if (tp + 0x20 > d.Length) break;
                            ulong ttype = Bin.U64(d, tp), tex = Bin.U64(d, tp + 8);
                            if (t >= numTex && ttype == 0 && tex == 0) continue;
                            m.Layers.Add(new MaterialLayer
                            {
                                Type = ttype,
                                Texture = tex,
                                AddressU = MapAddress(d[tp + 0x18]),
                                AddressV = MapAddress(d[tp + 0x19]),
                            });
                        }
                        // überzählige leere Slots am Ende entfernen
                        while (m.Layers.Count > 0 && m.Layers[m.Layers.Count - 1].Type == 0 && m.Layers[m.Layers.Count - 1].Texture == 0)
                            m.Layers.RemoveAt(m.Layers.Count - 1);
                    }
                }
                list.Add(m);
            }
            return list;
        }

        static byte MapAddress(byte tdu1)
        {
            switch (tdu1)
            {
                case 2: case 4: return 2;   // clamp / border
                case 3: return 3;           // mirror
                default: return 1;          // wrap
            }
        }

        static Vector4 V4(byte[] d, int o) => new Vector4(Bin.F32(d, o), Bin.F32(d, o + 4), Bin.F32(d, o + 8), Bin.F32(d, o + 12));

        // ------------------------------------------------------------------ 2DB

        public static TextureInfo ReadTexture(byte[] d, string stem, Logger log)
        {
            if (!EdenFile.Looks(d, ".2DB")) { log?.Warn($"{stem}.2db: not a 2DB file."); return null; }
            if (!Bin.TagIs(d, 16, "BMAP")) { log?.Warn($"{stem}.2db: missing BMAP section."); return null; }
            var t = new TextureInfo
            {
                Key = Bin.U64(d, 0x20),
                Name = stem,
                Width = Bin.U16(d, 0x28),
                Height = Bin.U16(d, 0x2A),
                Mips = Math.Max(1, (int)d[0x2E]),
            };
            uint flags = Bin.U32(d, 0x30);
            uint fmt = Bin.U32(d, 0x3C);
            int depth = Math.Max(1, (int)Bin.U16(d, 0x2C));
            t.Faces = (flags & 0x40) != 0 ? 6 : ((flags & 0x800) != 0 ? depth : 1);
            if (t.Key == 0) t.Key = Key8.FromName(stem);
            int src = 0x50;
            if ((flags & 0x200) != 0) { log?.Warn($"{stem}.2db: render-target texture without pixel data – skipped."); return null; }

            switch (fmt)
            {
                case 23: case 51: t.Format = TexFormat.Dxt1; break;
                case 24: case 25: case 52: case 53: t.Format = TexFormat.Dxt3; break;
                case 26: case 27: case 54: case 55: t.Format = TexFormat.Dxt5; break;
                default: t.Format = TexFormat.Argb8; break;
            }

            // Mip-Kette ab 4x4 (DXT) übernehmen, kleinere Stufen als ganze Blöcke ergänzen
            var outW = new ByteWriter();
            int maxMips = 1, mw = t.Width, mh = t.Height;
            while (maxMips < t.Mips && (mw > 1 || mh > 1)) { mw = Math.Max(1, mw / 2); mh = Math.Max(1, mh / 2); maxMips++; }
            t.Mips = Math.Min(t.Mips, maxMips);

            for (int face = 0; face < t.Faces; face++)
            {
                int w = t.Width, h = t.Height;
                byte[] lastBlock = null;
                for (int mip = 0; mip < t.Mips; mip++)
                {
                    int tdu1Size = Tdu1LevelSize(fmt, w, h);
                    int outSize = TextureInfo.LevelSize(t.Format, w, h);
                    if (src + tdu1Size > d.Length)
                    {
                        log?.Warn($"{stem}.2db: pixel data truncated at mip {mip} of face {face} – remaining levels filled.");
                        tdu1Size = Math.Max(0, d.Length - src);
                    }
                    if (t.Format == TexFormat.Argb8)
                    {
                        outW.Bytes(ConvertToArgb8(d, src, fmt, w, h, stem, log, mip == 0 && face == 0));
                    }
                    else if (w >= 4 && h >= 4 && tdu1Size >= outSize)
                    {
                        outW.Bytes(d, src, outSize);
                        int bs = t.Format == TexFormat.Dxt1 ? 8 : 16;
                        lastBlock = new byte[bs];
                        Buffer.BlockCopy(d, src, lastBlock, 0, bs);
                    }
                    else
                    {
                        int bs = t.Format == TexFormat.Dxt1 ? 8 : 16;
                        int blocks = outSize / bs;
                        var blk = lastBlock ?? new byte[bs];
                        for (int b = 0; b < blocks; b++) outW.Bytes(blk);
                    }
                    src += tdu1Size;
                    w = Math.Max(1, w / 2); h = Math.Max(1, h / 2);
                }
            }
            t.Pixels = outW.ToArray();
            return t;
        }

        /// <summary>Größe einer Mipstufe in TDU1 (Render2DB::CalcMipSize = Pitch * Höhe).</summary>
        static int Tdu1LevelSize(uint fmt, int w, int h)
        {
            switch (fmt)
            {
                case 23: case 51: return (w * 4 >> 3) * h;              // DXT1: w/2 Bytes je Pixelzeile
                case 24: case 25: case 26: case 27: case 52: case 53: case 54: case 55: case 61: return w * h;
                case 4: case 5: case 12: case 32: case 33: case 40: return w * 2 * h;
                case 6: case 11: case 34: case 39: return w * h;
                case 0: case 28: return w * 3 * h;
                case 10: case 16: return w * 8 * h;
                default: return w * 4 * h;
            }
        }

        static byte[] ConvertToArgb8(byte[] d, int src, uint fmt, int w, int h, string stem, Logger log, bool first)
        {
            int n = w * h;
            var o = new byte[n * 4];
            bool warned = false;
            for (int i = 0; i < n; i++)
            {
                byte b = 0, g = 0, r = 0, a = 255;
                switch (fmt)
                {
                    case 3: case 31: case 1: case 29: // A8R8G8B8 (B,G,R,A im Speicher)
                        if (src + i * 4 + 3 < d.Length) { b = d[src + i * 4]; g = d[src + i * 4 + 1]; r = d[src + i * 4 + 2]; a = d[src + i * 4 + 3]; }
                        break;
                    case 2: case 30: // X8R8G8B8
                        if (src + i * 4 + 3 < d.Length) { b = d[src + i * 4]; g = d[src + i * 4 + 1]; r = d[src + i * 4 + 2]; }
                        break;
                    case 0: case 28: // R8G8B8
                        if (src + i * 3 + 2 < d.Length) { b = d[src + i * 3]; g = d[src + i * 3 + 1]; r = d[src + i * 3 + 2]; }
                        break;
                    case 4: case 32: // R5G6B5
                        if (src + i * 2 + 1 < d.Length)
                        {
                            int v = Bin.U16(d, src + i * 2);
                            r = (byte)(((v >> 11) & 31) * 255 / 31); g = (byte)(((v >> 5) & 63) * 255 / 63); b = (byte)((v & 31) * 255 / 31);
                        }
                        break;
                    case 5: case 33: // A1R5G5B5
                        if (src + i * 2 + 1 < d.Length)
                        {
                            int v = Bin.U16(d, src + i * 2);
                            a = (byte)((v & 0x8000) != 0 ? 255 : 0);
                            r = (byte)(((v >> 10) & 31) * 255 / 31); g = (byte)(((v >> 5) & 31) * 255 / 31); b = (byte)((v & 31) * 255 / 31);
                        }
                        break;
                    case 6: case 34: // A8
                        if (src + i < d.Length) { r = g = b = 255; a = d[src + i]; }
                        break;
                    case 11: case 39: // L8
                        if (src + i < d.Length) { r = g = b = d[src + i]; }
                        break;
                    default:
                        if (!warned && first) { log?.Warn($"{stem}.2db: pixel format {fmt} is not supported – texture filled with grey."); warned = true; }
                        r = g = b = 128;
                        break;
                }
                o[i * 4] = b; o[i * 4 + 1] = g; o[i * 4 + 2] = r; o[i * 4 + 3] = a;
            }
            return o;
        }
    }
}
