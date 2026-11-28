using System;
using System.Collections.Generic;
using System.IO;
using Tdu1ToTdu2.Core.IO;

namespace Tdu1ToTdu2.Core.Convert
{
    /// <summary>RIFF/WAVE-Hilfen und ein MS-ADPCM-Encoder (TDU2 nutzt MS ADPCM, Formattag 2).</summary>
    public static class Wav
    {
        public sealed class Info
        {
            public ushort Tag, Channels, BlockAlign, Bits;
            public int Rate;
            public int DataOffset, DataLength;
            public int Frames;
            public override string ToString() => $"tag {Tag}, {Channels} ch, {Rate} Hz, {Bits} bit";
        }

        public static Info Read(byte[] d)
        {
            if (d == null || d.Length < 12 || !Bin.TagIs(d, 0, "RIFF") || !Bin.TagIs(d, 8, "WAVE")) return null;
            var info = new Info();
            int p = 12;
            int factFrames = -1;
            while (p + 8 <= d.Length)
            {
                string id = Bin.Tag(d, p);
                int len = (int)Bin.U32(d, p + 4);
                int body = p + 8;
                if (len < 0 || body + len > d.Length) len = Math.Max(0, d.Length - body);
                if (id == "fmt " && len >= 16)
                {
                    info.Tag = Bin.U16(d, body);
                    info.Channels = Bin.U16(d, body + 2);
                    info.Rate = (int)Bin.U32(d, body + 4);
                    info.BlockAlign = Bin.U16(d, body + 12);
                    info.Bits = Bin.U16(d, body + 14);
                }
                else if (id == "fact" && len >= 4) factFrames = (int)Bin.U32(d, body);
                else if (id == "data") { info.DataOffset = body; info.DataLength = len; }
                p = body + len + ((len & 1) != 0 && id != "data" ? 1 : 0);
            }
            if (info.Tag == 1 && info.Channels > 0 && info.Bits == 16) info.Frames = info.DataLength / (2 * info.Channels);
            else info.Frames = factFrames;
            return info.DataLength > 0 ? info : null;
        }

        static readonly int[] Adapt = { 230, 230, 230, 230, 307, 409, 512, 614, 768, 614, 512, 409, 307, 230, 230, 230 };
        static readonly int[] C1 = { 256, 512, 0, 192, 240, 460, 392 };
        static readonly int[] C2 = { 0, -256, 0, 64, 0, -208, -232 };

        /// <summary>16-Bit-PCM -> MS ADPCM (Blockgrößen wie TDU2: 1024 mono / 2048 stereo bei 44,1 kHz, 512 bei 22,05 kHz).</summary>
        public static byte[] EncodeMsAdpcm(short[] pcm, int channels, int rate)
        {
            int align = channels == 1 ? (rate <= 22050 ? 512 : 1024) : (rate <= 22050 ? 1024 : 2048);
            int spb = 2 + (align - 7 * channels) * 2 / channels;
            int frames = pcm.Length / channels;
            int blocks = Math.Max(1, (frames + spb - 1) / spb);
            var data = new ByteWriter();
            var chBuf = new short[channels][];
            for (int b = 0; b < blocks; b++)
            {
                int start = b * spb;
                for (int c = 0; c < channels; c++)
                {
                    chBuf[c] = new short[spb];
                    for (int i = 0; i < spb; i++)
                    {
                        int f = start + i;
                        chBuf[c][i] = f < frames ? pcm[f * channels + c] : (short)0;
                    }
                }
                var pred = new int[channels];
                var delta = new int[channels];
                var nibbles = new int[channels][];
                for (int c = 0; c < channels; c++)
                {
                    long best = long.MaxValue;
                    for (int pi = 0; pi < 7; pi++)
                    {
                        int d0 = InitialDelta(chBuf[c], pi);
                        var nb = new int[spb];
                        long err = EncodeChannel(chBuf[c], pi, d0, nb);
                        if (err < best) { best = err; pred[c] = pi; delta[c] = d0; nibbles[c] = nb; }
                    }
                }
                for (int c = 0; c < channels; c++) data.U8((byte)pred[c]);
                for (int c = 0; c < channels; c++) data.I16((short)delta[c]);
                for (int c = 0; c < channels; c++) data.I16(chBuf[c][1]);
                for (int c = 0; c < channels; c++) data.I16(chBuf[c][0]);
                if (channels == 1)
                {
                    for (int i = 2; i < spb; i += 2)
                    {
                        int hi = nibbles[0][i] & 15, lo = i + 1 < spb ? nibbles[0][i + 1] & 15 : 0;
                        data.U8((byte)((hi << 4) | lo));
                    }
                }
                else
                {
                    for (int i = 2; i < spb; i++)
                        data.U8((byte)(((nibbles[0][i] & 15) << 4) | (nibbles[1][i] & 15)));
                }
            }

            var w = new ByteWriter();
            byte[] body = data.ToArray();
            w.Tag("RIFF"); w.U32(0); w.Tag("WAVE");
            w.Tag("fmt "); w.U32(50);
            w.U16(2); w.U16((ushort)channels); w.U32((uint)rate);
            w.U32((uint)((long)rate * align / spb)); w.U16((ushort)align); w.U16(4);
            w.U16(32); w.U16((ushort)spb); w.U16(7);
            for (int i = 0; i < 7; i++) { w.I16((short)C1[i]); w.I16((short)C2[i]); }
            w.Tag("fact"); w.U32(4); w.U32((uint)frames);
            w.Tag("data"); w.U32((uint)body.Length); w.Bytes(body);
            w.PatchU32(4, (uint)(w.Length - 8));
            return w.ToArray();
        }

