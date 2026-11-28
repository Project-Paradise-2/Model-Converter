using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Tdu1ToTdu2.Core.Formats;
using Tdu1ToTdu2.Core.IO;
using Tdu1ToTdu2.Core.Model;

namespace Tdu1ToTdu2.Core.Convert
{
    public enum PartStatus { Found, Partial, Missing, Info }

    public sealed class PartCheck
    {
        public PartStatus Status { get; set; }
        public string Title { get; set; }
        public string Detail { get; set; }
        public string Symbol => Status switch { PartStatus.Found => "✔", PartStatus.Partial => "◐", PartStatus.Missing => "✖", _ => "ℹ" };
    }

    /// <summary>Ergebnis der Suche nach allen Teilen eines TDU1-Autos.</summary>
    public sealed class Tdu1Scan
    {
        public Tdu1Car Car;
        public ModelSet Exterior, Interior;
        public string GaugeHiRes, GaugeLowRes;
        public readonly List<PartCheck> Checks = new List<PartCheck>();
    }

    public sealed class Tdu2Scan
    {
        public Tdu2Donor Donor;
        public CarConverter.DonorData Data;
        public readonly List<PartCheck> Checks = new List<PartCheck>();
    }

    public static class PartsScanner
    {
        static PartCheck C(PartStatus s, string t, string d) => new PartCheck { Status = s, Title = t, Detail = d };

        static List<string> Names(ModelSet m) =>
            m == null ? new List<string>() : m.Scene.Walk().Select(n => Key8.ToName(n.Key)).Concat(m.Groups.Select(g => g.Name)).Distinct().ToList();

        static PartCheck Wheel(List<string> names, string prefix, string title)
        {
            var corners = new[] { "FL", "FR", "RL", "RR" };
            var found = corners.Where(c => names.Any(n => n.Equals(prefix + c, StringComparison.OrdinalIgnoreCase))).ToList();
            var st = found.Count == 4 ? PartStatus.Found : found.Count > 0 ? PartStatus.Partial : PartStatus.Missing;
            return C(st, title, found.Count == 4 ? "all four corners" : found.Count > 0 ? "only " + string.Join(", ", found) : "not found");
        }

