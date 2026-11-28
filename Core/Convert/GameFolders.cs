using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Tdu1ToTdu2.Core.Formats;
using Tdu1ToTdu2.Core.IO;
using Tdu1ToTdu2.Core.Model;
using Tdu1ToTdu2.Core.Tdu1;

namespace Tdu1ToTdu2.Core.Convert
{
    public static class PathUtil
    {
        /// <summary>Unterordner ohne Beachtung der Groß-/Kleinschreibung finden (Spielordner mischen die Schreibweise).</summary>
        public static string Sub(string dir, params string[] parts)
        {
            string cur = dir;
            foreach (var part in parts)
            {
                if (cur == null || !Directory.Exists(cur)) return null;
                var hit = Directory.EnumerateFileSystemEntries(cur)
                    .FirstOrDefault(e => string.Equals(Path.GetFileName(e), part, StringComparison.OrdinalIgnoreCase));
                if (hit == null) return null;
                cur = hit;
            }
            return cur;
        }

        public static string SubOrCreate(string dir, params string[] parts)
        {
            string cur = dir;
            foreach (var part in parts)
            {
                var hit = Directory.Exists(cur)
                    ? Directory.EnumerateDirectories(cur).FirstOrDefault(e => string.Equals(Path.GetFileName(e), part, StringComparison.OrdinalIgnoreCase))
                    : null;
                cur = hit ?? Path.Combine(cur, part);
            }
            Directory.CreateDirectory(cur);
            return cur;
        }

        /// <summary>Normalisiert auf den Ordner "Euro/Bnk" (akzeptiert Spielordner, Euro oder Bnk).</summary>
        public static string ResolveBnk(string any, string probe)
        {
            if (string.IsNullOrWhiteSpace(any) || !Directory.Exists(any)) return null;
            foreach (var cand in new[] { any, Sub(any, "Bnk"), Sub(any, "Euro", "Bnk") })
                if (cand != null && Sub(cand, probe) != null) return cand;
            return null;
        }
    }

    /// <summary>Ein TDU1-Auto mit seinen Bänken.</summary>
    public sealed class Tdu1Car
    {
        public string Name { get; set; }
        public string ExteriorBank, InteriorBank, SoundBank;
        public override string ToString() => Name;

        public static string ResolveBnk(string any) => PathUtil.ResolveBnk(any, "Vehicules");

        public static List<Tdu1Car> Scan(string bnk)
        {
            var list = new List<Tdu1Car>();
            var veh = PathUtil.Sub(bnk, "Vehicules");
            if (veh == null) return list;
            var sound = PathUtil.Sub(bnk, "Sound", "Vehicules");
            foreach (var f in Directory.EnumerateFiles(veh, "*.bnk").OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
            {
                string stem = Path.GetFileNameWithoutExtension(f);
                if (stem.EndsWith("_I", StringComparison.OrdinalIgnoreCase)) continue;
                if (stem.StartsWith("Default", StringComparison.OrdinalIgnoreCase)) continue;
                if (stem.IndexOf("common", StringComparison.OrdinalIgnoreCase) >= 0) continue;
                var car = new Tdu1Car { Name = stem, ExteriorBank = f };
                var inter = Path.Combine(veh, stem + "_I.bnk");
                var hit = Directory.EnumerateFiles(veh, "*.bnk").FirstOrDefault(x => string.Equals(Path.GetFileName(x), stem + "_I.bnk", StringComparison.OrdinalIgnoreCase));
                car.InteriorBank = hit;
                if (sound != null)
                    car.SoundBank = Directory.EnumerateFiles(sound, "*.bnk")
                        .FirstOrDefault(x => string.Equals(Path.GetFileNameWithoutExtension(x), stem + "_audio", StringComparison.OrdinalIgnoreCase));
                list.Add(car);
            }
            return list;
        }

        public static List<string> ScanGauges(string bnk, string res)
        {
            var g = PathUtil.Sub(bnk, "FrontEnd", res, "Gauges");
            if (g == null) return new List<string>();
            return Directory.EnumerateFiles(g, "*.bnk").OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList();
        }
    }

