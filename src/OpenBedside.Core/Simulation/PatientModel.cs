namespace OpenBedside.Simulation;

public enum Scenario
{
    Stable,
    /// <summary>Tachycardia, tachypnoea, fever, falling blood pressure, eventually confusion.</summary>
    Sepsis,
    /// <summary>Desaturation and tachypnoea; oxygen is started when SpO2 drops below 92%.</summary>
    RespiratoryFailure,
    /// <summary>Slow heart rate with mild hypotension.</summary>
    Bradycardia,
}

/// <summary>
/// Synthetic physiology. Each scenario runs in a loop (deteriorate → plateau → recover) so a demo
/// always shows something happening. Values follow their target with mean-reverting noise.
/// NOT a physiological model — just plausible numbers for integration testing.
/// </summary>
public sealed class PatientModel
{
    private readonly Random _rng;
    private readonly double _cycleSeconds;
    private double _t;
    private double _nibpTimer;

    public Scenario Scenario { get; }

    public double HeartRate { get; private set; }
    public double SpO2 { get; private set; }
    public double RespRate { get; private set; }
    public double Systolic { get; private set; }
    public double Diastolic { get; private set; }
    public double Temperature { get; private set; }
    public bool OnOxygen { get; private set; }
    /// <summary>0 = Alert, 1 = Confusion/Voice/Pain/Unresponsive.</summary>
    public int Acvpu { get; private set; }

    public double MeanArterial => Diastolic + (Systolic - Diastolic) / 3.0;

    /// <summary>Norepinephrine dose (mcg/kg/min) currently delivered by the pump — raises blood pressure.</summary>
    public double Vasopressor { get; set; }
    /// <summary>Intubated and ventilated: oxygen comes from the ventilator, so SpO2 is better supported.</summary>
    public bool Ventilated { get; init; }
    /// <summary>Perfusion index-like 0..1, drives the pleth amplitude.</summary>
    /// <summary>Current rhythm for the ECG synthesiser. Sepsis brings PVCs, runs and (in AF-prone patients) new-onset atrial fibrillation.</summary>
    public RhythmState Rhythm { get; private set; }
    private readonly bool _afProne;

    public double Perfusion => Math.Clamp((MeanArterial - 40) / 50, 0.15, 1.1);

    private readonly (double hr, double spo2, double rr, double sys, double dia, double temp) _base;

    public PatientModel(Scenario scenario, int seed, double cycleSeconds = 300)
    {
        Scenario = scenario;
        _rng = new Random(seed);
        _cycleSeconds = cycleSeconds;
        _base = (
            hr: 68 + _rng.NextDouble() * 14,
            spo2: 97 + _rng.NextDouble() * 2,
            rr: 13 + _rng.NextDouble() * 4,
            sys: 118 + _rng.NextDouble() * 14,
            dia: 70 + _rng.NextDouble() * 8,
            temp: 36.5 + _rng.NextDouble() * 0.5);
        (HeartRate, SpO2, RespRate, Systolic, Diastolic, Temperature) = _base;
        _t = _rng.NextDouble() * cycleSeconds * 0.3; // beds don't move in lock-step
        _afProne = _rng.NextDouble() < 0.5;
    }

    /// <summary>0 → 1 → 0 over one cycle: 60% deterioration, 20% plateau, 20% recovery.</summary>
    public double Severity
    {
        get
        {
            if (Scenario == Scenario.Stable) return 0;
            double phase = _t % _cycleSeconds / _cycleSeconds;
            double s = phase < 0.6 ? phase / 0.6 : phase < 0.8 ? 1 : 1 - (phase - 0.8) / 0.2;
            return s * s * (3 - 2 * s); // smoothstep
        }
    }

    public void Step(double dt)
    {
        _t += dt;
        double s = Severity;
        var (hr, spo2, rr, sys, dia, temp) = _base;

        switch (Scenario)
        {
            case Scenario.Sepsis:
                hr += 48 * s; rr += 12 * s; sys -= 40 * s; dia -= 24 * s; temp += 2.5 * s; spo2 -= 4 * s;
                break;
            case Scenario.RespiratoryFailure:
                spo2 -= 14 * s; rr += 16 * s; hr += 24 * s;
                break;
            case Scenario.Bradycardia:
                hr -= 30 * s; sys -= 16 * s; dia -= 8 * s;
                break;
        }

        // norepinephrine: ~ +60 mmHg systolic per 0.1 mcg/kg/min, saturating
        double pressor = 45 * (1 - Math.Exp(-Vasopressor / 0.12));
        sys += pressor; dia += pressor * 0.55;

        OnOxygen = Ventilated || Scenario == Scenario.RespiratoryFailure && (OnOxygen ? s > 0.3 : SpO2 < 92);
        if (OnOxygen) spo2 += Ventilated ? 6 * s : 4; // oxygen helps, partially
        Acvpu = Scenario == Scenario.Sepsis && s > 0.9 ? 1 : 0;

        Rhythm = Scenario switch
        {
            Scenario.Sepsis => new RhythmState(_afProne && s > 0.5, s > 0.25 ? 14 * s : 0.3, s > 0.75 ? 0.25 : 0),
            Scenario.RespiratoryFailure => new RhythmState(false, s > 0.5 ? 4 * s : 0.3),
            _ => new RhythmState(false, 0.3),
        };
        if (Rhythm.AtrialFibrillation) hr += 12; // fast ventricular response

        HeartRate = Follow(HeartRate, hr, 0.25, 1.2, dt);
        SpO2 = Math.Min(100, Follow(SpO2, spo2, 0.2, 0.4, dt));
        RespRate = Follow(RespRate, rr, 0.25, 0.4, dt);
        Temperature = Follow(Temperature, temp, 0.05, 0.02, dt);

        // NIBP is intermittent on real monitors: a new cuff reading every 30 s.
        _nibpTimer -= dt;
        if (_nibpTimer <= 0)
        {
            _nibpTimer = 30;
            Systolic = sys + Gaussian() * 4;
            Diastolic = Math.Min(Systolic - 20, dia + Gaussian() * 3);
        }
    }

    /// <summary>Mean-reverting step towards target plus Gaussian noise.</summary>
    private double Follow(double current, double target, double rate, double noise, double dt) =>
        current + (target - current) * Math.Min(1, rate * dt) + Gaussian() * noise * Math.Sqrt(dt);

    private double Gaussian()
    {
        double u1 = 1.0 - _rng.NextDouble(), u2 = _rng.NextDouble();
        return Math.Sqrt(-2.0 * Math.Log(u1)) * Math.Cos(2 * Math.PI * u2);
    }
}
