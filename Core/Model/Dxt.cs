using System;

namespace Tdu1ToTdu2.Core.Model
{
    /// <summary>DXT1/3/5-Decoder für die Vorschau (liefert BGRA32, oberste Mipstufe).</summary>
    public static class Dxt
    {
        public static byte[] DecodeTop(TextureInfo t, out int w, out int h)
        {
            w = t.Width; h = t.Height;
            var o = new byte[w * h * 4];
            var d = t.Pixels;
            if (d == null) return o;
            if (t.Format == TexFormat.Argb8)
            {
                Buffer.BlockCopy(d, 0, o, 0, Math.Min(o.Length, d.Length));
                return o;
            }
            int bs = t.Format == TexFormat.Dxt1 ? 8 : 16;
            int bw = Math.Max(1, (w + 3) / 4), bh = Math.Max(1, (h + 3) / 4);
            var col = new byte[4][];
            for (int i = 0; i < 4; i++) col[i] = new byte[4];
            var alpha = new byte[16];
            for (int by = 0; by < bh; by++)
                for (int bx = 0; bx < bw; bx++)
                {
                    int p = (by * bw + bx) * bs;
                    if (p + bs > d.Length) return o;
                    int cp = p;
                    for (int i = 0; i < 16; i++) alpha[i] = 255;
                    if (t.Format == TexFormat.Dxt3)
                    {
                        for (int i = 0; i < 8; i++) { alpha[i * 2] = (byte)((d[p + i] & 15) * 17); alpha[i * 2 + 1] = (byte)((d[p + i] >> 4) * 17); }
                        cp = p + 8;
                    }
                    else if (t.Format == TexFormat.Dxt5)
                    {
                        int a0 = d[p], a1 = d[p + 1];
                        var pal = new int[8];
                        pal[0] = a0; pal[1] = a1;
                        if (a0 > a1) for (int i = 1; i < 7; i++) pal[i + 1] = ((7 - i) * a0 + i * a1) / 7;
                        else { for (int i = 1; i < 5; i++) pal[i + 1] = ((5 - i) * a0 + i * a1) / 5; pal[6] = 0; pal[7] = 255; }
                        ulong bits = 0;
                        for (int i = 0; i < 6; i++) bits |= (ulong)d[p + 2 + i] << (8 * i);
                        for (int i = 0; i < 16; i++) alpha[i] = (byte)pal[(int)((bits >> (3 * i)) & 7)];
                        cp = p + 8;
                    }
                    int c0 = d[cp] | (d[cp + 1] << 8), c1 = d[cp + 2] | (d[cp + 3] << 8);
                    Rgb(c0, col[0]); Rgb(c1, col[1]);
                    bool four = c0 > c1 || t.Format != TexFormat.Dxt1;
                    for (int k = 0; k < 3; k++)
                    {
                        if (four)
                        {
                            col[2][k] = (byte)((2 * col[0][k] + col[1][k]) / 3);
                            col[3][k] = (byte)((col[0][k] + 2 * col[1][k]) / 3);
                        }
                        else
                        {
                            col[2][k] = (byte)((col[0][k] + col[1][k]) / 2);
                            col[3][k] = 0;
                        }
                    }
                    col[0][3] = col[1][3] = col[2][3] = 255;
                    col[3][3] = (byte)(four ? 255 : 0);
                    uint idx = (uint)(d[cp + 4] | (d[cp + 5] << 8) | (d[cp + 6] << 16) | (d[cp + 7] << 24));
                    for (int py = 0; py < 4; py++)
                        for (int px = 0; px < 4; px++)
                        {
                            int x = bx * 4 + px, y = by * 4 + py;
                            if (x >= w || y >= h) continue;
                            int i = py * 4 + px;
                            var c = col[(idx >> (2 * i)) & 3];
                            int q = (y * w + x) * 4;
                            o[q] = c[2]; o[q + 1] = c[1]; o[q + 2] = c[0];
                            o[q + 3] = t.Format == TexFormat.Dxt1 ? c[3] : alpha[i];
                        }
                }
            return o;
        }

        static void Rgb(int c, byte[] o)
        {
            o[0] = (byte)(((c >> 11) & 31) * 255 / 31);
            o[1] = (byte)(((c >> 5) & 63) * 255 / 63);
            o[2] = (byte)((c & 31) * 255 / 31);
        }
    }
}
