using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Tdu1ToTdu2.Core.Formats;
using Tdu1ToTdu2.Core.IO;

namespace Tdu1ToTdu2.Core.Convert
{
    /// <summary>
    /// Fahrzeugsound: TDU1 Sound/Vehicules/&lt;car&gt;_audio.bnk -> TDU2 sound/vehicles/&lt;spender&gt;_high.bnk.
    /// Beide nutzen CarVSTConfig.xmb (XMBF VehicleConfigExport) + WAV-Samples.
    /// </summary>
    public sealed class SoundConverter
    {
        readonly Logger log;
        public SoundConverter(Logger log) { this.log = log; }

        sealed class SampleCfg
        {
            public int SampleID, WaveIndex, BankFlag;
            public string Name;
            public string File;
        }

        sealed class Config
        {
            public Xmbf Doc;
            public BankMember Member;
            public List<string> Files = new List<string>();
            public List<SampleCfg> Samples = new List<SampleCfg>();
            public Xmbf.Value CarId;
        }

        Config Read(Bank b, string label)
        {
            var m = b.Members.FirstOrDefault(x => x.FileName.Equals("CarVSTConfig.xmb", StringComparison.OrdinalIgnoreCase))
                 ?? b.ByExt(".xmb").FirstOrDefault();
            if (m == null) { log.Error($"{label}: no CarVSTConfig.xmb in the sound bank."); return null; }
            var cfg = new Config { Member = m };
            try
            {
                cfg.Doc = Xmbf.Parse(m.Data);
                var root = cfg.Doc.Root;
                cfg.CarId = root.Field("nCarID");
                var files = root.Field("SampleFiles");
                if (files != null && files.IsArray)
                    for (int i = 0; i < files.Count; i++) cfg.Files.Add(files.Element(i).AsString() ?? "");
                var samples = root.Field("SamplesConfig");
                if (samples != null && samples.IsArray)
                    for (int i = 0; i < samples.Count; i++)
                    {
                        var e = samples.Element(i);
                        var s = new SampleCfg
                        {
                            SampleID = (int)(e.Field("SampleID")?.AsLong() ?? -1),
                            WaveIndex = (int)(e.Field("nWaveIndex")?.AsLong() ?? -1),
                            BankFlag = (int)(e.Field("Bank")?.AsLong() ?? 0),
                            Name = e.Field("sSampleName")?.AsString() ?? "",
                        };
                        if (s.WaveIndex >= 0 && s.WaveIndex < cfg.Files.Count) s.File = cfg.Files[s.WaveIndex];
                        cfg.Samples.Add(s);
                    }
                log.Detail($"{label}: CarVSTConfig.xmb – {cfg.Files.Count} sample files, {cfg.Samples.Count} sample configs" +
                           (cfg.CarId != null ? $", nCarID {cfg.CarId.AsLong()}" : "") + ".");
            }
            catch (Exception ex)
            {
                log.Error($"{label}: CarVSTConfig.xmb could not be parsed ({ex.Message}).");
                return null;
            }
            return cfg;
        }

