using System;
using System.Collections.Generic;
using System.Linq;
using Tdu1ToTdu2.Core.IO;
using Tdu1ToTdu2.Core.Model;
using Tdu1ToTdu2.Core.Tdu2;

namespace Tdu1ToTdu2.Core.Convert
{
    public enum MatCategory { Generic, Paint, Paint2, Glass, Light, Flare, Chrome, Tire, Rim, Interior, Plate, Gauge, Shadow, Mirror, Carbon }

    /// <summary>Vorlagen (TDU2-Materialien des Spenders) und Zuordnung der TDU1-Materialien.</summary>
    public sealed class MaterialMapper
    {
        public readonly List<Tdu2Material> Templates = new List<Tdu2Material>();
        /// <summary>Wie oft eine Vorlage im Spender gezeichnet wird (Beliebtheit als Rückfall).</summary>
        public readonly Dictionary<Tdu2Material, int> Usage = new Dictionary<Tdu2Material, int>();
        /// <summary>Manuelle Zuordnung aus der Oberfläche: TDU1-Material-Key -> Vorlage.</summary>
        public readonly Dictionary<ulong, Tdu2Material> Overrides = new Dictionary<ulong, Tdu2Material>();

        public static MatCategory Categorize(string name, IEnumerable<string> layerTypes = null)
        {
            string n = (name ?? "").ToUpperInvariant();
            bool Has(params string[] s) => s.Any(x => n.Contains(x));
            if (n.StartsWith("FA_") || Has("FLARE", "HALO")) return MatCategory.Flare;
            if (n == "PAINT2" || n.StartsWith("PAINT2")) return MatCategory.Paint2;
            if (n.StartsWith("PAINT") || Has("CARPAINT", "BODYPAINT", "CARROSS")) return MatCategory.Paint;
            if (Has("GLASS", "VITRE", "WINDOW", "WINDSCR", "PAREBR", "VERRE")) return MatCategory.Glass;
            if (n.StartsWith("LGT") || Has("LIGHT", "PHARE", "FEU", "LAMP", "BLINK", "CLIGN", "STOP", "XENON")) return MatCategory.Light;
            if (Has("MIRROR", "RETRO", "MIROIR")) return MatCategory.Mirror;
            if (Has("CHROM", "METAL", "ALU", "INOX", "EXHAUST", "ECHAP")) return MatCategory.Chrome;
            if (Has("CARBON", "CARBONE")) return MatCategory.Carbon;
            if (Has("TIRE", "TYRE", "PNEU", "RUBBER", "GOMME")) return MatCategory.Tire;
            if (Has("RIM", "JANTE", "DISC", "DISK", "BRAKE", "FREIN", "CALIP", "ETRIER")) return MatCategory.Rim;
            if (Has("PLATE", "PLAQUE", "IMMAT")) return MatCategory.Plate;
            if (Has("GAUGE", "NEEDLE", "AIGUIL", "COMPTEUR", "DIAL", "_KMH", "_MPH", "_RPM")) return MatCategory.Gauge;
            if (Has("SHADOW", "OMBRE") || n.StartsWith("D_SHAD")) return MatCategory.Shadow;
            if (n.StartsWith("C1") || n.StartsWith("C2") || n.StartsWith("C3") || n.StartsWith("A_C") || n.StartsWith("INT") ||
                Has("COCK", "SEAT", "SIEGE", "DASH", "LEATHER", "CUIR", "VOLANT", "STEER", "TISSU", "ALCANT", "MOQUET", "CARPET"))
                return MatCategory.Interior;
            if (layerTypes != null)
            {
                var lt = layerTypes.Select(x => x.ToUpperInvariant()).ToList();
                if (lt.Contains("TEXLIGHT") || lt.Contains("GLOSSLIGHT")) return MatCategory.Light;
                if (lt.Contains("FLAKE")) return MatCategory.Paint;
            }
            return MatCategory.Generic;
        }

        public static MatCategory Categorize(Tdu2Material t) =>
            Categorize(t.DisplayName, t.Layers().Select(l => Key8.ToName(l.type)));

        public static MatCategory Categorize(MaterialInfo m) =>
            Categorize(m.DisplayName, m.Layers.Select(l => l.TypeName));

