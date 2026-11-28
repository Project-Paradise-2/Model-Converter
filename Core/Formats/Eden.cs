using System;
using System.Collections.Generic;
using System.IO;
using Tdu1ToTdu2.Core.IO;

namespace Tdu1ToTdu2.Core.Formats
{
    /// <summary>
    /// Segment ("Section") einer Eden-Render-Datei (.3dg .3dd .2dm .2db) – identisch in TDU1 und TDU2:
    ///   +0 char[4] tag, +4 u32 (TDU1: u16 major/u16 minor), +8 u32 Gesamtgröße, +12 u32 Kind-Offset (TDU1: DataSize).
    ///   Kinder liegen in [Kind-Offset, Größe), die eigenen Daten in [16, Kind-Offset).
    /// Alle Zeiger in den Strukturen sind absolute Dateioffsets (REAL = Relokationstabelle).
    /// </summary>
    public sealed class EdenSection
    {
        public string Tag;
        public int Offset;
        public int Size;
        public int ChildOffset;
        public uint Field4;
        public readonly List<EdenSection> Children = new List<EdenSection>();
        public EdenSection Parent;

        public int PayloadOffset => Offset + 16;
        public int PayloadEnd => HasChildren ? Offset + ChildOffset : Offset + Size;
        public int PayloadLength => PayloadEnd - PayloadOffset;
        public int End => Offset + Size;
        public bool HasChildren => ChildOffset >= 16 && ChildOffset < Size;

        public EdenSection Child(string tag)
        {
            foreach (var c in Children) if (c.Tag == tag) return c;
            return null;
        }

        public IEnumerable<EdenSection> ChildrenTagged(string tag)
        {
            foreach (var c in Children) if (c.Tag == tag) yield return c;
        }

        public override string ToString() => $"{Tag}@0x{Offset:x} size={Size} child={ChildOffset}";
    }

    public sealed class EdenFile
    {
        public byte[] Data;
        public ushort Version;
        public ushort Flags;
        public string FileTag;
        public readonly List<EdenSection> Sections = new List<EdenSection>();
        public readonly Dictionary<int, EdenSection> ByOffset = new Dictionary<int, EdenSection>();

        public static bool Looks(byte[] d, string fileTag) => d != null && d.Length >= 16 && Bin.TagIs(d, 12, fileTag);

        public static EdenFile Parse(byte[] d)
        {
            if (d == null || d.Length < 16) throw new InvalidDataException("Datei zu klein für eine Eden-Datei.");
            var f = new EdenFile
            {
                Data = d,
                Version = Bin.U16(d, 0),
                Flags = Bin.U16(d, 2),
                FileTag = Bin.Tag(d, 12),
            };
            int size = (int)Bin.U32(d, 8);
            if (size <= 16 || size > d.Length) size = d.Length;
            f.ReadList(16, size, null, f.Sections, 0);
            return f;
        }

        void ReadList(int start, int end, EdenSection parent, List<EdenSection> outList, int depth)
        {
            int o = start;
            while (o + 16 <= end)
            {
                int size = (int)Bin.U32(Data, o + 8);
                int child = (int)Bin.U32(Data, o + 12);
                if (size < 16 || o + size > end) break;
                var s = new EdenSection
                {
                    Tag = Bin.Tag(Data, o),
                    Offset = o,
                    Size = size,
                    ChildOffset = child,
                    Field4 = Bin.U32(Data, o + 4),
                    Parent = parent,
                };
                outList.Add(s);
                ByOffset[o] = s;
                if (s.HasChildren && depth < 8) ReadList(o + child, o + size, s, s.Children, depth + 1);
                o += size;
            }
        }

        public EdenSection Top(string tag)
        {
            foreach (var s in Sections) if (s.Tag == tag) return s;
            return null;
        }

        public EdenSection At(int offset) => ByOffset.TryGetValue(offset, out var s) ? s : null;

        /// <summary>HASH-Einträge {u64 key, u32 Offset, u32 0}.</summary>
        public List<(ulong key, int target, int entryOffset)> ReadHash(EdenSection hash)
        {
            var r = new List<(ulong, int, int)>();
            if (hash == null) return r;
            for (int p = hash.PayloadOffset; p + 16 <= hash.PayloadEnd; p += 16)
                r.Add((Bin.U64(Data, p), (int)Bin.U32(Data, p + 8), p));
            return r;
        }
    }