        public static Tdu1Scan ScanTdu1(Tdu1Car car, string bnk, Logger log)
        {
            var s = new Tdu1Scan { Car = car };
            log.Info($"Scanning TDU1 car '{car.Name}'");
            Bank ext = null;
            try { ext = Bank.Load(car.ExteriorBank); }
            catch (Exception ex) { log.Error($"Exterior bank cannot be read: {ex.Message}"); }
            s.Checks.Add(C(ext != null ? PartStatus.Found : PartStatus.Missing, "Exterior bank", ext != null ? $"{Path.GetFileName(car.ExteriorBank)} – {ext.Members.Count} files" : "unreadable"));
            if (ext != null)
            {
                try { s.Exterior = ModelLoader.LoadTdu1(ext, car.Name, log, "TDU1 exterior"); }
                catch (Exception ex) { log.Error($"TDU1 exterior: {ex.Message}"); }
            }
            ModelLoader.AddSharedTextures(s.Exterior, bnk, log, "TDU1 exterior");
            var e = s.Exterior;
            s.Checks.Add(C(e != null ? PartStatus.Found : PartStatus.Missing, "Exterior model (3DG/3DD/2DM)",
                e != null ? $"{e.Groups.Count} groups, {e.Groups.Sum(g => g.Primitives.Count)} primitives, {e.Groups.Sum(g => g.Primitives.Sum(p => p.VertexCount)):N0} vertices" : "not found"));

            if (car.InteriorBank != null)
            {
                try { s.Interior = ModelLoader.LoadTdu1(Bank.Load(car.InteriorBank), car.Name + "_I", log, "TDU1 interior"); }
                catch (Exception ex) { log.Error($"TDU1 interior: {ex.Message}"); }
            }
            ModelLoader.AddSharedTextures(s.Interior, bnk, log, "TDU1 interior");
            s.Checks.Add(C(s.Interior != null ? PartStatus.Found : PartStatus.Missing, "Interior (cockpit)",
                s.Interior != null ? $"{Path.GetFileName(car.InteriorBank)} – {s.Interior.Groups.Count} groups" : "no <car>_I.bnk"));

            var names = Names(e);
            var inames = Names(s.Interior);
            var body = new[] { "BODY_HR", "BODY_MR", "BODY_LR" }.Where(b => names.Contains(b)).ToList();
            s.Checks.Add(C(body.Contains("BODY_HR") ? (body.Count == 3 ? PartStatus.Found : PartStatus.Partial) : PartStatus.Missing, "Body LODs", body.Count > 0 ? string.Join(", ", body) : "no BODY_HR"));
            var lights = names.Where(n => n.StartsWith("LGT", StringComparison.OrdinalIgnoreCase)).ToList();
            s.Checks.Add(C(lights.Count > 0 ? PartStatus.Found : PartStatus.Missing, "Lights (LGT_*)", lights.Count > 0 ? string.Join(", ", lights.Take(12)) + (lights.Count > 12 ? " …" : "") : "none"));
            var flares = names.Where(n => n.StartsWith("FA_", StringComparison.OrdinalIgnoreCase)).ToList();
            s.Checks.Add(C(flares.Count > 0 ? PartStatus.Found : PartStatus.Info, "Light flares (FA_*)", flares.Count > 0 ? $"{flares.Count}: " + string.Join(", ", flares.Take(8)) : "none (optional)"));
            s.Checks.Add(Wheel(names, "FORK_", "Wheel forks (FORK_xx)"));
            s.Checks.Add(Wheel(names, "DISC_", "Brake discs (DISC_xx)"));
            s.Checks.Add(Wheel(names, "D_RIM_", "Rim dummies (D_RIM_xx)"));
            var tire = Wheel(names, "D_TIRE_", "Tyre dummies (D_TIRE_xx)");
            if (tire.Status != PartStatus.Found && names.Any(n => n.StartsWith("D_RIM_", StringComparison.OrdinalIgnoreCase)))
            { tire.Status = PartStatus.Partial; tire.Detail = "not in TDU1 – created from the D_RIM_xx positions (TDU2 needs them for the tyres)"; }
            s.Checks.Add(tire);
            var doors = names.Where(n => n.StartsWith("DOOR", StringComparison.OrdinalIgnoreCase)).ToList();
            s.Checks.Add(C(PartStatus.Info, "Doors", doors.Count > 0 ? string.Join(", ", doors) + " – converted as fixed parts (TDU1 doors do not open)" : "none (static body)"));
            var exh = names.Where(n => n.StartsWith("EXO_FX", StringComparison.OrdinalIgnoreCase) || n.StartsWith("EXH_FX", StringComparison.OrdinalIgnoreCase)).ToList();
            s.Checks.Add(C(exh.Count > 0 ? PartStatus.Found : PartStatus.Partial, "Exhaust points", exh.Count > 0 ? string.Join(", ", exh) : "none – the donor's are used"));
            if (e != null)
            {
                bool paint = e.Materials.Any(m => (m.DisplayName ?? "").StartsWith("PAINT", StringComparison.OrdinalIgnoreCase));
                s.Checks.Add(C(paint ? PartStatus.Found : PartStatus.Partial, "Paint material (PAINT)", paint ? "present – TDU2 colour choices will apply" : "not found – the body keeps its fixed colour"));
                bool glass = e.Materials.Any(m => MaterialMapper.Categorize(m) == MatCategory.Glass);
                s.Checks.Add(C(glass ? PartStatus.Found : PartStatus.Partial, "Glass material", glass ? "present" : "not recognised by name"));
                var refTex = e.Materials.Concat(s.Interior?.Materials ?? new List<MaterialInfo>()).SelectMany(m => m.Layers).Where(l => l.Texture != 0).Select(l => l.Texture).Distinct().ToList();
                var have = new HashSet<ulong>(e.Textures.Select(t => t.Key).Concat(s.Interior?.Textures.Select(t => t.Key) ?? Enumerable.Empty<ulong>()));
                var miss = refTex.Where(k => !have.Contains(k)).ToList();
                s.Checks.Add(C(miss.Count == 0 ? PartStatus.Found : PartStatus.Partial, "Textures",
                    $"{have.Count} in the banks" + (miss.Count > 0 ? $", {miss.Count} shared/not found: {string.Join(", ", miss.Take(8).Select(Key8.ToName))}" : "")));
                s.Checks.Add(C(e.Materials.Count > 0 ? PartStatus.Found : PartStatus.Missing, "Materials", $"{e.Materials.Count} exterior, {s.Interior?.Materials.Count ?? 0} interior"));
            }
            if (s.Interior != null)
            {
                var cock = inames.Where(n => n.StartsWith("COCK", StringComparison.OrdinalIgnoreCase) || n.StartsWith("STEER", StringComparison.OrdinalIgnoreCase) || n.StartsWith("VOLANT", StringComparison.OrdinalIgnoreCase)).ToList();
                s.Checks.Add(C(cock.Count > 0 ? PartStatus.Found : PartStatus.Partial, "Cockpit parts", cock.Count > 0 ? string.Join(", ", cock) : "no COCK_/STEER nodes – driver dummies come from the donor"));
            }

            // Sound
            if (car.SoundBank != null)
            {
                try
                {
                    var sb = Bank.Load(car.SoundBank);
                    bool cfg = sb.Members.Any(m => m.FileName.Equals("CarVSTConfig.xmb", StringComparison.OrdinalIgnoreCase));
                    int wavs = sb.ByExt(".wav").Count();
                    s.Checks.Add(C(cfg && wavs > 0 ? PartStatus.Found : PartStatus.Partial, "Engine sound", $"{Path.GetFileName(car.SoundBank)} – {wavs} samples{(cfg ? ", CarVSTConfig.xmb" : ", config missing")}"));
                }
                catch (Exception ex) { s.Checks.Add(C(PartStatus.Missing, "Engine sound", "unreadable: " + ex.Message)); }
            }
            else s.Checks.Add(C(PartStatus.Missing, "Engine sound", "Sound/Vehicules/<car>_audio.bnk not found"));

            // Gauges: Name raten
            var hi = Tdu1Car.ScanGauges(bnk, "HiRes");
            var lo = Tdu1Car.ScanGauges(bnk, "LowRes");
            s.GaugeHiRes = GuessGauge(hi, car.Name);
            s.GaugeLowRes = s.GaugeHiRes != null ? lo.FirstOrDefault(x => Path.GetFileName(x).Equals(Path.GetFileName(s.GaugeHiRes), StringComparison.OrdinalIgnoreCase)) : null;
            if (s.GaugeHiRes != null)
            {
                bool ini = false;
                try { ini = Bank.Load(s.GaugeHiRes).ByExt(".ini").Any(); } catch { }
                s.Checks.Add(C(ini ? PartStatus.Found : PartStatus.Partial, "HUD gauges", $"{Path.GetFileName(s.GaugeHiRes)}{(ini ? " + hud.ini" : " (no hud.ini)")}{(s.GaugeLowRes != null ? ", LowRes too" : "")} – auto-matched, change in step 3 if wrong"));
            }
            else s.Checks.Add(C(hi.Count > 0 ? PartStatus.Partial : PartStatus.Missing, "HUD gauges", hi.Count > 0 ? $"{hi.Count} gauge banks available – pick one in step 3" : "FrontEnd/HiRes/Gauges not found"));

            int miss2 = s.Checks.Count(c => c.Status == PartStatus.Missing), part = s.Checks.Count(c => c.Status == PartStatus.Partial);
            if (miss2 > 0) log.Warn($"TDU1 scan: {miss2} part(s) missing, {part} partial.");
            else log.Ok($"TDU1 scan complete: {s.Checks.Count(c => c.Status == PartStatus.Found)} parts found, {part} partial.");
            return s;
        }

