using OpenBedside.Clinical;

namespace OpenBedside.Gateway;

/// <summary>Early-warning projections for one bed, from the 5-second trend store.</summary>
public static class BedForecast
{
    public static readonly TimeSpan Window = TimeSpan.FromMinutes(15);
    public static readonly TimeSpan Horizon = TimeSpan.FromMinutes(30);

    public static object? Build(BedState b, DateTimeOffset now)
    {
        if (Compute(b, now) is not { } r) return null;
        var (all, warning) = r;
        return new
        {
            windowMinutes = (int)Window.TotalMinutes,
            horizonMinutes = (int)Horizon.TotalMinutes,
            warning = warning is null ? null : new
            {
                parameter = warning.Parameter,
                minutes = warning.MinutesToThreshold,
                threshold = warning.Threshold,
                text = Text(warning),
            },
            projections = all,
        };
    }

    /// <summary>The headline sentence alone, e.g. for the site heartbeat; null when nothing is heading for a limit.</summary>
    public static string? Warning(BedState b, DateTimeOffset now) => Compute(b, now)?.Warning is { } w ? Text(w) : null;

    private static string Text(Projection w) =>
        $"{Label(w.Parameter)} {(w.SlopePerHour < 0 ? "below" : "above")} {w.Threshold:0.#} in ~{Math.Max(1, Math.Round(w.MinutesToThreshold!.Value))} min at the current rate";

    private static (List<Projection> All, Projection? Warning)? Compute(BedState b, DateTimeOffset now)
    {
        if (b.Patient is null) return null;
        var trend = b.Trend();
        var from = now - Window;
        var recent = trend.Where(p => DateTimeOffset.FromUnixTimeMilliseconds(p.T) >= from).ToList();
        List<(DateTimeOffset, double)> Series(Func<TrendPoint, double?> f) =>
            [.. recent.Where(p => f(p) is not null).Select(p => (DateTimeOffset.FromUnixTimeMilliseconds(p.T), f(p)!.Value))];

        var all = new[]
        {
            Forecast.Project("NEWS2", Series(p => p.News2), now, Horizon, 7, worseWhenRising: true, range: (0, 20)),
            Forecast.Project("MAP", Series(p => p.Map), now, Horizon, b.Limits.MapLow, worseWhenRising: false, range: (30, 160)),
            Forecast.Project("SpO2", Series(p => p.SpO2), now, Horizon, b.Limits.SpO2Low, worseWhenRising: false, range: (50, 100)),
            Forecast.Project("HR", Series(p => p.Hr), now, Horizon, b.Limits.HrHigh, worseWhenRising: true, range: (20, 220)),
            Forecast.Project("RR", Series(p => p.Rr), now, Horizon, b.Limits.RrHigh, worseWhenRising: true, range: (4, 60)),
        }.Where(p => p is not null).Select(p => p!).ToList();

        // the headline is the soonest clinically relevant crossing within the horizon
        var warning = all.Where(p => p.MinutesToThreshold > 0 && p.MinutesToThreshold <= p.HorizonMinutes).OrderBy(p => p.MinutesToThreshold).FirstOrDefault();
        return (all, warning);
    }

    private static string Label(string p) => p switch { "SpO2" => "SpO₂", _ => p };
}

/// <summary>
/// Unit-level alarm-fatigue analytics, the numbers an alarm-management committee asks for:
/// alarm load per bed-hour, the noisiest conditions, how long alarms wait for a person, and how many
/// cleared by themselves within seconds (candidates for longer delays or tailored limits).
/// </summary>
public static class AlarmAnalytics
{
    public const int TransientSeconds = 10;

    public static object Build(IReadOnlyList<Alarm> history, IEnumerable<BedState> beds, DateTimeOffset now, TimeSpan window)
    {
        var from = now - window;
        var list = history.Where(a => a.RaisedAt >= from).ToList();
        var bedList = beds.ToList();
        double hours = Math.Max(window.TotalHours, 1 / 60.0);
        int occupied = Math.Max(1, bedList.Count(b => b.Patient is not null));

