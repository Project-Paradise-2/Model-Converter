using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text;
using System.Threading;
using Tdu1ToTdu2.Core.Formats;
using Tdu1ToTdu2.Core.IO;
using Tdu1ToTdu2.Core.Model;
using Tdu1ToTdu2.Core.Tdu1;
using Tdu1ToTdu2.Core.Tdu2;

namespace Tdu1ToTdu2.Core.Convert
{
    public enum SoundMode { DonorCurvesTdu1Samples, Tdu1Config }

    public sealed class ConvertOptions
    {
        public string Tdu1Bnk, Tdu2Bnk, OutputRoot;
        public Tdu1Car Car;
        public Tdu2Donor Donor;
        public bool Interior = true, Med = true, Sound = true, Gauges = true;
        public SoundMode SoundMode = SoundMode.DonorCurvesTdu1Samples;
        public string Tdu1GaugeHiRes, Tdu1GaugeLowRes;
        public bool UniqueTextureNames = true;
        public bool AddDonorDummies = true;
        public bool CopyRenderState = true;
        public bool CopyColors = true;
        public bool EncodeAdpcm = true;
        /// <summary>D3DCOLOR für Meshes ohne Vertexfarbe (B,G,R,A im Speicher). Standard: weiß.</summary>
        public uint DefaultVertexColor = 0xFFFFFFFFu;
        public readonly Dictionary<ulong, ulong> MaterialOverrides = new Dictionary<ulong, ulong>();
    }

    public sealed class ConversionResult
    {
        public bool Success;
        public readonly List<string> WrittenFiles = new List<string>();
        public string ReportPath;
    }

    /// <summary>Material-Zuordnung (für die Oberfläche und das Protokoll).</summary>
    public sealed class MaterialAssignment
    {
        public string Model;            // exterior / interior
        public MaterialInfo Source;
        public Tdu2Material Template;
        public string Reason;
        public MatCategory Category;
        public bool Billboard;
        public string Tdu1Name => Source.DisplayName;
        public string TemplateName => Template?.DisplayName ?? "(none)";
        public string Layers => string.Join(" ", Source.Layers.Where(l => l.Type != 0).Select(l => l.TypeName));
    }

    public sealed class CarConverter
    {
        readonly Logger log;
        readonly ProgressTracker prog;
        CancellationToken ct;

        public CarConverter(Logger log, ProgressTracker prog) { this.log = log; this.prog = prog; }

        void Check() => ct.ThrowIfCancellationRequested();

        // =================================================================== Spender

        public sealed class DonorData
        {
            public Tdu2Donor Donor;
            public Bank High, Interior, Med, Sound;
            public readonly Dictionary<string, Bank> Gauges = new Dictionary<string, Bank>(StringComparer.OrdinalIgnoreCase);
            public BankMember Geo, Scene, Mat, IGeo, IScene, IMat, MGeo, MScene, MMat;
            public List<Tdu2Read.Tdu2Node> SceneNodes = new List<Tdu2Read.Tdu2Node>(), ISceneNodes = new List<Tdu2Read.Tdu2Node>();
            public Tdu2Conventions Conv = new Tdu2Conventions();
            public MaterialMapper Mapper = new MaterialMapper();
            public HashSet<ulong> HighTextureKeys = new HashSet<ulong>(), InteriorTextureKeys = new HashSet<ulong>();
        }

        static BankMember MainOf(Bank b, string ext, Func<string, bool> stemOk)
        {
            if (b == null) return null;
            return b.ByExt(ext).Where(m => stemOk(m.Stem)).OrderByDescending(m => m.Data.Length).FirstOrDefault();
        }

        static bool IsColorLib(string stem) => stem.EndsWith("_color", StringComparison.OrdinalIgnoreCase);

