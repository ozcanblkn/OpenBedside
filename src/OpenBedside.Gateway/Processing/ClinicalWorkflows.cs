using System.Collections.Concurrent;
using System.Globalization;
using OpenBedside.Clinical;
using OpenBedside.Hl7;
using OpenBedside.Protocol;

namespace OpenBedside.Gateway;

// ============================================================================================
//  Audit trail: who did what, when. Acknowledgements, limit changes, validations, strips.
// ============================================================================================

public sealed record AuditEntry(long Id, DateTimeOffset At, string User, string Action, string? Bed, string Detail);

public sealed class AuditLog(int capacity = 1000)
{
    private readonly object _gate = new();
    private readonly LinkedList<AuditEntry> _entries = new();
    private long _id;

    public AuditEntry Add(string user, string action, string? bed, string detail)
    {
        var e = new AuditEntry(Interlocked.Increment(ref _id), DateTimeOffset.UtcNow, user, action, bed, detail);
        lock (_gate)
        {
            _entries.AddFirst(e);
            while (_entries.Count > capacity) _entries.RemoveLast();
        }
        return e;
    }

    public IReadOnlyList<AuditEntry> Recent(int max = 200, string? bed = null)
    {
        lock (_gate) return [.. _entries.Where(e => bed is null || string.Equals(e.Bed, bed, StringComparison.OrdinalIgnoreCase)).Take(max)];
    }

    /// <summary>The signed-in user; scripts calling open endpoints may name themselves in an X-User header.</summary>
    public static string UserFrom(HttpContext http)
    {
        if (http.User.Identity is { IsAuthenticated: true, Name: { } signedIn }) return signedIn;
        var u = http.Request.Headers["X-User"].ToString().Trim();
        return u.Length is > 0 and <= 60 ? u : "ICU nurse (demo)";
    }
}

// ============================================================================================
//  Alarm strips ("full disclosure"): the waveform around an alarm, cut from the bed's recorder.
// ============================================================================================

public sealed record StripVitals(double? Hr, double? SpO2, double? Sys, double? Dia, double? Map, double? Rr, double? Temp, int? News2);

public sealed record Strip(
    string Id, string Bed, string? Patient, string Reason, string? AlarmId, string? Priority,
    DateTimeOffset Trigger, DateTimeOffset Start, DateTimeOffset End,
    IReadOnlyList<WaveSegment> Channels, StripVitals Vitals, IReadOnlyList<Beat>? Beats = null, string? Rhythm = null);

public sealed class StripStore(int capacity = 200)
{
    /// <summary>Seconds of waveform kept before and after the trigger.</summary>
    public const double Before = 10, After = 5;

    private sealed record Pending(DateTimeOffset Due, string Bed, string Reason, string? AlarmId, string? Priority, DateTimeOffset Trigger, StripVitals Vitals, string? Patient);

    private readonly ConcurrentDictionary<string, Strip> _strips = new();
    private readonly ConcurrentQueue<string> _order = new();
    private readonly List<Pending> _pending = [];
    private readonly object _gate = new();
    private long _seq;

    public static StripVitals VitalsOf(BedState b) => new(
        b.Value(VitalParameter.HeartRate), b.Value(VitalParameter.SpO2), b.Value(VitalParameter.NibpSystolic),
        b.Value(VitalParameter.NibpDiastolic), b.Value(VitalParameter.NibpMean), b.Value(VitalParameter.RespRate),
        b.Value(VitalParameter.Temperature), b.News2?.Total);

    /// <summary>Schedule a strip: it is cut <see cref="After"/> seconds after the trigger so the event is centred.</summary>
    public void Schedule(BedState bed, string reason, string? alarmId, string? priority, DateTimeOffset trigger)
    {
        lock (_gate) _pending.Add(new(trigger.AddSeconds(After), bed.Bed, reason, alarmId, priority, trigger, VitalsOf(bed), bed.Patient?.DisplayName));
    }

