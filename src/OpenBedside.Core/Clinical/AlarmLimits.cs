namespace OpenBedside.Clinical;

/// <summary>
/// Per-patient alarm limits. Crossing a limit raises a <b>medium</b>-priority alarm; going a fixed step
/// further (<see cref="HighStep"/>) escalates it to <b>high</b>. Clinicians tailor these per patient —
/// a COPD patient living at SpO₂ 88 % should not alarm all shift — which is one of the most effective
/// measures against alarm fatigue.
/// </summary>
public sealed record AlarmLimits(
    double HrLow = 50, double HrHigh = 120,
    double SpO2Low = 90,
    double RrLow = 8, double RrHigh = 28,
    double MapLow = 65,
    double SysHigh = 170,
    double TempHigh = 38.5)
{
    public static AlarmLimits Default { get; } = new();

    /// <summary>How far past the limit the alarm becomes high priority.</summary>
    public static class HighStep
    {
        public const double HrLow = 10, HrHigh = 30, SpO2Low = 5, RrLow = 2, RrHigh = 7, MapLow = 10, SysHigh = 30;
    }

    /// <summary>Plausibility check for limits entered by a user. Returns the problems, empty when valid.</summary>
    public IReadOnlyList<string> Validate()
    {
        var errors = new List<string>();
        void Range(string name, double v, double min, double max)
        {
            if (double.IsNaN(v) || v < min || v > max) errors.Add($"{name} must be between {min} and {max}.");
        }
        Range(nameof(HrLow), HrLow, 20, 120);
        Range(nameof(HrHigh), HrHigh, 60, 220);
        Range(nameof(SpO2Low), SpO2Low, 70, 99);
        Range(nameof(RrLow), RrLow, 3, 20);
        Range(nameof(RrHigh), RrHigh, 12, 60);
        Range(nameof(MapLow), MapLow, 40, 100);
        Range(nameof(SysHigh), SysHigh, 100, 250);
        Range(nameof(TempHigh), TempHigh, 37, 41);
        if (HrLow >= HrHigh) errors.Add("HrLow must be below HrHigh.");
        if (RrLow >= RrHigh) errors.Add("RrLow must be below RrHigh.");
        return errors;
    }

    /// <summary>Human-readable list of what differs from the defaults (for the audit trail).</summary>
    public string DiffFrom(AlarmLimits other)
    {
        var parts = new List<string>();
        void D(string n, double a, double b) { if (a != b) parts.Add($"{n} {b:0.#}→{a:0.#}"); }
        D("HR low", HrLow, other.HrLow); D("HR high", HrHigh, other.HrHigh); D("SpO₂ low", SpO2Low, other.SpO2Low);
        D("RR low", RrLow, other.RrLow); D("RR high", RrHigh, other.RrHigh); D("MAP low", MapLow, other.MapLow);
        D("Sys high", SysHigh, other.SysHigh); D("Temp high", TempHigh, other.TempHigh);
        return parts.Count == 0 ? "no change" : string.Join(", ", parts);
    }
}
