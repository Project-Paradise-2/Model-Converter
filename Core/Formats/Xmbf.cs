using System;
using System.Collections.Generic;
using System.IO;
using Tdu1ToTdu2.Core.IO;

namespace Tdu1ToTdu2.Core.Formats
{
    /// <summary>
    /// Minimaler XMBF-Leser (little-endian; TDU1 und TDU2 identisch, siehe tdu2-specs §4.1 und OpenTDU ed_xmb.cpp).
    /// Liefert absolute Datenoffsets, damit Werte gezielt gepatcht werden können.
    /// </summary>
    public sealed class Xmbf
    {
        public byte[] Data;
        int _strings, _schema, _data, _rootType;
        int _base; // 0 oder 12 (Wrapper)

        static readonly int[] BuiltinSize = { 0, 1, 1, 2, 4, 8, 1, 2, 4, 8, 4, 8, 4, 8 };

        public const int TObject = 0, TBool = 1, TS8 = 2, TS16 = 3, TS32 = 4, TS64 = 5, TU8 = 6, TU16 = 7, TU32 = 8,
                         TU64 = 9, TFloat = 10, TDouble = 11, TString = 12, TVirtual = 13;

        public sealed class Value
        {
            public string Name;
            public int Type;        // Typindex im Schema
            public bool IsArray;
            public int Offset;      // absoluter Offset der Daten (bzw. des {count, offset}-Paars bei Arrays)
            public Xmbf Doc;

            public int BuiltinCode => Doc.CodeOf(Type);
            public bool IsObject => Doc.IsObjectType(Type);

            public int Count => IsArray ? (int)Bin.U32(Doc.Data, Offset) : 0;

            public Value Element(int i)
            {
                if (!IsArray) throw new InvalidOperationException("not an array");
                int start = Doc._data + (int)Bin.U32(Doc.Data, Offset + 4);
                return new Value { Name = Name, Type = Type, IsArray = false, Offset = start + i * Doc.SizeOf(Type), Doc = Doc };
            }

            public Value Field(string name) => Doc.FindField(this, name);

            public long AsLong()
            {
                var d = Doc.Data;
                switch (BuiltinCode)
                {
                    case TBool: case TU8: return d[Offset];
                    case TS8: return (sbyte)d[Offset];
                    case TS16: return Bin.I16(d, Offset);
                    case TU16: return Bin.U16(d, Offset);
                    case TS32: return Bin.I32(d, Offset);
                    case TU32: return Bin.U32(d, Offset);
                    case TS64: case TU64: return (long)Bin.U64(d, Offset);
                    case TFloat: return (long)Bin.F32(d, Offset);
                    case TDouble: return (long)BitConverter.ToDouble(d, Offset);
                    default: return 0;
                }
            }

            public string AsString()
            {
                if (BuiltinCode != TString) return null;
                int o = Doc._data + (int)Bin.U32(Doc.Data, Offset);
                return o >= 0 && o < Doc.Data.Length ? Bin.CString(Doc.Data, o, 1024) : null;
            }

            public override string ToString() => $"{Name} type={Type} array={IsArray} @0x{Offset:x}";
        }

        public static bool Looks(byte[] d) => d != null && d.Length > 32 && (Bin.TagIs(d, 0, "XMBF") || Bin.TagIs(d, 12, "XMBF"));

        public static Xmbf Parse(byte[] d)
        {
            var x = new Xmbf { Data = d };
            x._base = Bin.TagIs(d, 0, "XMBF") ? 0 : (Bin.TagIs(d, 12, "XMBF") ? 12 : -1);
            if (x._base < 0) throw new InvalidDataException("not an XMBF document");
            uint so = Bin.U32(d, x._base + 8);
            if ((so & 0xff000000u) != 0) throw new InvalidDataException("big-endian XMBF is not supported");
            x._strings = x._base + (int)so;
            x._schema = x._base + (int)Bin.U32(d, x._base + 12);
            x._data = x._base + (int)Bin.U32(d, x._base + 16);
            x._rootType = (int)Bin.U32(d, x._base + 24) / 2;
            return x;
        }

        uint Info(int type) => Bin.U32(Data, _schema + type * 8);
        int CodeOf(int type) { uint lo = Info(type) & 0x7FFF; return (lo & 0xF) != 0 ? (int)(lo & 0xF) : TObject; }
        bool IsObjectType(int type) => (Info(type) & 0xF) == 0;
        int FieldCount(int type) => (int)((Info(type) & 0x7FFF) >> 4);

        int SizeOf(int type)
        {
            uint info = Info(type);
            int code = CodeOf(type);
            if (code != TObject) return BuiltinSize[code];
            return (int)(((info >> 16) & 0x7FFF) * 2 + ((info & 0x8000) != 0 ? 1 : 0));
        }

        string Str(int nameOffset) => Bin.CString(Data, _strings + nameOffset, 256);

        public Value Root => new Value { Name = "root", Type = _rootType, Offset = _data, Doc = this };

        Value FindField(Value obj, string name)
        {
            if (obj.IsArray || !IsObjectType(obj.Type)) return null;
            int n = FieldCount(obj.Type);
            int off = obj.Offset;
            for (int i = 0; i < n; i++)
            {
                int e = _schema + (obj.Type + 1 + i) * 8;
                uint nameOff = Bin.U32(Data, e);
                uint info = Bin.U32(Data, e + 4);
                int ftype = (int)((info & 0x7FFF) >> 1);
                bool arr = (info & 0x80000000u) != 0;
                string fname = Str((int)nameOff);
                if (fname == name) return new Value { Name = fname, Type = ftype, IsArray = arr, Offset = off, Doc = this };
                off += arr ? 8 : (CodeOf(ftype) == TString ? 4 : SizeOf(ftype));
            }
            return null;
        }
    }
}
