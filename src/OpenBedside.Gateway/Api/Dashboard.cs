using OpenBedside.Clinical;
using OpenBedside.Protocol;

namespace OpenBedside.Gateway;

public static class Dashboard
{
    public static object Link(LinkStats l, GatewayOptions o) => new
    {
        protocol = l.Protocol,
        deviceId = l.DeviceId,
        model = l.Model,
        endpoint = l.Endpoint,
        online = l.IsOnline(TimeSpan.FromSeconds(o.OfflineAfterSeconds)),
        seen = l.EverSeen,
        lastSeen = l.EverSeen ? l.LastSeen : (DateTimeOffset?)null,
        frames = l.Frames,
        errors = l.Errors,
        discarded = l.Discarded,
        lost = l.Lost,
    };

    public static object BedDto(BedState b, WardState ward, AlarmEngine alarms, GatewayOptions o)
    {
        _ = ward;
        var p = b.Patient;
        var bedAlarms = alarms.Active.Where(a => a.Bed == b.Bed).ToList();
        var trend = b.Trend();
        var recent = trend.Skip(Math.Max(0, trend.Count - 72)).ToList(); // last 6 minutes
        int? delta = b.News2 is { } n && recent.FirstOrDefault(t => t.News2 is not null)?.News2 is { } then ? n.Total - then : null;
        return new
        {
            bed = b.Bed,
            patient = p is null ? null : new
            {
                mrn = p.Mrn,
                name = p.DisplayName,
                family = p.Family,
                given = p.Given,
                birthDate = p.BirthDate,
                sex = p.Sex,
                visit = p.VisitNumber,
                admittedAt = b.AdmittedAt,
            },
            observedAt = b.ObservedAt,
            hr = b.Value(VitalParameter.HeartRate),
            spo2 = b.Value(VitalParameter.SpO2),
            rr = b.Value(VitalParameter.RespRate),
            sys = b.Value(VitalParameter.NibpSystolic),
            dia = b.Value(VitalParameter.NibpDiastolic),
            map = b.Value(VitalParameter.NibpMean),
            temp = b.Value(VitalParameter.Temperature),
            o2 = b.Value(VitalParameter.SupplementalO2) == 1,
            acvpu = b.Value(VitalParameter.Consciousness) == 1 ? "CVPU" : "A",
            news2 = b.News2 is null ? null : new
            {
                total = b.News2.Total,
                risk = b.News2.Risk.ToString(),
                response = b.News2.ClinicalResponse,
                components = b.News2.Components,
                delta,                                   // change over the last ~6 minutes: the trajectory matters
                spark = recent.Select(t => t.News2),
            },
            vent = b.Vent,
            pumps = b.PumpList,
            links = new
            {
                monitor = Link(b.Monitor, o),
                ventilator = b.Ventilator.EverSeen ? Link(b.Ventilator, o) : null,
                pumps = b.PumpLink.DeviceId is null ? null : Link(b.PumpLink, o),
            },
            alarm = bedAlarms.Count == 0 ? null : AlarmDto(bedAlarms[0]),
            alarmCount = bedAlarms.Count,
            unassociated = b.UnassociatedObservations,
            rhythm = b.Rhythm.Status(DateTimeOffset.UtcNow),
            limits = b.Limits,
            customLimits = b.Limits != AlarmLimits.Default,
            forecast = BedForecast.Build(b, DateTimeOffset.UtcNow),
        };
    }

    public static object AlarmDto(Alarm a) => new
    {
        id = a.Id,
        bed = a.Bed,
        code = a.Code,
        text = a.Text,
        priority = a.Priority.ToString(),
        kind = a.Kind.ToString(),
        source = a.Source,
        value = a.Value,
        raisedAt = a.RaisedAt,
        clearedAt = a.ClearedAt,
        acknowledgedAt = a.AcknowledgedAt,
        active = a.IsActive,
    };
}
