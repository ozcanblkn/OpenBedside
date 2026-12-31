using OpenBedside.Clinical;
using OpenBedside.Gateway;
using OpenBedside.Hl7;
using Xunit;

namespace OpenBedside.Tests;

public class AlarmLimitTests
{
    private static AlarmRules.VitalSnapshot Spo2(double v) => new(80, v, 16, 120, 80, 37, 0);

    private static bool Active(AlarmRules.VitalSnapshot s, string code, AlarmLimits? l = null) =>
        AlarmRules.Physiological(s, "M", l).Single(c => c.Code == code).Active;

    [Fact]
    public void Default_limits_match_the_documented_adult_thresholds()
    {
        Assert.True(Active(Spo2(89), "SPO2_LOW_M"));
        Assert.False(Active(Spo2(89), "SPO2_LOW_H"));
        Assert.True(Active(Spo2(84), "SPO2_LOW_H"));
    }

    [Fact]
    public void Custom_limit_silences_a_patient_who_lives_at_a_lower_saturation()
    {
        var copd = AlarmLimits.Default with { SpO2Low = 86 };
        Assert.False(Active(Spo2(88), "SPO2_LOW_M", copd));
        Assert.True(Active(Spo2(85), "SPO2_LOW_M", copd));
        Assert.True(Active(Spo2(80), "SPO2_LOW_H", copd)); // high = limit − 5
    }

    [Fact]
    public void Validation_rejects_implausible_and_inverted_limits()
    {
        Assert.Empty(AlarmLimits.Default.Validate());
        Assert.Contains((AlarmLimits.Default with { HrLow = 130, HrHigh = 120 }).Validate(), e => e.Contains("HrLow"));
        Assert.NotEmpty((AlarmLimits.Default with { SpO2Low = 100 }).Validate());
        Assert.NotEmpty((AlarmLimits.Default with { TempHigh = double.NaN }).Validate());
    }

    [Fact]
    public void Diff_describes_changes_for_the_audit_trail()
    {
        Assert.Equal("no change", AlarmLimits.Default.DiffFrom(AlarmLimits.Default));
        Assert.Equal("SpO₂ low 90→86", (AlarmLimits.Default with { SpO2Low = 86 }).DiffFrom(AlarmLimits.Default));
    }
}

public class WaveRecorderTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 30, 12, 0, 0, TimeSpan.Zero);

    private static short[] Ramp(int start, int n) => [.. Enumerable.Range(start, n).Select(i => (short)i)];

    [Fact]
    public void Cuts_the_window_around_an_event_from_contiguous_chunks()
    {
        var r = new WaveRecorder(60);
        for (int k = 0; k < 20; k++) r.Append(1, 100, Ramp(k * 10, 10), T0.AddMilliseconds(100 * (k + 1))); // 2 s of 100 Hz
        var seg = r.Cut(1, T0.AddSeconds(0.5), T0.AddSeconds(1.5))!;
        Assert.Equal(100, seg.Samples.Length);
        Assert.Equal(50, seg.Samples[0]);
        Assert.Equal(T0.AddSeconds(0.5), seg.Start);
    }

    [Fact]
    public void Keeps_only_the_configured_history()
    {
        var r = new WaveRecorder(1);
        for (int k = 0; k < 30; k++) r.Append(1, 100, Ramp(k * 10, 10), T0.AddMilliseconds(100 * (k + 1)));
        Assert.Equal(TimeSpan.FromSeconds(1), r.Buffered(1));
        var seg = r.Cut(1, T0, T0.AddSeconds(10))!;
        Assert.Equal(200, seg.Samples[0]); // oldest 2 s dropped
    }

    [Fact]
    public void A_gap_starts_a_fresh_stretch_instead_of_misaligning_time()
    {
        var r = new WaveRecorder(60);
        r.Append(1, 100, Ramp(0, 100), T0.AddSeconds(1));
        r.Append(1, 100, Ramp(1000, 100), T0.AddSeconds(10)); // 8 s gap
        Assert.Null(r.Cut(1, T0, T0.AddSeconds(5)));
        Assert.Equal(1000, r.Cut(1, T0.AddSeconds(9), T0.AddSeconds(10))!.Samples[0]);
    }
}

public class FlowsheetTests
{
    private static readonly DateTimeOffset T0 = DateTimeOffset.FromUnixTimeMilliseconds(1_800_000_000_000 / 60000 * 60000);

    private static TrendPoint P(int sec, double hr, double? infused = null) =>
        new(T0.AddSeconds(sec).ToUnixTimeMilliseconds(), hr, 97, 16, 120, 70, 85, 37, 1, null, infused);

    [Fact]
    public void An_isolated_spike_is_excluded_and_flagged_as_artefact()
    {
        var cell = Flowsheet.Cell([80, 81, 79, 160, 80, 82], 30);
        Assert.True(cell.Artifact);
        Assert.Equal(80, cell.Value);
        Assert.Equal(160, cell.Max);
    }

    [Fact]
    public void A_real_sustained_change_is_not_called_artefact()
    {
        var cell = Flowsheet.Cell([80, 82, 130, 132, 131, 133], 30);
        Assert.False(cell.Artifact);
    }

    [Fact]
    public void Columns_group_by_interval_and_sum_iv_intake_ignoring_bag_changes()
    {
        var trend = new List<TrendPoint>();
        double infused = 100;
        for (int s = 0; s < 120; s += 5)
        {
            infused = s == 70 ? 0 : infused + 0.5; // bag change resets the counter at 70 s
            trend.Add(P(s, 80, infused));
        }
        var cols = Flowsheet.Build(trend, 60, T0.AddSeconds(130));
        Assert.Equal(2, cols.Count);
        Assert.All(cols, c => Assert.True(c.Complete));
        Assert.Equal(12, cols[0].Points);
        Assert.Equal(5.5, cols[0].IntakeMl); // 11 deltas inside the first minute
        Assert.Equal(5.5, cols[1].IntakeMl); // 12 deltas, the negative one (bag change) skipped
    }

    [Fact]
    public void Validated_column_becomes_a_final_oru_with_the_observer()
    {
        var trend = Enumerable.Range(0, 12).Select(i => P(i * 5, 80 + i % 2)).ToList();
        var col = Flowsheet.Build(trend, 60, T0.AddSeconds(61)).Single();
        var msg = OruBuilder.Build(new Patient("MRN1", "Doe", "Jane", "19700101", "F", "V1"), "ICU-01", T0.AddSeconds(60),
            Flowsheet.Observations(col, "MON-1"), "C1", resultStatus: "F", responsibleObserver: "DEMO^Nurse");
        var hr = Hl7Message.Parse(msg);
        Assert.Equal("F", hr.Get("OBX", 11));
        Assert.StartsWith("DEMO", hr.Get("OBX", 16));
        Assert.Contains("OB_FLUID_IN", msg);
    }
}
