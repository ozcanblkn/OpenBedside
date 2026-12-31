using System.Reflection;
using Microsoft.Extensions.Options;
using OpenBedside.Clinical;
using OpenBedside.Contracts;
using OpenBedside.Messaging;
using OpenBedside.Protocol;

namespace OpenBedside.Gateway;

/// <summary>Translates internal state into versioned integration events. The only place that knows both models.</summary>
public sealed class IntegrationEvents(IEventBus bus, IOptions<MessagingOptions> options)
{
    private string Site => options.Value.Site;

    public void VitalsObserved(BedState bed, DateTimeOffset at, News2Result? news2) => bus.Publish(new VitalsObserved
    {
        Site = Site,
        OccurredAt = at,
        Bed = bed.Bed,
        PatientMrn = bed.Patient?.Mrn,
        PatientName = Name(bed),
        MonitorId = bed.Monitor.DeviceId,
        Vitals = [.. bed.Readings
            .Where(r => r.Parameter.Info().MdcCode is not null)
            .Select(r => { var i = r.Parameter.Info(); return new VitalSign(r.Parameter.ToString(), r.Value, i.Ucum, i.MdcCode); })],
        News2 = news2?.Total,
        News2Risk = news2?.Risk.ToString(),
    });

    public void AlarmChanged(AlarmEvent ev) => bus.Publish(new AlarmChanged
    {
        Site = Site,
        OccurredAt = ev.Transition switch
        {
            AlarmTransition.Cleared => ev.Alarm.ClearedAt ?? DateTimeOffset.UtcNow,
            AlarmTransition.Acknowledged => ev.Alarm.AcknowledgedAt ?? DateTimeOffset.UtcNow,
            _ => ev.Alarm.RaisedAt,
        },
        Bed = ev.Alarm.Bed,
        AlarmId = ev.Alarm.Id,
        Transition = ev.Transition.ToString(),
        Priority = ev.Alarm.Priority.ToString(),
        Code = ev.Alarm.Code,
        Text = ev.Alarm.Text,
        Value = ev.Alarm.Value,
    });

    public void AdtOccurred(AdtResult result, BedState? bed) => bus.Publish(new AdtOccurred
    {
        Site = Site,
        Trigger = result.Trigger,
        Bed = result.Bed,
        PatientMrn = bed?.Patient?.Mrn,
        PatientName = bed is null ? null : Name(bed),
    });

    internal static string? Name(BedState b) => b.Patient is { } p ? $"{p.Given} {p.Family}" : null;
}

/// <summary>Every few seconds, one compact summary of the whole unit for enterprise views (see OpenBedside.Hub).</summary>
public sealed class SiteHeartbeatPublisher(
    IEventBus bus, IOptions<MessagingOptions> messaging, IOptions<GatewayOptions> gateway,
    WardState ward, AlarmEngine alarms, Hl7Outbound outbound) : BackgroundService
{
    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(5);
    private static readonly string Version =
        typeof(SiteHeartbeatPublisher).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? "dev";

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(Interval);
        do bus.Publish(Build(DateTimeOffset.UtcNow));
        while (await timer.WaitForNextTickAsync(ct));
    }

    public SiteHeartbeat Build(DateTimeOffset now)
    {
        var timeout = TimeSpan.FromSeconds(gateway.Value.OfflineAfterSeconds);
        var active = alarms.Active;
        return new SiteHeartbeat
        {
            Site = messaging.Value.Site,
            DisplayName = messaging.Value.SiteDisplayName,
            OccurredAt = now,
            Version = Version,
            DevicesOnline = ward.All.Sum(b => (b.Monitor.IsOnline(timeout) ? 1 : 0) + (b.Ventilator.IsOnline(timeout) ? 1 : 0) + (b.PumpLink.IsOnline(timeout) ? 1 : 0)),
            OutboundQueueDepth = outbound.Depth,
            Hl7Delivered = outbound.Delivered,
            Beds = [.. ward.All.Select(b =>
            {
                // the NEWS2 score travels separately, so at equal priority name the concrete condition (SpO2 low, apnoea…) instead
                var mine = active.Where(a => a.Bed == b.Bed).OrderByDescending(a => a.Priority).ThenBy(a => a.Code == "NEWS2_HIGH").ThenBy(a => a.RaisedAt).ToList();
                return new BedSummary(b.Bed, b.Patient?.Mrn, IntegrationEvents.Name(b), b.News2?.Total, b.News2?.Risk.ToString(),
                    mine.Count, mine.FirstOrDefault()?.Text, mine.FirstOrDefault()?.Priority.ToString(),
                    b.Value(VitalParameter.HeartRate), b.Value(VitalParameter.SpO2), b.Value(VitalParameter.NibpMean),
                    BedForecast.Warning(b, now));
            })],
        };
    }
}
