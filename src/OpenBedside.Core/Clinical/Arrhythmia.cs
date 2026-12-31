namespace OpenBedside.Clinical;

/// <summary>One detected heartbeat. <paramref name="Type"/> is 'N' (normal/supraventricular) or 'V' (ventricular).</summary>
public sealed record Beat(DateTimeOffset At, char Type, double RrMs);

/// <summary>Rhythm interpretation over the last minute.</summary>
public sealed record RhythmStatus(
    string Label, double? HeartRate, double PvcPerMinute, int LongestVRun, bool VtRun,
    bool AtrialFibrillation, bool Asystole, double? Irregularity, int Beats, bool Learning);

/// <summary>
/// Real-time arrhythmia analysis on the raw lead-II samples the gateway receives, independent of the heart
/// rate the monitor reports. Educational, not validated — but built the way such detectors are built:
/// <list type="number">
/// <item><b>QRS detection</b> after Pan &amp; Tompkins (1985): five-point derivative → squaring → 150 ms moving-window
/// integration → adaptive signal/noise thresholds with a 200 ms refractory period and a 2 s learning phase.</item>
/// <item><b>Beat classification</b> by correlating each beat (−100…+120 ms around R) with a running template of
/// normal beats: low correlation = ventricular morphology.</item>
/// <item><b>Rhythm</b>: PVCs per minute, runs of ≥ 3 ventricular beats above 100/min (non-sustained VT),
/// atrial fibrillation from RR irregularity between normal beats, asystole when no QRS for 4 s.</item>
/// </list>
/// Feed it chunks in arrival order with <see cref="Process"/>; read <see cref="Status"/> from any thread.
/// </summary>
public sealed class ArrhythmiaDetector
{
    private readonly object _gate = new();
    private int _fs;
    private long _n;                         // samples processed
    private readonly List<double> _raw = []; // recent raw samples (µV), index base = _rawBase
    private long _rawBase;
    private readonly double[] _x = new double[5];
    private readonly Queue<double> _win = new();
    private double _winSum;
    private double _m1, _m2;                 // last two integrator outputs (peak picking)
    private double _spki, _npki, _thr;
    private double _learnMax, _learnSum;
    private long _learnCount;
    private long _lastQrs = long.MinValue / 2;
    private readonly List<long> _pending = []; // R positions waiting for enough samples to classify
    private readonly List<(long idx, double v)> _candidates = []; // sub-threshold peaks since the last QRS (for searchback)
    private readonly Queue<long> _qrsRr = new();                  // recent QRS-to-QRS intervals in samples
    private double[]? _template;
    private int _templateBeats;
    private readonly LinkedList<Beat> _beats = new();
    private long _lastR = -1;
    private DateTimeOffset _lastSampleAt;

    public static readonly TimeSpan AsystoleAfter = TimeSpan.FromSeconds(4);

