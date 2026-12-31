using OpenBedside.Clinical;
using OpenBedside.Gateway;
using OpenBedside.Hl7;
using OpenBedside.Simulation;

namespace OpenBedside.Tests;

public class AlarmTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 30, 10, 0, 0, TimeSpan.Zero);
    private static AlarmCondition Cond(bool active, int delay = 0, AlarmPriority p = AlarmPriority.High) =>
        new("HR_HIGH_H", "Tachycardia", p, AlarmKind.Physiological, "MON-1", active, "160 bpm", delay);

    [Fact]
    public void Raises_once_and_clears_when_the_condition_ends()
    {
        var e = new AlarmEngine();
        var raised = e.Evaluate("ICU-01", T0, [Cond(true)]);
        Assert.Equal(AlarmTransition.Raised, Assert.Single(raised).Transition);
        Assert.Empty(e.Evaluate("ICU-01", T0.AddSeconds(1), [Cond(true)])); // still active: no duplicate
        Assert.Single(e.Active);

        var cleared = Assert.Single(e.Evaluate("ICU-01", T0.AddSeconds(2), [Cond(false)]));
        Assert.Equal(AlarmTransition.Cleared, cleared.Transition);
        Assert.Empty(e.Active);
        Assert.NotNull(Assert.Single(e.History()).ClearedAt);
    }

    [Fact]
    public void Condition_delay_suppresses_short_artefacts()
    {
        var e = new AlarmEngine();
        Assert.Empty(e.Evaluate("B", T0, [Cond(true, delay: 10)]));
        Assert.Empty(e.Evaluate("B", T0.AddSeconds(5), [Cond(true, delay: 10)]));
        Assert.Empty(e.Evaluate("B", T0.AddSeconds(6), [Cond(false, delay: 10)])); // artefact over: timer resets
        Assert.Empty(e.Evaluate("B", T0.AddSeconds(7), [Cond(true, delay: 10)]));
        Assert.Empty(e.Evaluate("B", T0.AddSeconds(16), [Cond(true, delay: 10)]));
        Assert.Single(e.Evaluate("B", T0.AddSeconds(17), [Cond(true, delay: 10)]));
    }

    [Fact]
    public void Acknowledge_is_idempotent_and_alarms_sort_by_priority()
    {
        var e = new AlarmEngine();
        e.Evaluate("A", T0, [Cond(true, p: AlarmPriority.Low) with { Code = "L" }, Cond(true, p: AlarmPriority.High) with { Code = "H" }]);
        Assert.Equal([AlarmPriority.High, AlarmPriority.Low], e.Active.Select(a => a.Priority));
        var id = e.Active[0].Id;
        Assert.NotNull(e.Acknowledge(id, T0));
        Assert.Null(e.Acknowledge(id, T0));
        Assert.Null(e.Acknowledge("nope", T0));
    }

    [Fact]
    public void Limits_escalate_from_medium_to_high_under_one_parameter()
    {
        AlarmRules.VitalSnapshot S(double hr) => new(hr, 98, 14, 120, 85, 37, 0);
        bool Active(double hr, string code) => AlarmRules.Physiological(S(hr), "M").Single(c => c.Code == code).Active;
        Assert.False(Active(110, "HR_HIGH_M"));
        Assert.True(Active(130, "HR_HIGH_M"));
        Assert.False(Active(130, "HR_HIGH_H"));
        Assert.True(Active(160, "HR_HIGH_H"));
        Assert.False(Active(160, "HR_HIGH_M")); // high replaces medium, it doesn't stack
        Assert.True(Active(45, "HR_LOW_M"));
        Assert.True(Active(35, "HR_LOW_H"));
    }

    [Fact]
    public void Missing_values_never_alarm()
    {
        var snap = new AlarmRules.VitalSnapshot(null, null, null, null, null, null, null);
        Assert.DoesNotContain(AlarmRules.Physiological(snap, "M"), c => c.Active);
    }

    [Fact]
    public void Device_rules_map_states_to_priorities()
    {
        var pump = AlarmRules.Pump(new(2, "Norepinephrine", "OCCLUSION", 50), "IPX").Single(c => c.Active);
        Assert.Equal(AlarmPriority.High, pump.Priority);
        Assert.Contains("Norepinephrine", pump.Text);
        Assert.Single(AlarmRules.Ventilator(new(0.8, 0, true, 40), "V"), c => c.Active && c.Code == "VENT_DISC");
        Assert.Single(AlarmRules.Ventilator(new(38, 7, false, 40), "V"), c => c.Active && c.Code == "VENT_PAW_HIGH");
    }
}

