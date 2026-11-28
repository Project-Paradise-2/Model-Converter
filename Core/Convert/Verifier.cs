using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Tdu1ToTdu2.Core.Formats;
using Tdu1ToTdu2.Core.IO;
using Tdu1ToTdu2.Core.Tdu2;

namespace Tdu1ToTdu2.Core.Convert
{
    /// <summary>Liest die geschriebenen Bänke wieder ein und prüft die Strukturen gegen die TDU2-Regeln (tdu2-specs §5).</summary>
    public sealed class Verifier
    {
        readonly Logger log;
        int _errors;
        public Verifier(Logger log) { this.log = log; }

        void Err(string s) { _errors++; log.Error("Verify: " + s); }

        public bool VerifyBank(string path)
        {
            _errors = 0;
            string name = Path.GetFileName(path);
            Bank b;
            try { b = Bank.Load(path); }
            catch (Exception ex) { Err($"{name}: bank cannot be re-read ({ex.Message})."); return false; }
            log.Info($"Verify: {name} – {b.Members.Count} members re-read.");

            var texKeys = new HashSet<ulong>();
            foreach (var m in b.ByExt(".2db")) { if (VerifyTexture(m, name)) texKeys.Add(Bin.U64(m.Data, 32)); }

            var geoGroups = new Dictionary<ulong, int>();
            var geoSlots = new Dictionary<ulong, int>();
            foreach (var m in b.ByExt(".3dg")) VerifyGeometry(m, name, geoGroups, geoSlots);

            var matKeys = new HashSet<ulong>();
            var matTextures = new List<(string mat, ulong tex)>();
            foreach (var m in b.ByExt(".2dm"))
            {
                try
                {
                    var f = EdenFile.Parse(m.Data);
                    CheckFile(f, m, name);
                    foreach (var mat in Tdu2Read.ReadMaterials(f, m.FileName))
                    {
                        matKeys.Add(mat.Key);
                        foreach (var (_, _, tex) in mat.Layers()) if (tex != 0) matTextures.Add((mat.DisplayName, tex));
                    }
                }
                catch (Exception ex) { Err($"{name}/{m.FileName}: {ex.Message}"); }
            }

            foreach (var m in b.ByExt(".3dd")) VerifyScene(m, name, geoGroups, geoSlots, matKeys);

            int foreign = matTextures.Select(x => x.tex).Distinct().Count(t => !texKeys.Contains(t));
            if (foreign > 0)
                log.Detail($"Verify: {name}: {foreign} texture key(s) are not inside this bank (shared TDU2 textures such as dirt/damage maps, resolved by the game).");

            if (_errors == 0) log.Ok($"Verify: {name} OK.");
            return _errors == 0;
        }

        void CheckFile(EdenFile f, BankMember m, string bank)
        {
            int declared = (int)Bin.U32(f.Data, 8);
            if (declared != f.Data.Length) Err($"{bank}/{m.FileName}: header size {declared} != file size {f.Data.Length}.");
            int end = 16;
            foreach (var s in f.Sections) end = s.End;
            if (end != f.Data.Length) Err($"{bank}/{m.FileName}: segments end at {end}, file at {f.Data.Length}.");
            var real = f.Top("REAL");
            if (real != null)
                for (int p = real.PayloadOffset; p + 4 <= real.PayloadEnd; p += 4)
                {
                    int at = (int)Bin.U32(f.Data, p);
                    if (at == 0) continue;
                    if (at + 4 > f.Data.Length) { Err($"{bank}/{m.FileName}: REAL entry 0x{at:x} outside the file."); continue; }
                    int target = (int)Bin.U32(f.Data, at);
                    if (target <= 0 || target >= f.Data.Length) Err($"{bank}/{m.FileName}: pointer at 0x{at:x} -> 0x{target:x} out of range.");
                }
        }

        bool VerifyTexture(BankMember m, string bank)
        {
            var d = m.Data;
            if (!EdenFile.Looks(d, ".2DB") || !Bin.TagIs(d, 16, "BMAP")) { Err($"{bank}/{m.FileName}: not a 2DB."); return false; }
            if (d.Length < 80) { Err($"{bank}/{m.FileName}: truncated."); return false; }
            return true;
        }