    /// <summary>Ein TDU2-Spenderauto (das ersetzt wird).</summary>
    public sealed class Tdu2Donor
    {
        public string Name { get; set; }
        public string HighBank, InteriorBank, MedBank, SoundBank;
        public readonly Dictionary<string, string> GaugeBanks = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        public override string ToString() => Name;

        public static string ResolveBnk(string any) => PathUtil.ResolveBnk(any, "vehicules");

        public static List<Tdu2Donor> Scan(string bnk)
        {
            var list = new List<Tdu2Donor>();
            var high = PathUtil.Sub(bnk, "vehicules", "high");
            if (high == null) return list;
            var inter = PathUtil.Sub(bnk, "vehicules", "interiors");
            var med = PathUtil.Sub(bnk, "vehicules", "med");
            var snd = PathUtil.Sub(bnk, "sound", "vehicles");
            string Find(string dir, string file) => dir == null ? null :
                Directory.EnumerateFiles(dir, "*.bnk").FirstOrDefault(x => string.Equals(Path.GetFileName(x), file, StringComparison.OrdinalIgnoreCase));
            foreach (var f in Directory.EnumerateFiles(high, "*.bnk").OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
            {
                string stem = Path.GetFileNameWithoutExtension(f);
                var d = new Tdu2Donor
                {
                    Name = stem,
                    HighBank = f,
                    InteriorBank = Find(inter, stem + "_i.bnk"),
                    MedBank = Find(med, stem + "_med.bnk"),
                    SoundBank = Find(snd, stem + "_high.bnk"),
                };
                foreach (var res in new[] { "hires", "medres", "lowres" })
                {
                    var gdir = PathUtil.Sub(bnk, "frontend", res, "gauges");
                    var gb = Find(gdir, stem + ".bnk");
                    if (gb != null) d.GaugeBanks[res] = gb;
                }
                list.Add(d);
            }
            return list;
        }
    }

    public static class ModelLoader
    {
        static readonly object _sharedLock = new object();
        static string _sharedBnk;
        static Dictionary<ulong, (Bank bank, BankMember member)> _shared;

        /// <summary>Gemeinsame TDU1-Texturen (Vehicules/Common_car.bnk und Vehicules/Common_car/*.bnk) indizieren.</summary>
        static Dictionary<ulong, (Bank bank, BankMember member)> SharedIndex(string bnk, Logger log)
        {
            lock (_sharedLock)
            {
                if (_shared != null && string.Equals(_sharedBnk, bnk, StringComparison.OrdinalIgnoreCase)) return _shared;
                _shared = new Dictionary<ulong, (Bank bank, BankMember member)>();
                _sharedBnk = bnk;
                var veh = PathUtil.Sub(bnk, "Vehicules");
                if (veh == null) return _shared;
                var files = new List<string>();
                files.AddRange(Directory.EnumerateFiles(veh, "*.bnk").Where(f => Path.GetFileNameWithoutExtension(f).IndexOf("common", StringComparison.OrdinalIgnoreCase) >= 0));
                var dir = PathUtil.Sub(veh, "Common_car");
                if (dir != null && Directory.Exists(dir)) files.AddRange(Directory.EnumerateFiles(dir, "*.bnk", SearchOption.AllDirectories));
                foreach (var f in files)
                {
                    try
                    {
                        var b = Bank.Load(f);
                        foreach (var m in b.ByExt(".2db"))
                            if (m.Data.Length >= 0x28)
                            {
                                ulong k = Bin.U64(m.Data, 0x20);
                                if (!_shared.ContainsKey(k)) _shared[k] = (b, m);
                                ulong k2 = Key8.FromName(m.Stem);
                                if (!_shared.ContainsKey(k2)) _shared[k2] = (b, m);
                            }
                    }
                    catch (Exception ex) { log?.Warn($"Shared TDU1 bank {Path.GetFileName(f)} cannot be read: {ex.Message}"); }
                }
                log?.Detail($"Shared TDU1 textures indexed: {_shared.Count} keys from {files.Count} bank(s).");
                return _shared;
            }
        }