        var acked = list.Where(a => a.AcknowledgedAt is not null).Select(a => (a.AcknowledgedAt!.Value - a.RaisedAt).TotalSeconds).OrderBy(s => s).ToList();
        var transient = list.Count(a => a.Kind == AlarmKind.Physiological && a.ClearedAt is { } c && (c - a.RaisedAt).TotalSeconds <= TransientSeconds && a.AcknowledgedAt is null);
        int physio = list.Count(a => a.Kind == AlarmKind.Physiological);

        return new
        {
            windowMinutes = (int)window.TotalMinutes,
            total = list.Count,
            perBedHour = Math.Round(list.Count / hours / occupied, 1),
            byPriority = Enum.GetValues<AlarmPriority>().ToDictionary(p => p.ToString(), p => list.Count(a => a.Priority == p)),
            acknowledged = acked.Count,
            medianAckSeconds = acked.Count == 0 ? (double?)null : Math.Round(Percentile(acked, 0.5)),
            p90AckSeconds = acked.Count == 0 ? (double?)null : Math.Round(Percentile(acked, 0.9)),
            transient,
            transientShare = physio == 0 ? 0 : Math.Round(100.0 * transient / physio),
            topConditions = list.GroupBy(a => a.Code)
                .Select(g => new { code = g.Key, text = Strip(g.First().Text), count = g.Count(), priority = g.Max(a => a.Priority).ToString(),
                    transient = g.Count(a => a.ClearedAt is { } c && (c - a.RaisedAt).TotalSeconds <= TransientSeconds && a.AcknowledgedAt is null) })
                .OrderByDescending(x => x.count).Take(8),
            byBed = bedList.Select(b => new
            {
                bed = b.Bed,
                patient = b.Patient is { } pt ? $"{pt.Given} {pt.Family}" : null,
                count = list.Count(a => a.Bed == b.Bed),
                high = list.Count(a => a.Bed == b.Bed && a.Priority == AlarmPriority.High),
            }).OrderBy(x => x.bed, StringComparer.Ordinal),
            // beds × minutes, max NEWS2 per minute: the whole unit's last hour at a glance
            heatmap = bedList.OrderBy(b => b.Bed, StringComparer.Ordinal).Select(b => new
            {
                bed = b.Bed,
                cells = Heat(b.Trend(), now, 60),
            }),
            // alarm onsets per minute across the unit, for the "storm" sparkline
            perMinute = Enumerable.Range(0, 60).Select(i =>
            {
                var s = now.AddMinutes(-60 + i); var e = s.AddMinutes(1);
                return list.Count(a => a.RaisedAt >= s && a.RaisedAt < e);
            }),
        };
    }

    public static int?[] Heat(IReadOnlyList<TrendPoint> trend, DateTimeOffset now, int minutes)
    {
        var cells = new int?[minutes];
        long start = now.AddMinutes(-minutes).ToUnixTimeMilliseconds();
        foreach (var p in trend)
        {
            if (p.News2 is not { } n || p.T < start) continue;
            int i = (int)((p.T - start) / 60000);
            if (i >= 0 && i < minutes) cells[i] = Math.Max(cells[i] ?? 0, n);
        }
        return cells;
    }

    private static double Percentile(List<double> sorted, double q)
    {
        double pos = (sorted.Count - 1) * q;
        int lo = (int)Math.Floor(pos), hi = (int)Math.Ceiling(pos);
        return sorted[lo] + (sorted[hi] - sorted[lo]) * (pos - lo);
    }

    // "Tachycardia 133 bpm" → "Tachycardia": group by condition, not by value
    private static string Strip(string text)
    {
        // cut at the first number that stands alone (a value), not one inside a word such as NEWS2 or SpO2
        var m = System.Text.RegularExpressions.Regex.Match(text, @"\s[-+]?\d");
        var head = m.Success ? text[..m.Index] : text;
        return head.TrimEnd(' ', '(', ',');
    }
}