        void VerifyGeometry(BankMember m, string bank, Dictionary<ulong, int> groups, Dictionary<ulong, int> maxSlot)
        {
            try
            {
                var f = EdenFile.Parse(m.Data);
                CheckFile(f, m, bank);
                var d = f.Data;
                if (f.Version != 3 || f.Flags != 4) Err($"{bank}/{m.FileName}: header {f.Version}.{f.Flags}, expected 3.4.");
                var geoa = f.Top("GEOA");
                if (geoa == null) { Err($"{bank}/{m.FileName}: no GEOA."); return; }
                ulong prev = 0; bool first = true;
                int prims = 0, verts = 0;
                foreach (var (key, target, _) in f.ReadHash(geoa.Child("HASH")))
                {
                    if (!first && key <= prev) Err($"{bank}/{m.FileName}: HASH not sorted/unique at {Key8.ToName(key)}.");
                    first = false; prev = key;
                    var geom = f.At(target);
                    if (geom == null || geom.Tag != "GEOM") { Err($"{bank}/{m.FileName}: HASH {Key8.ToName(key)} -> 0x{target:x} is not a GEOM."); continue; }
                    int count = 0, slotMax = -1;
                    foreach (var ps in geom.ChildrenTagged("PRIM"))
                    {
                        count++; prims++;
                        int p = ps.PayloadOffset;
                        int ib = (int)Bin.U32(d, p), vb = (int)Bin.U32(d, p + 4);
                        int nv = (int)Bin.U32(d, p + 28), ni = (int)Bin.U32(d, p + 40);
                        slotMax = Math.Max(slotMax, Bin.U16(d, p + 16));
                        verts += nv;
                        if (!Bin.TagIs(d, vb, "DXVB")) { Err($"{bank}/{m.FileName}: {Key8.ToName(key)} PRIM VB pointer invalid."); continue; }
                        if (!Bin.TagIs(d, ib, "DXIB")) { Err($"{bank}/{m.FileName}: {Key8.ToName(key)} PRIM IB pointer invalid."); continue; }
                        if ((int)Bin.U32(d, vb + 16) != nv) Err($"{bank}/{m.FileName}: {Key8.ToName(key)} vertex count mismatch.");
                        if ((int)Bin.U32(d, ib + 16) != ni) Err($"{bank}/{m.FileName}: {Key8.ToName(key)} index count mismatch.");
                        // Größe aus den Flags
                        int dec = vb + 20;
                        int stride = 12 + (d[dec + 2] != 0 ? 8 : 0) + (d[dec + 4] != 0 ? 4 : 0) + d[dec + 8] * 8 + (d[dec + 10] != 0 ? 8 : 0) + (d[dec + 12] != 0 ? 8 : 0);
                        int vbEnd = vb + (int)Bin.U32(d, vb + 8);
                        if (vb + 48 + stride * nv > vbEnd) Err($"{bank}/{m.FileName}: {Key8.ToName(key)} vertex data larger than its DXVB.");
                        int ibEnd = ib + (int)Bin.U32(d, ib + 8);
                        if (ib + 32 + ni * 2 > ibEnd) Err($"{bank}/{m.FileName}: {Key8.ToName(key)} index data larger than its DXIB.");
                        else
                            for (int i = 0; i < ni; i++)
                                if (Bin.U16(d, ib + 32 + i * 2) >= nv) { Err($"{bank}/{m.FileName}: {Key8.ToName(key)} index {i} out of range."); break; }
                    }
                    groups[key] = count;
                    maxSlot[key] = slotMax;
                }
                log.Detail($"Verify: {m.FileName}: {groups.Count} groups, {prims} primitives, {verts} vertices.");
            }
            catch (Exception ex) { Err($"{bank}/{m.FileName}: {ex.Message}"); }
        }

        void VerifyScene(BankMember m, string bank, Dictionary<ulong, int> groups, Dictionary<ulong, int> maxSlot, HashSet<ulong> mats)
        {
            try
            {
                var f = EdenFile.Parse(m.Data);
                CheckFile(f, m, bank);
                var d = f.Data;
                var objHash = f.Top("OBJA")?.Child("HASH");
                var objEntries = new Dictionary<int, ulong>();
                foreach (var (key, target, entry) in f.ReadHash(objHash))
                {
                    objEntries[entry] = key;
                    if (groups.Count > 0 && !groups.ContainsKey(key)) Err($"{bank}/{m.FileName}: object {Key8.ToName(key)} has no geometry group.");
                    var o = f.At(target);
                    if (o != null && groups.TryGetValue(key, out int pc) && Bin.U32(d, o.PayloadOffset + 12) != pc)
                        Err($"{bank}/{m.FileName}: object {Key8.ToName(key)} primitive count differs from the geometry.");
                }
                var insa = f.Top("INSA");
                int missingMats = 0;
                foreach (var s in insa?.ChildrenTagged("INS.") ?? Enumerable.Empty<EdenSection>())
                {
                    int p = s.PayloadOffset;
                    int bankPtr = (int)Bin.U32(d, p + 68);
                    int nl = Bin.U16(d, p + 78);
                    int bankSize = 0;
                    if (bankPtr != 0)
                    {
                        if (!Bin.TagIs(d, bankPtr, "MBNK")) { Err($"{bank}/{m.FileName}: instance material bank pointer invalid."); continue; }
                        bankSize = ((int)Bin.U32(d, bankPtr + 8) - 16) / 16;
                        for (int i = 0; i < bankSize; i++)
                        {
                            ulong mk = Bin.U64(d, bankPtr + 16 + i * 16);
                            if (mats.Count > 0 && !mats.Contains(mk)) missingMats++;
                        }
                    }
                    for (int l = 0; l < nl && l < 4; l++)
                    {
                        int ptr = (int)Bin.U32(d, p + 80 + l * 20);
                        if (!objEntries.TryGetValue(ptr, out ulong ok)) { Err($"{bank}/{m.FileName}: LOD pointer 0x{ptr:x} is not an OBJA HASH entry."); continue; }
                        if (maxSlot.TryGetValue(ok, out int ms) && ms >= bankSize)
                            Err($"{bank}/{m.FileName}: group {Key8.ToName(ok)} uses material slot {ms} but its instance bank has {bankSize} entries.");
                    }
                }
                if (missingMats > 0) Err($"{bank}/{m.FileName}: {missingMats} material bank entr(y/ies) name materials missing from the .2dm.");
                var hiea = f.Top("HIEA");
                foreach (var s in hiea?.ChildrenTagged("HIE.") ?? Enumerable.Empty<EdenSection>())
                {
                    int ins = (int)Bin.U32(d, s.PayloadOffset + 4);
                    if (!Bin.TagIs(d, ins, "INS.")) Err($"{bank}/{m.FileName}: hierarchy node points to a non-instance.");
                    int parent = (int)Bin.U32(d, s.PayloadOffset + 12);
                    if (parent != 0 && !Bin.TagIs(d, parent, "HIE.")) Err($"{bank}/{m.FileName}: hierarchy parent pointer invalid.");
                }
            }
            catch (Exception ex) { Err($"{bank}/{m.FileName}: {ex.Message}"); }
        }
    }
}
