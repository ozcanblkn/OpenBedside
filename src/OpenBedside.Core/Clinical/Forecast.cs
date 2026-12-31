namespace OpenBedside.Clinical;

/// <summary>A projected value with a band, and when (if ever) it crosses a threshold.</summary>
public sealed record Projection(
    string Parameter,
    double Current,
    double SlopePerHour,
    double Projected,
    double Low,
    double High,
    int HorizonMinutes,
    double? Threshold,
    double? MinutesToThreshold,
    string Direction);

/// <summary>
/// Trajectory extrapolation for early warning: "at this rate, MAP will be below 65 in 12 minutes".
/// <para>
/// The slope is <b>Theil–Sen</b> (the median of all pairwise slopes), not least squares, because ICU signals are full
/// of artefacts: a single spike can't swing the estimate. The band is the median absolute residual scaled to ≈ 1 σ
/// (×1.4826), widened with the horizon. This is extrapolation, not a validated prediction model, and the UI says so.
/// </para>
/// </summary>
public static class Forecast
{
    /// <param name="points">(time, value) pairs, oldest first; null values already removed.</param>
    /// <param name="threshold">Value whose crossing matters, e.g. MAP 65 (falling) or NEWS2 7 (rising).</param>
    /// <param name="worseWhenRising">Direction that is clinically worse; decides whether a crossing counts.</param>
    public static Projection? Project(string parameter, IReadOnlyList<(DateTimeOffset t, double v)> points, DateTimeOffset now,
        TimeSpan horizon, double? threshold = null, bool worseWhenRising = true, int minPoints = 12, (double min, double max)? range = null)
    {
        if (points.Count < minPoints) return null;
        // thin to at most 120 points so the O(n²) pairwise slopes stay cheap
        var pts = points.Count <= 120 ? points : Enumerable.Range(0, 120).Select(i => points[i * points.Count / 120]).ToList();
        var t0 = pts[0].t;
        var x = pts.Select(p => (p.t - t0).TotalHours).ToArray();
        var y = pts.Select(p => p.v).ToArray();
        if (x[^1] - x[0] < 3 / 60.0) return null; // need at least 3 minutes of history

        var slopes = new List<double>(x.Length * x.Length / 2);
        for (int i = 0; i < x.Length; i++)
            for (int j = i + 1; j < x.Length; j++)
                if (x[j] - x[i] > 1e-6) slopes.Add((y[j] - y[i]) / (x[j] - x[i]));
        double slope = Median(slopes);
        double intercept = Median(y.Select((v, i) => v - slope * x[i]).ToList());
        double sigma = 1.4826 * Median(y.Select((v, i) => Math.Abs(v - (intercept + slope * x[i]))).ToList());

        // anchor on what the patient is doing now (median of the last ~30 s), not on the lagging fitted line
        double current = Median(y.Skip(Math.Max(0, y.Length - 6)).ToList());
        // never look further ahead than twice the history we have: 4 minutes of data do not predict 30
        double span = x[^1] - x[0];
        double h = Math.Min(horizon.TotalHours, 2 * span);
        double projected = current + slope * h;
        // uncertainty grows with distance from the data, so the band fans out
        double spread = Math.Max(sigma, 0.5) * (1 + h / Math.Max(1 / 60.0, span));
        double Clamp(double v) => range is { } r ? Math.Clamp(v, r.min, r.max) : v;

        // small slopes are noise: call them stable rather than drawing an arrow
        double perHorizon = Math.Abs(slope * h);
        string dir = perHorizon < Math.Max(1, sigma) ? "stable" : slope > 0 ? "rising" : "falling";

        double? minutes = null;
        if (threshold is { } th && Math.Abs(slope) > 1e-9)
        {
            bool approaching = worseWhenRising ? slope > 0 && current < th : slope < 0 && current > th;
            // a trend lost in the noise is not a warning, even if the fitted line happens to cross the threshold
            if (approaching && dir != "stable") { var m = (th - current) / slope * 60; minutes = m <= h * 60 ? Math.Round(m, 1) : null; }
            else if (worseWhenRising ? current >= th : current <= th) minutes = 0;
        }
        return new Projection(parameter, Math.Round(current, 1), Math.Round(slope, 2), Math.Round(Clamp(projected), 1),
            Math.Round(Clamp(projected - spread), 1), Math.Round(Clamp(projected + spread), 1), (int)Math.Round(h * 60), threshold, minutes, dir);
    }

    private static double Median(List<double> v)
    {
        if (v.Count == 0) return 0;
        v.Sort();
        int m = v.Count / 2;
        return v.Count % 2 == 1 ? v[m] : (v[m - 1] + v[m]) / 2;
    }
}
