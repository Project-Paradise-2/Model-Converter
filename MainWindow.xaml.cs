using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using Tdu1ToTdu2.Core;
using Tdu1ToTdu2.Core.Convert;
using Tdu1ToTdu2.Core.IO;
using Tdu1ToTdu2.Core.Tdu2;

namespace Tdu1ToTdu2
{
    public sealed class LogLine
    {
        public string Line { get; set; }
        public Brush Brush { get; set; }
        public LogLevel Level;
    }

    public sealed class NamedPath
    {
        public string Name { get; set; }
        public string Path { get; set; }
        public override string ToString() => Name;
    }

    public sealed class AssignmentRow : INotifyPropertyChanged
    {
        public string Model { get; set; }
        public string Tdu1Name { get; set; }
        public string Category { get; set; }
        public string Layers { get; set; }
        public List<Tdu2Material> Templates { get; set; }
        public ulong Key;
        public Tdu2Material Automatic;
        public Action<AssignmentRow> Changed;
        Tdu2Material _sel;
        string _reason;
        public Tdu2Material Selected
        {
            get => _sel;
            set { if (_sel == value) return; _sel = value; Raise(nameof(Selected)); Changed?.Invoke(this); }
        }
        public string Reason { get => _reason; set { _reason = value; Raise(nameof(Reason)); } }
        public event PropertyChangedEventHandler PropertyChanged;
        void Raise(string n) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(n));
    }

    sealed class Settings
    {
        public string Tdu1 { get; set; }
        public string Tdu2 { get; set; }
        public string Out { get; set; }
    }

    public partial class MainWindow : Window
    {
        readonly Logger _log = new Logger();
        readonly ProgressTracker _prog = new ProgressTracker();
        readonly ConcurrentQueue<LogEntry> _pending = new ConcurrentQueue<LogEntry>();
        readonly List<LogLine> _allLines = new List<LogLine>();
        readonly ObservableCollection<LogLine> _visible = new ObservableCollection<LogLine>();
        readonly DispatcherTimer _flush = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(120) };
        ProgressInfo _lastProgress;
        bool _progressDirty;

        List<Tdu1Car> _tdu1Cars = new List<Tdu1Car>();
        List<Tdu2Donor> _donors = new List<Tdu2Donor>();
        string _tdu1Bnk, _tdu2Bnk;
        Tdu1Scan _scan1;
        Tdu2Scan _scan2;
        CancellationTokenSource _cts;
        ConversionResult _lastResult;
        int _scanToken1, _scanToken2;

        static readonly string SettingsFile = System.IO.Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "TDU1toTDU2Converter", "settings.json");

        public MainWindow()
        {
            InitializeComponent();
            LogList.ItemsSource = _visible;

            _log.Added += e => _pending.Enqueue(e);
            _prog.Changed += p => { _lastProgress = p; _progressDirty = true; };
            _flush.Tick += (s, e) => FlushUi();
            _flush.Start();

            NavStep1.Checked += (s, e) => ShowPage(1);
            NavStep2.Checked += (s, e) => ShowPage(2);
            NavStep3.Checked += (s, e) => ShowPage(3);

            Tdu1Browse.Click += (s, e) => { var p = PickFolder("Select the Test Drive Unlimited (TDU1) folder", Tdu1Path.Text); if (p != null) { Tdu1Path.Text = p; ScanTdu1Folder(); } };
            Tdu1Rescan.Click += (s, e) => ScanTdu1Folder();
            Tdu1Filter.TextChanged += (s, e) => FilterTdu1();
            Tdu1List.SelectionChanged += async (s, e) => await SelectTdu1Async(Tdu1List.SelectedItem as Tdu1Car);
            PreviewInterior.Click += (s, e) => UpdatePreview();

            Tdu2Browse.Click += (s, e) => { var p = PickFolder("Select the unpacked TDU2 folder (contains Euro\\Bnk)", Tdu2Path.Text); if (p != null) { Tdu2Path.Text = p; ScanTdu2Folder(); } };
            Tdu2Rescan.Click += (s, e) => ScanTdu2Folder();
            Tdu2Filter.TextChanged += (s, e) => FilterTdu2();
            Tdu2List.SelectionChanged += async (s, e) => await SelectTdu2Async(Tdu2List.SelectedItem as Tdu2Donor);
            ResetAssign.Click += (s, e) => { foreach (AssignmentRow r in AssignList.Items) r.Selected = r.Automatic; };

            OutBrowse.Click += (s, e) => { var p = PickFolder("Save the converted car to …", OutPath.Text); if (p != null) OutPath.Text = p; };
            OutPath.TextChanged += (s, e) => UpdateOutPreview();
            ConvertBtn.Click += async (s, e) => await ConvertAsync();
            CancelBtn.Click += (s, e) => _cts?.Cancel();
            OpenOutBtn.Click += (s, e) => OpenPath(OutPath.Text);
            OpenReportBtn.Click += (s, e) => { if (_lastResult?.ReportPath != null) OpenPath(_lastResult.ReportPath); };

            LogDetails.Click += (s, e) => RebuildVisibleLog();
            LogClear.Click += (s, e) => { _allLines.Clear(); _visible.Clear(); };
            LogCopy.Click += (s, e) => { try { Clipboard.SetText(_log.Dump()); } catch { } };
            LogSave.Click += (s, e) =>
            {
                var d = new SaveFileDialog { Filter = "Text|*.txt", FileName = $"tdu1to2_log_{DateTime.Now:yyyyMMdd_HHmm}.txt" };
                if (d.ShowDialog(this) == true) File.WriteAllText(d.FileName, _log.Dump());
            };

            Loaded += (s, e) =>
            {
                LoadSettings();
                _log.Info("TDU1 → TDU2 Car Converter ready. Step 1: select the TDU1 folder and a car.");
                if (!string.IsNullOrWhiteSpace(Tdu1Path.Text)) ScanTdu1Folder();
                if (!string.IsNullOrWhiteSpace(Tdu2Path.Text)) ScanTdu2Folder();
                UpdateOutPreview();
            };
            Closing += (s, e) => SaveSettings();
        }

        // ================================================================= UI-Hilfen

        void ShowPage(int n)
        {
            if (Page1 == null) return;
            Page1.Visibility = n == 1 ? Visibility.Visible : Visibility.Collapsed;
            Page2.Visibility = n == 2 ? Visibility.Visible : Visibility.Collapsed;
            Page3.Visibility = n == 3 ? Visibility.Visible : Visibility.Collapsed;
            if (n == 3) UpdateOutPreview();
        }

        string PickFolder(string title, string start)
        {
            var d = new OpenFolderDialog { Title = title };
            if (!string.IsNullOrWhiteSpace(start) && Directory.Exists(start)) d.InitialDirectory = start;
            return d.ShowDialog(this) == true ? d.FolderName : null;
        }

        static void OpenPath(string p)
        {
            try { if (!string.IsNullOrWhiteSpace(p) && (Directory.Exists(p) || File.Exists(p))) Process.Start(new ProcessStartInfo(p) { UseShellExecute = true }); }
            catch { }
        }

        Brush BrushFor(LogLevel l) => (Brush)FindResource(l switch
        {
            LogLevel.Error => "LogError",
            LogLevel.Warning => "LogWarn",
            LogLevel.Success => "LogOk",
            LogLevel.Detail => "LogDetail",
            _ => "LogInfo",
        });

        void FlushUi()
        {
            bool added = false;
            while (_pending.TryDequeue(out var e))
            {
                var line = new LogLine { Line = e.ToString(), Brush = BrushFor(e.Level), Level = e.Level };
                _allLines.Add(line);
                if (line.Level != LogLevel.Detail || LogDetails.IsChecked == true) { _visible.Add(line); added = true; }
            }
            if (added && LogAutoScroll.IsChecked == true && _visible.Count > 0) LogList.ScrollIntoView(_visible[_visible.Count - 1]);
            CounterText.Text = $"{_log.Warnings} warning(s) · {_log.Errors} error(s)";
            CounterText.Foreground = _log.Errors > 0 ? BrushFor(LogLevel.Error) : _log.Warnings > 0 ? BrushFor(LogLevel.Warning) : (Brush)FindResource("Text3");

            if (_progressDirty && _lastProgress != null)
            {
                _progressDirty = false;
                var p = _lastProgress;
                Progress.IsIndeterminate = false;
                Progress.Value = p.Fraction;
                StepText.Text = p.StepCount > 0 ? $"Step {p.StepIndex}/{p.StepCount} · {p.Step}" : p.Step;
                string rem = p.Remaining.HasValue ? (p.Fraction >= 1 ? "done" : $"~{Fmt(p.Remaining.Value)} remaining") : "estimating …";
                EtaText.Text = $"{p.Fraction * 100:0}% · elapsed {Fmt(p.Elapsed)} · {rem}";
            }
        }

        static string Fmt(TimeSpan t) => t.TotalHours >= 1 ? t.ToString(@"h\:mm\:ss") : t.ToString(@"m\:ss");

        void RebuildVisibleLog()
        {
            _visible.Clear();
            foreach (var l in _allLines) if (l.Level != LogLevel.Detail || LogDetails.IsChecked == true) _visible.Add(l);
        }

        void Busy(bool busy, string text)
        {
            StatusDot.Fill = (Brush)FindResource(busy ? "Warn" : "Ok");
            StatusText.Text = text;
            if (busy && (_cts == null))
            {
                Progress.IsIndeterminate = true;
                StepText.Text = text;
                EtaText.Text = "";
            }
            else if (!busy && _cts == null)
            {
                Progress.IsIndeterminate = false;
                Progress.Value = 0;
                StepText.Text = text;
            }
        }

        // ================================================================= Einstellungen

        void LoadSettings()
        {
            try
            {
                if (!File.Exists(SettingsFile)) return;
                var s = JsonSerializer.Deserialize<Settings>(File.ReadAllText(SettingsFile));
                Tdu1Path.Text = s?.Tdu1 ?? ""; Tdu2Path.Text = s?.Tdu2 ?? ""; OutPath.Text = s?.Out ?? "";
            }
            catch { }
        }

        void SaveSettings()
        {
            try
            {
                Directory.CreateDirectory(System.IO.Path.GetDirectoryName(SettingsFile));
                File.WriteAllText(SettingsFile, JsonSerializer.Serialize(new Settings { Tdu1 = Tdu1Path.Text, Tdu2 = Tdu2Path.Text, Out = OutPath.Text }));
            }
            catch { }
        }

        // ================================================================= Schritt 1: TDU1

        void ScanTdu1Folder()
        {
            _tdu1Bnk = Tdu1Car.ResolveBnk(Tdu1Path.Text.Trim());
            if (_tdu1Bnk == null)
            {
                _log.Error($"TDU1: '{Tdu1Path.Text}' contains no Euro\\Bnk\\Vehicules folder.");
                _tdu1Cars = new List<Tdu1Car>();
                FilterTdu1();
                return;
            }
            _tdu1Cars = Tdu1Car.Scan(_tdu1Bnk);
            _log.Info($"TDU1: {_tdu1Cars.Count} car banks found in {_tdu1Bnk}.");
            var hi = Tdu1Car.ScanGauges(_tdu1Bnk, "HiRes").Select(x => new NamedPath { Name = System.IO.Path.GetFileNameWithoutExtension(x), Path = x }).ToList();
            var lo = Tdu1Car.ScanGauges(_tdu1Bnk, "LowRes").Select(x => new NamedPath { Name = System.IO.Path.GetFileNameWithoutExtension(x), Path = x }).ToList();
            hi.Insert(0, new NamedPath { Name = "(none)" });
            lo.Insert(0, new NamedPath { Name = "(same as HiRes)" });
            GaugeHi.ItemsSource = hi; GaugeLo.ItemsSource = lo;
            GaugeHi.SelectedIndex = 0; GaugeLo.SelectedIndex = 0;
            _log.Detail($"TDU1: {hi.Count - 1} HiRes and {lo.Count - 1} LowRes gauge banks.");
            FilterTdu1();
        }

        void FilterTdu1()
        {
            string f = Tdu1Filter.Text.Trim();
            Tdu1List.ItemsSource = _tdu1Cars.Where(c => f.Length == 0 || c.Name.IndexOf(f, StringComparison.OrdinalIgnoreCase) >= 0).ToList();
        }

        async Task SelectTdu1Async(Tdu1Car car)
        {
            if (car == null) return;
            int token = ++_scanToken1;
            Busy(true, $"Scanning TDU1 car {car.Name} …");
            Tdu1Checks.ItemsSource = null;
            Preview.Clear("Loading …");
            Tdu1Materials.ItemsSource = null;
            Tdu1Scan scan = null;
            string bnk = _tdu1Bnk;
            try { scan = await Task.Run(() => PartsScanner.ScanTdu1(car, bnk, _log)); }
            catch (Exception ex) { _log.Error($"TDU1 scan failed: {ex.Message}"); }
            if (token != _scanToken1) return;
            Busy(false, "Ready");
            _scan1 = scan;
            if (scan == null) return;
            Tdu1Checks.ItemsSource = scan.Checks;
            int found = scan.Checks.Count(c => c.Status == PartStatus.Found), miss = scan.Checks.Count(c => c.Status == PartStatus.Missing);
            Step1Summary.Text = $"{car.Name} · {found} found, {miss} missing";
            UpdatePreview();
            var rows = new List<string>();
            foreach (var (label, m) in new[] { ("EXT", scan.Exterior), ("INT", scan.Interior) })
            {
                if (m == null) continue;
                foreach (var mat in m.Materials)
                    rows.Add($"{label} MAT {mat.DisplayName,-18} {MaterialMapper.Categorize(mat),-9} {string.Join(" ", mat.Layers.Where(l => l.Type != 0).Select(l => l.TypeName + ":" + l.TextureName))}");
                foreach (var t in m.Textures)
                    rows.Add($"{label} TEX {t.Name,-24} {t.Width}x{t.Height} {t.Format}{(t.IsCube ? " cube" : "")} {t.Mips} mips");
            }
            Tdu1Materials.ItemsSource = rows;
            // Gauges vorwählen
            if (GaugeHi.ItemsSource is List<NamedPath> hi)
                GaugeHi.SelectedItem = hi.FirstOrDefault(x => x.Path != null && string.Equals(x.Path, scan.GaugeHiRes, StringComparison.OrdinalIgnoreCase)) ?? hi[0];
            if (GaugeLo.ItemsSource is List<NamedPath> lo)
                GaugeLo.SelectedItem = lo.FirstOrDefault(x => x.Path != null && string.Equals(x.Path, scan.GaugeLowRes, StringComparison.OrdinalIgnoreCase)) ?? lo[0];
            RebuildAssignments();
        }

        void UpdatePreview()
        {
            if (_scan1?.Exterior == null) { Preview.Clear(_scan1 == null ? "No model loaded" : "Exterior model could not be loaded"); return; }
            try
            {
                Preview.Show(_scan1.Exterior, PreviewInterior.IsChecked == true ? _scan1.Interior : null);
                PreviewInfo.Text = $"{_scan1.Exterior.Textures.Count + (_scan1.Interior?.Textures.Count ?? 0)} textures · {_scan1.Exterior.Materials.Count + (_scan1.Interior?.Materials.Count ?? 0)} materials";
            }
            catch (Exception ex) { _log.Warn($"Preview: {ex.Message}"); Preview.Clear("Preview failed"); }
        }

        // ================================================================= Schritt 2: TDU2

        void ScanTdu2Folder()
        {
            _tdu2Bnk = Tdu2Donor.ResolveBnk(Tdu2Path.Text.Trim());
            if (_tdu2Bnk == null)
            {
                _log.Error($"TDU2: '{Tdu2Path.Text}' contains no Euro\\Bnk\\vehicules folder (unpacked data is required).");
                _donors = new List<Tdu2Donor>();
                FilterTdu2();
                return;
            }
            _donors = Tdu2Donor.Scan(_tdu2Bnk);
            _log.Info($"TDU2: {_donors.Count} cars found in {_tdu2Bnk}\\vehicules\\high.");
            FilterTdu2();
        }

        void FilterTdu2()
        {
            string f = Tdu2Filter.Text.Trim();
            Tdu2List.ItemsSource = _donors.Where(c => f.Length == 0 || c.Name.IndexOf(f, StringComparison.OrdinalIgnoreCase) >= 0).ToList();
        }

        async Task SelectTdu2Async(Tdu2Donor donor)
        {
            if (donor == null) return;
            int token = ++_scanToken2;
            Busy(true, $"Scanning TDU2 donor {donor.Name} …");
            Tdu2Checks.ItemsSource = null;
            AssignList.ItemsSource = null;
            Tdu2Scan scan = null;
            try { scan = await Task.Run(() => PartsScanner.ScanTdu2(donor, _log)); }
            catch (Exception ex) { _log.Error($"TDU2 scan failed: {ex.Message}"); }
            if (token != _scanToken2) return;
            Busy(false, "Ready");
            _scan2 = scan;
            if (scan == null) return;
            Tdu2Checks.ItemsSource = scan.Checks;
            int found = scan.Checks.Count(c => c.Status == PartStatus.Found), miss = scan.Checks.Count(c => c.Status == PartStatus.Missing);
            Step2Summary.Text = $"{donor.Name} · {found} found, {miss} missing";
            RebuildAssignments();
            UpdateOutPreview();
        }

        void RebuildAssignments()
        {
            if (_scan1?.Exterior == null || _scan2?.Data == null) { AssignList.ItemsSource = null; return; }
            var dd = _scan2.Data;
            dd.Mapper.Overrides.Clear();
            var conv = new CarConverter(_log, new ProgressTracker());
            var list = conv.AssignMaterials(_scan1.Exterior, "exterior", false, dd);
            if (_scan1.Interior != null && dd.IMat != null) list.AddRange(conv.AssignMaterials(_scan1.Interior, "interior", true, dd));
            var templates = dd.Mapper.Templates.OrderBy(t => t.DisplayName).ToList();
            var rows = new List<AssignmentRow>();
            foreach (var a in list)
            {
                var row = new AssignmentRow
                {
                    Model = a.Model, Tdu1Name = a.Tdu1Name, Category = a.Category.ToString(), Layers = a.Layers,
                    Templates = templates, Key = a.Source.Key, Automatic = a.Template, Reason = a.Reason,
                };
                row.Selected = a.Template;
                row.Changed = r =>
                {
                    if (r.Selected == null || r.Selected == r.Automatic) { dd.Mapper.Overrides.Remove(r.Key); r.Reason = "automatic"; }
                    else { dd.Mapper.Overrides[r.Key] = r.Selected; r.Reason = "manual"; }
                };
                rows.Add(row);
            }
            AssignList.ItemsSource = rows;
            int none = list.Count(a => a.Template == null);
            if (none > 0) _log.Warn($"{none} TDU1 material(s) have no template.");
            _log.Info($"Material assignment: {list.Count} TDU1 materials mapped to donor templates (change them in step 2 if needed).");
        }

        // ================================================================= Schritt 3

        void UpdateOutPreview()
        {
            if (OutPreview == null) return;
            var d = _scan2?.Donor;
            string root = string.IsNullOrWhiteSpace(OutPath.Text) ? "<target>" : OutPath.Text.Trim();
            if (d == null) { OutPreview.Text = "Select a donor in step 2 to see the files that will be written."; return; }
            string Rel(string full) => full == null ? null : RelBnk(full);
            var lines = new List<string>
            {
                "Files that will be written:",
                System.IO.Path.Combine(root, "Euro", "Bnk", Rel(d.HighBank)) + "   (body, textures)",
            };
            if (d.InteriorBank != null) lines.Add(System.IO.Path.Combine(root, "Euro", "Bnk", Rel(d.InteriorBank)) + "   (interior)");
            if (d.MedBank != null) lines.Add(System.IO.Path.Combine(root, "Euro", "Bnk", Rel(d.MedBank)) + "   (medium LOD)");
            if (d.SoundBank != null) lines.Add(System.IO.Path.Combine(root, "Euro", "Bnk", Rel(d.SoundBank)) + "   (engine sound)");
            foreach (var g in d.GaugeBanks) lines.Add(System.IO.Path.Combine(root, "Euro", "Bnk", Rel(g.Value)) + $"   (gauges {g.Key})");
            lines.Add(System.IO.Path.Combine(root, "report_<car>_to_<donor>.txt"));
            OutPreview.Text = string.Join(Environment.NewLine, lines);
            Step3Summary.Text = string.IsNullOrWhiteSpace(OutPath.Text) ? "choose a target folder" : "→ " + System.IO.Path.GetFileName(OutPath.Text.TrimEnd('\\', '/'));
        }

        string RelBnk(string full)
        {
            if (_tdu2Bnk == null) return System.IO.Path.GetFileName(full);
            var b = System.IO.Path.GetFullPath(_tdu2Bnk).TrimEnd('\\', '/') + System.IO.Path.DirectorySeparatorChar;
            var f = System.IO.Path.GetFullPath(full);
            return f.StartsWith(b, StringComparison.OrdinalIgnoreCase) ? f.Substring(b.Length) : System.IO.Path.GetFileName(f);
        }

        async Task ConvertAsync()
        {
            if (_scan1?.Car == null) { _log.Error("Step 1: select a TDU1 car first."); NavStep1.IsChecked = true; return; }
            if (_scan2?.Data == null) { _log.Error("Step 2: select a TDU2 donor first."); NavStep2.IsChecked = true; return; }
            if (string.IsNullOrWhiteSpace(OutPath.Text))
            {
                var p = PickFolder("Save the converted car to …", null);
                if (p == null) return;
                OutPath.Text = p;
            }
            string outRoot = OutPath.Text.Trim();
            if (_tdu2Bnk != null && System.IO.Path.GetFullPath(outRoot).StartsWith(System.IO.Path.GetFullPath(_tdu2Bnk), StringComparison.OrdinalIgnoreCase))
            {
                if (MessageBox.Show(this, "The target folder is inside the TDU2 source data. The donor banks would be overwritten.\n\nContinue anyway?",
                    "Target folder", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
            }
            Directory.CreateDirectory(outRoot);
            var o = new ConvertOptions
            {
                Tdu1Bnk = _tdu1Bnk, Tdu2Bnk = _tdu2Bnk, OutputRoot = outRoot,
                Car = _scan1.Car, Donor = _scan2.Donor,
                Interior = OptInterior.IsChecked == true, Med = OptMed.IsChecked == true,
                Sound = OptSound.IsChecked == true, Gauges = OptGauges.IsChecked == true,
                SoundMode = OptSoundMode.SelectedIndex == 1 ? SoundMode.Tdu1Config : SoundMode.DonorCurvesTdu1Samples,
                Tdu1GaugeHiRes = (GaugeHi.SelectedItem as NamedPath)?.Path,
                Tdu1GaugeLowRes = (GaugeLo.SelectedItem as NamedPath)?.Path,
                UniqueTextureNames = OptUniqueTex.IsChecked == true,
                AddDonorDummies = OptDummies.IsChecked == true,
                CopyRenderState = OptRenderState.IsChecked == true,
                CopyColors = OptColors.IsChecked == true,
                EncodeAdpcm = OptAdpcm.IsChecked == true,
                DefaultVertexColor = OptVertexColor.SelectedIndex == 1 ? 0xFF808080u : 0xFFFFFFFFu,
            };
            foreach (var kv in _scan2.Data.Mapper.Overrides) o.MaterialOverrides[kv.Key] = kv.Value.Key;

            _cts = new CancellationTokenSource();
            ConvertBtn.IsEnabled = false; CancelBtn.IsEnabled = true; OpenOutBtn.IsEnabled = false; OpenReportBtn.IsEnabled = false;
            NavStep1.IsEnabled = NavStep2.IsEnabled = false;
            StatusDot.Fill = (Brush)FindResource("Warn");
            StatusText.Text = "Converting …";
            ResultText.Text = "Converting – see the log below.";
            ResultText.Foreground = (Brush)FindResource("Text2");
            var conv = new CarConverter(_log, _prog);
            var ext = _scan1.Exterior; var inter = _scan1.Interior; var dd = _scan2.Data;
            ConversionResult res = null;
            try { res = await Task.Run(() => conv.Run(o, ext, inter, dd, _cts.Token)); }
            catch (Exception ex) { _log.Error("Conversion crashed: " + ex.Message); }
            _cts = null;
            FlushUi();
            _lastResult = res;
            ConvertBtn.IsEnabled = true; CancelBtn.IsEnabled = false;
            NavStep1.IsEnabled = NavStep2.IsEnabled = true;
            OpenOutBtn.IsEnabled = Directory.Exists(outRoot);
            OpenReportBtn.IsEnabled = res?.ReportPath != null;
            bool ok = res?.Success == true;
            StatusDot.Fill = (Brush)FindResource(ok ? "Ok" : "Danger");
            StatusText.Text = ok ? "Conversion finished" : "Finished with errors";
            ResultText.Foreground = (Brush)FindResource(ok ? (_log.Warnings > 0 ? "LogWarn" : "LogOk") : "LogError");
            ResultText.Text = res == null ? "Conversion failed – see the log." :
                $"{(ok ? "Done" : "Finished with errors")}: {res.WrittenFiles.Count} bank(s) written, {_log.Warnings} warning(s), {_log.Errors} error(s).\n" +
                "Copy the 'Euro' folder from the target over your TDU2 install (back up the originals first).";
        }
    }
}