        public DonorData LoadDonor(Tdu2Donor d, Logger lg)
        {
            var dd = new DonorData { Donor = d };
            lg.Info($"Donor: loading TDU2 bank {Path.GetFileName(d.HighBank)}");
            dd.High = Bank.Load(d.HighBank);
            lg.Detail($"Donor high bank: {dd.High.Members.Count} members.");
            dd.Geo = MainOf(dd.High, ".3dg", s => true);
            dd.Scene = MainOf(dd.High, ".3dd", s => dd.Geo == null || string.Equals(s, dd.Geo.Stem, StringComparison.OrdinalIgnoreCase)) ?? MainOf(dd.High, ".3dd", s => true);
            dd.Mat = MainOf(dd.High, ".2dm", s => !IsColorLib(s));
            if (dd.Geo == null || dd.Scene == null || dd.Mat == null) throw new InvalidDataException("Donor high bank has no .3dg/.3dd/.2dm model.");
            lg.Detail($"Donor model: {dd.Geo.FileName}, {dd.Scene.FileName}, {dd.Mat.FileName}");

            if (d.InteriorBank != null)
            {
                lg.Info($"Donor: loading interior bank {Path.GetFileName(d.InteriorBank)}");
                dd.Interior = Bank.Load(d.InteriorBank);
                dd.IGeo = MainOf(dd.Interior, ".3dg", s => true);
                dd.IScene = MainOf(dd.Interior, ".3dd", s => dd.IGeo == null || string.Equals(s, dd.IGeo.Stem, StringComparison.OrdinalIgnoreCase)) ?? MainOf(dd.Interior, ".3dd", s => true);
                dd.IMat = MainOf(dd.Interior, ".2dm", s => !IsColorLib(s));
            }
            else lg.Warn("Donor has no interior bank (vehicules/interiors/<car>_i.bnk) – interior will not be converted.");
            if (d.MedBank != null)
            {
                dd.Med = Bank.Load(d.MedBank);
                dd.MGeo = MainOf(dd.Med, ".3dg", s => true);
                dd.MScene = MainOf(dd.Med, ".3dd", s => true);
                dd.MMat = MainOf(dd.Med, ".2dm", s => !IsColorLib(s));
            }
            if (d.SoundBank != null) { lg.Info($"Donor: loading sound bank {Path.GetFileName(d.SoundBank)}"); dd.Sound = Bank.Load(d.SoundBank); }
            foreach (var kv in d.GaugeBanks) { lg.Detail($"Donor gauges ({kv.Key}): {Path.GetFileName(kv.Value)}"); dd.Gauges[kv.Key] = Bank.Load(kv.Value); }

            // Konventionen lernen
            var gf = EdenFile.Parse(dd.Geo.Data);
            var sf = EdenFile.Parse(dd.Scene.Data);
            var mf = EdenFile.Parse(dd.Mat.Data);
            if (gf.Version != 3) lg.Warn($"Donor geometry version {gf.Version}.{gf.Flags} (expected 3.4) – is this really a TDU2 bank?");
            dd.Conv.Geo = Tdu2Read.SegmentField4(gf);
            dd.Conv.Scene = Tdu2Read.SegmentField4(sf);
            dd.Conv.Mat = Tdu2Read.SegmentField4(mf);
            var tex = dd.High.ByExt(".2db").FirstOrDefault();
            if (tex != null) dd.Conv.Tex = Tdu2Read.SegmentField4(EdenFile.Parse(tex.Data));
            var hiea = sf.Top("HIEA");
            var firstHie = hiea?.ChildrenTagged("HIE.").FirstOrDefault();
            if (firstHie != null) dd.Conv.HieMarker = Bin.U16(sf.Data, firstHie.PayloadOffset + 10);
            foreach (var s in gf.Top("VBA.")?.Children ?? new List<EdenSection>())
            {
                if (s.Tag != "DXVB" || gf.Data[s.PayloadOffset + 4 + 14] != 0) continue; // ohne Knochen
                dd.Conv.VbFlagTemplate = new byte[28];
                Buffer.BlockCopy(gf.Data, s.PayloadOffset + 4, dd.Conv.VbFlagTemplate, 0, 28);
                break;
            }

            // Vorlagen + ihre Vertex-Signaturen
            void Templates(BankMember mat, BankMember geo, BankMember scene, List<Tdu2Read.Tdu2Node> nodesOut)
            {
                if (mat == null) return;
                var list = Tdu2Read.ReadMaterials(EdenFile.Parse(mat.Data), mat.FileName);
                if (geo != null && scene != null)
                {
                    var layout = Tdu2Read.ReadGeometryLayout(EdenFile.Parse(geo.Data));
                    var nodes = Tdu2Read.ReadScene(EdenFile.Parse(scene.Data));
                    nodesOut?.AddRange(nodes);
                    var byKey = list.GroupBy(x => x.Key).ToDictionary(x => x.Key, x => x.First());
                    foreach (var n in nodes)
                    {
                        if (n.Bank == null) continue;
                        foreach (var obj in n.LodObjects)
                        {
                            if (!layout.TryGetValue(obj, out var prims)) continue;
                            foreach (var pr in prims)
                            {
                                if (pr.MaterialSlot >= n.Bank.Count || pr.Signature == null) continue;
                                if (!byKey.TryGetValue(n.Bank[pr.MaterialSlot], out var t)) continue;
                                t.Signature ??= pr.Signature;
                                dd.Mapper.Usage[t] = (dd.Mapper.Usage.TryGetValue(t, out int u) ? u : 0) + 1;
                            }
                        }
                    }
                }
                dd.Mapper.AddTemplates(list);
                lg.Detail($"Donor templates from {mat.FileName}: {list.Count} materials ({list.Count(x => x.Signature != null)} with a known vertex layout).");
            }
            Templates(dd.Mat, dd.Geo, dd.Scene, dd.SceneNodes);
            Templates(dd.IMat, dd.IGeo, dd.IScene, dd.ISceneNodes);

            foreach (var m in dd.High.ByExt(".2db")) if (m.Data.Length >= 40) dd.HighTextureKeys.Add(Bin.U64(m.Data, 32));
            if (dd.Interior != null) foreach (var m in dd.Interior.ByExt(".2db")) if (m.Data.Length >= 40) dd.InteriorTextureKeys.Add(Bin.U64(m.Data, 32));
            lg.Ok($"Donor '{d.Name}' loaded: {dd.Mapper.Templates.Count} material templates.");
            return dd;
        }

        // =================================================================== Material-Zuordnung