        /// <summary>Texturen, die die Materialien nennen, die aber nicht in der Autobank liegen, aus den gemeinsamen Bänken holen.</summary>
        public static void AddSharedTextures(ModelSet ms, string bnk, Logger log, string label)
        {
            if (ms == null || bnk == null) return;
            var have = new HashSet<ulong>(ms.Textures.Select(t => t.Key));
            var wanted = ms.Materials.SelectMany(m => m.Layers).Where(l => l.Texture != 0 && !have.Contains(l.Texture)).Select(l => l.Texture).Distinct().ToList();
            if (wanted.Count == 0) return;
            var idx = SharedIndex(bnk, log);
            var found = new List<string>();
            var missing = new List<string>();
            foreach (var k in wanted)
            {
                if (idx.TryGetValue(k, out var hit))
                {
                    var ti = Tdu1Reader.ReadTexture(hit.member.Data, hit.member.Stem, log);
                    if (ti != null) { ti.Key = k; ti.SourcePath = hit.member.Path; ms.Textures.Add(ti); found.Add(hit.member.Stem); continue; }
                }
                missing.Add(Key8.ToName(k));
            }
            if (found.Count > 0) log.Info($"{label}: {found.Count} shared texture(s) taken from the TDU1 common car bank: {string.Join(", ", found)}");
            if (missing.Count > 0) log.Warn($"{label}: {missing.Count} texture(s) not found in any TDU1 bank (slot keeps the TDU2 template texture): {string.Join(", ", missing)}");
        }

        static BankMember Pick(Bank b, string ext, string stem)
        {
            var all = b.ByExt(ext).ToList();
            if (all.Count == 0) return null;
            return all.FirstOrDefault(m => string.Equals(m.Stem, stem, StringComparison.OrdinalIgnoreCase))
                ?? all.OrderByDescending(m => m.Data.Length).First();
        }

        /// <summary>Lädt Modell (3dg/3dd/2dm) und alle Texturen einer TDU1-Bank.</summary>
        public static ModelSet LoadTdu1(Bank bank, string stem, Logger log, string label)
        {
            var ms = new ModelSet { Stem = stem };
            var g = Pick(bank, ".3dg", stem);
            var s = Pick(bank, ".3dd", stem);
            var m = Pick(bank, ".2dm", stem);
            if (g == null || s == null) { log.Error($"{label}: bank has no .3dg/.3dd pair."); return null; }
            ms.Stem = g.Stem;
            log.Info($"{label}: reading geometry {g.FileName} ({g.Data.Length / 1024} KB)");
            var gf = EdenFile.Parse(g.Data);
            if (!Tdu1Reader.IsTdu1Geometry(gf)) log.Warn($"{label}: {g.FileName} does not look like a TDU1 geometry file (PRIM records are not the 160-byte TDU1 layout) – trying anyway.");
            ms.Groups.AddRange(Tdu1Reader.ReadGeometry(gf, log, label));
            log.Detail($"{label}: {ms.Groups.Count} geometry groups, {ms.Groups.Sum(x => x.Primitives.Count)} primitives, " +
                       $"{ms.Groups.Sum(x => x.Primitives.Sum(p => p.VertexCount))} vertices.");

            log.Info($"{label}: reading scene {s.FileName}");
            ms.Scene = Tdu1Reader.ReadScene(EdenFile.Parse(s.Data), log, label);
            log.Detail($"{label}: {ms.Scene.Instances.Count} instances, {ms.Scene.Objects.Count} objects, {ms.Scene.MaterialBanks.Count} material banks.");

            foreach (var mm in bank.ByExt(".2dm"))
            {
                log.Info($"{label}: reading materials {mm.FileName}");
                try { ms.Materials.AddRange(Tdu1Reader.ReadMaterials(EdenFile.Parse(mm.Data), log, label)); }
                catch (Exception ex) { log.Error($"{label}: {mm.FileName} could not be read ({ex.Message})."); }
            }
            log.Detail($"{label}: {ms.Materials.Count} materials.");

            var tex = bank.ByExt(".2db").ToList();
            log.Info($"{label}: reading {tex.Count} textures");
            foreach (var t in tex)
            {
                try
                {
                    var ti = Tdu1Reader.ReadTexture(t.Data, t.Stem, log);
                    if (ti != null) { ti.SourcePath = t.Path; ms.Textures.Add(ti); }
                }
                catch (Exception ex) { log.Error($"{label}: texture {t.FileName} could not be read ({ex.Message})."); }
            }
            return ms;
        }
    }
}
