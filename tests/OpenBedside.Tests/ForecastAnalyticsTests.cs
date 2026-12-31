using OpenBedside.Clinical;
using OpenBedside.Gateway;

namespace OpenBedside.Tests;

public class ForecastTests
{
    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);

    private static List<(DateTimeOffset, double)> Line(double start, double perMinute, int minutes, Func<int, double>? noise = null) =>
        [.. Enumerable.Range(0, minutes * 12).Select(i => (T0.AddSeconds(i * 5), start + perMinute * i / 12.0 + (noise?.Invoke(i) ?? 0)))];

    [Fact]
    public void Falling_map_predicts_when_it_crosses_the_limit()
    {
        var pts = Line(85, -1, 15); // 85 → 70 over 15 min, 1 mmHg/min
        var p = Forecast.Project("MAP", pts, pts[^1].Item1, TimeSpan.FromMinutes(30), 65, worseWhenRising: false)!;
        Assert.Equal("falling", p.Direction);
        Assert.Equal(-60, p.SlopePerHour, 1);
        Assert.InRange(p.MinutesToThreshold!.Value, 4.5, 5.5); // ~70 now, 65 in 5 min
        Assert.True(p.Low < p.Projected && p.Projected < p.High);
    }

    [Fact]
    public void Artefacts_do_not_swing_the_slope()
    {
        // flat at 80 with 10 % of points as wild spikes: Theil–Sen ignores them, least squares would not
        var pts = Line(80, 0, 15, i => i % 10 == 0 ? (i % 20 == 0 ? 60 : -50) : 0);
        var p = Forecast.Project("HR", pts, pts[^1].Item1, TimeSpan.FromMinutes(30), 120)!;
        Assert.Equal("stable", p.Direction);
        Assert.InRange(p.SlopePerHour, -3, 3);
        Assert.Null(p.MinutesToThreshold);
    }

    [Fact]
    public void A_drift_smaller_than_the_noise_is_stable_and_never_a_warning()
    {
        // MAP ~75 ± 25 drifting down 0.3/min: the fitted line crosses 65 within the horizon, but the trend is lost in the noise
        var noisy = Line(75, -0.3, 15, i => i % 2 == 0 ? 25 : -25);
        var p = Forecast.Project("MAP", noisy, noisy[^1].Item1, TimeSpan.FromMinutes(30), 65, worseWhenRising: false)!;
        Assert.Equal("stable", p.Direction);
        Assert.False(p.MinutesToThreshold > 0, $"warned: {p.MinutesToThreshold} min");
    }

    [Fact]
    public void Improving_trend_is_not_a_warning_and_short_history_gives_nothing()
    {
        var up = Line(70, 1, 15);
        Assert.Null(Forecast.Project("MAP", up, up[^1].Item1, TimeSpan.FromMinutes(30), 65, worseWhenRising: false)!.MinutesToThreshold);
        var shortRun = Line(70, 1, 2);
        Assert.Null(Forecast.Project("MAP", shortRun, shortRun[^1].Item1, TimeSpan.FromMinutes(30), 65));
    }

    [Fact]
    public void Short_history_limits_the_horizon_and_values_stay_physiological()
    {
        var pts = Line(80, -6, 4); // a steep fall over 4 minutes
        var p = Forecast.Project("MAP", pts, pts[^1].Item1, TimeSpan.FromMinutes(30), 65, worseWhenRising: false, range: (30, 160))!;
        Assert.InRange(p.HorizonMinutes, 7, 8);          // 2 × the history, not 30 minutes
        Assert.True(p.Low >= 30 && p.Projected >= 30);  // clamped, never a negative pressure
    }

    [Fact]
    public void Already_beyond_the_threshold_reports_zero_minutes()
    {
        var pts = Line(8, 0.05, 15);
        Assert.Equal(0, Forecast.Project("NEWS2", pts, pts[^1].Item1, TimeSpan.FromMinutes(30), 7)!.MinutesToThreshold);
    }
}

public class AlarmAnalyticsTests
{
    private static Alarm A(string bed, string code, int raisedSecAgo, int? clearedAfter, int? ackAfter, AlarmPriority pr, DateTimeOffset now) => new()
    {
        Id = Guid.NewGuid().ToString(), Bed = bed, Code = code, Text = code == "HR_HIGH" ? "Tachycardia 133 bpm" : "NEWS2 high, emergency review score 9",
        Priority = pr, Kind = AlarmKind.Physiological, Source = "test", RaisedAt = now.AddSeconds(-raisedSecAgo),
        ClearedAt = clearedAfter is { } c ? now.AddSeconds(-raisedSecAgo + c) : null,
        AcknowledgedAt = ackAfter is { } k ? now.AddSeconds(-raisedSecAgo + k) : null,
    };

    [Fact]
    public void Computes_ack_times_transients_and_groups_conditions_ignoring_values()
    {
        var now = DateTimeOffset.UtcNow;
        var history = new List<Alarm>
        {
            A("ICU-01", "HR_HIGH", 600, 5, null, AlarmPriority.Medium, now),   // transient
            A("ICU-01", "HR_HIGH", 500, 4, null, AlarmPriority.Medium, now),   // transient
            A("ICU-01", "HR_HIGH", 400, 120, 30, AlarmPriority.Medium, now),
            A("ICU-02", "SPO2_LOW", 300, null, 10, AlarmPriority.High, now),
            A("ICU-02", "SPO2_LOW", 7200, null, 50, AlarmPriority.High, now),  // outside the window
        };
        var r = System.Text.Json.JsonSerializer.SerializeToElement(AlarmAnalytics.Build(history, [], now, TimeSpan.FromHours(1)));
        Assert.Equal(4, r.GetProperty("total").GetInt32());
        Assert.Equal(2, r.GetProperty("transient").GetInt32());
        Assert.Equal(50, r.GetProperty("transientShare").GetDouble());
        Assert.Equal(20, r.GetProperty("medianAckSeconds").GetDouble());
        var top = r.GetProperty("topConditions")[0];
        Assert.Equal("HR_HIGH", top.GetProperty("code").GetString());
        Assert.Equal("Tachycardia", top.GetProperty("text").GetString());
        Assert.Equal(3, top.GetProperty("count").GetInt32());
        Assert.Equal("NEWS2 high, emergency review score", r.GetProperty("topConditions")[1].GetProperty("text").GetString());
    }

    [Fact]
    public void Heatmap_takes_the_worst_news2_per_minute()
    {
        var now = DateTimeOffset.UtcNow;
        long ms(int secAgo) => now.AddSeconds(-secAgo).ToUnixTimeMilliseconds();
        var trend = new List<TrendPoint>
        {
            new(ms(119), 80, 97, 16, 120, 70, 85, 37, 2, null),
            new(ms(100), 80, 97, 16, 120, 70, 85, 37, 5, null),
            new(ms(30), 80, 97, 16, 120, 70, 85, 37, 1, null),
        };
        var cells = AlarmAnalytics.Heat(trend, now, 60);
        Assert.Equal(5, cells[58]);
        Assert.Equal(1, cells[59]);
        Assert.Null(cells[0]);
    }
}