        public List<MaterialAssignment> AssignMaterials(ModelSet model, string label, bool interior, DonorData dd)
        {
            var res = new List<MaterialAssignment>();
            if (model == null) return res;
            // Materialien, die von FA_-Gruppen (Flares) benutzt werden
            var billboardMats = new HashSet<ulong>();
            foreach (var (g, bank) in GroupBanks(model))
                if (g.Name.StartsWith("FA_", StringComparison.OrdinalIgnoreCase))
                    foreach (var p in g.Primitives)
                        if (p.MaterialSlot < bank.Count) billboardMats.Add(bank[p.MaterialSlot]);

            // fehlende Materialien (in Banken referenziert, aber nicht definiert) als Stub anlegen
            foreach (var bank in model.Scene.MaterialBanks)
                foreach (var k in bank)
                    if (k != 0 && model.FindMaterial(k) == null)
                    {
                        log.Warn($"{label}: material {Key8.ToName(k)} is referenced but not defined in the TDU1 .2dm – created from a template.");
                        model.Materials.Add(new MaterialInfo { Key = k, Name = Key8.IsReadable(k) ? Key8.ToName(k) : null, RenderState = new byte[] { 1, 1, 0, 2, 0, 0, 0, 0, 2, 1, 6, 0 } });
                    }

            bool hasBillboardTemplates = dd.Mapper.Templates.Any(t => t.Signature?.Billboard == true);
            foreach (var m in model.Materials)
            {
                bool bb = billboardMats.Contains(m.Key) && hasBillboardTemplates;
                var t = dd.Mapper.Choose(m, interior, bb, out string why);
                var a = new MaterialAssignment { Model = label, Source = m, Template = t, Reason = why, Category = MaterialMapper.Categorize(m), Billboard = bb && t?.Signature?.Billboard == true };
                res.Add(a);
            }
            return res;
        }

        /// <summary>Gruppe -> Materialbank der ersten Instanz, die sie zeichnet.</summary>
        static List<(Group g, List<ulong> bank)> GroupBanks(ModelSet model)
        {
            var r = new List<(Group, List<ulong>)>();
            var byObj = new Dictionary<ulong, List<ulong>>();
            foreach (var ins in model.Scene.Instances)
            {
                if (ins.MaterialBank < 0) continue;
                foreach (var l in ins.Lods)
                    if (!byObj.ContainsKey(l.ObjectKey)) byObj[l.ObjectKey] = model.Scene.MaterialBanks[ins.MaterialBank];
            }
            foreach (var g in model.Groups) if (byObj.TryGetValue(g.Key, out var b)) r.Add((g, b));
            return r;
        }

        // =================================================================== Hauptablauf