    public void Process(ReadOnlySpan<short> samples, int sampleRate, DateTimeOffset receivedAt)
    {
        if (sampleRate <= 0 || samples.IsEmpty) return;
        lock (_gate)
        {
            if (sampleRate != _fs) Reset(sampleRate);
            int window = Math.Max(1, (int)(0.150 * _fs));
            long endN = _n + samples.Length;
            foreach (var s in samples)
            {
                _raw.Add(s);
                // five-point derivative (Pan–Tompkins): emphasises the QRS slope, kills baseline wander
                Array.Copy(_x, 0, _x, 1, 4);
                _x[0] = s;
                double d = (2 * _x[0] + _x[1] - _x[3] - 2 * _x[4]) / 8.0;
                double sq = d * d;
                _win.Enqueue(sq); _winSum += sq;
                if (_win.Count > window) _winSum -= _win.Dequeue();
                double m = _winSum / window;

                long idx = _n;
                if (idx < 2 * _fs)
                {
                    _learnMax = Math.Max(_learnMax, m); _learnSum += m; _learnCount++;
                    if (idx == 2 * _fs - 1) { _spki = _learnMax * 0.5; _npki = _learnSum / Math.Max(1, _learnCount) * 0.5; _thr = _npki + 0.25 * (_spki - _npki); }
                }
                else if (_m1 > _m2 && _m1 >= m) // local maximum of the integrator at idx-1
                {
                    if (_m1 > _thr && idx - 1 - _lastQrs > 0.2 * _fs)
                    {
                        _spki = 0.125 * _m1 + 0.875 * _spki;
                        AcceptQrs(idx - 1, window);
                    }
                    else
                    {
                        _npki = 0.125 * _m1 + 0.875 * _npki;
                        if (idx - 1 - _lastQrs > 0.2 * _fs) _candidates.Add((idx - 1, _m1));
                    }
                    _thr = _npki + 0.25 * (_spki - _npki);
                }

                // searchback (Pan–Tompkins): no QRS for 1.66 × the average RR → take the best earlier peak above half the threshold
                if (_qrsRr.Count >= 2 && idx - _lastQrs > 1.66 * _qrsRr.Average() && _candidates.Count > 0)
                {
                    var best = _candidates.MaxBy(c => c.v);
                    if (best.v > 0.5 * _thr)
                    {
                        _spki = 0.25 * best.v + 0.75 * _spki;
                        _thr = _npki + 0.25 * (_spki - _npki);
                        AcceptQrs(best.idx, window);
                    }
                    else _candidates.Clear();
                }
                _m2 = _m1; _m1 = m;
                _n++;
            }
            _lastSampleAt = receivedAt;

            // classify beats once 120 ms after R are available
            int post = (int)(0.12 * _fs);
            for (int i = 0; i < _pending.Count; i++)
            {
                long r = _pending[i];
                if (r + post >= _n) continue;
                Classify(r, receivedAt - TimeSpan.FromSeconds((double)(endN - r) / _fs));
                _pending.RemoveAt(i--);
            }

            // keep ~3 s of raw signal
            int keep = 3 * _fs;
            if (_raw.Count > keep) { int drop = _raw.Count - keep; _raw.RemoveRange(0, drop); _rawBase += drop; }
            while (_beats.Count > 0 && receivedAt - _beats.First!.Value.At > TimeSpan.FromSeconds(90)) _beats.RemoveFirst();
        }
    }

    private void AcceptQrs(long peak, int window)
    {
        if (_lastQrs > 0) { _qrsRr.Enqueue(peak - _lastQrs); while (_qrsRr.Count > 8) _qrsRr.Dequeue(); }
        _lastQrs = peak;
        _candidates.Clear();
        long r = LocateR(peak, window);
        // searchback can find a beat older than one still pending; keep the queue in time order
        int at = _pending.FindIndex(p => p > r);
        if (at < 0) _pending.Add(r); else _pending.Insert(at, r);
    }

    private void Reset(int fs)
    {
        _fs = fs; _n = 0; _raw.Clear(); _rawBase = 0; Array.Clear(_x); _win.Clear(); _winSum = 0; _m1 = _m2 = 0;
        _spki = _npki = _thr = 0; _learnMax = _learnSum = 0; _learnCount = 0; _lastQrs = long.MinValue / 2;
        _pending.Clear(); _candidates.Clear(); _qrsRr.Clear(); _template = null; _templateBeats = 0; _beats.Clear(); _lastR = -1;
    }

    private double Raw(long i) => i - _rawBase is var k && k >= 0 && k < _raw.Count ? _raw[(int)k] : 0;

    /// <summary>The integrator peaks after the QRS; the R wave is the largest deflection from baseline just before it.</summary>
    private long LocateR(long peak, int window)
    {
        long from = Math.Max(_rawBase, peak - window - 6), to = Math.Min(_rawBase + _raw.Count - 1, peak);
        double mean = 0; int c = 0;
        for (long i = from; i <= to; i++) { mean += Raw(i); c++; }
        mean /= Math.Max(1, c);
        long best = to; double bestV = -1;
        for (long i = from; i <= to; i++) { double v = Math.Abs(Raw(i) - mean); if (v > bestV) { bestV = v; best = i; } }
        return best;
    }

