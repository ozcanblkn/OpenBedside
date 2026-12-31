using System.Globalization;
using System.Net.Sockets;
using System.Threading.Channels;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Options;
using OpenBedside.Clinical;
using OpenBedside.Hl7;
using OpenBedside.Protocol;

namespace OpenBedside.Gateway;

/// <summary>
/// Consumes decoded vitals: scores NEWS2, keeps trends, pushes to the dashboard and, every
/// <see cref="GatewayOptions.Hl7IntervalSeconds"/>, emits one ORU^R01 per bed carrying the monitor,
/// ventilator and pump observations together (device id in OBX-18).
/// </summary>
public sealed class ObservationPipeline(
    Channel<VitalsEvent> vitals,
    IOptions<GatewayOptions> options,
    WardState ward,
    AlarmEngine alarms,
    Hl7Outbound outbound,
    IHubContext<MonitorHub> hub,
    IntegrationEvents events,
    ILogger<ObservationPipeline> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        await foreach (var ev in vitals.Reader.ReadAllAsync(ct))
        {
            try { await ProcessAsync(ev, ct); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.LogError(ex, "Failed to process vitals for {Bed}", ev.Bed.Bed);
            }
        }
    }

    private async Task ProcessAsync(VitalsEvent ev, CancellationToken ct)
    {
        var bed = ev.Bed;
        var readings = ev.Vitals.Readings;
        var news2 = ScoreNews2(readings);
        bed.Update(ev.Vitals.Timestamp, readings, news2);

        if (ev.Vitals.Timestamp - bed.LastTrend >= TimeSpan.FromSeconds(5))
        {
            bed.LastTrend = ev.Vitals.Timestamp;
            bed.AddTrend(new TrendPoint(ev.Vitals.Timestamp.ToUnixTimeMilliseconds(),
                bed.Value(VitalParameter.HeartRate), bed.Value(VitalParameter.SpO2), bed.Value(VitalParameter.RespRate),
                bed.Value(VitalParameter.NibpSystolic), bed.Value(VitalParameter.NibpDiastolic), bed.Value(VitalParameter.NibpMean),
                bed.Value(VitalParameter.Temperature), news2?.Total, bed.Vent?.PeakPressure,
                bed.Pumps.IsEmpty ? null : bed.PumpList.Sum(p => p.VolumeInfused)));
        }

        await hub.Clients.All.SendAsync("bed", Dashboard.BedDto(bed, ward, alarms, options.Value), ct);

        var opts = options.Value;
        if (ev.Vitals.Timestamp - bed.LastHl7 < TimeSpan.FromSeconds(opts.Hl7IntervalSeconds)) return;
        bed.LastHl7 = ev.Vitals.Timestamp;
        events.VitalsObserved(bed, ev.Vitals.Timestamp, news2);

        if (bed.Patient is null)
        {
            // Device data without an ADT association: never guess the patient. Count it and move on.
            Interlocked.Increment(ref bed.UnassociatedObservations);
            return;
        }

        string controlId = outbound.NextControlId();
        // Raw device data: OBX-11 "R" (not verified). The nurse-validated flowsheet column follows later as "F".
        string message = OruBuilder.Build(bed.Patient, bed.Bed, ev.Vitals.Timestamp.ToLocalTime(), Observations(bed, news2), controlId, resultStatus: "R");
        await outbound.SendAsync("ORU^R01", bed.Bed, controlId, message, ct);
    }

    public static IEnumerable<ObxItem> Observations(BedState bed, News2Result? news2)
    {
        foreach (var o in ObxItem.FromVitals(bed.Readings, bed.Monitor.DeviceId ?? "MONITOR")) yield return o;
        if (news2 is not null) yield return ObxItem.FromNews2(news2);
        if (bed.Rhythm.Status(DateTimeOffset.UtcNow) is { Learning: false } rh)
        {
            // gateway-derived ECG interpretation; local codes until mapped to MDC in the interface engine
            yield return new("OB_ECG_RHYTHM", "ECG rhythm (gateway analysis)", "L", "ST", rh.Label, null, null, "OPENBEDSIDE-ARR");
            yield return new("OB_ECG_PVC_RATE", "PVC rate (gateway analysis)", "L", "NM", rh.PvcPerMinute.ToString("F0", CultureInfo.InvariantCulture), "/min", "/min", "OPENBEDSIDE-ARR");
        }

        if (bed.Vent is { Disconnected: false } v && bed.Ventilator.DeviceId is { } vid)
        {
            string F(double x, int d) => x.ToString($"F{d}", CultureInfo.InvariantCulture);
            yield return new("151957", "MDC_PRESS_AWAY_INSP_PEAK", "MDC", "NM", F(v.PeakPressure, 1), "cm[H2O]", "cmH2O", vid);
            yield return new("151976", "MDC_PRESS_AWAY_END_EXP_POS", "MDC", "NM", F(v.Peep, 0), "cm[H2O]", "cmH2O", vid);
            // Codes below are local (^L) on purpose: map them to MDC in your interface engine once verified against RTMMS.
            yield return new("OB_VENT_PPLAT", "Plateau pressure", "L", "NM", F(v.PlateauPressure, 1), "cm[H2O]", "cmH2O", vid);
            yield return new("OB_VENT_VTE", "Exhaled tidal volume", "L", "NM", F(v.ExhaledVt, 0), "mL", "mL", vid);
            yield return new("OB_VENT_MV", "Expired minute volume", "L", "NM", F(v.MinuteVolume, 2), "L/min", "L/min", vid);
            yield return new("OB_VENT_FIO2", "FiO2 setting", "L", "NM", F(v.FiO2, 0), "%", "%", vid);
            yield return new("OB_VENT_RR_SET", "Set respiratory rate", "L", "NM", F(v.RrSet, 0), "/min", "/min", vid);
            yield return new("OB_VENT_MODE", "Ventilation mode", "L", "ST", v.Mode, null, null, vid);
        }

        foreach (var p in bed.PumpList)
        {
            var pid = $"{bed.PumpLink.DeviceId}-CH{p.Channel}";
            yield return new("OB_DRUG", "Drug / fluid", "L", "ST", p.Drug, null, null, pid);
            yield return new("157784", "MDC_FLOW_FLUID_PUMP", "MDC", "NM", p.Rate.ToString("F1", CultureInfo.InvariantCulture), "mL/h", "mL/h", pid);
            yield return new("157872", "MDC_VOL_FLUID_TBI_REMAIN", "MDC", "NM", p.Vtbi.ToString("F1", CultureInfo.InvariantCulture), "mL", "mL", pid);
            yield return new("OB_PUMP_STATE", "Pump state", "L", "ST", p.State, null, null, pid);
        }
    }

    public static News2Result? ScoreNews2(IReadOnlyList<VitalReading> readings)
    {
        double? Get(VitalParameter p) => readings.Where(r => r.Parameter == p).Select(r => (double?)r.Value).FirstOrDefault();
        var rr = Get(VitalParameter.RespRate);
        var spo2 = Get(VitalParameter.SpO2);
        var sys = Get(VitalParameter.NibpSystolic);
        var hr = Get(VitalParameter.HeartRate);
        var temp = Get(VitalParameter.Temperature);
        if (rr is null || spo2 is null || sys is null || hr is null || temp is null) return null; // incomplete set: don't guess

        return News2.Calculate(new News2Input(
            rr.Value, spo2.Value,
            OnOxygen: Get(VitalParameter.SupplementalO2) == 1,
            sys.Value, hr.Value,
            Alert: (Get(VitalParameter.Consciousness) ?? 0) == 0,
            temp.Value));
    }
}

