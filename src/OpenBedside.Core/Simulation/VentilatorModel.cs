namespace OpenBedside.Simulation;

/// <summary>
/// Volume-controlled ventilation (VC-AC) on a single-compartment lung:
/// P_aw = PEEP + V/C + R·Flow during inspiration (constant flow), passive exponential exhalation
/// with τ = R·C. As the patient's lung stiffens (severity ↑), compliance falls, so peak pressure rises —
/// exactly what triggers a high-pressure alarm on a real ventilator.
/// </summary>
public sealed class VentilatorModel
{
    private readonly Random _rng;
    private double _tInBreath;
    private double _disconnectLeft;

    public string Mode { get; } = "VC-AC";
    public double RrSet { get; private set; } = 16;
    public double VtSet { get; private set; } = 450;     // mL
    public double Peep { get; private set; } = 6;        // cmH2O
    public double FiO2 { get; private set; } = 40;       // %
    public double Ti { get; } = 1.0;                     // s
    public double Compliance { get; private set; } = 45; // mL/cmH2O
    public double Resistance { get; private set; } = 10; // cmH2O/(L/s)

    public double PeakPressure { get; private set; }
    public double PlateauPressure { get; private set; }
    public double ExhaledVt { get; private set; }
    public double MinuteVolume => ExhaledVt * RrSet / 1000.0;
    public bool Disconnected => _disconnectLeft > 0;

    public VentilatorModel(int seed) { _rng = new Random(seed); Update(0); }

    /// <summary>Advance physiology/settings once per second.</summary>
    public void Step(double dt, double severity, bool allowEvents)
    {
        // clinician response: more PEEP and oxygen as the lung gets worse
        Compliance = 45 - 23 * severity + (_rng.NextDouble() - 0.5);
        Peep = Math.Round(6 + 6 * severity);
        FiO2 = Math.Round((40 + 45 * severity) / 5) * 5;
        RrSet = severity > 0.5 ? 20 : 16;

        if (_disconnectLeft > 0) _disconnectLeft -= dt;
        else if (allowEvents && _rng.NextDouble() < dt / 600) _disconnectLeft = 15; // ~every 10 min: circuit disconnect for 15 s
        Update(severity);
    }

    private void Update(double severity)
    {
        double flowInsp = VtSet / 1000.0 / Ti; // L/s
        PlateauPressure = Peep + VtSet / Compliance;
        PeakPressure = PlateauPressure + Resistance * flowInsp + (_rng.NextDouble() - 0.5) * 0.8;
        ExhaledVt = VtSet * (0.97 + _rng.NextDouble() * 0.05);
        if (Disconnected) { PeakPressure = 0.8; PlateauPressure = 0; ExhaledVt = 0; }
        _ = severity;
    }

    /// <summary>Airway pressure (cmH2O) and flow (L/min) samples.</summary>
    public (double[] pressure, double[] flow) Waveform(int count, int sampleRate)
    {
        var p = new double[count];
        var f = new double[count];
        double period = 60.0 / RrSet;
        double c = Compliance / 1000.0;           // L/cmH2O
        double tau = Resistance * c;              // s
        double vt = VtSet / 1000.0;               // L
        double flowInsp = vt / Ti;                // L/s
        for (int i = 0; i < count; i++)
        {
            if (Disconnected) { p[i] = 0.3 * _rng.NextDouble(); f[i] = 0; }
            else if (_tInBreath < Ti)
            {
                double v = flowInsp * _tInBreath;
                p[i] = Peep + v / c + Resistance * flowInsp;
                f[i] = flowInsp * 60;
            }
            else
            {
                double te = _tInBreath - Ti;
                double v = vt * Math.Exp(-te / tau);
                p[i] = Peep + 0.15 * (v / c);     // circuit pressure falls quickly to PEEP
                f[i] = -(v / tau) * 60;
            }
            p[i] += (_rng.NextDouble() - 0.5) * 0.2;
            _tInBreath += 1.0 / sampleRate;
            if (_tInBreath >= period) _tInBreath -= period;
        }
        return (p, f);
    }
}
