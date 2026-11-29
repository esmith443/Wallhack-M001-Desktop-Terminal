using System.Globalization;
using System.IO;

namespace WallhackTerminal.Services;

public enum BatteryTrend { Unknown, Charging, Discharging, Full, Steady }

public sealed record BatteryStats(
    int Percent,
    BatteryTrend Trend,
    double? RatePerHour,
    TimeSpan? Estimate,
    DateTime? LastFull,
    int Low24h,
    int High24h);

public sealed class BatteryMonitor
{
    public sealed record Sample(DateTime Time, int? Mouse, int? Dock);

    static readonly TimeSpan Keep = TimeSpan.FromDays(7);
    static readonly TimeSpan Heartbeat = TimeSpan.FromMinutes(10);
    static readonly TimeSpan TrendWindow = TimeSpan.FromHours(6);
    const double MinChange = 2;
    readonly List<Sample> _samples = [];
    int _appendsSincePrune;

    static string FilePath => Path.Combine(AppSettings.Directory, "battery-history.csv");
    static string OldFilePath => Path.Combine(AppSettings.Directory, "battery.csv");

    public BatteryMonitor()
    {
        Load();
    }

    void Load()
    {
        try
        {
            if (File.Exists(OldFilePath)) File.Delete(OldFilePath);
            if (!File.Exists(FilePath)) return;
            var cutoff = DateTime.Now - Keep;
            foreach (var line in File.ReadAllLines(FilePath))
            {
                var parts = line.Split(',');
                if (parts.Length < 3 || !DateTime.TryParse(parts[0], CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var time)) continue;
                if (time < cutoff) continue;
                _samples.Add(new Sample(time, ParseLevel(parts[1]), ParseLevel(parts[2])));
            }
        }
        catch (Exception ex)
        {
            Log.Error("battery history load failed", ex);
        }
    }

    static int? ParseLevel(string text) => int.TryParse(text, out int v) && v is > 0 and <= 100 ? v : null;

    public void Record(int? mouse, int? dock)
    {
        var now = DateTime.Now;
        if (_samples.Count > 0)
        {
            var last = _samples[^1];
            if (last.Mouse == mouse && last.Dock == dock && now - last.Time < Heartbeat) return;
        }
        _samples.Add(new Sample(now, mouse, dock));
        Persist(_samples[^1]);
    }

    void Persist(Sample sample)
    {
        try
        {
            System.IO.Directory.CreateDirectory(AppSettings.Directory);
            if (++_appendsSincePrune >= 200)
            {
                _appendsSincePrune = 0;
                var cutoff = DateTime.Now - Keep;
                _samples.RemoveAll(s => s.Time < cutoff);
                File.WriteAllLines(FilePath, _samples.Select(Format));
                return;
            }
            File.AppendAllText(FilePath, Format(sample) + Environment.NewLine);
        }
        catch (Exception ex)
        {
            Log.Error("battery history save failed", ex);
        }
    }

    static string Format(Sample s) =>
        $"{s.Time.ToString("o", CultureInfo.InvariantCulture)},{s.Mouse?.ToString() ?? ""},{s.Dock?.ToString() ?? ""}";

    public IEnumerable<(DateTime Time, int? Level)> Series(bool mouse) =>
        _samples.Select(s => (s.Time, mouse ? s.Mouse : s.Dock));

    public BatteryStats? Stats(bool mouse)
    {
        var all = Series(mouse).ToList();
        if (all.Count == 0 || all[^1].Level is not int current) return null;
        var now = DateTime.Now;

        var known = all.Where(p => p.Level is not null).Select(p => (p.Time, Level: p.Level!.Value)).ToList();
        var lastFull = known.LastOrDefault(p => p.Level >= 100).Time;
        var day = known.Where(p => now - p.Time <= TimeSpan.FromHours(24)).Select(p => p.Level).DefaultIfEmpty(current).ToList();
        DateTime? full = lastFull == default ? null : lastFull;

        int start = SegmentStart(all);
        var since = all[start].Time;

        var window = all.Skip(start)
            .Where(p => now - p.Time <= TrendWindow)
            .Select(p => (p.Time, Level: p.Level!.Value))
            .ToList();
        var (slope, span) = Fit(window);
        bool moving = span >= 0.25 && Math.Abs(slope * span) >= MinChange;

        var trend = current >= 100 ? BatteryTrend.Full
            : moving && slope < 0 ? BatteryTrend.Discharging
            : moving && !mouse ? BatteryTrend.Charging
            : now - since > TimeSpan.FromMinutes(30) ? BatteryTrend.Steady
            : BatteryTrend.Unknown;

        double? rate = null;
        TimeSpan? estimate = null;
        if (trend is BatteryTrend.Charging or BatteryTrend.Discharging)
        {
            rate = Math.Abs(slope);
            double remaining = trend == BatteryTrend.Discharging ? current : 100 - current;
            estimate = TimeSpan.FromHours(remaining / rate.Value);
        }

        return new BatteryStats(current, trend, rate, estimate, full, day.Min(), day.Max());
    }

    static int SegmentStart(List<(DateTime Time, int? Level)> all)
    {
        for (int i = all.Count - 1; i > 0; i--)
            if (all[i - 1].Level is null) return i;
        return 0;
    }

    static (double Slope, double SpanHours) Fit(List<(DateTime Time, int Level)> points)
    {
        if (points.Count < 2) return (0, 0);
        var origin = points[0].Time;
        double n = points.Count, sx = 0, sy = 0, sxx = 0, sxy = 0;
        foreach (var (time, level) in points)
        {
            double x = (time - origin).TotalHours;
            sx += x;
            sy += level;
            sxx += x * x;
            sxy += x * level;
        }
        double denominator = n * sxx - sx * sx;
        double span = (points[^1].Time - origin).TotalHours;
        return denominator <= 0 ? (0, span) : ((n * sxy - sx * sy) / denominator, span);
    }
}