        static string GuessGauge(List<string> banks, string car)
        {
            if (banks.Count == 0) return null;
            string Norm(string x) => new string(x.ToLowerInvariant().Where(char.IsLetterOrDigit).ToArray());
            string c = Norm(car);
            var exact = banks.FirstOrDefault(b => Norm(Path.GetFileNameWithoutExtension(b)) == c);
            if (exact != null) return exact;
            var tokens = car.Split('_', '-', ' ').Where(t => t.Length >= 3).Select(t => t.ToLowerInvariant()).ToList();
            return banks.Select(b => (b, score: tokens.Count(t => Path.GetFileNameWithoutExtension(b).ToLowerInvariant().Contains(t))))
                        .Where(x => x.score > 0).OrderByDescending(x => x.score).Select(x => x.b).FirstOrDefault();
        }

        public static Tdu2Scan ScanTdu2(Tdu2Donor donor, Logger log)
        {
            var s = new Tdu2Scan { Donor = donor };
            log.Info($"Scanning TDU2 donor '{donor.Name}'");
            try { s.Data = new CarConverter(log, new ProgressTracker()).LoadDonor(donor, log); }
            catch (Exception ex) { log.Error($"Donor cannot be loaded: {ex.Message}"); }
            var d = s.Data;
            s.Checks.Add(C(d != null ? PartStatus.Found : PartStatus.Missing, "Body bank (vehicules/high)", d != null ? $"{Path.GetFileName(donor.HighBank)} – {d.High.Members.Count} files, model {d.Geo?.Stem}" : "unreadable"));
            s.Checks.Add(C(donor.InteriorBank != null ? PartStatus.Found : PartStatus.Missing, "Interior bank (vehicules/interiors)", donor.InteriorBank != null ? Path.GetFileName(donor.InteriorBank) : "not found – interior cannot be replaced"));
            s.Checks.Add(C(donor.MedBank != null ? PartStatus.Found : PartStatus.Partial, "Medium LOD (vehicules/med)", donor.MedBank != null ? Path.GetFileName(donor.MedBank) : "not found – far model stays the donor's"));
            s.Checks.Add(C(donor.SoundBank != null ? PartStatus.Found : PartStatus.Missing, "Sound bank (sound/vehicles)", donor.SoundBank != null ? Path.GetFileName(donor.SoundBank) : "not found"));
            foreach (var res in new[] { "hires", "medres", "lowres" })
                s.Checks.Add(C(donor.GaugeBanks.ContainsKey(res) ? PartStatus.Found : PartStatus.Partial, $"Gauges ({res})", donor.GaugeBanks.TryGetValue(res, out var g) ? Path.GetFileName(g) : "not found"));
            if (d != null)
            {
                var t = d.Mapper.Templates;
                PartCheck T(string title, MatCategory cat) {
                    var hit = t.Where(x => MaterialMapper.Categorize(x) == cat).ToList();
                    return C(hit.Count > 0 ? PartStatus.Found : PartStatus.Partial, title, hit.Count > 0 ? string.Join(", ", hit.Take(6).Select(x => x.DisplayName)) : "none – a generic template is used");
                }
                s.Checks.Add(C(t.Count > 0 ? PartStatus.Found : PartStatus.Missing, "Material templates", $"{t.Count} ({t.Count(x => x.Signature != null)} with a known vertex layout)"));
                s.Checks.Add(T("Paint template", MatCategory.Paint));
                s.Checks.Add(T("Glass template", MatCategory.Glass));
                s.Checks.Add(T("Light template", MatCategory.Light));
                bool bb = t.Any(x => x.Signature?.Billboard == true);
                s.Checks.Add(C(bb ? PartStatus.Found : PartStatus.Partial, "Flare template (billboard)", bb ? string.Join(", ", t.Where(x => x.Signature?.Billboard == true).Take(4).Select(x => x.DisplayName)) : "none – flares become static quads"));
                s.Checks.Add(T("Interior template", MatCategory.Interior));
                bool color = d.High.ByExt(".2dm").Any(m => m.Stem.EndsWith("_color", StringComparison.OrdinalIgnoreCase));
                s.Checks.Add(C(color ? PartStatus.Found : PartStatus.Info, "Paint choices (_color.2dm)", color ? "kept – dealer colours work on PAINT" : "fixed-colour donor"));
                bool dhk = d.High.ByExt(".dhk").Any();
                s.Checks.Add(C(dhk ? PartStatus.Found : PartStatus.Partial, "Collision (.dhk)", dhk ? "kept from the donor" : "not in the bank"));
                bool torque = d.High.ByExt(".xmb").Any() || d.High.ByExt(".btrq").Any();
                s.Checks.Add(C(torque ? PartStatus.Found : PartStatus.Info, "Engine curves", torque ? "kept from the donor (physics = donor)" : "from the database"));
                int dummies = d.SceneNodes.Count(n => !n.HasObject);
                s.Checks.Add(C(PartStatus.Info, "Donor dummies", $"{dummies} pivots (exhaust, seat, hands …) available for missing TDU1 nodes"));
            }
            int miss = s.Checks.Count(c => c.Status == PartStatus.Missing);
            if (miss > 0) log.Warn($"TDU2 scan: {miss} part(s) missing.");
            else log.Ok($"TDU2 donor scan complete.");
            return s;
        }
    }
}