        public ConversionResult Run(ConvertOptions o, ModelSet ext, ModelSet inter, DonorData dd, CancellationToken token)
        {
            ct = token;
            var result = new ConversionResult();
            prog.Plan(new (string, double)[]
            {
                ("Loading TDU1 exterior", 10), ("Loading TDU1 interior", 5), ("Loading TDU2 donor", 10),
                ("Assigning materials", 3), ("Converting textures", 15), ("Writing exterior model", 20),
                ("Writing interior model", 10), ("Writing medium LOD", 5), ("Converting sounds", 10),
                ("Converting gauges", 5), ("Writing banks", 5), ("Verifying output", 5),
            });
            log.ResetCounters();
            log.Info($"=== Conversion started: TDU1 '{o.Car?.Name}' -> TDU2 donor slot '{o.Donor?.Name}' ===");
            try
            {
                if (o.Car == null || o.Donor == null) throw new InvalidOperationException("Select a TDU1 car and a TDU2 donor first.");
                // 1 Außenmodell
                prog.Begin(0);
                Bank tdu1Ext = Bank.Load(o.Car.ExteriorBank);
                if (ext == null) { ext = ModelLoader.LoadTdu1(tdu1Ext, o.Car.Name, log, "TDU1 exterior"); ModelLoader.AddSharedTextures(ext, o.Tdu1Bnk, log, "TDU1 exterior"); }
                if (ext == null) throw new InvalidDataException("TDU1 exterior model could not be loaded.");
                Check();
                // 2 Innenraum
                prog.Begin(1);
                Bank tdu1Int = null;
                if (o.Interior && o.Car.InteriorBank != null)
                {
                    tdu1Int = Bank.Load(o.Car.InteriorBank);
                    if (inter == null) { inter = ModelLoader.LoadTdu1(tdu1Int, o.Car.Name + "_I", log, "TDU1 interior"); ModelLoader.AddSharedTextures(inter, o.Tdu1Bnk, log, "TDU1 interior"); }
                }
                else if (o.Interior) log.Warn("TDU1 car has no interior bank (<car>_I.bnk) – interior skipped.");
                Check();
                // 3 Spender
                prog.Begin(2);
                if (dd == null || dd.Donor != o.Donor) dd = LoadDonor(o.Donor, log);
                foreach (var kv in o.MaterialOverrides)
                {
                    var t = dd.Mapper.Templates.FirstOrDefault(x => x.Key == kv.Value);
                    if (t != null) dd.Mapper.Overrides[kv.Key] = t;
                }
                Check();
                // 4 Materialien
                prog.Begin(3);
                var extAssign = AssignMaterials(ext, "exterior", false, dd);
                var intAssign = inter != null && dd.IMat != null ? AssignMaterials(inter, "interior", true, dd) : new List<MaterialAssignment>();
                foreach (var a in extAssign.Concat(intAssign))
                {
                    if (a.Template == null) log.Error($"{a.Model}: no template for material {a.Tdu1Name}.");
                    else log.Detail($"{a.Model}: material {a.Tdu1Name,-16} -> template {a.TemplateName,-16} ({a.Reason})");
                }
                Check();

                string outBnk = PathUtil.SubOrCreate(o.OutputRoot, "Euro", "Bnk");
                var report = new StringBuilder();
                report.AppendLine($"TDU1 -> TDU2 conversion report");
                report.AppendLine($"TDU1 car : {o.Car.Name}");
                report.AppendLine($"TDU2 slot: {o.Donor.Name}");
                report.AppendLine($"Date     : {DateTime.Now:yyyy-MM-dd HH:mm}");
                report.AppendLine();

                // 5 Texturen
                prog.Begin(4);
                var texMap = new Dictionary<ulong, ulong>();
                var extTex = ConvertTextures(ext, o, dd, texMap, report, "exterior");
                var intTex = inter != null ? ConvertTextures(inter, o, dd, texMap, report, "interior") : new List<(string, byte[], ulong)>();
                Check();

                // 6 Außen
                prog.Begin(5);
                var outHigh = BuildModelBank(dd.High, dd.Geo, dd.Scene, dd.Mat, dd.HighTextureKeys, ext, extAssign, extTex, texMap, o, dd, dd.SceneNodes, "exterior");
                Check();
                // 7 Innen
                prog.Begin(6);
                Bank outInt = null;
                if (inter != null && dd.Interior != null && dd.IGeo != null && dd.IScene != null && dd.IMat != null)
                    outInt = BuildModelBank(dd.Interior, dd.IGeo, dd.IScene, dd.IMat, dd.InteriorTextureKeys, inter, intAssign, intTex, texMap, o, dd, dd.ISceneNodes, "interior");
                Check();
                // 8 Mittlere LOD
                prog.Begin(7);
                Bank outMed = null;
                if (o.Med && dd.Med != null && dd.MGeo != null && dd.MScene != null && dd.MMat != null)
                {
                    log.Info("Medium LOD: using the full converted exterior model for the _med bank.");
                    var medTexKeys = new HashSet<ulong>(dd.Med.ByExt(".2db").Where(m => m.Data.Length >= 40).Select(m => Bin.U64(m.Data, 32)));
                    outMed = BuildModelBank(dd.Med, dd.MGeo, dd.MScene, dd.MMat, medTexKeys, ext, extAssign, extTex, texMap, o, dd, null, "medium LOD");
                }
                else if (o.Med) log.Warn("Donor has no _med bank – medium LOD skipped (the game will keep the donor's far model).");
                Check();
                // 9 Sound
                prog.Begin(8);
                Bank outSound = null;
                if (o.Sound)
                {
                    if (o.Car.SoundBank == null) log.Warn("TDU1 car has no Sound/Vehicules/<car>_audio.bnk – sound skipped.");
                    else if (dd.Sound == null) log.Warn("Donor has no sound/vehicles/<car>_high.bnk – sound skipped.");
                    else outSound = new SoundConverter(log).Convert(Bank.Load(o.Car.SoundBank), dd.Sound, o.SoundMode, o.EncodeAdpcm, report, p => prog.Sub(p));
                }
                Check();
                // 10 Gauges
                prog.Begin(9);
                var outGauges = new Dictionary<string, Bank>();
                if (o.Gauges)
                {
                    if (o.Tdu1GaugeHiRes == null) log.Warn("No TDU1 gauge bank selected – gauges skipped.");
                    else if (dd.Gauges.Count == 0) log.Warn("Donor has no frontend/<res>/gauges/<car>.bnk – gauges skipped.");
                    else
                    {
                        var gc = new GaugeConverter(log);
                        var hi = Bank.Load(o.Tdu1GaugeHiRes);
                        var lo = o.Tdu1GaugeLowRes != null && File.Exists(o.Tdu1GaugeLowRes) ? Bank.Load(o.Tdu1GaugeLowRes) : hi;
                        foreach (var kv in dd.Gauges)
                        {
                            var src = kv.Key.Equals("lowres", StringComparison.OrdinalIgnoreCase) ? lo : hi;
                            var gb = gc.Convert(src, kv.Value, dd.Conv, kv.Key, report);
                            if (gb != null) outGauges[kv.Key] = gb;
                        }
                    }
                }
                Check();
                // 11 Schreiben
                prog.Begin(10);
                void Save(Bank b, string sourcePath, string rel)
                {
                    if (b == null) return;
                    string target = Path.Combine(outBnk, rel);
                    Directory.CreateDirectory(Path.GetDirectoryName(target));
                    var bytes = b.Write();
                    File.WriteAllBytes(target, bytes);
                    result.WrittenFiles.Add(target);
                    log.Ok($"Written {rel} ({bytes.Length / 1024} KB, {b.Members.Count} members)");
                }
                string Rel(string full) => RelativeToBnk(full, o.Tdu2Bnk);
                Save(outHigh, dd.Donor.HighBank, Rel(dd.Donor.HighBank));
                if (outInt != null) Save(outInt, dd.Donor.InteriorBank, Rel(dd.Donor.InteriorBank));
                if (outMed != null) Save(outMed, dd.Donor.MedBank, Rel(dd.Donor.MedBank));
                if (outSound != null) Save(outSound, dd.Donor.SoundBank, Rel(dd.Donor.SoundBank));
                foreach (var kv in outGauges) Save(kv.Value, dd.Donor.GaugeBanks[kv.Key], Rel(dd.Donor.GaugeBanks[kv.Key]));
                Check();
                // 12 Prüfen
                prog.Begin(11);
                var verifier = new Verifier(log);
                foreach (var f in result.WrittenFiles) verifier.VerifyBank(f);

                report.AppendLine();
                report.AppendLine("Material assignment:");
                foreach (var a in extAssign.Concat(intAssign))
                    report.AppendLine($"  [{a.Model}] {a.Tdu1Name,-20} -> {a.TemplateName,-20} {a.Reason}");
                report.AppendLine();
                report.AppendLine($"Warnings: {log.Warnings}, errors: {log.Errors}");
                report.AppendLine();
                report.AppendLine("Install: copy the 'Euro' folder of this output over the TDU2 install folder (back up the originals).");
                report.AppendLine("The car replaces the donor in the game (dealer, physics, collision and database entry stay the donor's).");
                result.ReportPath = Path.Combine(o.OutputRoot, $"report_{o.Car.Name}_to_{o.Donor.Name}.txt");
                File.WriteAllText(result.ReportPath, report.ToString() + Environment.NewLine + "---- log ----" + Environment.NewLine + log.Dump());
                prog.Finish();
                result.Success = log.Errors == 0;
                if (result.Success) log.Ok($"=== Conversion finished: {result.WrittenFiles.Count} bank(s), {log.Warnings} warning(s). Report: {result.ReportPath} ===");
                else log.Error($"=== Conversion finished with {log.Errors} error(s) and {log.Warnings} warning(s). See the report: {result.ReportPath} ===");
            }
            catch (OperationCanceledException)
            {
                log.Warn("Conversion cancelled by the user.");
            }
            catch (Exception ex)
            {
                log.Error($"Conversion failed: {ex.Message}");
                log.Detail(ex.ToString());
            }
            return result;
        }

