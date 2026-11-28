using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Tdu1ToTdu2.Core.Formats;
using Tdu1ToTdu2.Core.IO;
using Tdu1ToTdu2.Core.Model;
using Tdu1ToTdu2.Core.Tdu1;
using Tdu1ToTdu2.Core.Tdu2;

namespace Tdu1ToTdu2.Core.Convert
{
    /// <summary>
    /// HUD-Instrumente: TDU1 FrontEnd/&lt;Res&gt;/Gauges/&lt;hud&gt;.bnk (2dm + 2db + hud.ini) in die Gauge-Bank des Spenders.
    /// Die TD_Gouraud-Materialien des Spenders bleiben, nur die Zifferblatt-/Nadeltexturen und die AddHud-Zeilen
    /// der hud.ini werden ersetzt (gleiches Format in beiden Spielen: STYLE/ADDHUD).
    /// </summary>
    public sealed class GaugeConverter
    {
        readonly Logger log;
        public GaugeConverter(Logger log) { this.log = log; }

        static readonly string[][] Roles =
        {
            new[] { "INT_KMH", "kmh" }, new[] { "INT_MPH", "mph" }, new[] { "INT_RPM", "int_rpm", "rpm_int" },
            new[] { "EXT_RPM", "ext_rpm", "rpm_ext", "rpm" }, new[] { "NEEDLE", "needle", "aiguille" },
        };

        static int RoleOf(string name)
        {
            string n = (name ?? "").ToLowerInvariant();
            for (int i = 0; i < Roles.Length; i++)
                if (n == Roles[i][0].ToLowerInvariant() || Roles[i].Skip(1).Any(r => n.Contains(r))) return i;
            return -1;
        }