    /// <summary>Cut every strip whose post-trigger window has passed. Returns the new strips.</summary>
    public IReadOnlyList<Strip> ProcessDue(WardState ward, DateTimeOffset now)
    {
        List<Pending> due;
        lock (_gate)
        {
            due = _pending.Where(p => p.Due <= now).ToList();
            _pending.RemoveAll(p => p.Due <= now);
        }
        var made = new List<Strip>();
        foreach (var p in due)
        {
            if (ward.Get(p.Bed) is not { } bed) continue;
            if (Cut(bed, p.Reason, p.AlarmId, p.Priority, p.Trigger, p.Vitals, p.Patient) is { } s) made.Add(s);
        }
        return made;
    }

    /// <summary>Cut a strip right now from what the recorder holds (manual "record" button: the last 15 s).</summary>
    public Strip? CutNow(BedState bed, string reason, DateTimeOffset now) =>
        Cut(bed, reason, null, null, now.AddSeconds(-After), VitalsOf(bed), bed.Patient?.DisplayName);

    private Strip? Cut(BedState bed, string reason, string? alarmId, string? priority, DateTimeOffset trigger, StripVitals vitals, string? patient)
    {
        var from = trigger.AddSeconds(-Before);
        var to = trigger.AddSeconds(After);
        var channels = new[] { (int)WaveChannel.EcgII, (int)WaveChannel.Pleth }
            .Select(ch => bed.Waves.Cut(ch, from, to)).OfType<WaveSegment>().ToList();
        if (channels.Count == 0) return null;
        var strip = new Strip($"ST{Interlocked.Increment(ref _seq):00000}", bed.Bed, patient, reason, alarmId, priority, trigger, from, to, channels, vitals,
            bed.Rhythm.Beats(from, to), bed.Rhythm.Status(to) is { Learning: false } rs ? rs.Label : null);
        _strips[strip.Id] = strip;
        _order.Enqueue(strip.Id);
        while (_order.Count > capacity && _order.TryDequeue(out var old)) _strips.TryRemove(old, out _);
        return strip;
    }

    public Strip? Get(string id) => _strips.TryGetValue(id, out var s) ? s : null;

    public Strip? ForAlarm(string alarmId) => _strips.Values.FirstOrDefault(s => s.AlarmId == alarmId);

    public IReadOnlyList<Strip> Recent(string? bed = null, int max = 50) =>
        [.. _strips.Values.Where(s => bed is null || s.Bed.Equals(bed, StringComparison.OrdinalIgnoreCase)).OrderByDescending(s => s.Trigger).Take(max)];

    /// <summary>Summary without samples, for lists.</summary>
    public static object Summary(Strip s) => new
    {
        s.Id, s.Bed, s.Patient, s.Reason, s.AlarmId, s.Priority, s.Trigger, s.Start, s.End, s.Vitals,
        seconds = (s.End - s.Start).TotalSeconds,
    };
}

// ============================================================================================
//  Flowsheet (PDMS charting): device data condensed into columns a nurse checks and validates.
//  Unvalidated device data goes out as OBX-11 "R"; a validated column goes out once as "F".
// ============================================================================================

public sealed record FlowCell(double? Value, double? Min, double? Max, bool Artifact);

public sealed record FlowColumn(long Start, long End, bool Complete, int Points, IReadOnlyDictionary<string, FlowCell> Cells, double IntakeMl, Validation? Validated);

public static class Flowsheet
{
    /// <summary>Rows in display order: key, label, unit, decimals, artefact threshold (an isolated jump bigger than this from the column median is flagged).</summary>
    public static readonly (string Key, string Label, string Unit, int Decimals, double Spike)[] Rows =
    [
        ("hr", "Heart rate", "bpm", 0, 30),
        ("spo2", "SpO₂", "%", 0, 8),
        ("rr", "Resp. rate", "rpm", 0, 10),
        ("sys", "NIBP sys", "mmHg", 0, 35),
        ("dia", "NIBP dia", "mmHg", 0, 25),
        ("map", "NIBP mean", "mmHg", 0, 25),
        ("temp", "Temperature", "°C", 1, 1.0),
        ("ppeak", "Ppeak", "cmH₂O", 0, 12),
        ("news2", "NEWS2", "", 0, double.PositiveInfinity),
    ];

