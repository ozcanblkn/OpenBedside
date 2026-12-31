using System.Globalization;
using System.Text;
using OpenBedside.Clinical;

namespace OpenBedside.Gateway;

/// <summary>Prometheus text exposition (format 0.0.4), hand-rolled — no dependency for a dozen gauges.</summary>
public static class Metrics
{
    public static string Render(WardState ward, AlarmEngine alarms, MessageLog messages, GatewayOptions o, Hl7Outbound? outbound = null)
    {
        var sb = new StringBuilder();
        var timeout = TimeSpan.FromSeconds(o.OfflineAfterSeconds);
        var beds = ward.All.ToList();

        void Help(string name, string type, string help) => sb.Append("# HELP ").Append(name).Append(' ').Append(help).Append('\n')
                                                              .Append("# TYPE ").Append(name).Append(' ').Append(type).Append('\n');
        void Line(string name, string labels, double v) => sb.Append(name).Append(labels.Length > 0 ? $"{{{labels}}}" : "").Append(' ')
                                                            .Append(v.ToString(CultureInfo.InvariantCulture)).Append('\n');

        var links = beds.SelectMany(b => new[] { b.Monitor, b.Ventilator, b.PumpLink }).Where(l => l.EverSeen).ToList();
        string[] protocols = ["BSP/TCP", "VNT/UDP", "IPX/serial"];

        Help("openbedside_devices_online", "gauge", "Devices currently communicating, by protocol.");
        foreach (var p in protocols) Line("openbedside_devices_online", $"protocol=\"{p}\"", links.Count(l => l.Protocol == p && l.IsOnline(timeout)));

        Help("openbedside_frames_total", "counter", "Valid frames/datagrams/replies received.");
        foreach (var p in protocols) Line("openbedside_frames_total", $"protocol=\"{p}\"", links.Where(l => l.Protocol == p).Sum(l => l.Frames));

        Help("openbedside_link_errors_total", "counter", "Frames rejected by CRC/checksum/LRC.");
        foreach (var p in protocols) Line("openbedside_link_errors_total", $"protocol=\"{p}\"", links.Where(l => l.Protocol == p).Sum(l => l.Errors));

        Help("openbedside_link_lost_total", "counter", "Lost UDP datagrams (sequence gaps) and unanswered polls.");
        foreach (var p in protocols) Line("openbedside_link_lost_total", $"protocol=\"{p}\"", links.Where(l => l.Protocol == p).Sum(l => l.Lost));

        Help("openbedside_beds_occupied", "gauge", "Beds with an admitted patient (from ADT).");
        Line("openbedside_beds_occupied", "", beds.Count(b => b.Patient is not null));

        Help("openbedside_alarms_active", "gauge", "Active alarms by priority.");
        foreach (var pr in Enum.GetValues<AlarmPriority>()) Line("openbedside_alarms_active", $"priority=\"{pr}\"", alarms.Active.Count(a => a.Priority == pr));

        Help("openbedside_hl7_messages_total", "counter", "HL7 messages by direction and type.");
        foreach (var (key, count) in messages.Counts.OrderBy(kv => kv.Key, StringComparer.Ordinal))
        {
            var parts = key.Split('|');
            Line("openbedside_hl7_messages_total", $"direction=\"{parts[0].ToLowerInvariant()}\",type=\"{parts[1]}\"", count);
        }

        Help("openbedside_unassociated_observations_total", "counter", "ORU cycles skipped because no patient was admitted to the bed.");
        Line("openbedside_unassociated_observations_total", "", beds.Sum(b => b.UnassociatedObservations));
        if (outbound is not null)
        {
            Help("openbedside_outbound_queue_depth", "gauge", "HL7 messages waiting for an ACK from the EMR.");
            Line("openbedside_outbound_queue_depth", "", outbound.Depth);
            Help("openbedside_outbound_delivered_total", "counter", "HL7 messages acknowledged AA/CA by the EMR.");
            Line("openbedside_outbound_delivered_total", "", outbound.Delivered);
        }
        return sb.ToString();
    }

    public static string RenderBus(OpenBedside.Messaging.EventBusStatus s)
    {
        var t = "{transport=\"" + s.Transport + "\"}";
        string I(double v) => v.ToString(CultureInfo.InvariantCulture);
        return $$"""
            # HELP openbedside_events_published_total Integration events handed to the transport.
            # TYPE openbedside_events_published_total counter
            openbedside_events_published_total{{t}} {{I(s.Published)}}
            # HELP openbedside_events_consumed_total Integration events handled by consumers in this process.
            # TYPE openbedside_events_consumed_total counter
            openbedside_events_consumed_total{{t}} {{I(s.Consumed)}}
            # HELP openbedside_events_dropped_total Events shed because a queue or the outbox was full.
            # TYPE openbedside_events_dropped_total counter
            openbedside_events_dropped_total{{t}} {{I(s.Dropped)}}
            # HELP openbedside_events_failed_total Events a consumer failed on (dead-lettered on RabbitMQ).
            # TYPE openbedside_events_failed_total counter
            openbedside_events_failed_total{{t}} {{I(s.Failed)}}
            # HELP openbedside_events_buffered Events waiting locally (outbox or in-process queues).
            # TYPE openbedside_events_buffered gauge
            openbedside_events_buffered{{t}} {{I(s.Buffered)}}
            # HELP openbedside_event_bus_connected 1 when the transport is connected.
            # TYPE openbedside_event_bus_connected gauge
            openbedside_event_bus_connected{{t}} {{(s.Connected ? 1 : 0)}}

            """;
    }
}