/// <summary>
/// Evaluates every bed once a second: physiological limits (only for admitted patients), ventilator,
/// pumps and connectivity. Raised/cleared alarms go to the dashboard and out as ORU^R40.
/// </summary>
public sealed class AlarmService(
    IOptions<GatewayOptions> options,
    WardState ward,
    AlarmEngine engine,
    StripStore strips,
    Hl7Outbound outbound,
    IHubContext<MonitorHub> hub,
    IntegrationEvents events,
    ILogger<AlarmService> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        string lastSignature = "";
        while (await timer.WaitForNextTickAsync(ct))
        {
            try
            {
                var now = DateTimeOffset.UtcNow;
                foreach (var bed in ward.All)
                    foreach (var ev in engine.Evaluate(bed.Bed, now, Conditions(bed, options.Value)))
                        await PublishAsync(bed, ev, ct);

                foreach (var s in strips.ProcessDue(ward, now))
                    await hub.Clients.All.SendAsync("strip", StripStore.Summary(s), ct);

                var active = engine.Active;
                var signature = string.Join(',', active.Select(a => $"{a.Id}{(a.AcknowledgedAt is null ? "" : "a")}"));
                if (signature != lastSignature)
                {
                    lastSignature = signature;
                    await hub.Clients.All.SendAsync("alarms", active.Select(Dashboard.AlarmDto), ct);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.LogError(ex, "Alarm evaluation failed");
            }
        }
    }

    public static IEnumerable<AlarmCondition> Conditions(BedState bed, GatewayOptions o)
    {
        var timeout = TimeSpan.FromSeconds(o.OfflineAfterSeconds);
        if (bed.Monitor.EverSeen)
            yield return AlarmRules.Offline("MON_OFFLINE", bed.Monitor.DeviceId ?? "Monitor", !bed.Monitor.IsOnline(timeout));
        if (bed.Ventilator.EverSeen)
            yield return AlarmRules.Offline("VENT_OFFLINE", bed.Ventilator.DeviceId ?? "Ventilator", !bed.Ventilator.IsOnline(timeout));
        if (bed.PumpLink.EverSeen)
            yield return AlarmRules.Offline("PUMP_OFFLINE", bed.PumpLink.DeviceId ?? "Pumps", !bed.PumpLink.IsOnline(timeout));

        bool monitorFresh = bed.Patient is not null && bed.Monitor.IsOnline(timeout);
        var snap = monitorFresh
            ? new AlarmRules.VitalSnapshot(bed.Value(VitalParameter.HeartRate), bed.Value(VitalParameter.SpO2), bed.Value(VitalParameter.RespRate),
                bed.Value(VitalParameter.NibpSystolic), bed.Value(VitalParameter.NibpMean), bed.Value(VitalParameter.Temperature), bed.News2?.Total)
            : new AlarmRules.VitalSnapshot(null, null, null, null, null, null, null); // clears physiological alarms
        foreach (var c in AlarmRules.Physiological(snap, bed.Monitor.DeviceId ?? "Monitor", bed.Limits)) yield return c;
        foreach (var c in AlarmRules.Rhythm(monitorFresh ? bed.Rhythm.Status(DateTimeOffset.UtcNow) : null, "ECG analysis")) yield return c;

        if (bed.Vent is { } v)
        {
            bool fresh = bed.Ventilator.IsOnline(timeout);
            foreach (var c in AlarmRules.Ventilator(fresh ? new(v.PeakPressure, v.MinuteVolume, v.Disconnected, v.FiO2) : new(0, 99, false, 0), bed.Ventilator.DeviceId ?? "Ventilator"))
                yield return c;
        }

        var pumps = bed.PumpLink.IsOnline(timeout) ? bed.PumpList : [];
        for (int ch = 1; ch <= 6; ch++)
        {
            var p = pumps.FirstOrDefault(x => x.Channel == ch);
            foreach (var c in AlarmRules.Pump(p is null ? new(ch, "", "OFF", 100) : new(ch, p.Drug, p.State, p.Battery), bed.PumpLink.DeviceId ?? "Pumps"))
                yield return c;
        }
    }

    private async Task PublishAsync(BedState bed, AlarmEvent ev, CancellationToken ct)
    {
        var a = ev.Alarm;
        if (ev.Transition == AlarmTransition.Raised && a.Kind == AlarmKind.Physiological && a.Code != "NEWS2_HIGH")
            strips.Schedule(bed, a.Text + (a.Value is null ? "" : $" {a.Value}"), a.Id, a.Priority.ToString(), a.RaisedAt);
        if (ev.Transition == AlarmTransition.Raised)
            log.LogInformation("ALARM {Priority} {Bed}: {Text} {Value}", a.Priority, a.Bed, a.Text, a.Value);
        await hub.Clients.All.SendAsync("alarm", ev.Transition.ToString(), Dashboard.AlarmDto(a), ct);
        events.AlarmChanged(ev);

        if (ev.Transition == AlarmTransition.Acknowledged) return;
        string controlId = outbound.NextControlId();
        var msg = AlarmMessageBuilder.Build(bed.Patient, bed.Bed, a.Source, a.Id, a.Code, a.Text + (a.Value is null ? "" : $" ({a.Value})"),
            a.Priority.ToString(), ev.Transition == AlarmTransition.Raised, DateTimeOffset.Now, controlId);
        await outbound.SendAsync("ORU^R40", bed.Bed, controlId, msg, ct);
    }
}