    private static double? Pick(TrendPoint p, string key) => key switch
    {
        "hr" => p.Hr, "spo2" => p.SpO2, "rr" => p.Rr, "sys" => p.Sys, "dia" => p.Dia, "map" => p.Map,
        "temp" => p.Temp, "ppeak" => p.PPeak, "news2" => p.News2, _ => null,
    };

    public static IReadOnlyList<FlowColumn> Build(IReadOnlyList<TrendPoint> trend, int intervalSeconds, DateTimeOffset now,
        IReadOnlyDictionary<long, Validation>? validations = null, int maxColumns = 12)
    {
        if (trend.Count == 0 || intervalSeconds <= 0) return [];
        long w = intervalSeconds * 1000L;
        long nowMs = now.ToUnixTimeMilliseconds();
        var columns = new List<FlowColumn>();

        // index of each point so the intake delta can look at the previous point, even across columns
        var groups = trend.Select((p, i) => (p, i)).GroupBy(x => x.p.T / w * w).OrderBy(g => g.Key).ToList();
        foreach (var g in groups.TakeLast(maxColumns))
        {
            var pts = g.Select(x => x.p).ToList();
            var cells = new Dictionary<string, FlowCell>();
            foreach (var row in Rows)
            {
                var vals = pts.Select(p => Pick(p, row.Key)).ToList();
                cells[row.Key] = Cell(vals, row.Spike);
            }

            double intake = 0;
            foreach (var (p, i) in g)
            {
                if (i == 0 || p.Infused is not { } now2 || trend[i - 1].Infused is not { } before) continue;
                double d = now2 - before;
                if (d > 0 && d < 50) intake += d; // negative = bag change; huge = new pump appeared
            }
            columns.Add(new FlowColumn(g.Key, g.Key + w, g.Key + w <= nowMs, pts.Count, cells, Math.Round(intake, 1),
                validations is not null && validations.TryGetValue(g.Key, out var v) ? v : null));
        }
        return columns;
    }

    /// <summary>
    /// Median of the column, ignoring isolated spikes: a sample that jumps more than <paramref name="spike"/> away from
    /// the median <i>and</i> from both neighbours is treated as artefact (motion, probe off) and flagged for the nurse.
    /// </summary>
    public static FlowCell Cell(IReadOnlyList<double?> values, double spike)
    {
        var present = values.Select((v, i) => (v, i)).Where(x => x.v is not null).Select(x => (v: x.v!.Value, x.i)).ToList();
        if (present.Count == 0) return new FlowCell(null, null, null, false);
        double median = Median(present.Select(x => x.v));
        var clean = new List<double>();
        bool artifact = false;
        for (int k = 0; k < present.Count; k++)
        {
            double v = present[k].v;
            bool farFromMedian = Math.Abs(v - median) > spike;
            bool farFromPrev = k == 0 || Math.Abs(v - present[k - 1].v) > spike;
            bool farFromNext = k == present.Count - 1 || Math.Abs(v - present[k + 1].v) > spike;
            if (farFromMedian && farFromPrev && farFromNext && present.Count >= 3) artifact = true;
            else clean.Add(v);
        }
        if (clean.Count == 0) clean = [.. present.Select(x => x.v)];
        return new FlowCell(Median(clean), present.Min(x => x.v), present.Max(x => x.v), artifact);
    }

    private static double Median(IEnumerable<double> xs)
    {
        var a = xs.OrderBy(x => x).ToArray();
        return a.Length % 2 == 1 ? a[a.Length / 2] : (a[a.Length / 2 - 1] + a[a.Length / 2]) / 2;
    }