public class AdtProcessorTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.UtcNow;
    private static readonly Patient Ada = new("MRN1", "Lovelace", "Ada", "19151210", "F", "V1");

    private static AdtResult Send(WardState ward, AlarmEngine alarms, string msg) => AdtProcessor.Apply(Hl7Message.Parse(msg), ward, alarms, Now);

    [Fact]
    public void Admit_transfer_update_discharge()
    {
        var ward = new WardState();
        var alarms = new AlarmEngine();

        var r = Send(ward, alarms, AdtBuilder.Build("A01", Ada, "ICU-03", "1"));
        Assert.Equal("AA", r.AckCode);
        Assert.Equal("Ada Lovelace", ward.Get("ICU-03")!.Patient!.DisplayName);

        alarms.Evaluate("ICU-03", Now, [new("X", "x", AlarmPriority.High, AlarmKind.Physiological, "M", true)]);
        r = Send(ward, alarms, AdtBuilder.Build("A02", Ada, "ICU-05", "2", priorBed: "ICU-03"));
        Assert.Equal("AA", r.AckCode);
        Assert.Null(ward.Get("ICU-03")!.Patient);
        Assert.Equal("MRN1", ward.Get("ICU-05")!.Patient!.Mrn);
        Assert.Empty(alarms.Active); // old bed's alarms don't follow the patient

        r = Send(ward, alarms, AdtBuilder.Build("A08", Ada with { Family = "King" }, "ICU-05", "3"));
        Assert.Equal("AA", r.AckCode);
        Assert.Equal("King", ward.Get("ICU-05")!.Patient!.Family);

        r = Send(ward, alarms, AdtBuilder.Build("A03", Ada, "ICU-05", "4"));
        Assert.Equal("AA", r.AckCode);
        Assert.Null(ward.Get("ICU-05")!.Patient);

        r = Send(ward, alarms, AdtBuilder.Build("A03", Ada, "ICU-05", "5"));
        Assert.Equal("AE", r.AckCode); // can't discharge twice
    }

    [Fact]
    public void Readmission_elsewhere_moves_the_patient_instead_of_duplicating()
    {
        var ward = new WardState();
        var alarms = new AlarmEngine();
        Send(ward, alarms, AdtBuilder.Build("A01", Ada, "ICU-01", "1"));
        Send(ward, alarms, AdtBuilder.Build("A01", Ada, "ICU-02", "2"));
        Assert.Null(ward.Get("ICU-01")!.Patient);
        Assert.Single(ward.All, b => b.Patient?.Mrn == "MRN1");
    }

    [Fact]
    public void Rejects_what_it_cannot_process()
    {
        var ward = new WardState();
        var alarms = new AlarmEngine();
        Assert.Equal("AR", Send(ward, alarms, "MSH|^~\\&|LAB|H|||||ORU^R01|9|P|2.5\rPID|1||X").AckCode);
        Assert.Equal("AE", Send(ward, alarms, "MSH|^~\\&|HIS|H|||||ADT^A01|9|P|2.5\rEVN|A01\rPID|1||MRN9\rPV1|1|I|").AckCode);
        Assert.Equal("AE", Send(ward, alarms, "MSH|^~\\&|HIS|H|||||ADT^A01|9|P|2.5\rEVN|A01\rPV1|1|I|ICU^^01").AckCode);
    }

    [Theory]
    [InlineData("ICU^^03", "ICU-03")]
    [InlineData("^^7", "7")]
    [InlineData("CCU", "CCU")]
    [InlineData("CCU^12^B", "CCU-B")]
    public void Maps_PV1_3_to_a_bed(string pv13, string bed) =>
        Assert.Equal(bed, AdtProcessor.BedFrom(Hl7Message.Parse($"MSH|^~\\&|A\rPV1|1|I|{pv13}"), 3));
}