        public void AddTemplates(IEnumerable<Tdu2Material> list)
        {
            foreach (var t in list)
            {
                if (Templates.Any(x => x.Key == t.Key && x.SourceFile == t.SourceFile)) continue;
                Templates.Add(t);
                if (!Usage.ContainsKey(t)) Usage[t] = 0;
            }
        }

        /// <summary>Wählt die beste Vorlage für ein TDU1-Material.</summary>
        public Tdu2Material Choose(MaterialInfo m, bool interior, bool needBillboard, out string reason)
        {
            if (Overrides.TryGetValue(m.Key, out var ov) && ov != null) { reason = "manual"; return ov; }
            var cat = Categorize(m);
            var mTypes = new HashSet<ulong>(m.Layers.Where(l => l.Type != 0).Select(l => l.Type));
            Tdu2Material best = null;
            double bestScore = double.MinValue;
            string bestWhy = "";
            foreach (var t in Templates)
            {
                bool tBill = t.Signature?.Billboard == true;
                if (needBillboard != tBill && Templates.Any(x => (x.Signature?.Billboard == true) == needBillboard)) continue;
                double s = 0;
                var why = new List<string>();
                if (t.Key == m.Key) { s += 100; why.Add("same name"); }
                var tc = Categorize(t);
                if (tc == cat) { s += 40; why.Add("category " + cat); }
                else if (cat == MatCategory.Paint2 && tc == MatCategory.Paint) { s += 25; why.Add("paint"); }
                else if (cat == MatCategory.Mirror && tc == MatCategory.Chrome) { s += 20; why.Add("chrome"); }
                else if (cat == MatCategory.Carbon && tc == MatCategory.Generic) { s += 5; }
                if (m.ShaderGuid != 0 && t.ShaderGuid == m.ShaderGuid) { s += 30; why.Add("same shader"); }
                int overlap = t.Layers().Count(l => mTypes.Contains(l.type));
                s += overlap * 4;
                if (overlap > 0) why.Add($"{overlap} matching layer(s)");
                bool tInterior = t.SourceFile != null && t.SourceFile.EndsWith("_i.2dm", StringComparison.OrdinalIgnoreCase);
                if (tInterior == interior) s += 6;
                // Unbekannte/allgemeine TDU1-Materialien nicht auf Spezial-Vorlagen (Felge, Licht, Glas, Lack ...) legen
                if (cat == MatCategory.Generic && tc != MatCategory.Generic && tc != MatCategory.Interior && tc != MatCategory.Chrome && tc != MatCategory.Carbon) s -= 25;
                if (interior && cat == MatCategory.Generic && tc == MatCategory.Interior) s += 10;
                if (tc == MatCategory.Gauge && cat != MatCategory.Gauge) s -= 15;
                if (m.IsBlended == (t.Payload[48 + 10] != 6)) s += 5;
                if (m.IsAlphaTested == (t.Payload[48 + 5] == 0)) s += 2;
                if (t.Signature == null) s -= 8; // im Spender nie gezeichnet: Vertex-Layout unbekannt
                s += Math.Min(10, Usage.TryGetValue(t, out int u) ? u * 0.5 : 0);
                if (s > bestScore) { bestScore = s; best = t; bestWhy = string.Join(", ", why); }
            }
            reason = best == null ? "no template" : (bestWhy.Length > 0 ? bestWhy : "fallback (most used)");
            return best;
        }

        // ------------------------------------------------------------------ Layer-Zuordnung

        static readonly string[][] Synonyms =
        {
            new[] { "COLOR", "DIFFUSE", "BASECOLOR", "COLOR0", "COLOROPACITY", "DETAIL", "MATERIAL" },
            new[] { "NORMAL", "NMAP", "NORMALMAP", "NORMAL0", "NORMALMAP0", "BUMP", "DETAILNORMAL1" },
            new[] { "GLOSS", "SPECULAR", "SPEC", "GLOSSDETAILCUT", "DETAIL_GLOSS" },
            new[] { "REFLECTION", "ENVMAP", "CUBEMAP", "ENV", "SKYENVMAP", "SPHEREMAP" },
            new[] { "TEXLIGHT", "GLOSSLIGHT", "LIGHT", "NIGHTLIGHTMAP", "NEONGLOW" },
            new[] { "SHADOW", "OCCLUSION", "AO", "SHADOWN", "LIGHTMAP" },
            new[] { "DIRTCOLOR", "DIRTSCRATCH", "DIRT" },
            new[] { "DAMAGE" },
            new[] { "FLAKE" },
        };

