using System.Globalization;

namespace OpenBedside.Clinical;

/// <summary>IEC 60601-1-8 alarm priorities.</summary>
public enum AlarmPriority { Low = 1, Medium = 2, High = 3 }

public enum AlarmKind { Physiological, Technical }

/// <summary>A condition evaluated this tick: is it true right now, and what to show.</summary>
public sealed record AlarmCondition(string Code, string Text, AlarmPriority Priority, AlarmKind Kind, string Source, bool Active, string? Value = null, int DelaySeconds = 0);

public sealed class Alarm
{
    public required string Id { get; init; }
    public required string Bed { get; init; }
    public required string Code { get; init; }
    public required string Text { get; init; }
    public required AlarmPriority Priority { get; init; }
    public required AlarmKind Kind { get; init; }
    public required string Source { get; init; }
    public required DateTimeOffset RaisedAt { get; init; }
    public string? Value { get; set; }
    public DateTimeOffset? ClearedAt { get; set; }
    public DateTimeOffset? AcknowledgedAt { get; set; }
    public bool IsActive => ClearedAt is null;
}

public enum AlarmTransition { Raised, Cleared, Acknowledged }

public sealed record AlarmEvent(AlarmTransition Transition, Alarm Alarm);

/// <summary>
/// Stateful alarm engine. Turns per-tick conditions into raise/clear events with
/// <b>alarm condition delay</b> (a condition must persist before it alarms, cutting nuisance alarms
/// from motion artefacts) and acknowledgement. Thread-safe.
/// </summary>
public sealed class AlarmEngine(int historySize = 500)
{
    private readonly object _gate = new();
    private readonly Dictionary<(string bed, string code), DateTimeOffset> _pendingSince = [];
    private readonly Dictionary<(string bed, string code), Alarm> _active = [];
    private readonly LinkedList<Alarm> _history = new();
    private long _seq;

    public IReadOnlyList<AlarmEvent> Evaluate(string bed, DateTimeOffset now, IEnumerable<AlarmCondition> conditions)
    {
        var events = new List<AlarmEvent>();
        lock (_gate)
        {
            foreach (var c in conditions)
            {
                var key = (bed, c.Code);
                if (c.Active)
                {
                    if (_active.TryGetValue(key, out var existing)) { existing.Value = c.Value; continue; }
                    if (!_pendingSince.TryGetValue(key, out var since)) _pendingSince[key] = since = now;
                    if ((now - since).TotalSeconds < c.DelaySeconds) continue;

                    _pendingSince.Remove(key);
                    var alarm = new Alarm
                    {
                        Id = $"AL{++_seq:000000}", Bed = bed, Code = c.Code, Text = c.Text, Priority = c.Priority,
                        Kind = c.Kind, Source = c.Source, RaisedAt = now, Value = c.Value,
                    };
                    _active[key] = alarm;
                    _history.AddFirst(alarm);
                    while (_history.Count > historySize) _history.RemoveLast();
                    events.Add(new AlarmEvent(AlarmTransition.Raised, alarm));
                }
                else
                {
                    _pendingSince.Remove(key);
                    if (_active.Remove(key, out var alarm))
                    {
                        alarm.ClearedAt = now;
                        events.Add(new AlarmEvent(AlarmTransition.Cleared, alarm));
                    }
                }
            }
        }
        return events;
    }

    /// <summary>Clear every alarm of a bed whose source is gone (e.g. patient discharged).</summary>
    public IReadOnlyList<AlarmEvent> ClearBed(string bed, DateTimeOffset now, Func<Alarm, bool>? predicate = null)
    {
        lock (_gate)
        {
            var keys = _active.Where(kv => kv.Key.bed == bed && (predicate?.Invoke(kv.Value) ?? true)).Select(kv => kv.Key).ToList();
            var events = new List<AlarmEvent>();
            foreach (var k in keys)
            {
                var a = _active[k];
                _active.Remove(k);
                a.ClearedAt = now;
                events.Add(new AlarmEvent(AlarmTransition.Cleared, a));
            }
            foreach (var k in _pendingSince.Keys.Where(k => k.bed == bed).ToList()) _pendingSince.Remove(k);
            return events;
        }
    }

