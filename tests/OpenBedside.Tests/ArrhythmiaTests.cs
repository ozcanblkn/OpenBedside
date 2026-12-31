using OpenBedside.Clinical;
using OpenBedside.Simulation;
using Xunit;

namespace OpenBedside.Tests;

/// <summary>
/// The detector only sees raw samples; the synthesiser knows the truth. Each test feeds a minute or two of
/// synthetic lead II in 100 ms chunks (as the gateway receives it) and checks the interpretation.
/// (The detector keeps 90 s of beats, so runs stay under that.)
/// </summary>
public class ArrhythmiaTests
{
    private const int Fs = 250;
    private static readonly DateTimeOffset T0 = new(2026, 12, 30, 12, 0, 0, TimeSpan.Zero);

    private static (ArrhythmiaDetector det, EcgSynth synth, DateTimeOffset end) Run(double hr, RhythmState rhythm, double seconds, int seed = 1)
    {
        var synth = new EcgSynth(Fs, seed) { LogBeats = true };
        var det = new ArrhythmiaDetector();
        var t = T0;
        for (int i = 0; i < seconds * 10; i++)
        {
            t = t.AddMilliseconds(100);
            det.Process(synth.NextChunk(Fs / 10, hr, 15, 1, rhythm).Ecg, Fs, t);
        }
        return (det, synth, t);
    }

    [Theory]
    [InlineData(45)]
    [InlineData(75)]
    [InlineData(130)]
    public void Sinus_rhythm_is_detected_with_the_right_rate_and_no_false_pvcs(double hr)
    {
        var (det, _, end) = Run(hr, RhythmState.Sinus, 60);
        var s = det.Status(end);
        Assert.False(s.Learning);
        Assert.InRange(s.HeartRate!.Value, hr - 4, hr + 4);
        Assert.Equal(0, s.PvcPerMinute);
        Assert.False(s.AtrialFibrillation);
        Assert.StartsWith("Sinus", s.Label);
    }

    [Fact]
    public void Every_beat_is_found_sensitivity_and_positive_predictivity_above_99_percent()
    {
        var (det, synth, end) = Run(80, new RhythmState(PvcPerMinute: 6), 80, seed: 3);
        var truth = synth.BeatLog.Select(b => T0.AddSeconds(b.At)).Where(t => t > T0.AddSeconds(3) && t < end.AddSeconds(-1)).ToList();
        var found = det.Beats(T0.AddSeconds(3), end.AddSeconds(-1));
        int tp = truth.Count(t => found.Any(f => Math.Abs((f.At - t).TotalMilliseconds) < 150));
        Assert.True(tp >= truth.Count * 0.99, $"sensitivity {tp}/{truth.Count}");
        Assert.True(found.Count <= tp * 1.01 + 1, $"false positives: {found.Count - tp}");
    }

    [Fact]
    public void Pvcs_are_classified_as_ventricular()
    {
        var (det, synth, end) = Run(80, new RhythmState(PvcPerMinute: 10), 85, seed: 5);
        var truthV = synth.BeatLog.Where(b => b.Ventricular).Select(b => T0.AddSeconds(b.At)).Where(t => t > T0.AddSeconds(5) && t < end.AddSeconds(-1)).ToList();
        var found = det.Beats(T0.AddSeconds(5), end.AddSeconds(-1));
        int hit = truthV.Count(t => found.Any(f => f.Type == 'V' && Math.Abs((f.At - t).TotalMilliseconds) < 150));
        int falseV = found.Count(f => f.Type == 'V' && !truthV.Any(t => Math.Abs((f.At - t).TotalMilliseconds) < 150));
        Assert.True(truthV.Count >= 8, "test needs some PVCs");
        Assert.True(hit >= truthV.Count * 0.9, $"PVC sensitivity {hit}/{truthV.Count}");
        Assert.True(falseV <= 1, $"{falseV} normal beats called V");
        Assert.InRange(det.Status(end).PvcPerMinute, 4, 18);
    }

    [Fact]
    public void Atrial_fibrillation_is_recognised_from_rr_irregularity()
    {
        var (det, _, end) = Run(95, new RhythmState(AtrialFibrillation: true), 60, seed: 7);
        var s = det.Status(end);
        Assert.True(s.AtrialFibrillation, $"irregularity {s.Irregularity}");
        Assert.Equal("Atrial fibrillation", s.Label);
    }

    [Fact]
    public void A_run_of_ventricular_beats_is_reported_as_vt()
    {
        var synth = new EcgSynth(Fs, 11);
        var det = new ArrhythmiaDetector();
        var t = T0;
        bool vtSeen = false;
        for (int i = 0; i < 1800; i++) // 3 min, frequent PVCs that always start runs
        {
            t = t.AddMilliseconds(100);
            det.Process(synth.NextChunk(Fs / 10, 85, 15, 1, new RhythmState(PvcPerMinute: 3, RunChance: 1)).Ecg, Fs, t);
            if (i % 5 == 0 && det.Status(t).VtRun) vtSeen = true;
        }
        Assert.True(vtSeen);
    }

    [Fact]
    public void Flat_line_after_a_rhythm_is_asystole()
    {
        var (det, _, end) = Run(70, RhythmState.Sinus, 20);
        var t = end;
        for (int i = 0; i < 50; i++) { t = t.AddMilliseconds(100); det.Process(new short[Fs / 10], Fs, t); }
        var s = det.Status(t);
        Assert.True(s.Asystole);
        Assert.Equal("Asystole", s.Label);
        Assert.Equal(0, s.HeartRate);
    }

    [Fact]
    public void Says_so_while_learning_and_when_the_ecg_stops()
    {
        var (det, _, end) = Run(70, RhythmState.Sinus, 1);
        Assert.True(det.Status(end).Learning);
        Assert.Equal("No ECG", det.Status(end.AddSeconds(10)).Label);
    }
}