public class SimulationTests
{
    [Fact]
    public void Norepinephrine_dose_converts_to_rate_and_titrates_to_MAP()
    {
        var pump = new InfusionPumpModel(Infusion.Norepinephrine(48), seed: 1);
        // 0.08 mcg/kg/min × 70 kg × 60 / 80 mcg/mL = 4.2 mL/h
        Assert.Equal(4.2, pump.Rate, 1);
        double dose0 = pump.Dose;
        for (int i = 0; i < 120; i++) pump.Step(1, meanArterialPressure: 55, allowEvents: false);
        Assert.True(pump.Dose > dose0, "low MAP should increase the dose");
        for (int i = 0; i < 600; i++) pump.Step(1, meanArterialPressure: 90, allowEvents: false);
        Assert.True(pump.Dose < dose0, "high MAP should wean the dose");
        Assert.True(pump.VolumeInfused > 0);
    }

    [Fact]
    public void Pump_runs_near_end_then_kvo()
    {
        var pump = new InfusionPumpModel(Infusion.Fluid("NaCl", rate: 3600, vtbi: 60), seed: 2); // 1 mL/s
        var states = new List<PumpState>();
        for (int i = 0; i < 70; i++) { pump.Step(1, 80, allowEvents: false); states.Add(pump.State); }
        Assert.Contains(PumpState.NearEnd, states);
        Assert.Contains(PumpState.Kvo, states);
        Assert.Equal(1.0, pump.Rate); // KVO rate
    }

    [Fact]
    public void Stiffer_lungs_raise_peak_pressure()
    {
        var vent = new VentilatorModel(seed: 1);
        vent.Step(1, severity: 0, allowEvents: false);
        double healthy = vent.PeakPressure;
        vent.Step(1, severity: 1, allowEvents: false);
        Assert.True(vent.PeakPressure > healthy + 10, $"{healthy:F1} → {vent.PeakPressure:F1}");
        Assert.True(vent.Peep > 6);
        var (p, f) = vent.Waveform(150, 50);
        Assert.Contains(f, x => x > 0);   // inspiration
        Assert.Contains(f, x => x < 0);   // expiration
        Assert.True(p.Max() > vent.Peep);
    }

    [Fact]
    public void Vasopressor_raises_blood_pressure()
    {
        var with = new PatientModel(Scenario.Sepsis, seed: 4, cycleSeconds: 100) { Vasopressor = 0.2 };
        var without = new PatientModel(Scenario.Sepsis, seed: 4, cycleSeconds: 100);
        for (int i = 0; i < 70; i++) { with.Step(1); without.Step(1); }
        Assert.True(with.MeanArterial > without.MeanArterial + 15);
    }

    [Fact]
    public void Pleth_and_resp_waves_are_produced_with_the_ecg()
    {
        var synth = new EcgSynth(250, seed: 1);
        var chunk = synth.NextChunk(2500, heartRate: 60, respRate: 12, perfusion: 1);
        Assert.Equal(2500, chunk.Pleth.Length);
        Assert.True(chunk.Pleth.Max() - chunk.Pleth.Min() > 500);
        Assert.True(chunk.Resp.Max() - chunk.Resp.Min() > 500);
    }
}