    public AlarmEvent? Acknowledge(string id, DateTimeOffset now)
    {
        lock (_gate)
        {
            var a = _active.Values.FirstOrDefault(x => x.Id == id);
            if (a is null || a.AcknowledgedAt is not null) return null;
            a.AcknowledgedAt = now;
            return new AlarmEvent(AlarmTransition.Acknowledged, a);
        }
    }

    public IReadOnlyList<Alarm> Active
    {
        get { lock (_gate) return [.. _active.Values.OrderByDescending(a => a.Priority).ThenBy(a => a.RaisedAt)]; }
    }

    public IReadOnlyList<Alarm> History(int max = 200) { lock (_gate) return [.. _history.Take(max)]; }
}

/// <summary>Default alarm limits for an adult ICU patient, and the conditions derived from them.</summary>
public static class AlarmRules
{
    public sealed record VitalSnapshot(double? Hr, double? SpO2, double? Rr, double? Sys, double? Map, double? Temp, int? News2);

    public sealed record VentSnapshot(double PeakPressure, double MinuteVolume, bool Disconnected, double FiO2);

    public sealed record PumpSnapshot(int Channel, string Drug, string State, int Battery);

    public static IEnumerable<AlarmCondition> Physiological(VitalSnapshot s, string source, AlarmLimits? limits = null)
    {
        var L = limits ?? AlarmLimits.Default;
        foreach (var c in Limit("HR_LOW", "Bradycardia", s.Hr, "bpm", v => v < L.HrLow - AlarmLimits.HighStep.HrLow, v => v < L.HrLow, source, 5)) yield return c;
        foreach (var c in Limit("HR_HIGH", "Tachycardia", s.Hr, "bpm", v => v > L.HrHigh + AlarmLimits.HighStep.HrHigh, v => v > L.HrHigh, source, 5)) yield return c;
        foreach (var c in Limit("SPO2_LOW", "SpO\u2082 low", s.SpO2, "%", v => v < L.SpO2Low - AlarmLimits.HighStep.SpO2Low, v => v < L.SpO2Low, source, 10)) yield return c;
        foreach (var c in Limit("RR_HIGH", "Respiratory rate high", s.Rr, "rpm", v => v > L.RrHigh + AlarmLimits.HighStep.RrHigh, v => v > L.RrHigh, source, 10)) yield return c;
        foreach (var c in Limit("RR_LOW", "Respiratory rate low", s.Rr, "rpm", v => v < L.RrLow - AlarmLimits.HighStep.RrLow, v => v < L.RrLow, source, 10)) yield return c;
        foreach (var c in Limit("MAP_LOW", "Hypotension (MAP)", s.Map, "mmHg", v => v < L.MapLow - AlarmLimits.HighStep.MapLow, v => v < L.MapLow, source, 0)) yield return c;
        foreach (var c in Limit("SYS_HIGH", "Hypertension", s.Sys, "mmHg", v => v > L.SysHigh + AlarmLimits.HighStep.SysHigh, v => v > L.SysHigh, source, 0)) yield return c;
        yield return new AlarmCondition("TEMP_HIGH", "Fever", AlarmPriority.Low, AlarmKind.Physiological, source,
            s.Temp > L.TempHigh, s.Temp is { } t ? string.Create(CultureInfo.InvariantCulture, $"{t:0.0} °C") : null, 30);
        yield return new AlarmCondition("NEWS2_HIGH", "NEWS2 high, emergency review", AlarmPriority.High, AlarmKind.Physiological, "NEWS2",
            s.News2 >= 7, s.News2 is { } n ? $"score {n}" : null, 0);
    }

