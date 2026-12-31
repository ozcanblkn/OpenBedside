namespace OpenBedside.Simulation;

/// <summary>Underlying cardiac rhythm the synthesiser should produce.</summary>
/// <param name="AtrialFibrillation">No P waves, fibrillatory baseline, irregularly irregular RR.</param>
/// <param name="PvcPerMinute">Premature ventricular complexes: early, wide, no P wave, compensatory pause.</param>
/// <param name="RunChance">Probability that a PVC starts a run of 3–6 (non-sustained VT at ~160/min).</param>
public readonly record struct RhythmState(bool AtrialFibrillation = false, double PvcPerMinute = 0, double RunChance = 0)
{
    public static RhythmState Sinus => default;
}

/// <summary>One chunk of monitor waveforms, sample-aligned.</summary>
public sealed record WaveChunk(short[] Ecg, short[] Pleth, short[] Resp);

/// <summary>
/// Synthetic monitor waveforms sharing one beat clock:
/// <list type="bullet">
/// <item>ECG lead II — sum of Gaussian P, Q, R, S, T waves (in the spirit of McSharry et al. 2003), HRV,
/// baseline wander and noise; QRS width fixed, QT scaled with √RR (Bazett).</item>
/// <item>SpO2 plethysmogram — systolic upstroke ~200 ms after the R wave plus a dicrotic wave; amplitude
/// shrinks with poor perfusion.</item>
/// <item>Impedance respiration — asymmetric breathing curve at the current respiratory rate.</item>
/// </list>
/// </summary>
public sealed class EcgSynth(int sampleRate, int seed)
{
    private readonly Random _rng = new(seed);
    private double _tInBeat;      // seconds since the current beat started
    private double _rr = 0.8;     // current beat length in seconds
    private double _prevRr = 0.8;
    private double _tGlobal;
    private double _respPhase;
    private bool _ventricular;     // the current beat is a PVC
    private bool _nextVentricular; // the next beat will be a PVC (this beat is shortened so it comes early)
    private int _runLeft;          // PVCs still to come in a run
    private double _pulseAmp = 1, _prevPulseAmp = 1;
    private double _fPhase;

    public int SampleRate { get; } = sampleRate;

    /// <summary>ECG only, in microvolts.</summary>
    public short[] Next(int count, double heartRate) => NextChunk(count, heartRate, 15, 1.0).Ecg;

    /// <summary>Type of each beat started so far (true = ventricular), for tests.</summary>
    public List<(double At, bool Ventricular)> BeatLog { get; } = [];
    public bool LogBeats { get; init; }

    /// <param name="perfusion">0..1 — scales the pleth amplitude.</param>
    public WaveChunk NextChunk(int count, double heartRate, double respRate, double perfusion, RhythmState rhythm = default)
    {
        var ecg = new short[count];
        var pleth = new short[count];
        var resp = new short[count];
        double dt = 1.0 / SampleRate;
        for (int i = 0; i < count; i++)
        {
            if (_tInBeat >= _rr)
            {
                _tInBeat -= _rr;
                _prevRr = _rr;
                _prevPulseAmp = _pulseAmp;
                double target = 60.0 / Math.Clamp(heartRate, 20, 250);
                bool wasVentricular = _ventricular;
                _ventricular = _nextVentricular;
                if (LogBeats) BeatLog.Add((_tGlobal + 0.30, _ventricular));

                // decide the NEXT beat now, so this one can be shortened when a PVC follows
                if (_runLeft > 0) { _nextVentricular = true; _runLeft--; }
                else if (_rng.NextDouble() < rhythm.PvcPerMinute / Math.Max(30, heartRate))
                {
                    _nextVentricular = true;
                    if (_rng.NextDouble() < rhythm.RunChance) _runLeft = 2 + _rng.Next(4); // run of 3–6
                }
                else _nextVentricular = false;

                double rr = rhythm.AtrialFibrillation
                    ? target * (0.6 + _rng.NextDouble() * 0.8)                       // irregularly irregular
                    : target * (1 + (_rng.NextDouble() - 0.5) * 0.04);               // ±2% HRV
                if (_nextVentricular && _ventricular) rr = 60.0 / 160;               // inside a run: VT ~160/min
                else if (_nextVentricular) rr = target * 0.62;                       // premature
                else if (_ventricular && !rhythm.AtrialFibrillation) rr = target * 1.35; // compensatory pause
                _rr = rr;
                // pulse: a PVC ejects little; the beat after a pause ejects more (post-extrasystolic potentiation)
                _pulseAmp = _ventricular ? 0.35 : wasVentricular ? 1.25 : 1;
            }

            double t = _tInBeat;
            double qt = 0.28 * Math.Sqrt(_rr);
            double mv = _ventricular
                ? Wave(t, 0.29, 0.026, 1.25) +         // wide R
                  Wave(t, 0.36, 0.030, -0.70) +        // deep S
                  Wave(t, 0.36 + qt, 0.060, -0.35)     // discordant T
                : (rhythm.AtrialFibrillation ? 0 : Wave(t, 0.16, 0.025, 0.12)) + // P (absent in AF)
                  Wave(t, 0.27, 0.008, -0.10) +        // Q
                  Wave(t, 0.30, 0.010, 1.10) +         // R
                  Wave(t, 0.33, 0.010, -0.25) +        // S
                  Wave(t, 0.30 + qt, 0.040, 0.30);     // T
            if (rhythm.AtrialFibrillation)
            {
                _fPhase += dt * 2 * Math.PI * (5.5 + (_rng.NextDouble() - 0.5) * 2); // f waves ~5–6 Hz
                mv += 0.035 * Math.Sin(_fPhase);
            }
            mv += 0.05 * Math.Sin(2 * Math.PI * 0.25 * _tGlobal); // baseline wander
            mv += (_rng.NextDouble() - 0.5) * 0.02;                // noise
            ecg[i] = Clamp(mv * 1000);

            // Pleth: pulse wave of this beat plus the tail of the previous one
            double sinceR = t - 0.30;
            double p = PulseWave(sinceR) * _pulseAmp + PulseWave(sinceR + _prevRr) * _prevPulseAmp;
            pleth[i] = Clamp((p * 900 * Math.Clamp(perfusion, 0.15, 1.2)) + (_rng.NextDouble() - 0.5) * 8);

            // Respiration: faster inspiration than expiration
            _respPhase += dt * Math.Clamp(respRate, 2, 60) / 60.0;
            if (_respPhase >= 1) _respPhase -= 1;
            double r = _respPhase < 0.4 ? Math.Sin(Math.PI * _respPhase / 0.4 / 2) : Math.Cos(Math.PI * (_respPhase - 0.4) / 0.6 / 2);
            resp[i] = Clamp((r - 0.5) * 900 + (_rng.NextDouble() - 0.5) * 10);

            _tInBeat += dt;
            _tGlobal += dt;
        }
        return new WaveChunk(ecg, pleth, resp);
    }

    private static double PulseWave(double s) => s < 0 ? 0 : Wave(s, 0.20, 0.060, 1.0) + Wave(s, 0.42, 0.080, 0.38);

    private static short Clamp(double v) => (short)Math.Clamp(Math.Round(v), short.MinValue, short.MaxValue);

    private static double Wave(double t, double center, double width, double amplitude)
    {
        double x = (t - center) / width;
        return amplitude * Math.Exp(-0.5 * x * x);
    }
}