    private void Classify(long r, DateTimeOffset at)
    {
        int pre = (int)(0.10 * _fs), post = (int)(0.12 * _fs);
        var seg = new double[pre + post];
        for (int i = 0; i < seg.Length; i++) seg[i] = Raw(r - pre + i);
        double mean = seg.Average();
        for (int i = 0; i < seg.Length; i++) seg[i] -= mean;

        double rr = _lastR < 0 ? 0 : (r - _lastR) * 1000.0 / _fs;
        _lastR = r;
        char type = 'N';
        if (_template is null || _templateBeats < 4)
        {
            // learn the patient's normal morphology from the first beats
            _template = _template is null ? seg : [.. _template.Zip(seg, (a, b) => (a * _templateBeats + b) / (_templateBeats + 1))];
            _templateBeats++;
        }
        else
        {
            double corr = Correlation(seg, _template);
            if (corr < 0.75) type = 'V';
            else for (int i = 0; i < seg.Length; i++) _template[i] = 0.92 * _template[i] + 0.08 * seg[i];
        }
        _beats.AddLast(new Beat(at, type, rr));
    }

    private static double Correlation(double[] a, double[] b)
    {
        double sab = 0, saa = 0, sbb = 0;
        for (int i = 0; i < a.Length; i++) { sab += a[i] * b[i]; saa += a[i] * a[i]; sbb += b[i] * b[i]; }
        return saa == 0 || sbb == 0 ? 0 : sab / Math.Sqrt(saa * sbb);
    }

    public IReadOnlyList<Beat> Beats(DateTimeOffset from, DateTimeOffset to)
    {
        lock (_gate) return [.. _beats.Where(b => b.At >= from && b.At <= to)];
    }

    public IReadOnlyList<Beat> RecentBeats(int max = 200)
    {
        lock (_gate) return [.. _beats.Skip(Math.Max(0, _beats.Count - max))];
    }

    public RhythmStatus Status(DateTimeOffset now)
    {
        lock (_gate)
        {
            bool learning = _fs == 0 || _n < 3 * _fs || _templateBeats < 4;
            bool signal = _fs > 0 && now - _lastSampleAt < TimeSpan.FromSeconds(2);
            var minute = _beats.Where(b => now - b.At <= TimeSpan.FromSeconds(60)).ToList();
            var last = _beats.Last?.Value;
            bool asystole = !learning && signal && (last is null ? false : now - last.At > AsystoleAfter);
            if (learning || !signal) return new RhythmStatus(signal ? "Learning" : "No ECG", null, 0, 0, false, false, false, null, minute.Count, true);

            var rrs = minute.Where(b => b.RrMs > 0).Select(b => b.RrMs).TakeLast(8).ToList();
            double? hr = asystole ? 0 : rrs.Count >= 3 ? 60000 / rrs.Average() : null;

            double span = minute.Count == 0 ? 60 : Math.Clamp((now - minute[0].At).TotalSeconds, 10, 60);
            double pvc = minute.Count(b => b.Type == 'V') * 60 / span;

            // runs of ventricular beats in the last 10 s
            int longest = 0, run = 0; double runRr = 0; bool vt = false;
            foreach (var b in minute.Where(b => now - b.At <= TimeSpan.FromSeconds(10)))
            {
                if (b.Type == 'V') { run++; if (run > 1) runRr += b.RrMs; longest = Math.Max(longest, run); if (run >= 3 && 60000 / (runRr / (run - 1)) > 100) vt = true; }
                else { run = 0; runRr = 0; }
            }

            // AF: irregularity of RR between consecutive normal beats (intervals touching a PVC excluded)
            var nn = new List<double>();
            var arr = minute.ToList();
            for (int i = 1; i < arr.Count; i++)
                if (arr[i].Type == 'N' && arr[i - 1].Type == 'N' && arr[i].RrMs > 0) nn.Add(arr[i].RrMs);
            nn = nn.TakeLast(30).ToList();
            double? irregularity = null;
            bool af = false;
            if (nn.Count >= 12)
            {
                double meanAbsDiff = nn.Zip(nn.Skip(1), (a, b) => Math.Abs(b - a)).Average();
                irregularity = meanAbsDiff / nn.Average();
                af = irregularity > 0.09;
            }

            string label = asystole ? "Asystole"
                : vt ? $"V-tach run ({longest} beats)"
                : af ? "Atrial fibrillation"
                : hr > 100 ? "Sinus tachycardia" : hr < 60 ? "Sinus bradycardia" : "Sinus rhythm";
            return new RhythmStatus(label, hr is null ? null : Math.Round(hr.Value), Math.Round(pvc, 1), longest, vt, af, asystole,
                irregularity is null ? null : Math.Round(irregularity.Value, 3), minute.Count, false);
        }
    }
}
