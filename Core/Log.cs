using System;
using System.Collections.Generic;
using System.Diagnostics;

namespace Tdu1ToTdu2.Core
{
    public enum LogLevel { Detail, Info, Success, Warning, Error }

    public sealed class LogEntry
    {
        public DateTime Time;
        public LogLevel Level;
        public string Text;
        public override string ToString() => $"[{Time:HH:mm:ss.fff}] {Level.ToString().ToUpperInvariant(),-7} {Text}";
    }

    /// <summary>Thread-sicheres Log (englische Meldungen) mit Zählern für Warnungen/Fehler.</summary>
    public sealed class Logger
    {
        readonly object _lock = new object();
        public readonly List<LogEntry> Entries = new List<LogEntry>();
        public event Action<LogEntry> Added;
        public int Warnings { get; private set; }
        public int Errors { get; private set; }

        public void Write(LogLevel level, string text)
        {
            var e = new LogEntry { Time = DateTime.Now, Level = level, Text = text };
            lock (_lock)
            {
                Entries.Add(e);
                if (level == LogLevel.Warning) Warnings++;
                if (level == LogLevel.Error) Errors++;
            }
            Added?.Invoke(e);
        }

        public void Detail(string t) => Write(LogLevel.Detail, t);
        public void Info(string t) => Write(LogLevel.Info, t);
        public void Ok(string t) => Write(LogLevel.Success, t);
        public void Warn(string t) => Write(LogLevel.Warning, t);
        public void Error(string t) => Write(LogLevel.Error, t);

        public void ResetCounters() { lock (_lock) { Warnings = 0; Errors = 0; } }

        public string Dump()
        {
            lock (_lock) return string.Join(Environment.NewLine, Entries);
        }
    }

    /// <summary>Fortschritt mit gewichteten Schritten und Restzeitschätzung.</summary>
    public sealed class ProgressTracker
    {
        readonly Stopwatch _sw = new Stopwatch();
        readonly List<(string name, double weight)> _steps = new List<(string, double)>();
        double _totalWeight;
        int _current = -1;
        double _doneWeight;
        double _sub;

        public event Action<ProgressInfo> Changed;

        public void Plan(IEnumerable<(string name, double weight)> steps)
        {
            _steps.Clear(); _totalWeight = 0; _current = -1; _doneWeight = 0; _sub = 0;
            foreach (var s in steps) { _steps.Add(s); _totalWeight += s.weight; }
            _sw.Restart();
            Raise();
        }

        public void Begin(int index)
        {
            if (_current >= 0 && _current < _steps.Count && index > _current)
                for (int i = _current; i < index; i++) _doneWeight += _steps[i].weight;
            _current = index;
            _sub = 0;
            Raise();
        }

        /// <summary>Teilfortschritt des aktuellen Schritts (0..1).</summary>
        public void Sub(double fraction)
        {
            _sub = Math.Clamp(fraction, 0, 1);
            Raise();
        }

        public void Finish()
        {
            _doneWeight = _totalWeight; _sub = 0; _current = _steps.Count;
            _sw.Stop();
            Raise();
        }

        void Raise()
        {
            double frac = 0;
            if (_totalWeight > 0)
            {
                double cur = _current >= 0 && _current < _steps.Count ? _steps[_current].weight * _sub : 0;
                frac = Math.Clamp((_doneWeight + cur) / _totalWeight, 0, 1);
            }
            var el = _sw.Elapsed;
            TimeSpan? eta = null;
            if (frac > 0.02 && frac < 1) eta = TimeSpan.FromSeconds(el.TotalSeconds * (1 - frac) / frac);
            else if (frac >= 1) eta = TimeSpan.Zero;
            Changed?.Invoke(new ProgressInfo
            {
                Fraction = frac,
                Step = _current >= 0 && _current < _steps.Count ? _steps[_current].name : (frac >= 1 ? "Done" : "Preparing"),
                StepIndex = Math.Min(_current + 1, _steps.Count),
                StepCount = _steps.Count,
                Elapsed = el,
                Remaining = eta,
            });
        }
    }

    public sealed class ProgressInfo
    {
        public double Fraction;
        public string Step;
        public int StepIndex, StepCount;
        public TimeSpan Elapsed;
        public TimeSpan? Remaining;
    }
}