    // ===================================================================== Schreiben

    /// <summary>Verweis auf eine Position in einem anderen Knoten (Segmentanfang oder Payload-Offset).</summary>
    public sealed class EdenPtr
    {
        public EdenNode Target;
        /// <summary>-1 = Segmentanfang, sonst Offset relativ zum Payload-Beginn (Segment +16).</summary>
        public int PayloadOffset = -1;
        public static EdenPtr ToSegment(EdenNode n) => new EdenPtr { Target = n };
        public static EdenPtr ToPayload(EdenNode n, int off) => new EdenPtr { Target = n, PayloadOffset = off };
    }

    public sealed class EdenNode
    {
        public string Tag;
        public uint Field4;
        public byte[] Payload = Array.Empty<byte>();
        public readonly List<EdenNode> Children = new List<EdenNode>();
        /// <summary>Zeigerfelder innerhalb des Payloads (Payload-Offset -> Ziel).</summary>
        public readonly List<(int at, EdenPtr ptr)> Pointers = new List<(int, EdenPtr)>();
        /// <summary>Payload auf 16 Byte auffüllen (Standard).</summary>
        public bool PadPayload = true;
        public byte PadByte = 0;

        // Layout (beim Schreiben gesetzt)
        internal int FileOffset;
        internal int PayloadLen;
        internal int TotalSize;

        public EdenNode(string tag, uint field4 = 0) { Tag = tag; Field4 = field4; }

        public EdenNode Add(EdenNode child) { Children.Add(child); return child; }
        public void Ptr(int at, EdenPtr p) => Pointers.Add((at, p));
    }

    /// <summary>Baut eine Eden-Datei inkl. REAL-Relokationstabelle.</summary>
    public sealed class EdenWriter
    {
        public ushort Version;
        public ushort Flags;
        public string FileTag;
        public readonly List<EdenNode> Top = new List<EdenNode>();
        public bool WriteReal = true;
        public uint RealField4 = 0;

        public EdenWriter(string fileTag, ushort version, ushort flags)
        {
            FileTag = fileTag; Version = version; Flags = flags;
        }

        int Layout(EdenNode n, int at)
        {
            n.FileOffset = at;
            n.PayloadLen = n.PadPayload ? Bin.Align(n.Payload.Length, 16) : n.Payload.Length;
            int p = at + 16 + n.PayloadLen;
            foreach (var c in n.Children) p = Layout(c, p);
            n.TotalSize = p - at;
            return p;
        }

        static int Resolve(EdenPtr ptr)
        {
            if (ptr == null || ptr.Target == null) return 0;
            return ptr.PayloadOffset < 0 ? ptr.Target.FileOffset : ptr.Target.FileOffset + 16 + ptr.PayloadOffset;
        }

        void Emit(EdenNode n, ByteWriter w, List<int> reloc)
        {
            w.Tag(n.Tag);
            w.U32(n.Field4);
            w.U32((uint)n.TotalSize);
            w.U32((uint)(n.Children.Count > 0 ? 16 + n.PayloadLen : n.TotalSize));
            int payloadStart = w.Position;
            w.Bytes(n.Payload);
            w.Fill(n.PadByte, n.PayloadLen - n.Payload.Length);
            foreach (var (at, ptr) in n.Pointers)
            {
                int target = Resolve(ptr);
                w.PatchU32(payloadStart + at, (uint)target);
                if (target != 0) reloc.Add(payloadStart + at);
            }
            foreach (var c in n.Children) Emit(c, w, reloc);
        }

        public byte[] Build()
        {
            int p = 16;
            foreach (var n in Top) p = Layout(n, p);
            var w = new ByteWriter();
            w.U16(Version); w.U16(Flags); w.U32(0); w.U32(0); w.Tag(FileTag);
            var reloc = new List<int>();
            foreach (var n in Top) Emit(n, w, reloc);
            if (WriteReal)
            {
                int realPayload = Bin.Align(reloc.Count * 4, 16);
                int size = 16 + realPayload;
                w.Tag("REAL");
                w.U32(RealField4);
                w.U32((uint)size);
                w.U32((uint)size);
                foreach (var r in reloc) w.U32((uint)r);
                w.Zeros(realPayload - reloc.Count * 4);
            }
            w.PatchU32(8, (uint)w.Length);
            return w.ToArray();
        }
    }
}