        public Bank Convert(Bank tdu1, Bank donor, Tdu2Conventions conv, string res, StringBuilder report)
        {
            log.Info($"Gauges ({res}): TDU1 bank {tdu1.Members.Count} members -> donor {System.IO.Path.GetFileName(donor.SourcePath ?? "?")}.");

            // TDU1: Material -> Textur
            var t1Tex = new Dictionary<ulong, TextureInfo>();
            foreach (var m in tdu1.ByExt(".2db"))
            {
                var t = Tdu1Reader.ReadTexture(m.Data, m.Stem, log);
                if (t != null) t1Tex[t.Key] = t;
            }
            var t1ByRole = new Dictionary<int, TextureInfo>();
            foreach (var mm in tdu1.ByExt(".2dm"))
                foreach (var mat in Tdu1Reader.ReadMaterials(EdenFile.Parse(mm.Data), log, "TDU1 gauges"))
                {
                    int role = RoleOf(mat.DisplayName);
                    var lay = mat.Layers.FirstOrDefault(l => l.Texture != 0 && t1Tex.ContainsKey(l.Texture));
                    if (role >= 0 && lay != null && !t1ByRole.ContainsKey(role)) t1ByRole[role] = t1Tex[lay.Texture];
                }
            foreach (var t in t1Tex.Values)
            {
                int role = RoleOf(t.Name);
                if (role >= 0 && !t1ByRole.ContainsKey(role)) t1ByRole[role] = t;
            }

            // Spender: Material -> Texturkey -> Bankmitglied
            var donorTexByKey = donor.ByExt(".2db").Where(m => m.Data.Length >= 40).GroupBy(m => Bin.U64(m.Data, 32)).ToDictionary(g => g.Key, g => g.First());
            var replace = new Dictionary<BankMember, byte[]>();
            foreach (var mm in donor.ByExt(".2dm"))
                foreach (var mat in Tdu2Read.ReadMaterials(EdenFile.Parse(mm.Data), mm.FileName))
                {
                    int role = RoleOf(mat.DisplayName);
                    if (role < 0 || !t1ByRole.TryGetValue(role, out var src)) continue;
                    foreach (var (_, _, tex) in mat.Layers())
                    {
                        if (tex == 0 || !donorTexByKey.TryGetValue(tex, out var member) || replace.ContainsKey(member)) continue;
                        var copy = new TextureInfo { Key = tex, Name = member.Stem, Width = src.Width, Height = src.Height, Faces = 1, Mips = src.Mips, Format = src.Format, Pixels = src.Pixels };
                        replace[member] = Tdu2Write.Texture(copy, conv);
                        log.Detail($"Gauges ({res}): {mat.DisplayName} texture {member.FileName} <- TDU1 {src.Name} ({src.Width}x{src.Height}).");
                        report.AppendLine($"gauge [{res}] {member.FileName} <- {src.Name}");
                    }
                }
            // direkt über Dateinamen (falls die Materialnamen nicht passen)
            foreach (var m in donor.ByExt(".2db"))
            {
                if (replace.ContainsKey(m)) continue;
                int role = RoleOf(m.Stem);
                if (role < 0 || !t1ByRole.TryGetValue(role, out var src)) continue;
                ulong key = m.Data.Length >= 40 ? Bin.U64(m.Data, 32) : Key8.FromName(m.Stem);
                var copy = new TextureInfo { Key = key, Name = m.Stem, Width = src.Width, Height = src.Height, Faces = 1, Mips = src.Mips, Format = src.Format, Pixels = src.Pixels };
                replace[m] = Tdu2Write.Texture(copy, conv);
                log.Detail($"Gauges ({res}): {m.FileName} <- TDU1 {src.Name} (by file name).");
            }

            // hud.ini
            string newIni = null;
            var ini1 = tdu1.ByExt(".ini").FirstOrDefault();
            var ini2 = donor.ByExt(".ini").FirstOrDefault();
            if (ini1 != null && ini2 != null)
            {
                newIni = MergeIni(Bin.Latin1(ini1.Data, 0, ini1.Data.Length), Bin.Latin1(ini2.Data, 0, ini2.Data.Length), res);
            }
            else log.Warn($"Gauges ({res}): hud.ini missing in the {(ini1 == null ? "TDU1" : "donor")} bank – needle ranges stay the donor's.");

            var outBank = new Bank();
            outBank.CopyLayoutFrom(donor);
            foreach (var m in donor.Members)
            {
                var c = m.Clone();
                if (replace.TryGetValue(m, out var data)) c.Data = data;
                else if (m == ini2 && newIni != null) c.Data = Bin.Latin1Bytes(newIni);
                outBank.Members.Add(c);
            }
            if (replace.Count == 0) log.Warn($"Gauges ({res}): no dial texture could be matched – the donor's dials stay.");
            else log.Ok($"Gauges ({res}): {replace.Count} texture(s) replaced.");
            return outBank;
        }

        /// <summary>Ersetzt die AddHud-Zeilen des Spenders durch die ADDHUD-Zeilen von TDU1 (Style des Spenders bleibt).</summary>
        string MergeIni(string tdu1, string donor, string res)
        {
            var add = new List<string>();
            foreach (var raw in tdu1.Split('\n'))
            {
                var line = raw.Trim('\r', ' ', '\t');
                if (line.StartsWith("//")) continue;
                if (line.StartsWith("ADDHUD", StringComparison.OrdinalIgnoreCase))
                    add.Add("AddHud" + line.Substring(6));
            }
            if (add.Count == 0) { log.Warn($"Gauges ({res}): TDU1 hud.ini has no ADDHUD lines."); return donor; }
            var sb = new StringBuilder();
            bool inserted = false;
            foreach (var raw in donor.Split('\n'))
            {
                var line = raw.TrimEnd('\r');
                if (line.TrimStart().StartsWith("AddHud", StringComparison.OrdinalIgnoreCase))
                {
                    if (!inserted) { foreach (var a in add) sb.Append(a).Append("\r\n"); inserted = true; }
                    continue;
                }
                sb.Append(line).Append("\r\n");
            }
            if (!inserted) foreach (var a in add) sb.Append(a).Append("\r\n");
            log.Detail($"Gauges ({res}): hud.ini – {add.Count} TDU1 dial line(s): {string.Join(" | ", add)}");
            return sb.ToString().TrimEnd('\r', '\n') + "\r\n";
        }
    }
}