        static string RelativeToBnk(string full, string bnk)
        {
            var f = Path.GetFullPath(full);
            var b = Path.GetFullPath(bnk).TrimEnd('\\', '/') + Path.DirectorySeparatorChar;
            return f.StartsWith(b, StringComparison.OrdinalIgnoreCase) ? f.Substring(b.Length) : Path.GetFileName(f);
        }

        // =================================================================== Texturen

        List<(string name, byte[] data, ulong key)> ConvertTextures(ModelSet model, ConvertOptions o, DonorData dd,
                                                                  Dictionary<ulong, ulong> texMap, StringBuilder report, string label)
        {
            var list = new List<(string, byte[], ulong)>();
            int i = 0;
            foreach (var t in model.Textures)
            {
                Check();
                prog.Sub(++i / (double)Math.Max(1, model.Textures.Count));
                string name = t.Name;
                ulong key = t.Key;
                if (o.UniqueTextureNames)
                {
                    uint h = Crc.Bank(Bin.Latin1Bytes((o.Car.Name + "/" + t.Name).ToUpperInvariant()), 0, (o.Car.Name + "/" + t.Name).Length);
                    name = "T" + (h & 0x0FFFFFFF).ToString("X7");
                    key = Key8.FromName(name);
                }
                if (!texMap.ContainsKey(t.Key)) texMap[t.Key] = key;
                else { key = texMap[t.Key]; }
                var copy = new TextureInfo { Key = key, Name = name, Width = t.Width, Height = t.Height, Faces = t.Faces, Mips = t.Mips, Format = t.Format, Pixels = t.Pixels };
                if (t.Faces != 1 && t.Faces != 6) { log.Warn($"{label}: texture {t.Name} has {t.Faces} slices (array) – only the first is kept."); copy.Faces = 1; copy.Pixels = t.Pixels.Take(t.ChainSize(t.Mips)).ToArray(); }
                var bytes = Tdu2Write.Texture(copy, dd.Conv);
                if (list.Any(x => x.Item3 == key)) continue;
                list.Add((name, bytes, key));
                log.Detail($"{label}: texture {t.Name} ({t.Width}x{t.Height} {t.Format}{(t.IsCube ? " cube" : "")}, {t.Mips} mips) -> {name}.2db");
                report.AppendLine($"texture [{label}] {t.Name,-24} -> {name}.2db  {t.Width}x{t.Height} {t.Format}");
            }
            log.Info($"{label}: {list.Count} textures converted.");
            return list;
        }

        // =================================================================== Modellbank

