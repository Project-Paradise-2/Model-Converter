using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace Tdu1ToTdu2.Core.IO
{
    /// <summary>Little-endian Lesehilfen (TDU1 und TDU2 PC sind little-endian).</summary>
    public static class Bin
    {
        public static byte U8(byte[] d, int o) => d[o];
        public static ushort U16(byte[] d, int o) => (ushort)(d[o] | (d[o + 1] << 8));
        public static short I16(byte[] d, int o) => (short)(d[o] | (d[o + 1] << 8));
        public static uint U32(byte[] d, int o) => (uint)(d[o] | (d[o + 1] << 8) | (d[o + 2] << 16) | (d[o + 3] << 24));
        public static int I32(byte[] d, int o) => d[o] | (d[o + 1] << 8) | (d[o + 2] << 16) | (d[o + 3] << 24);
        public static ulong U64(byte[] d, int o) => BitConverter.ToUInt64(d, o);
        public static float F32(byte[] d, int o) => BitConverter.ToSingle(d, o);

        public static string Tag(byte[] d, int o) => o + 4 <= d.Length ? Encoding.ASCII.GetString(d, o, 4) : "";
        public static bool TagIs(byte[] d, int o, string tag) =>
            o >= 0 && o + 4 <= d.Length && d[o] == tag[0] && d[o + 1] == tag[1] && d[o + 2] == tag[2] && d[o + 3] == tag[3];

        public static uint TagValue(string tag) => (uint)(tag[0] | (tag[1] << 8) | (tag[2] << 16) | (tag[3] << 24));

        public static string CString(byte[] d, int o, int maxLen)
        {
            int n = 0;
            while (n < maxLen && o + n < d.Length && d[o + n] != 0) n++;
            return Latin1(d, o, n);
        }

        public static string Latin1(byte[] d, int o, int len)
        {
            var c = new char[len];
            for (int i = 0; i < len; i++) c[i] = (char)d[o + i];
            return new string(c);
        }

        public static byte[] Latin1Bytes(string s)
        {
            var b = new byte[s.Length];
            for (int i = 0; i < s.Length; i++) b[i] = (byte)(s[i] <= 0xff ? s[i] : '?');
            return b;
        }

        /// <summary>IEEE half -> float.</summary>
        public static float Half(ushort h) => (float)BitConverter.UInt16BitsToHalf(h);
        public static float HalfAt(byte[] d, int o) => Half(U16(d, o));
        public static ushort ToHalf(float f) => BitConverter.HalfToUInt16Bits((System.Half)f);

        public static int Align(int v, int a) => (v + (a - 1)) & ~(a - 1);

        public static byte[] ReadAll(string path) => File.ReadAllBytes(path);
    }

    /// <summary>Wachsender Little-Endian-Puffer mit Patch-Funktionen.</summary>
    public sealed class ByteWriter
    {
        byte[] _b = new byte[4096];
        int _len;

        public int Position => _len;
        public int Length => _len;

        void Ensure(int extra)
        {
            if (_len + extra <= _b.Length) return;
            int n = _b.Length;
            while (n < _len + extra) n *= 2;
            Array.Resize(ref _b, n);
        }

        public void U8(byte v) { Ensure(1); _b[_len++] = v; }
        public void U16(ushort v) { Ensure(2); _b[_len++] = (byte)v; _b[_len++] = (byte)(v >> 8); }
        public void I16(short v) => U16((ushort)v);
        public void U32(uint v) { Ensure(4); for (int i = 0; i < 4; i++) _b[_len++] = (byte)(v >> (8 * i)); }
        public void I32(int v) => U32((uint)v);
        public void U64(ulong v) { Ensure(8); for (int i = 0; i < 8; i++) _b[_len++] = (byte)(v >> (8 * i)); }
        public void F32(float v) => U32(BitConverter.SingleToUInt32Bits(v));
        public void Tag(string t) { foreach (char c in t) U8((byte)c); }
        public void Bytes(byte[] src) { if (src == null) return; Bytes(src, 0, src.Length); }
        public void Bytes(byte[] src, int off, int count)
        {
            if (count <= 0) return;
            Ensure(count);
            Buffer.BlockCopy(src, off, _b, _len, count);
            _len += count;
        }
        public void Zeros(int n) { if (n <= 0) return; Ensure(n); Array.Clear(_b, _len, n); _len += n; }
        public void Fill(byte value, int n) { if (n <= 0) return; Ensure(n); for (int i = 0; i < n; i++) _b[_len++] = value; }
        public void PadTo(int alignment, byte value = 0)
        {
            int target = Bin.Align(_len, alignment);
            Fill(value, target - _len);
        }

        public void PatchU32(int at, uint v) { for (int i = 0; i < 4; i++) _b[at + i] = (byte)(v >> (8 * i)); }
        public void PatchU16(int at, ushort v) { _b[at] = (byte)v; _b[at + 1] = (byte)(v >> 8); }
        public void PatchU64(int at, ulong v) { for (int i = 0; i < 8; i++) _b[at + i] = (byte)(v >> (8 * i)); }
        public void PatchBytes(int at, byte[] src, int off, int count) => Buffer.BlockCopy(src, off, _b, at, count);
        public uint ReadU32(int at) => (uint)(_b[at] | (_b[at + 1] << 8) | (_b[at + 2] << 16) | (_b[at + 3] << 24));

        public byte[] ToArray()
        {
            var r = new byte[_len];
            Buffer.BlockCopy(_b, 0, r, 0, _len);
            return r;
        }
    }

    /// <summary>
    /// 8-Byte-Namen ("Key8"): Großbuchstaben, Zeichen i wird auf Byte i % 8 aufaddiert.
    /// Identisch in TDU1 (GetIdentifier64bit) und TDU2.
    /// </summary>
    public static class Key8
    {
        public static ulong FromName(string name)
        {
            if (string.IsNullOrEmpty(name)) return 0;
            var b = new byte[8];
            for (int i = 0; i < name.Length; i++)
            {
                char c = char.ToUpperInvariant(name[i]);
                b[i % 8] = (byte)(b[i % 8] + (byte)c);
            }
            return BitConverter.ToUInt64(b, 0);
        }

        /// <summary>Lesbarer Name (falls die Bytes druckbar sind), sonst Hex.</summary>
        public static string ToName(ulong key)
        {
            if (key == 0) return "";
            var sb = new StringBuilder(16);
            bool printable = true;
            for (int i = 0; i < 8; i++)
            {
                byte b = (byte)(key >> (8 * i));
                if (b == 0) { for (int j = i + 1; j < 8; j++) if ((byte)(key >> (8 * j)) != 0) printable = false; break; }
                if (b < 32 || b >= 127) printable = false;
                sb.Append((char)b);
            }
            return printable ? sb.ToString() : "#" + key.ToString("X16");
        }

        public static bool IsReadable(ulong key) => !ToName(key).StartsWith("#");

        public static bool StartsWith(ulong key, string prefix)
        {
            string n = ToName(key);
            return !n.StartsWith("#") && n.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
        }
    }

    public static class Crc
    {
        static readonly uint[] Table = MakeTable();

        static uint[] MakeTable()
        {
            var t = new uint[256];
            for (uint i = 0; i < 256; i++)
            {
                uint c = i;
                for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
                t[i] = c;
            }
            return t;
        }

        /// <summary>Bank-CRC: CRC-32 (reflektiert, Start 0xFFFFFFFF) OHNE abschließende Invertierung.</summary>
        public static uint Bank(byte[] d, int off, int len)
        {
            uint c = 0xFFFFFFFFu;
            for (int i = 0; i < len; i++) c = (c >> 8) ^ Table[(d[off + i] ^ c) & 0xff];
            return c;
        }

        // --- CRC-64 der Eden-Engine (Pfad-Hash / Shader-Item-ID), siehe tdu2-specs §3.2 ---
        const ulong Poly64 = 0x0060034000F0D50BUL;
        static readonly ulong[] Table64 = MakeTable64();

        static ulong[] MakeTable64()
        {
            var t = new ulong[256];
            for (int i = 0; i < 256; i++)
            {
                ulong v = (ulong)i << 56;
                for (int k = 0; k < 8; k++) v = (v & 0x8000000000000000UL) != 0 ? (v << 1) ^ Poly64 : v << 1;
                t[i] = v;
            }
            return t;
        }

        public static ulong Eden64(byte[] data)
        {
            ulong h = 0xFAC432B10CD5E44AUL;
            foreach (byte b in data) h = ((h << 8) | b) ^ Table64[h >> 56];
            return (h << 32) | (h >> 32);
        }

        public static ulong Eden64(string s) => Eden64(Bin.Latin1Bytes(s));
    }
}
