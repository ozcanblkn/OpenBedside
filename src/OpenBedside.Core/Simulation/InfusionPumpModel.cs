namespace OpenBedside.Simulation;

public enum PumpState { Running, Paused, Occlusion, NearEnd, Kvo }

/// <summary>A drug or fluid running on one pump channel.</summary>
public sealed record Infusion(string Drug, double Concentration, string ConcUnit, double Dose, string DoseUnit, double Vtbi, bool Titrate = false)
{
    public static Infusion Norepinephrine(double vtbi) => new("Norepinephrine", 80, "mcg/mL", 0.08, "mcg/kg/min", vtbi, Titrate: true);
    public static Infusion Propofol(double vtbi) => new("Propofol", 10, "mg/mL", 2.0, "mg/kg/h", vtbi);
    public static Infusion Fentanyl(double vtbi) => new("Fentanyl", 10, "mcg/mL", 1.0, "mcg/kg/h", vtbi);
    public static Infusion Fluid(string name, double rate, double vtbi) => new(name, 1, "mL/mL", rate, "mL/h", vtbi);
}

/// <summary>
/// Syringe/volumetric pump. Converts dose to rate for a 70 kg patient, delivers volume, raises
/// near-end / KVO / occlusion states, and — for vasopressors — titrates to a MAP target of 65–75 mmHg
/// the way an ICU nurse would.
/// </summary>
public sealed class InfusionPumpModel
{
    private readonly Random _rng;
    private readonly double _initialVtbi;
    private double _eventLeft;
    private double _titrateTimer;
    private double _battery;
    private const double WeightKg = 70;

    public string Drug { get; }
    public double Concentration { get; }
    public string ConcUnit { get; }
    public string DoseUnit { get; }
    public bool Titrate { get; }
    public double Dose { get; private set; }
    public double Vtbi { get; private set; }
    public double VolumeInfused { get; private set; }
    public PumpState State { get; private set; } = PumpState.Running;
    public int Battery => (int)Math.Round(_battery);

    public InfusionPumpModel(Infusion infusion, int seed)
    {
        _rng = new Random(seed);
        (Drug, Concentration, ConcUnit, Dose, DoseUnit, Vtbi, Titrate) = infusion;
        _initialVtbi = Math.Max(50, infusion.Vtbi);
        _battery = 60 + _rng.NextDouble() * 40;
    }

    /// <summary>mL/h for the current dose.</summary>
    public double Rate => State is PumpState.Kvo ? 1.0 : DoseUnit switch
    {
        "mcg/kg/min" => Dose * WeightKg * 60 / Concentration,
        "mg/kg/h" or "mcg/kg/h" => Dose * WeightKg / Concentration,
        _ => Dose, // mL/h
    };

    /// <summary>mcg/kg/min if this is a vasopressor, else 0 — fed back into the patient model.</summary>
    public double VasopressorDose => Titrate && State is PumpState.Running or PumpState.NearEnd ? Dose : 0;

    public void Step(double dt, double meanArterialPressure, bool allowEvents)
    {
        _battery = Math.Max(5, _battery - dt * 0.0005);

        if (State == PumpState.Occlusion)
        {
            if ((_eventLeft -= dt) <= 0) State = Vtbi < NearEndThreshold ? PumpState.NearEnd : PumpState.Running; // nurse clears it
            return;
        }
        if (State == PumpState.Kvo)
        {
            VolumeInfused += Rate * dt / 3600;
            if ((_eventLeft -= dt) <= 0) { Vtbi = _initialVtbi; State = PumpState.Running; } // new syringe/bag
            return;
        }
        if (allowEvents && _rng.NextDouble() < dt / 1800) { State = PumpState.Occlusion; _eventLeft = 20 + _rng.NextDouble() * 20; return; }

        if (Titrate && (_titrateTimer -= dt) <= 0)
        {
            _titrateTimer = 30;
            if (meanArterialPressure < 65) Dose = Math.Min(0.5, Math.Round(Dose + 0.02, 2));
            else if (meanArterialPressure > 75) Dose = Math.Max(0.02, Math.Round(Dose - 0.02, 2));
        }

        double delivered = Rate * dt / 3600;
        Vtbi = Math.Max(0, Vtbi - delivered);
        VolumeInfused += delivered;
        if (Vtbi <= 0) { State = PumpState.Kvo; _eventLeft = 60; }
        else State = Vtbi < NearEndThreshold ? PumpState.NearEnd : PumpState.Running;
    }

    private double NearEndThreshold => _initialVtbi <= 60 ? 5 : 50;
}