        Bank BuildModelBank(Bank donorBank, BankMember dGeo, BankMember dScene, BankMember dMat, HashSet<ulong> donorTexKeys,
                            ModelSet model, List<MaterialAssignment> assign, List<(string name, byte[] data, ulong key)> textures,
                            Dictionary<ulong, ulong> texMap, ConvertOptions o, DonorData dd, List<Tdu2Read.Tdu2Node> donorNodes, string label)
        {
            log.Info($"{label}: building TDU2 model ({model.Groups.Count} groups).");
            var byKey = assign.Where(a => a.Template != null).GroupBy(a => a.Source.Key).ToDictionary(g => g.Key, g => g.First());
            var neededDonorTextures = new HashSet<ulong>();
            ulong MapTex(ulong k) => k != 0 && texMap.TryGetValue(k, out var nk) ? nk : k;

            // --- Materialien
            var mats = new List<(ulong, byte[])>();
            foreach (var a in assign)
            {
                if (a.Template == null) continue;
                var layers = MaterialMapper.MapLayers(a.Source, a.Template, MapTex, out var unused);
                foreach (var l in layers)
                    if (l.KeptTemplateTexture)
                    {
                        if (donorTexKeys.Contains(l.Texture)) neededDonorTextures.Add(l.Texture);
                        log.Detail($"{label}: {a.Tdu1Name}: slot {Key8.ToName(l.Type)} keeps the donor texture {Key8.ToName(l.Texture)}.");
                    }
                foreach (var l in layers)
                    if (l.FromTdu1 && !textures.Any(t => t.key == l.Texture) && !texMap.ContainsValue(l.Texture))
                        log.Warn($"{label}: {a.Tdu1Name}: texture {Key8.ToName(l.Texture)} is not inside the TDU1 car bank (shared TDU1 texture?) – it must exist in TDU2 or the slot stays empty.");
                if (unused.Count > 0) log.Detail($"{label}: {a.Tdu1Name}: TDU1 layers without a slot in the template: {string.Join(", ", unused)}");
                mats.Add((a.Source.Key, MaterialMapper.BuildPayload(a.Source, a.Template, layers, o.CopyRenderState, o.CopyColors)));
            }
            byte[] matBytes = Tdu2Write.Materials(mats, dd.Conv);

            // --- Szene (+ Spender-Dummies)
            var scene = CloneScene(model.Scene);
            FixMaterialBanks(scene, model, label);
            AddTyreDummies(scene, label);
            if (o.AddDonorDummies && donorNodes != null) AddDonorDummies(scene, donorNodes, label);
            // Objekte: neu berechnen (Primitivzahl nach Aufteilung kann sich ändern -> nach der Geometrie)

            // --- Geometrie
            var gb = GroupBanks(model).ToDictionary(x => x.g, x => x.bank);
            int badSlots = 0;
            VertexSignature SigOf(Group g, Primitive p)
            {
                if (!gb.TryGetValue(g, out var bank) || bank.Count == 0) return Default(p);
                int slot = p.MaterialSlot;
                if (slot >= bank.Count) { badSlots++; slot = bank.Count - 1; }
                if (!byKey.TryGetValue(bank[slot], out var a) || a.Template?.Signature == null) return Default(p);
                var s = a.Template.Signature;
                if (s.Billboard && !a.Billboard) s = new VertexSignature { UvCount = s.UvCount, Normal = true, Color = s.Color, Tangent = s.Tangent, Binormal = s.Binormal };
                if (s.Billboard && p.BillboardCorners == null) MakeBillboard(p, g.Name);
                if (p.UVs.Count > s.UvCount) log.Detail($"{label}: {g.Name}: TDU1 has {p.UVs.Count} UV sets, template uses {s.UvCount}.");
                return s;
            }
            VertexSignature Default(Primitive p) => new VertexSignature { UvCount = Math.Max(1, Math.Min(4, p.UVs.Count)) };

            byte[] geoBytes = Tdu2Write.Geometry(model.Groups, SigOf, o.DefaultVertexColor, dd.Conv, log, f => prog.Sub(f * 0.8));
            if (badSlots > 0) log.Warn($"{label}: {badSlots} primitive(s) use a material slot outside their first instance's bank (bank padded).");

            // Objekte aus der geschriebenen Geometrie (Primitivzahl, Bounding-Sphere)
            var gfile = EdenFile.Parse(geoBytes);
            var primCount = new Dictionary<ulong, int>();
            var geoa = gfile.Top("GEOA");
            foreach (var (key, target, _) in gfile.ReadHash(geoa.Child("HASH")))
                primCount[key] = gfile.At(target)?.ChildrenTagged("PRIM").Count() ?? 0;
            var objects = new List<SceneObject>();
            foreach (var g in model.Groups)
            {
                var sph = MeshUtil.BoundingSphere(g.Primitives.SelectMany(p => p.Positions ?? Array.Empty<Vector3>()));
                objects.Add(new SceneObject { Key = g.Key, PrimitiveCount = primCount.TryGetValue(g.Key, out int c) ? c : 0, Sphere = sph });
            }
            byte[] sceneBytes = Tdu2Write.Scene(scene, objects, dd.Conv, log);
            prog.Sub(0.9);

            // --- Bank zusammenstellen
            var outBank = new Bank();
            outBank.CopyLayoutFrom(donorBank);
            string mapsDir = donorBank.ByExt(".2db").GroupBy(m => m.Directory).OrderByDescending(x => x.Count()).Select(x => x.Key).FirstOrDefault()
                             ?? dGeo.Directory + "/maps";
            uint texType = donorBank.ByExt(".2db").Select(m => m.TypeCode).FirstOrDefault();
            if (texType == 0) texType = (dGeo.TypeCode & 0xFFFF0000u) | 3;
            int dropped = 0;
            foreach (var m in donorBank.Members)
            {
                var c = m.Clone();
                if (ReferenceEquals(m, dGeo)) c.Data = geoBytes;
                else if (ReferenceEquals(m, dScene)) c.Data = sceneBytes;
                else if (ReferenceEquals(m, dMat)) c.Data = matBytes;
                else if (m.Extension == ".2db")
                {
                    ulong k = m.Data.Length >= 40 ? Bin.U64(m.Data, 32) : 0;
                    bool keep = neededDonorTextures.Contains(k) || m.Directory != mapsDir;
                    if (!keep) { dropped++; continue; }
                }
                else if (m.Extension == ".3dg" || m.Extension == ".3dd" || (m.Extension == ".2dm" && !IsColorLib(m.Stem)))
                {
                    log.Warn($"{label}: donor member {m.FileName} is a second model file – dropped (only the main model is replaced).");
                    continue;
                }
                outBank.Members.Add(c);
            }
            foreach (var (name, data, key) in textures)
                outBank.Members.Add(new BankMember { Path = mapsDir + "/" + name + ".2db", Data = data, TypeCode = texType });
            log.Ok($"{label}: model written (geometry {geoBytes.Length / 1024} KB, scene {sceneBytes.Length / 1024} KB, {mats.Count} materials, {textures.Count} textures; {dropped} donor textures removed).");
            prog.Sub(1);
            return outBank;
        }

