using System.Collections.Concurrent;
using OpenBedside.Clinical;
using OpenBedside.Hl7;
using OpenBedside.Protocol;

namespace OpenBedside.Gateway;

public sealed class PumpRackOptions
{
    public string Host { get; set; } = "127.0.0.1";
    public int Port { get; set; }
    public string Bed { get; set; } = "";
}

public sealed class GatewayOptions
{
    /// <summary>TCP port patient monitors connect to (BSP).</summary>
    public int BspPort { get; set; } = 5600;
    /// <summary>UDP port ventilators send VNT sentences to.</summary>
    public int VentilatorPort { get; set; } = 5601;
    /// <summary>MLLP port the HIS sends ADT to.</summary>
    public int AdtPort { get; set; } = 2575;
    /// <summary>Infusion-pump racks behind serial device servers; the gateway connects and polls them.</summary>
    public List<PumpRackOptions> PumpRacks { get; set; } = [];

    /// <summary>Simulated beds (monitor + ventilator + pumps + HIS) started in-process. 0 = real/external devices only.</summary>
    public int EmbeddedSimulatorBeds { get; set; } = 8;
    public double SimulatorCorruptionRate { get; set; } = 0.002;
    public double ScenarioCycleSeconds { get; set; } = 300;
    public int SimulatorPumpBasePort { get; set; } = 5700;
    public double AdtEventSeconds { get; set; } = 120;
    /// <summary>Vary patients and scenario mix between simulated sites (0 = reference ward).</summary>
    public int SimulatorSeed { get; set; }

    /// <summary>ORU^R01 cadence per bed.</summary>
    public int Hl7IntervalSeconds { get; set; } = 10;
    /// <summary>Optional downstream MLLP endpoint (interface engine / EMR) for ORU^R01 and ORU^R40.</summary>
    public string? MllpHost { get; set; }
    public int MllpPort { get; set; } = 6661;
    public string Hl7LensBaseUrl { get; set; } = Hl7Lens.DefaultBaseUrl;
    /// <summary>Seconds without traffic before a device counts as offline.</summary>
    public int OfflineAfterSeconds { get; set; } = 10;
    /// <summary>Flowsheet column width. Hourly in a real ICU; one minute by default so the demo fills up while you watch.</summary>
    public int ChartIntervalSeconds { get; set; } = 60;
    /// <summary>Port of the built-in simulated EMR that receives ORU when no <see cref="MllpHost"/> is set. 0 = off.</summary>
    public int EmbeddedEmrPort { get; set; } = 6661;
    /// <summary>Where undelivered outbound HL7 is persisted across restarts. Empty = memory only.</summary>
    public string? OutboundQueuePath { get; set; }
}

/// <summary>Per-device communication statistics.</summary>
public sealed class LinkStats(string protocol)
{
    public string Protocol { get; } = protocol;
    public string? DeviceId { get; set; }
    public string? Model { get; set; }
    public string? Endpoint { get; set; }
    public bool Connected { get; set; }
    public bool EverSeen => LastSeen != default;
    public DateTimeOffset LastSeen { get; set; }
    public long Frames;
    public long Errors;
    public long Discarded;
    public long Lost;

    public bool IsOnline(TimeSpan timeout) => Connected && DateTimeOffset.UtcNow - LastSeen < timeout;
}

public sealed record VentStatus(
    string Mode, double RrSet, double VtSet, double Peep, double FiO2,
    double PeakPressure, double PlateauPressure, double ExhaledVt, double MinuteVolume, double Compliance,
    bool Disconnected, DateTimeOffset At);

public sealed record PumpStatus(
    int Channel, string Drug, double Concentration, string ConcUnit, double Dose, string DoseUnit,
    double Rate, double Vtbi, double VolumeInfused, string State, int Battery, DateTimeOffset At);

public sealed record TrendPoint(long T, double? Hr, double? SpO2, double? Rr, double? Sys, double? Dia, double? Map, double? Temp, int? News2, double? PPeak, double? Infused = null);

public sealed record Validation(string User, DateTimeOffset At, string ControlId);

public sealed class BedState(string bed)
{
    private readonly object _gate = new();
    private readonly LinkedList<TrendPoint> _trend = new();

    public string Bed { get; } = bed;
    public Patient? Patient { get; private set; }
    public DateTimeOffset? AdmittedAt { get; private set; }

    public LinkStats Monitor { get; } = new("BSP/TCP");
    public LinkStats Ventilator { get; } = new("VNT/UDP");
    public LinkStats PumpLink { get; } = new("IPX/serial");

    public DateTimeOffset? ObservedAt { get; private set; }
    public IReadOnlyList<VitalReading> Readings { get; private set; } = [];
    public News2Result? News2 { get; private set; }
    public VentStatus? Vent { get; set; }
    public ConcurrentDictionary<int, PumpStatus> Pumps { get; } = new();
    public DateTimeOffset LastHl7 { get; set; } = DateTimeOffset.MinValue;
    public DateTimeOffset LastTrend { get; set; } = DateTimeOffset.MinValue;
    public long UnassociatedObservations;

