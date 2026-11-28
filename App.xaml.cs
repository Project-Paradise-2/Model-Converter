using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows;
using Tdu1ToTdu2.Core;
using Tdu1ToTdu2.Core.Convert;

namespace Tdu1ToTdu2
{
    public partial class App : Application
    {
        protected override void OnStartup(StartupEventArgs e)
        {
            // Kommandozeile (für Tests/Batch):
            //   TDU1toTDU2Converter.exe --cli <tdu1 folder> <tdu1 car> <tdu2 folder> <donor> <output folder> [--scan]
            if (e.Args.Length >= 1 && e.Args[0] == "--cli")
            {
                int code = RunCli(e.Args.Skip(1).ToArray());
                Shutdown(code);
                return;
            }
            base.OnStartup(e);
            DispatcherUnhandledException += (s, ex) =>
            {
                MessageBox.Show("Unexpected error:\n\n" + ex.Exception, "TDU1 → TDU2", MessageBoxButton.OK, MessageBoxImage.Error);
                ex.Handled = true;
            };
            new MainWindow().Show();
        }

        static int RunCli(string[] a)
        {
            string logFile = Path.Combine(AppContext.BaseDirectory, "cli_log.txt");
            var log = new Logger();
            using var w = new StreamWriter(logFile, false) { AutoFlush = true };
            log.Added += en => w.WriteLine(en.ToString());
            try
            {
                if (a.Length < 2) { log.Error("usage: --cli <tdu1 folder> <car> [<tdu2 folder> <donor> <output>] [--scan]"); return 2; }
                string bnk1 = Tdu1Car.ResolveBnk(a[0]);
                if (bnk1 == null) { log.Error("TDU1 folder not found: " + a[0]); return 2; }
                var cars = Tdu1Car.Scan(bnk1);
                log.Info($"TDU1 cars: {string.Join(", ", cars.Select(c => c.Name))}");
                var car = cars.FirstOrDefault(c => c.Name.Equals(a[1], StringComparison.OrdinalIgnoreCase));
                if (car == null) { log.Error("TDU1 car not found: " + a[1]); return 2; }
                var s1 = PartsScanner.ScanTdu1(car, bnk1, log);
                foreach (var c in s1.Checks) log.Info($"  [{c.Status}] {c.Title}: {c.Detail}");
                if (a.Length < 5) return log.Errors > 0 ? 1 : 0;
                string bnk2 = Tdu2Donor.ResolveBnk(a[2]);
                if (bnk2 == null) { log.Error("TDU2 folder not found: " + a[2]); return 2; }
                var donor = Tdu2Donor.Scan(bnk2).FirstOrDefault(d => d.Name.Equals(a[3], StringComparison.OrdinalIgnoreCase));
                if (donor == null) { log.Error("TDU2 donor not found: " + a[3]); return 2; }
                var s2 = PartsScanner.ScanTdu2(donor, log);
                foreach (var c in s2.Checks) log.Info($"  [{c.Status}] {c.Title}: {c.Detail}");
                if (a.Contains("--scan")) return log.Errors > 0 ? 1 : 0;
                var o = new ConvertOptions
                {
                    Tdu1Bnk = bnk1, Tdu2Bnk = bnk2, OutputRoot = a[4], Car = car, Donor = donor,
                    Tdu1GaugeHiRes = s1.GaugeHiRes, Tdu1GaugeLowRes = s1.GaugeLowRes,
                };
                var res = new CarConverter(log, new ProgressTracker()).Run(o, s1.Exterior, s1.Interior, s2.Data, CancellationToken.None);
                return res.Success ? 0 : 1;
            }
            catch (Exception ex) { log.Error(ex.ToString()); return 3; }
        }
    }
}