    /// <summary>OBX items for a validated column: the medians, coded like the live data, plus fluid intake.</summary>
    public static IEnumerable<ObxItem> Observations(FlowColumn c, string deviceId)
    {
        var map = new (string key, VitalParameter p)[]
        {
            ("hr", VitalParameter.HeartRate), ("spo2", VitalParameter.SpO2), ("rr", VitalParameter.RespRate),
            ("sys", VitalParameter.NibpSystolic), ("dia", VitalParameter.NibpDiastolic), ("map", VitalParameter.NibpMean),
            ("temp", VitalParameter.Temperature),
        };
        var readings = map.Where(m => c.Cells[m.key].Value is not null).Select(m => new VitalReading(m.p, c.Cells[m.key].Value!.Value));
        foreach (var o in ObxItem.FromVitals(readings, deviceId)) yield return o;
        if (c.Cells["ppeak"].Value is { } pp)
            yield return new("151957", "MDC_PRESS_AWAY_INSP_PEAK", "MDC", "NM", pp.ToString("F0", CultureInfo.InvariantCulture), "cm[H2O]", "cmH2O", deviceId);
        yield return new("OB_FLUID_IN", "IV intake (infusions) in interval", "L", "NM", c.IntakeMl.ToString("F1", CultureInfo.InvariantCulture), "mL", "mL", deviceId);
    }
}

// ============================================================================================
//  SBAR handover: the shift-change summary nurses otherwise write by hand from five screens.
// ============================================================================================

public static class Handover
{
    private static readonly string[] Vasopressors = ["norepinephrine", "noradrenaline", "vasopressin", "epinephrine", "adrenaline", "dopamine"];

    public sealed record Stat(string Label, string Unit, double? Min, double? Median, double? Max, int Decimals);

    public static object Build(BedState b, IReadOnlyList<Alarm> activeAlarms, IReadOnlyList<Alarm> history, GatewayOptions o, DateTimeOffset now)
    {
        var trend = b.Trend();
        var p = b.Patient;
        var hourAgo = now.AddHours(-1);
        var lastHour = trend.Where(t => t.T >= hourAgo.ToUnixTimeMilliseconds()).ToList();
        var news = lastHour.Where(t => t.News2 is not null).Select(t => t.News2!.Value).ToList();
        int? newsDelta = news.Count >= 2 && b.News2 is { } nn ? nn.Total - news[0] : null;
        var alarmsLastHour = history.Where(a => a.Bed == b.Bed && a.RaisedAt >= hourAgo).ToList();
        double intake = Flowsheet.Build(trend, 3600, now, null, 2).Where(c => c.End > hourAgo.ToUnixTimeMilliseconds()).Sum(c => c.IntakeMl);
        var columns = Flowsheet.Build(trend, o.ChartIntervalSeconds, now, b.Validations, 60);
        int unvalidated = columns.Count(c => c.Complete && c.Validated is null);

        Stat S(string label, string unit, Func<TrendPoint, double?> f, int d)
        {
            var v = lastHour.Select(f).OfType<double>().OrderBy(x => x).ToList();
            return v.Count == 0 ? new(label, unit, null, null, null, d) : new(label, unit, v[0], v[v.Count / 2], v[^1], d);
        }