    /// <summary>Alarm limits for the current patient; reset to defaults on admission and discharge.</summary>
    public AlarmLimits Limits { get; set; } = AlarmLimits.Default;
    /// <summary>Last 60 s of every waveform channel, for alarm strips.</summary>
    public WaveRecorder Waves { get; } = new(60);
    /// <summary>QRS detection and rhythm analysis on the raw ECG, independent of the monitor's own numbers.</summary>
    public ArrhythmiaDetector Rhythm { get; } = new();
    /// <summary>Flowsheet columns a clinician has validated: column start (unix ms) → who and when.</summary>
    public ConcurrentDictionary<long, Validation> Validations { get; } = new();

    public void Admit(Patient p, DateTimeOffset at) { lock (_gate) { Patient = p; AdmittedAt = at; _trend.Clear(); Limits = AlarmLimits.Default; Validations.Clear(); } }
    public void UpdateDemographics(Patient p) { lock (_gate) Patient = p; }
    public void Discharge() { lock (_gate) { Patient = null; AdmittedAt = null; _trend.Clear(); Limits = AlarmLimits.Default; Validations.Clear(); } }

    public void Update(DateTimeOffset observedAt, IReadOnlyList<VitalReading> readings, News2Result? news2)
    {
        lock (_gate) { ObservedAt = observedAt; Readings = readings; News2 = news2; }
    }

    public double? Value(VitalParameter p)
    {
        foreach (var r in Readings) if (r.Parameter == p) return r.Value;
        return null;
    }

    public void AddTrend(TrendPoint p, int max = 720)
    {
        lock (_gate)
        {
            _trend.AddLast(p);
            while (_trend.Count > max) _trend.RemoveFirst();
        }
    }

    public IReadOnlyList<TrendPoint> Trend() { lock (_gate) return [.. _trend]; }

    public IReadOnlyList<PumpStatus> PumpList => [.. Pumps.Values.OrderBy(p => p.Channel)];
}

/// <summary>In-memory view of the ward, keyed by bed. Devices and ADT both create beds on first sight.</summary>
public sealed class WardState
{
    private readonly ConcurrentDictionary<string, BedState> _beds = new(StringComparer.OrdinalIgnoreCase);

    public BedState GetOrAdd(string bed) => _beds.GetOrAdd(bed, b => new BedState(b));

    public BedState? Get(string bed) => _beds.TryGetValue(bed, out var b) ? b : null;

    public BedState? FindByPatient(string mrn) => _beds.Values.FirstOrDefault(b => b.Patient?.Mrn == mrn);

    public BedState? FindByDevice(string deviceId) => _beds.Values.FirstOrDefault(b =>
        b.Monitor.DeviceId == deviceId || b.Ventilator.DeviceId == deviceId || b.PumpLink.DeviceId == deviceId);

    public IEnumerable<BedState> All => _beds.Values.OrderBy(b => b.Bed, StringComparer.Ordinal);
}

public enum Hl7Direction { In, Out }

public sealed record Hl7Entry(long Id, DateTimeOffset At, Hl7Direction Direction, string Type, string? Bed, string ControlId, string Message, string? Ack, string? AckCode, string Hl7LensUrl);

/// <summary>Every HL7 message that crossed the gateway, newest first — the "interface engine" view.</summary>
public sealed class MessageLog(int capacity = 400)
{
    private readonly object _gate = new();
    private readonly LinkedList<Hl7Entry> _entries = new();
    private readonly ConcurrentDictionary<string, long> _counts = new();
    private long _id;

    public Hl7Entry Add(Hl7Direction dir, string type, string? bed, string controlId, string message, string? ack, string lensBaseUrl)
    {
        string? ackCode = null;
        if (ack is not null)
        {
            try { ackCode = Hl7Message.Parse(ack).Get("MSA", 1); } catch (FormatException) { ackCode = "ERR"; }
        }
        var e = new Hl7Entry(Interlocked.Increment(ref _id), DateTimeOffset.UtcNow, dir, type, bed, controlId, message, ack, ackCode, Hl7Lens.Link(message, lensBaseUrl));
        lock (_gate)
        {
            _entries.AddFirst(e);
            while (_entries.Count > capacity) _entries.RemoveLast();
        }
        _counts.AddOrUpdate($"{dir}|{type}", 1, (_, v) => v + 1);
        return e;
    }

    /// <summary>Record the ACK that arrived later for a queued message.</summary>
    public Hl7Entry? SetAck(long id, string ack)
    {
        string code;
        try { code = Hl7Message.Parse(ack).Get("MSA", 1); } catch (FormatException) { code = "ERR"; }
        lock (_gate)
        {
            for (var n = _entries.First; n is not null; n = n.Next)
                if (n.Value.Id == id) { n.Value = n.Value with { Ack = ack, AckCode = code }; return n.Value; }
        }
        return null;
    }

    public IReadOnlyList<Hl7Entry> Recent(int max = 100, string? bed = null)
    {
        lock (_gate) return [.. _entries.Where(e => bed is null || string.Equals(e.Bed, bed, StringComparison.OrdinalIgnoreCase)).Take(max)];
    }

    public IReadOnlyDictionary<string, long> Counts => _counts;
}