    /// <summary>One code per limit direction; priority escalates from Medium to High in place.</summary>
    private static IEnumerable<AlarmCondition> Limit(string code, string text, double? v, string unit,
        Func<double, bool> high, Func<double, bool> medium, string source, int delay)
    {
        var value = v is { } x ? string.Create(CultureInfo.InvariantCulture, $"{x:0} {unit}") : null;
        bool isHigh = v is { } a && high(a);
        bool isMed = v is { } b && !isHigh && medium(b);
        yield return new AlarmCondition(code + "_H", text, AlarmPriority.High, AlarmKind.Physiological, source, isHigh, value, delay);
        yield return new AlarmCondition(code + "_M", text, AlarmPriority.Medium, AlarmKind.Physiological, source, isMed, value, delay);
    }

    public static IEnumerable<AlarmCondition> Ventilator(VentSnapshot v, string source)
    {
        yield return new AlarmCondition("VENT_DISC", "Ventilator: circuit disconnect", AlarmPriority.High, AlarmKind.Technical, source, v.Disconnected, null, 3);
        yield return new AlarmCondition("VENT_PAW_HIGH", "Ventilator: high airway pressure", AlarmPriority.High, AlarmKind.Physiological, source,
            !v.Disconnected && v.PeakPressure > 35, string.Create(CultureInfo.InvariantCulture, $"{v.PeakPressure:0} cmH₂O"), 3);
        yield return new AlarmCondition("VENT_MV_LOW", "Ventilator: low minute volume", AlarmPriority.Medium, AlarmKind.Physiological, source,
            !v.Disconnected && v.MinuteVolume < 4, string.Create(CultureInfo.InvariantCulture, $"{v.MinuteVolume:0.0} L/min"), 10);
    }

    public static IEnumerable<AlarmCondition> Pump(PumpSnapshot p, string source)
    {
        string who = $"Pump {p.Channel} ({p.Drug})";
        yield return new AlarmCondition($"PUMP{p.Channel}_OCCL", $"{who}: occlusion", AlarmPriority.High, AlarmKind.Technical, source, p.State == "OCCLUSION");
        yield return new AlarmCondition($"PUMP{p.Channel}_KVO", $"{who}: infusion complete — KVO", AlarmPriority.Medium, AlarmKind.Technical, source, p.State == "KVO");
        yield return new AlarmCondition($"PUMP{p.Channel}_NEAREND", $"{who}: near end", AlarmPriority.Low, AlarmKind.Technical, source, p.State == "NEAREND");
        yield return new AlarmCondition($"PUMP{p.Channel}_BATT", $"{who}: low battery", AlarmPriority.Low, AlarmKind.Technical, source, p.Battery < 15, $"{p.Battery}%");
    }

    /// <summary>Rhythm alarms from the gateway's own ECG analysis.</summary>
    public static IEnumerable<AlarmCondition> Rhythm(RhythmStatus? r, string source)
    {
        bool ok = r is { Learning: false };
        yield return new AlarmCondition("ARR_ASYSTOLE", "Asystole", AlarmPriority.High, AlarmKind.Physiological, source, ok && r!.Asystole);
        yield return new AlarmCondition("ARR_VTACH", "V-tach run", AlarmPriority.High, AlarmKind.Physiological, source, ok && r!.VtRun,
            ok ? string.Create(CultureInfo.InvariantCulture, $"{r!.LongestVRun} beats") : null);
        yield return new AlarmCondition("ARR_AFIB", "Atrial fibrillation", AlarmPriority.Medium, AlarmKind.Physiological, source, ok && r!.AtrialFibrillation,
            ok && r!.HeartRate is { } hr ? string.Create(CultureInfo.InvariantCulture, $"{hr:0} bpm") : null, 20);
        yield return new AlarmCondition("ARR_PVC", "Frequent PVCs", AlarmPriority.Low, AlarmKind.Physiological, source, ok && r!.PvcPerMinute > 10,
            ok ? string.Create(CultureInfo.InvariantCulture, $"{r!.PvcPerMinute:0}/min") : null, 10);
    }

    public static AlarmCondition Offline(string code, string device, bool offline) =>
        new(code, $"{device}: no communication", AlarmPriority.Medium, AlarmKind.Technical, device, offline, null, 0);
}