        static Scene CloneScene(Scene s)
        {
            var r = new Scene();
            foreach (var b in s.MaterialBanks) r.MaterialBanks.Add(new List<ulong>(b));
            foreach (var o in s.Objects) r.Objects.Add(o);
            foreach (var i in s.Instances)
            {
                var c = new SceneInstance { Key = i.Key, Matrix = (float[])i.Matrix.Clone(), MaterialBank = i.MaterialBank, Flags = i.Flags };
                c.Lods.AddRange(i.Lods);
                r.Instances.Add(c);
            }
            HierarchyNode Copy(HierarchyNode n, HierarchyNode parent)
            {
                var c = new HierarchyNode { Key = n.Key, Instance = n.Instance, Parent = parent };
                foreach (var ch in n.Children) c.Children.Add(Copy(ch, c));
                return c;
            }
            foreach (var root in s.Roots) r.Roots.Add(Copy(root, null));
            return r;
        }

        /// <summary>
        /// Jede zeichnende Instanz braucht für alle Material-Slots ihrer Primitive einen Eintrag in ihrer Bank.
        /// Leere Bänke (TDU1 zeichnet dann nichts) -> LODs entfernen; zu kurze Bänke -> mit dem letzten Material auffüllen.
        /// </summary>
        void FixMaterialBanks(Scene scene, ModelSet model, string label)
        {
            var groups = model.Groups.GroupBy(g => g.Key).ToDictionary(g => g.Key, g => g.First());
            foreach (var ins in scene.Instances)
            {
                if (ins.Lods.Count == 0) continue;
                int need = 0;
                foreach (var l in ins.Lods)
                    if (groups.TryGetValue(l.ObjectKey, out var g))
                        foreach (var p in g.Primitives) need = Math.Max(need, p.MaterialSlot + 1);
                if (need == 0) continue;
                if (ins.MaterialBank < 0 || ins.MaterialBank >= scene.MaterialBanks.Count || scene.MaterialBanks[ins.MaterialBank].Count == 0)
                {
                    log.Warn($"{label}: instance {ins.Name} draws {string.Join(", ", ins.Lods.Select(l => Key8.ToName(l.ObjectKey)))} without materials (empty bank in TDU1) – it is left out.");
                    ins.Lods.Clear();
                    ins.MaterialBank = -1;
                    continue;
                }
                var bank = scene.MaterialBanks[ins.MaterialBank];
                if (bank.Count < need)
                {
                    log.Warn($"{label}: instance {ins.Name}: material bank has {bank.Count} entries, the geometry uses {need} – padded with {Key8.ToName(bank[bank.Count - 1])}.");
                    while (bank.Count < need) bank.Add(bank[bank.Count - 1]);
                }
            }
        }

        /// <summary>TDU2 braucht D_TIRE_xx (Radrahmen) – TDU1 hat nur D_RIM_xx: an gleicher Stelle anlegen.</summary>
        void AddTyreDummies(Scene scene, string label)
        {
            var added = new List<string>();
            foreach (var c in new[] { "FL", "FR", "RL", "RR" })
            {
                if (scene.FindNode("D_TIRE_" + c) != null) continue;
                var rim = scene.FindNode("D_RIM_" + c);
                if (rim == null) continue;
                var src = scene.Instances[rim.Instance];
                scene.Instances.Add(new SceneInstance { Key = Key8.FromName("D_TIRE_" + c), Matrix = (float[])src.Matrix.Clone() });
                var node = new HierarchyNode { Key = Key8.FromName("D_TIRE_" + c), Instance = scene.Instances.Count - 1, Parent = rim.Parent };
                if (rim.Parent != null) rim.Parent.Children.Add(node); else scene.Roots.Add(node);
                added.Add("D_TIRE_" + c);
            }
            if (added.Count > 0) log.Info($"{label}: tyre frames created from the rim dummies: {string.Join(", ", added)}");
        }