        var recs = new List<(string level, string text)>();
        if (b.News2 is { } n2)
        {
            var level = n2.Risk switch { News2Risk.High => "high", News2Risk.Medium => "medium", News2Risk.LowMedium => "medium", _ => "low" };
            recs.Add((level, $"NEWS2 {n2.Total}: {n2.ClinicalResponse.ToLowerInvariant()}."));
        }
        if (newsDelta >= 2) recs.Add(("high", $"NEWS2 rose by {newsDelta} in the last hour: reassess the patient, not just the number."));
        var map = b.Value(VitalParameter.NibpMean);
        var pressor = b.PumpList.FirstOrDefault(x => Vasopressors.Any(v => x.Drug.Contains(v, StringComparison.OrdinalIgnoreCase)));
        if (map < b.Limits.MapLow && pressor is not null)
            recs.Add(("high", $"MAP {map:0} mmHg below target on {pressor.Drug} {pressor.Dose:0.###} {pressor.DoseUnit}: review vasopressor dose and volume status."));
        else if (map < b.Limits.MapLow)
            recs.Add(("medium", $"MAP {map:0} mmHg below the alarm limit ({b.Limits.MapLow:0}) with no vasopressor running."));
        if (b.Vent is { Disconnected: false } v)
        {
            if (v.PlateauPressure > 30) recs.Add(("high", $"Plateau pressure {v.PlateauPressure:0} cmH₂O (> 30), compliance {v.Compliance:0} mL/cmH₂O: lung-protective settings, check for secretions or bronchospasm."));
            if (v.FiO2 >= 60) recs.Add(("medium", $"FiO₂ {v.FiO2:0} % with PEEP {v.Peep:0}: high oxygen requirement, discuss PEEP strategy."));
        }
        foreach (var pump in b.PumpList)
        {
            if (pump.State is "NEAREND" or "KVO") recs.Add(("medium", $"Pump {pump.Channel} ({pump.Drug}) {(pump.State == "KVO" ? "finished, running KVO" : $"near end, {pump.Vtbi:0.#} mL left")}: prepare the next syringe or bag."));
            if (pump.State == "OCCLUSION") recs.Add(("high", $"Pump {pump.Channel} ({pump.Drug}) occluded: check the line and the cannula."));
        }
        if (b.Value(VitalParameter.Temperature) > 38.5) recs.Add(("low", "Febrile: consider cultures and source control per local protocol."));
        if (alarmsLastHour.Count >= 10) recs.Add(("low", $"{alarmsLastHour.Count} alarms in the last hour: check whether the limits suit this patient."));
        if (b.Limits != AlarmLimits.Default) recs.Add(("low", $"Custom alarm limits in place ({b.Limits.DiffFrom(AlarmLimits.Default)})."));
        if (unvalidated > 0) recs.Add(("low", $"{unvalidated} flowsheet column{(unvalidated == 1 ? "" : "s")} not yet validated."));
        if (recs.Count == 0) recs.Add(("low", "Stable. Continue routine monitoring."));

        return new
        {
            bed = b.Bed,
            generatedAt = now,
            situation = new
            {
                patient = p is null ? null : new { p.DisplayName, p.Mrn, p.Sex, p.BirthDate, p.VisitNumber },
                news2 = b.News2 is null ? null : new { b.News2.Total, risk = b.News2.Risk.ToString(), response = b.News2.ClinicalResponse, delta = newsDelta },
                activeAlarms = activeAlarms.Where(a => a.Bed == b.Bed).Select(Dashboard.AlarmDto),
            },
            background = new
            {
                admittedAt = b.AdmittedAt,
                ventilated = b.Vent is not null,
                vent = b.Vent,
                infusions = b.PumpList.Select(x => new { x.Channel, x.Drug, x.Dose, x.DoseUnit, x.Rate, x.Vtbi, x.State }),
                limits = b.Limits,
                customLimits = b.Limits != AlarmLimits.Default,
            },
            assessment = new
            {
                vitals = new[]
                {
                    S("Heart rate", "bpm", t => t.Hr, 0), S("SpO₂", "%", t => t.SpO2, 0), S("Resp. rate", "rpm", t => t.Rr, 0),
                    S("MAP", "mmHg", t => t.Map, 0), S("Temperature", "°C", t => t.Temp, 1), S("Ppeak", "cmH₂O", t => t.PPeak, 0),
                },
                news2Trend = news,
                alarms = alarmsLastHour.GroupBy(a => a.Text).Select(g => new { text = g.Key, count = g.Count(), priority = g.Max(a => a.Priority).ToString() })
                    .OrderByDescending(x => x.count),
                intakeLastHourMl = Math.Round(intake, 0),
                trendMinutes = lastHour.Count == 0 ? 0 : (int)Math.Round((now.ToUnixTimeMilliseconds() - lastHour[0].T) / 60000.0),
            },
            recommendation = recs.Select(r => new { r.level, r.text }),
        };
    }
}