        static int Family(string type)
        {
            string t = (type ?? "").ToUpperInvariant();
            for (int i = 0; i < Synonyms.Length; i++) if (Synonyms[i].Contains(t)) return i;
            return -1;
        }

        public sealed class LayerResult
        {
            public ulong Type, Texture;
            public byte U = 1, V = 1;
            public bool FromTdu1;
            public bool KeptTemplateTexture;
        }

        /// <summary>
        /// Belegt die Slots der Vorlage mit TDU1-Texturen. Ein Slot ist das Sampler-Register des Shaders, daher bleibt
        /// die Slot-Reihenfolge der Vorlage erhalten.
        /// </summary>
        public static List<LayerResult> MapLayers(MaterialInfo m, Tdu2Material t, Func<ulong, ulong> mapTexture, out List<string> unused)
        {
            var res = new List<LayerResult>();
            var pool = m.Layers.Where(l => l.Texture != 0).ToList();
            var used = new HashSet<MaterialLayer>();
            foreach (var (slot, type, tex) in t.Layers())
            {
                var lr = new LayerResult { Type = type, Texture = tex };
                int p = 256 + slot * 32;
                lr.U = t.Payload[p + 24] == 0 ? (byte)1 : t.Payload[p + 24];
                lr.V = t.Payload[p + 25] == 0 ? (byte)1 : t.Payload[p + 25];
                if (type != 0)
                {
                    string tn = Key8.ToName(type);
                    var hit = pool.FirstOrDefault(l => !used.Contains(l) && l.Type == type)
                           ?? pool.FirstOrDefault(l => !used.Contains(l) && Family(l.TypeName) >= 0 && Family(l.TypeName) == Family(tn));
                    if (hit != null)
                    {
                        used.Add(hit);
                        lr.Texture = mapTexture(hit.Texture);
                        lr.U = hit.AddressU; lr.V = hit.AddressV;
                        lr.FromTdu1 = true;
                    }
                    else lr.KeptTemplateTexture = tex != 0;
                }
                res.Add(lr);
            }
            unused = pool.Where(l => !used.Contains(l)).Select(l => $"{l.TypeName}={l.TextureName}").ToList();
            return res;
        }

        /// <summary>Baut den TDU2-MAT.-Payload aus Vorlage + TDU1-Daten.</summary>
        public static byte[] BuildPayload(MaterialInfo m, Tdu2Material t, List<LayerResult> layers, bool copyRenderState, bool copyColors)
        {
            var p = (byte[])t.Payload.Clone();
            void PutU64(int at, ulong v) { for (int i = 0; i < 8; i++) p[at + i] = (byte)(v >> (8 * i)); }
            void PutF(int at, float v) { var b = BitConverter.GetBytes(v); Buffer.BlockCopy(b, 0, p, at, 4); }

            PutU64(0, m.Key);
            Array.Clear(p, 8, 8);
            Array.Clear(p, 16, 32);
            string name = !string.IsNullOrEmpty(m.Name) ? m.Name : "M" + m.Key.ToString("X14");
            var nb = Bin.Latin1Bytes(name.Length > 15 ? name.Substring(0, 15) : name);
            Buffer.BlockCopy(nb, 0, p, 16, nb.Length);
            if (copyRenderState) Buffer.BlockCopy(m.RenderState, 0, p, 48, 12);
            if (copyColors)
            {
                var cols = new[] { m.Ambient, m.Diffuse, m.Specular, m.Emissive };
                for (int c = 0; c < 4; c++)
                {
                    PutF(176 + c * 16, cols[c].X); PutF(180 + c * 16, cols[c].Y); PutF(184 + c * 16, cols[c].Z); PutF(188 + c * 16, cols[c].W);
                }
            }
            for (int i = 0; i < layers.Count && i < 16; i++)
            {
                int q = 256 + i * 32;
                var l = layers[i];
                if (l.Type == 0 && l.Texture == 0) { Array.Clear(p, q + 28, 4); continue; }
                PutU64(q, l.Type);
                PutU64(q + 8, l.Texture);
                Array.Clear(p, q + 16, 8);
                p[q + 24] = l.U; p[q + 25] = l.V; p[q + 26] = 1; p[q + 27] = 0;
                Array.Clear(p, q + 28, 4);                   // keine Texturanimation (MTP.)
            }
            return p;
        }
    }
}