        static int InitialDelta(short[] s, int pi)
        {
            if (s.Length < 4) return 16;
            long sum = 0; int n = 0;
            for (int i = 2; i < Math.Min(s.Length, 10); i++)
            {
                int p = (s[i - 1] * C1[pi] + s[i - 2] * C2[pi]) / 256;
                sum += Math.Abs(s[i] - p); n++;
            }
            return Math.Clamp((int)(sum / Math.Max(1, n) / 4), 16, 32767);
        }

        static long EncodeChannel(short[] s, int pi, int delta, int[] outNib)
        {
            int s1 = s[1], s2 = s[0];
            long err = 0;
            for (int i = 2; i < s.Length; i++)
            {
                int p = (s1 * C1[pi] + s2 * C2[pi]) / 256;
                int e = s[i] - p;
                int nib = (int)Math.Round(e / (double)delta);
                nib = Math.Clamp(nib, -8, 7);
                int rec = Math.Clamp(p + nib * delta, short.MinValue, short.MaxValue);
                long de = s[i] - rec; err += de * de;
                outNib[i] = nib;
                delta = Math.Max(16, Adapt[nib & 15] * delta / 256);
                s2 = s1; s1 = rec;
            }
            return err;
        }

        /// <summary>Gibt eine TDU2-taugliche WAV zurück (PCM16 wird zu MS ADPCM kodiert, ADPCM bleibt unverändert).</summary>
        public static byte[] ToTdu2(byte[] wav, string name, Logger log, bool encode)
        {
            var info = Read(wav);
            if (info == null) { log?.Warn($"{name}: not a readable WAV file – copied unchanged."); return wav; }
            if (info.Tag == 2) return wav;
            if (info.Tag == 1 && info.Bits == 16 && encode)
            {
                var pcm = new short[info.DataLength / 2];
                for (int i = 0; i < pcm.Length; i++) pcm[i] = Bin.I16(wav, info.DataOffset + i * 2);
                log?.Detail($"{name}: PCM16 {info.Channels} ch {info.Rate} Hz -> MS ADPCM.");
                return EncodeMsAdpcm(pcm, info.Channels, info.Rate);
            }
            if (info.Tag == 1 && info.Bits == 8 && encode)
            {
                var pcm = new short[info.DataLength];
                for (int i = 0; i < pcm.Length; i++) pcm[i] = (short)((wav[info.DataOffset + i] - 128) << 8);
                log?.Detail($"{name}: PCM8 -> MS ADPCM.");
                return EncodeMsAdpcm(pcm, info.Channels, info.Rate);
            }
            if (info.Tag != 1) log?.Warn($"{name}: WAV format tag {info.Tag} is unusual for TDU2 – copied unchanged.");
            return wav;
        }
    }
}