        static BankMember FindWav(Bank b, string file)
        {
            if (string.IsNullOrEmpty(file)) return null;
            string fn = file.Replace('\\', '/');
            fn = fn.Substring(fn.LastIndexOf('/') + 1);
            if (!fn.EndsWith(".wav", StringComparison.OrdinalIgnoreCase)) fn += ".wav";
            return b.Members.FirstOrDefault(m => m.FileName.Equals(fn, StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>Rückfall: Motor-Rolle über den Dateinamen der TDU1-Aufnahme (idle/onlow/onmid/onhigh/offlow/...).</summary>
        static SampleCfg ByRole(Config c1, string role)
        {
            string[] keys = role switch
            {
                "EngineLoad_0" => new[] { "idle" },
                "EngineLoad_1" => new[] { "onlow" },
                "EngineLoad_2" => new[] { "onmid" },
                "EngineLoad_3" => new[] { "onhigh" },
                "EngineUnload_0" => new[] { "offidle", "idle" },
                "EngineUnload_1" => new[] { "offlow" },
                "EngineUnload_2" => new[] { "offmid" },
                "EngineUnload_3" => new[] { "offhigh" },
                "EngineStart" => new[] { "start" },
                _ => null,
            };
            if (keys == null) return Lower(c1, role);
            foreach (var k in keys)
            {
                bool Match(string file)
                {
                    string n = System.IO.Path.GetFileNameWithoutExtension(file).ToLowerInvariant().Replace("_", "");
                    return k == "start" ? n.Contains("start") : n.EndsWith(k);
                }
                var hit = c1.Samples.FirstOrDefault(x => x.BankFlag != 1 && x.File != null && Match(x.File));
                if (hit != null) return hit;
                var f = c1.Files.FirstOrDefault(x => !string.IsNullOrEmpty(x) && Match(x));
                if (f != null) return new SampleCfg { Name = role, File = f };
            }
            return Lower(c1, role);
        }

        /// <summary>
        /// Höhere Lastsamples des Spenders (z.B. EngineLoad_4) mit dem nächstniedrigeren TDU1-Sample belegen,
        /// damit kein fremder Motorsound übrig bleibt.
        /// </summary>
        static SampleCfg Lower(Config c1, string role)
        {
            foreach (var prefix in new[] { "EngineLoad_", "EngineUnload_" })
                if (role.StartsWith(prefix) && int.TryParse(role.Substring(prefix.Length), out int n))
                    for (int k = n - 1; k >= 0; k--)
                    {
                        var lower = c1.Samples.FirstOrDefault(x => x.BankFlag != 1 && x.File != null && x.Name.Equals(prefix + k, StringComparison.OrdinalIgnoreCase));
                        if (lower != null) return lower;
                    }
            return null;
        }

        public Bank Convert(Bank tdu1, Bank donor, SoundMode mode, bool encode, StringBuilder report, Action<double> progress)
        {
            log.Info($"Sound: TDU1 bank has {tdu1.Members.Count} members, donor bank {donor.Members.Count}.");
            var c1 = Read(tdu1, "TDU1 sound");
            var c2 = Read(donor, "Donor sound");
            if (c1 == null || c2 == null) return null;

            var outBank = new Bank();
            outBank.CopyLayoutFrom(donor);

            if (mode == SoundMode.DonorCurvesTdu1Samples)
            {
                log.Info("Sound mode: donor volume/pitch curves, TDU1 recordings.");
                var replaced = new Dictionary<string, BankMember>(StringComparer.OrdinalIgnoreCase);
                var missing = new List<string>();
                int i = 0;
                foreach (var s2 in c2.Samples)
                {
                    progress?.Invoke(++i / (double)Math.Max(1, c2.Samples.Count));
                    if (s2.BankFlag == 1 || string.IsNullOrEmpty(s2.File)) continue;      // gemeinsame Bank des Spiels
                    if (replaced.ContainsKey(s2.File)) continue;
                    var cands = new[]
                    {
                        c1.Samples.FirstOrDefault(x => x.BankFlag != 1 && x.File != null && x.Name.Length > 0 &&
                                                       x.Name.Equals(s2.Name, StringComparison.OrdinalIgnoreCase)),
                        ByRole(c1, s2.Name),
                        Lower(c1, s2.Name),
                    };
                    BankMember w1 = null;
                    foreach (var cand in cands)
                    {
                        if (cand == null) continue;
                        w1 = FindWav(tdu1, cand.File);
                        if (w1 != null) break;
                    }
                    var w2 = FindWav(donor, s2.File);
                    if (w2 == null) { log.Warn($"Sound: donor file {s2.File} not found in its bank."); continue; }
                    if (w1 == null) { missing.Add($"{s2.Name} ({s2.File})"); continue; }
                    var data = Wav.ToTdu2(w1.Data, w1.FileName, log, encode);
                    var c = w2.Clone(); c.Data = data;
                    replaced[s2.File] = c;
                    log.Detail($"Sound: {s2.Name,-18} {w2.FileName} <- TDU1 {w1.FileName} ({Wav.Read(w1.Data)})");
                    report.AppendLine($"sound {s2.Name,-18} {w2.FileName} <- {w1.FileName}");
                }
                foreach (var m in donor.Members)
                {
                    var key = c2.Files.FirstOrDefault(f => FindWav(donor, f) == m);
                    outBank.Members.Add(key != null && replaced.TryGetValue(key, out var r) ? r : m.Clone());
                }
                if (missing.Count > 0)
                    log.Warn($"Sound: {missing.Count} donor sample(s) had no TDU1 counterpart and keep the donor sound: {string.Join(", ", missing)}");
                log.Ok($"Sound: {replaced.Count} sample file(s) replaced with TDU1 recordings.");
                return outBank;
            }

            // Modus: TDU1-Konfiguration komplett übernehmen
            log.Info("Sound mode: complete TDU1 configuration (curves + recordings).");
            var cfgBytes = (byte[])c1.Member.Data.Clone();
            if (c1.CarId != null && c2.CarId != null)
            {
                long donorId = c2.CarId.AsLong();
                int code = c1.CarId.BuiltinCode;
                if (code == Xmbf.TS32 || code == Xmbf.TU32)
                {
                    var b = BitConverter.GetBytes((int)donorId);
                    Buffer.BlockCopy(b, 0, cfgBytes, c1.CarId.Offset, 4);
                    log.Detail($"Sound: nCarID {c1.CarId.AsLong()} -> {donorId} (donor).");
                }
                else log.Warn("Sound: nCarID has an unexpected type – left unchanged.");
            }
            string dir = c2.Member.Directory;
            uint wavType = donor.ByExt(".wav").Select(m => m.TypeCode).FirstOrDefault();
            outBank.Members.Add(new BankMember { Path = c2.Member.Path, Data = cfgBytes, TypeCode = c2.Member.TypeCode });
            int n = 0;
            foreach (var m in tdu1.ByExt(".wav"))
            {
                progress?.Invoke(++n / (double)Math.Max(1, tdu1.ByExt(".wav").Count()));
                outBank.Members.Add(new BankMember { Path = dir + "/" + m.FileName, Data = Wav.ToTdu2(m.Data, m.FileName, log, encode), TypeCode = wavType });
            }
            // übrige Spender-Mitglieder (keine WAV/XMB) behalten
            foreach (var m in donor.Members)
                if (m.Extension != ".wav" && m.Extension != ".xmb") outBank.Members.Add(m.Clone());
            log.Warn("Sound: the TDU1 curves use TDU1 physics indices – if pitch/volume behave oddly, use the donor-curve mode.");
            log.Ok($"Sound: {n} TDU1 sample file(s) packed with the TDU1 configuration.");
            return outBank;
        }
    }
}
