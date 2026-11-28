using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace Tdu1ToTdu2.Core.IO
{
    /// <summary>Ein Mitglied einer .bnk (TDU1 oder TDU2).</summary>
    public sealed class BankMember
    {
        /// <summary>Voller Build-Pfad mit '/' (z.B. "d:/eden-prog/.../maps/body.2db").</summary>
        public string Path;
        public byte[] Data;
        /// <summary>Typcode: hohe 16 Bit = Loader-Klasse, niedrige 16 Bit = Art (0 3dd, 1 3dg, 2 2dm, 3 2db ...).</summary>
        public uint TypeCode;
        public uint Date;
        public uint Crc;
        public uint Extra;

        public string FileName => System.IO.Path.GetFileName(Path.Replace('\\', '/'));
        public string Extension => System.IO.Path.GetExtension(FileName).ToLowerInvariant();
        public string Stem => System.IO.Path.GetFileNameWithoutExtension(FileName);
        public string Directory
        {
            get
            {
                var p = Path.Replace('\\', '/');
                int i = p.LastIndexOf('/');
                return i < 0 ? "" : p.Substring(0, i);
            }
        }

        public BankMember Clone() => new BankMember
        {
            Path = Path, Data = Data, TypeCode = TypeCode, Date = Date, Crc = Crc, Extra = Extra,
        };

        public override string ToString() => $"{FileName} ({Data?.Length ?? 0} B, 0x{TypeCode:x8})";
    }

    /// <summary>
    /// Eden-Bank ("KNAB"). Lesen für TDU1 (16-Byte-Größeneinträge) und TDU2 (20 Byte),
    /// Schreiben im TDU2-Layout (siehe tdu2-specs §3.5).
    /// </summary>
    public sealed class Bank
    {
        public string SourcePath;
        public readonly List<BankMember> Members = new List<BankMember>();

        // Header-Felder (beim Schreiben übernommen, wenn eine Spender-Bank gelesen wurde)
        public ushort Flag1, Flag2;
        public uint BlockSize1 = 32, BlockSize2 = 16;
        public uint Year = 2010;
        public bool HasTypeSection = true;
        public int RecordSize = 20;
        public bool TypeSectionHasSentinel;

        // ------------------------------------------------------------------ Lesen

        public static Bank Load(string path)
        {
            var b = Parse(File.ReadAllBytes(path));
            b.SourcePath = path;
            return b;
        }

        public static bool LooksLikeBank(byte[] d) => d.Length >= 0x48 && Bin.TagIs(d, 8, "KNAB");

        public static Bank Parse(byte[] d)
        {
            if (!LooksLikeBank(d)) throw new InvalidDataException("Keine Eden-Bank (KNAB fehlt).");
            var bank = new Bank();
            bank.Flag1 = Bin.U16(d, 0x14);
            bank.Flag2 = Bin.U16(d, 0x16);
            bank.BlockSize1 = Bin.U32(d, 0x20);
            bank.BlockSize2 = Bin.U32(d, 0x24);
            int count = (int)Bin.U32(d, 0x28);
            bank.Year = Bin.U32(d, 0x2C);
            int secSize = (int)Bin.U32(d, 0x30);
            int secType = (int)Bin.U32(d, 0x34);
            int secTree = (int)Bin.U32(d, 0x38);
            int secOrder = (int)Bin.U32(d, 0x3C);

            if (count == 0 || secSize == 0) return bank;

            int sizeLen = (int)Bin.U32(d, secSize);
            int stride = sizeLen / Math.Max(1, count + 1);
            if (stride != 16 && stride != 20) stride = sizeLen >= (count + 1) * 20 ? 20 : 16;
            bank.RecordSize = stride;

            var records = new List<BankMember>();
            for (int i = 0; i < count; i++)
            {
                int o = secSize + 8 + i * stride;
                int off = (int)Bin.U32(d, o);
                int size = (int)Bin.U32(d, o + 4);
                var m = new BankMember
                {
                    Date = Bin.U32(d, o + 8),
                    Crc = Bin.U32(d, o + 12),
                    Extra = stride >= 20 ? Bin.U32(d, o + 16) : 0,
                };
                if (off < 0 || size < 0 || off + size > d.Length) { off = 0; size = 0; }
                m.Data = new byte[size];
                Buffer.BlockCopy(d, off, m.Data, 0, size);
                if (secType != 0)
                {
                    m.TypeCode = Bin.U32(d, secType + 8 + i * 4);
                }
                else
                {
                    // Fallback wie im Spiel: Header-Typ (SubType = +0x14, Type = +0x16)
                    m.TypeCode = ((uint)bank.Flag2 << 16) | bank.Flag1;
                }
                records.Add(m);
            }
            bank.HasTypeSection = secType != 0;
            if (secType != 0)
            {
                int typeLen = (int)Bin.U32(d, secType);
                bank.TypeSectionHasSentinel = typeLen >= (count + 1) * 4;
            }

            // Namensbaum
            var names = new List<string>();
            if (secTree != 0)
            {
                int treeLen = (int)Bin.U32(d, secTree);
                int p = secTree + 8, end = Math.Min(d.Length, secTree + 8 + treeLen);
                var stack = new List<string>();
                bool v2 = p < end && d[p] != 0 && d[p] < 0x80;
                int guard = 0;
                while (p < end && d[p] != 0 && guard++ < 64)
                    p = ReadNode(d, p, end, stack, names, v2);
            }

            // Reihenfolge (Blatt i -> Größeneintrag order[i])
            var assigned = new bool[count];
            if (secOrder != 0)
            {
                for (int leaf = 0; leaf < names.Count && leaf < count; leaf++)
                {
                    int idx;
                    if (count < 0x100) idx = d[secOrder + 8 + leaf];
                    else if (count < 0x10000) idx = Bin.U16(d, secOrder + 8 + leaf * 2);
                    else idx = (int)Bin.U32(d, secOrder + 8 + leaf * 4);
                    if (idx < 0 || idx >= count || assigned[idx]) continue;
                    records[idx].Path = names[leaf];
                    assigned[idx] = true;
                }
            }
            for (int i = 0; i < count; i++)
                if (records[i].Path == null) records[i].Path = $"unnamed/file{i:D4}.bin";
            bank.Members.AddRange(records);
            return bank;
        }

        static int ReadLeb(byte[] d, ref int p, int end)
        {
            int v = 0, shift = 0;
            while (p < end)
            {
                byte b = d[p++];
                v |= (b & 0x7f) << shift;
                if ((b & 0x80) == 0) break;
                shift += 7;
            }
            return v;
        }

        /// <summary>
        /// Klassischer Baum (TDU1 und TDU2-Original): Byte mit gesetztem Bit 7 = Ordner (Länge 256-b, 0x80 = erweiterte
        /// Länge), sonst Blatt (0x7f = erweiterte Länge). Neu gepackte Mod-Bänke (V2): Ordner = [Länge][Kinder][Name],
        /// Blätter nur in Endungs-Eimern (".3dg").
        /// </summary>
        static int ReadNode(byte[] d, int p, int end, List<string> stack, List<string> outNames, bool v2)
        {
            byte b = d[p++];
            bool inBucket = stack.Count > 0 && stack[stack.Count - 1].StartsWith(".");
            bool folder = v2 ? !inBucket : b >= 0x80;
            int len;
            if (folder)
            {
                if (!v2 && b == 0x80) len = d[p++] + 0x80;
                else len = b >= 0x80 ? 0x100 - b : b;
                int childCount = ReadLeb(d, ref p, end);
                if (p + len > end) return end;
                string name = Bin.Latin1(d, p, len);
                p += len;
                stack.Add(name);
                for (int i = 0; i < childCount && p < end; i++)
                    p = ReadNode(d, p, end, stack, outNames, v2);
                stack.RemoveAt(stack.Count - 1);
                return p;
            }
            len = b == 0x7f ? d[p++] + 0x7f : b;
            if (p + len > end) return end;
            string leaf = Bin.Latin1(d, p, len);
            p += len;
            if (inBucket)
            {
                var parts = new List<string>(stack);
                string ext = parts[parts.Count - 1];
                parts.RemoveAt(parts.Count - 1);
                outNames.Add(string.Join("/", parts) + "/" + leaf + ext);
            }
            else outNames.Add(string.Join("/", stack) + "/" + leaf);
            return p;
        }

        // ------------------------------------------------------------------ Suche

        public BankMember Find(string fileName) =>
            Members.FirstOrDefault(m => string.Equals(m.FileName, fileName, StringComparison.OrdinalIgnoreCase));

        public IEnumerable<BankMember> ByExt(string ext) =>
            Members.Where(m => m.Extension == ext.ToLowerInvariant());

        public BankMember FirstByExt(string ext, Func<BankMember, bool> pred = null) =>
            ByExt(ext).FirstOrDefault(m => pred == null || pred(m));

        // ------------------------------------------------------------------ Schreiben

        static readonly byte[] PadText = Encoding.ASCII.GetBytes("STNICC2000 RULEZPADDING DATAS...-ORIC AND ATARI--COOL  MACHINES-");

        static void PadWith(ByteWriter w, int alignment)
        {
            int target = Bin.Align(w.Position, alignment);
            int i = 0;
            while (w.Position < target) w.U8(PadText[i++ % PadText.Length]);
        }

        sealed class Folder
        {
            public string Name;
            public readonly SortedDictionary<string, Folder> Sub = new SortedDictionary<string, Folder>(StringComparer.Ordinal);
            public readonly SortedDictionary<string, List<(string leaf, BankMember m)>> Buckets =
                new SortedDictionary<string, List<(string, BankMember)>>(StringComparer.Ordinal);
        }

        static string NormalizePath(string p)
        {
            p = p.Replace('\\', '/').Trim('/');
            if (!p.Contains(':')) p = "d:/" + p;  // Wurzel muss ein Laufwerk sein
            return p;
        }

        /// <summary>Schreibt die Bank im TDU2-Layout. Reihenfolge der Mitglieder = Baumreihenfolge.</summary>
        public byte[] Write(int memberAlignment = 0)
        {
            if (memberAlignment <= 0) memberAlignment = (int)Math.Max(16u, Math.Min(4096u, BlockSize1));
            if ((memberAlignment & (memberAlignment - 1)) != 0) memberAlignment = 32;
            // Baum aufbauen
            var roots = new SortedDictionary<string, Folder>(StringComparer.Ordinal);
            foreach (var m in Members)
            {
                var p = NormalizePath(m.Path);
                var parts = p.Split('/');
                string file = parts[parts.Length - 1];
                string ext = System.IO.Path.GetExtension(file);
                string leaf = System.IO.Path.GetFileNameWithoutExtension(file);
                if (string.IsNullOrEmpty(ext)) { ext = ".bin"; }
                if (!roots.TryGetValue(parts[0], out var f)) roots[parts[0]] = f = new Folder { Name = parts[0] };
                for (int i = 1; i < parts.Length - 1; i++)
                {
                    if (!f.Sub.TryGetValue(parts[i], out var s)) f.Sub[parts[i]] = s = new Folder { Name = parts[i] };
                    f = s;
                }
                if (!f.Buckets.TryGetValue(ext, out var list)) f.Buckets[ext] = list = new List<(string, BankMember)>();
                list.Add((leaf, m));
            }

            // Baum serialisieren, Blätter in Tiefensuche nummerieren
            var tree = new ByteWriter();
            var ordered = new List<BankMember>();
            void WriteName(string name, bool folder)
            {
                var nb = Bin.Latin1Bytes(name);
                if (nb.Length > 127) throw new InvalidDataException("Name zu lang für die Bank: " + name);
                tree.U8(folder ? (byte)(0x100 - nb.Length) : (byte)nb.Length);
                return;
            }
            void WriteLeb(int v)
            {
                do
                {
                    byte b = (byte)(v & 0x7f);
                    v >>= 7;
                    if (v != 0) b |= 0x80;
                    tree.U8(b);
                } while (v != 0);
            }
            void WriteFolder(Folder f)
            {
                var nb = Bin.Latin1Bytes(f.Name);
                WriteName(f.Name, true);
                WriteLeb(f.Sub.Count + f.Buckets.Count);
                tree.Bytes(nb);
                foreach (var s in f.Sub.Values) WriteFolder(s);
                foreach (var kv in f.Buckets)
                {
                    var eb = Bin.Latin1Bytes(kv.Key);
                    WriteName(kv.Key, true);
                    WriteLeb(kv.Value.Count);
                    tree.Bytes(eb);
                    foreach (var (leaf, m) in kv.Value)
                    {
                        var lb = Bin.Latin1Bytes(leaf);
                        WriteName(leaf, false);
                        tree.Bytes(lb);
                        ordered.Add(m);
                    }
                }
            }
            foreach (var r in roots.Values) WriteFolder(r);
            tree.U8(0);

            int count = ordered.Count;
            var w = new ByteWriter();
            // Header-Sektion (Platzhalter, wird am Ende gefüllt)
            w.U32(0x40); w.U32(0);
            int hdr = w.Position;
            w.Zeros(0x40);
            PadWith(w, 16);

            int WriteSection(byte[] payload)
            {
                PadWith(w, 16);
                int at = w.Position;
                w.U32((uint)payload.Length);
                w.U32(Crc.Bank(payload, 0, payload.Length));
                w.Bytes(payload);
                return at;
            }

            // Datenpositionen vorab berechnen: Sektionen zuerst bauen, dann die Daten
            // (Größeneinträge brauchen die Datenoffsets -> zweistufig)
            var typePayload = new ByteWriter();
            foreach (var m in ordered) typePayload.U32(m.TypeCode);
            if (TypeSectionHasSentinel) typePayload.U32(0);

            var orderPayload = new ByteWriter();
            for (int i = 0; i < count; i++)
            {
                if (count < 0x100) orderPayload.U8((byte)i);
                else if (count < 0x10000) orderPayload.U16((ushort)i);
                else orderPayload.U32((uint)i);
            }
            var treePayload = tree.ToArray();
            int sizePayloadLen = (count + 1) * 20;

            // Layout simulieren
            int pos = w.Position;
            int Sim(int p, int payloadLen) { p = Bin.Align(p, 16); return p + 8 + payloadLen; }
            int afterSize = Sim(pos, sizePayloadLen);
            int afterType = HasTypeSection ? Sim(afterSize, typePayload.Length) : afterSize;
            int afterTree = Sim(afterType, treePayload.Length);
            int afterOrder = Sim(afterTree, orderPayload.Length);
            int dataStart = Bin.Align(afterOrder, memberAlignment);

            var offsets = new int[count];
            int dp = dataStart;
            for (int i = 0; i < count; i++)
            {
                offsets[i] = dp;
                dp = Bin.Align(dp + ordered[i].Data.Length, i + 1 < count ? memberAlignment : 16);
            }
            int usedEnd = count > 0 ? offsets[count - 1] + ordered[count - 1].Data.Length : dataStart;

            var sizePayload = new ByteWriter();
            for (int i = 0; i < count; i++)
            {
                var m = ordered[i];
                sizePayload.U32((uint)offsets[i]);
                sizePayload.U32((uint)m.Data.Length);
                sizePayload.U32(m.Date);
                sizePayload.U32(Crc.Bank(m.Data, 0, m.Data.Length));
                sizePayload.U32(m.Extra);
            }
            // Sentinel
            sizePayload.U32((uint)usedEnd); sizePayload.U32(0); sizePayload.U32(0); sizePayload.U32(0); sizePayload.U32(0);

            int oSize = WriteSection(sizePayload.ToArray());
            int oType = HasTypeSection ? WriteSection(typePayload.ToArray()) : 0;
            int oTree = WriteSection(treePayload);
            int oOrder = WriteSection(orderPayload.ToArray());
            PadWith(w, memberAlignment);
            if (w.Position != dataStart) throw new InvalidOperationException("Bank-Layout inkonsistent.");
            for (int i = 0; i < count; i++)
            {
                if (w.Position != offsets[i]) PadWith(w, memberAlignment);
                w.Bytes(ordered[i].Data);
                PadWith(w, i + 1 < count ? memberAlignment : 16);
            }
            int fileSize = w.Position;

            // Header
            var h = new ByteWriter();
            h.Tag("KNAB");
            h.Zeros(8);
            h.U16(Flag1); h.U16(Flag2);
            h.U32((uint)fileSize);
            h.U32((uint)usedEnd);
            h.U32(BlockSize1); h.U32(BlockSize2);
            h.U32((uint)count);
            h.U32(Year);
            h.U32((uint)oSize); h.U32((uint)oType); h.U32((uint)oTree); h.U32((uint)oOrder);
            h.U32(0);
            h.U32((uint)(count > 0 ? dataStart : 0));
            var hb = h.ToArray();
            var all = w.ToArray();
            Buffer.BlockCopy(hb, 0, all, hdr, hb.Length);
            uint hcrc = Crc.Bank(all, hdr, 0x40);
            all[4] = (byte)hcrc; all[5] = (byte)(hcrc >> 8); all[6] = (byte)(hcrc >> 16); all[7] = (byte)(hcrc >> 24);
            return all;
        }

        /// <summary>Kopiert die Kopf-Eigenschaften einer Spender-Bank (Flags, Blockgrößen, Typsektion).</summary>
        public void CopyLayoutFrom(Bank donor)
        {
            if (donor == null) return;
            Flag1 = donor.Flag1; Flag2 = donor.Flag2;
            BlockSize1 = donor.BlockSize1; BlockSize2 = donor.BlockSize2;
            Year = donor.Year == 0 ? 2010 : donor.Year;
            HasTypeSection = donor.HasTypeSection;
            TypeSectionHasSentinel = donor.TypeSectionHasSentinel;
        }
    }
}