        void AddDonorDummies(Scene scene, List<Tdu2Read.Tdu2Node> donor, string label)
        {
            var have = new HashSet<ulong>(scene.Walk().Select(n => n.Key).Concat(scene.Instances.Select(i => i.Key)));
            var donorByKey = new Dictionary<ulong, Tdu2Read.Tdu2Node>();
            foreach (var n in donor) if (n.Key != 0 && !donorByKey.ContainsKey(n.Key)) donorByKey[n.Key] = n;
            Matrix4x4 DonorWorld(Tdu2Read.Tdu2Node n)
            {
                var m = Model.Scene.ToMatrix(n.Matrix);
                int guard = 0;
                var cur = n;
                while (cur.ParentKey != 0 && donorByKey.TryGetValue(cur.ParentKey, out var p) && guard++ < 64)
                {
                    m = m * Model.Scene.ToMatrix(p.Matrix);
                    cur = p;
                }
                return m;
            }
            var added = new List<string>();
            var fallbackParent = scene.FindNode("D_CAR") ?? scene.Roots.FirstOrDefault();
            static bool IsMovingPart(string name) =>
                new[] { "DOOR", "HOOD", "TRUNK", "BOOT", "CAPOT", "COFFRE", "WIPER", "STEER", "GEAR", "HBK" }
                    .Any(p => name.StartsWith(p, StringComparison.OrdinalIgnoreCase));
            // Wurzel des Spenders (SCENE01) über unsere Wurzeln setzen, damit die Hierarchie SCENE01 > D_CAR > ... stimmt
            var donorRoots = donor.Where(n => n.Key != 0 && n.ParentKey == 0 && !have.Contains(n.Key)).ToList();
            foreach (var r in donorRoots)
            {
                var kids = donor.Where(c => c.ParentKey == r.Key && have.Contains(c.Key)).Select(c => scene.FindNode(c.Key)).Where(c => c != null && c.Parent == null).ToList();
                if (kids.Count == 0) continue;
                scene.Instances.Add(new SceneInstance { Key = r.Key, Matrix = (float[])r.Matrix.Clone() });
                var rn = new HierarchyNode { Key = r.Key, Instance = scene.Instances.Count - 1 };
                Matrix4x4.Invert(Model.Scene.ToMatrix(r.Matrix), out var rinv);
                foreach (var k in kids)
                {
                    // Weltlage des Kindes beibehalten
                    var ki = scene.Instances[k.Instance];
                    ki.Matrix = Model.Scene.FromMatrix(Model.Scene.ToMatrix(ki.Matrix) * rinv);
                    scene.Roots.Remove(k);
                    k.Parent = rn;
                    rn.Children.Add(k);
                }
                scene.Roots.Insert(0, rn);
                have.Add(r.Key);
                added.Add(Key8.ToName(r.Key) + " (root)");
            }
            foreach (var n in donor)
            {
                if (n.Key == 0 || have.Contains(n.Key)) continue;
                if (n.HasObject && !IsMovingPart(Key8.ToName(n.Key))) continue;   // gezeichnete Spender-Teile nicht als Leerknoten
                var parent = n.ParentKey != 0 ? scene.FindNode(n.ParentKey) : null;
                if (parent == null && n.ParentKey != 0) parent = fallbackParent;
                var world = DonorWorld(n);
                Matrix4x4 local = world;
                if (parent != null && Matrix4x4.Invert(scene.World(parent), out var inv)) local = world * inv;
                scene.Instances.Add(new SceneInstance { Key = n.Key, Matrix = Model.Scene.FromMatrix(local) });
                var node = new HierarchyNode { Key = n.Key, Instance = scene.Instances.Count - 1, Parent = parent };
                if (parent != null) parent.Children.Add(node); else scene.Roots.Add(node);
                have.Add(n.Key);
                added.Add(Key8.ToName(n.Key) + (n.HasObject ? "*" : ""));
            }
            if (added.Count > 0)
                log.Info($"{label}: {added.Count} donor node(s) added as empty pivots (* = moving part of the donor, e.g. doors): {string.Join(", ", added)}");
        }

        /// <summary>Lampen-Flare (FA_*): Quads in Billboards mit Mittelpunkt + Eckoffset umwandeln.</summary>
        void MakeBillboard(Primitive p, string group)
        {
            int n = p.VertexCount;
            var corners = new Vector2[n];
            var pos = (Vector3[])p.Positions.Clone();
            for (int q = 0; q + 3 < n; q += 4)
            {
                var c = (pos[q] + pos[q + 1] + pos[q + 2] + pos[q + 3]) / 4f;
                var ax = pos[q + 1] - pos[q];
                bool collapsed = ax.LengthSquared() < 1e-10f && (pos[q + 2] - pos[q]).LengthSquared() < 1e-10f;
                if (collapsed)
                {
                    for (int k = 0; k < 4; k++)
                    {
                        Vector2 off;
                        if (p.Normals != null && Math.Abs(p.Normals[q + k].X) + Math.Abs(p.Normals[q + k].Y) > 0.01f && p.Normals[q + k].Z == 0)
                            off = new Vector2(p.Normals[q + k].X, p.Normals[q + k].Y);
                        else if (p.UVs.Count > 0)
                            off = new Vector2(p.UVs[0][q + k].X * 2 - 1, 1 - p.UVs[0][q + k].Y * 2) * 0.25f;
                        else off = Vector2.Zero;
                        corners[q + k] = off;
                    }
                    continue;
                }
                var nrm = Vector3.Cross(pos[q + 1] - pos[q], pos[q + 2] - pos[q]);
                if (nrm.LengthSquared() < 1e-12f) nrm = Vector3.UnitZ;
                nrm = Vector3.Normalize(nrm);
                var u = Vector3.Normalize(ax.LengthSquared() > 1e-12f ? ax : Vector3.UnitX);
                var v = Vector3.Cross(nrm, u);
                for (int k = 0; k < 4; k++)
                {
                    var d = pos[q + k] - c;
                    corners[q + k] = new Vector2(Vector3.Dot(d, u), Vector3.Dot(d, v));
                    p.Positions[q + k] = c;
                }
            }
            p.BillboardCorners = corners;
            log.Detail($"Flare {group}: {n / 4} quad(s) converted to TDU2 billboards.");
        }
    }
}
