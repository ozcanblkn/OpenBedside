using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.SignalR;
using OpenBedside.Clinical;
using OpenBedside.Protocol;
using static OpenBedside.Gateway.Api.EndpointHelpers;

namespace OpenBedside.Gateway.Api;

/// <summary>Interface engine views: device links, the outbound HL7 queue, the simulated EMR and the protocol lab.</summary>
public static class InterfaceEndpoints
{
    public static void MapInterfaceApi(this RouteGroupBuilder api)
    {
        api.MapGet("/interfaces", (WardState ward, MessageLog log, HttpContext http) =>
        {
            var o = Opt(http.RequestServices);
            var t = TimeSpan.FromSeconds(o.OfflineAfterSeconds);
            var beds = ward.All.ToList();
            object Summary(string name, string transport, string port, string direction, IEnumerable<LinkStats> links) => new
            {
                name, transport, port, direction,
                devices = links.Count(l => l.EverSeen),
                online = links.Count(l => l.IsOnline(t)),
                frames = links.Sum(l => l.Frames),
                errors = links.Sum(l => l.Errors),
                lost = links.Sum(l => l.Lost),
            };
            return new
            {
                devices = new[]
                {
                    Summary("Patient monitors", "BSP · binary over TCP · push", $"tcp/{o.BspPort}", "in", beds.Select(b => b.Monitor)),
                    Summary("Ventilators", "VNT · ASCII over UDP · push", $"udp/{o.VentilatorPort}", "in", beds.Select(b => b.Ventilator)),
                    Summary("Infusion pumps", "IPX · serial STX/ETX via device server · polled", "tcp client", "poll", beds.Select(b => b.PumpLink)),
                },
                hl7 = log.Counts,
                adtPort = o.AdtPort,
                mllpOut = http.RequestServices.GetRequiredService<Hl7Outbound>().Destination is { } dst ? $"{dst.host}:{dst.port}" : null,
                simulatedEmr = string.IsNullOrWhiteSpace(o.MllpHost) && o.EmbeddedEmrPort > 0,
                fhirExport = http.RequestServices.GetRequiredService<FhirExporter>().Status,
                hubForwarding = http.RequestServices.GetRequiredService<HubForwarder>().Status,
                eventBus = http.RequestServices.GetRequiredService<OpenBedside.Messaging.IEventBus>().Status,
                beds = beds.Count,
                occupied = beds.Count(b => b.Patient is not null),
            };
        });

        // ---- outbound interface: store-and-forward queue and the simulated EMR ----
        api.MapGet("/outbound", (Hl7Outbound q, EmbeddedEmr emr) => new { queue = q.Snapshot(), emr = emr.Snapshot() });
        api.MapPost("/outbound/retry", (Hl7Outbound q) => { q.RetryNow(); return Results.Accepted(); }).RequireAuthorization(Auth.Policy.Interfaces);
        api.MapPost("/outbound/dead/{id:long}/resend", (long id, Hl7Outbound q, AuditLog audit, HttpContext http) =>
        {
            if (!q.Resend(id)) return Results.NotFound();
            audit.Add(AuditLog.UserFrom(http), "Dead letter resent", null, $"message #{id}");
            return Results.Accepted();
        }).RequireAuthorization(Auth.Policy.Interfaces);
        api.MapDelete("/outbound/dead/{id:long}", (long id, Hl7Outbound q, AuditLog audit, HttpContext http) =>
        {
            if (!q.Discard(id)) return Results.NotFound();
            audit.Add(AuditLog.UserFrom(http), "Dead letter discarded", null, $"message #{id}");
            return Results.NoContent();
        }).RequireAuthorization(Auth.Policy.Interfaces);
        api.MapPut("/emr/mode/{mode}", (string mode, EmbeddedEmr emr, AuditLog audit, HttpContext http) =>
        {
            if (!Enum.TryParse<EmrMode>(mode, ignoreCase: true, out var m)) return Results.BadRequest(new { error = $"Unknown mode. Use one of: {string.Join(", ", Enum.GetNames<EmrMode>())}." });
            emr.SetMode(m);
            audit.Add(AuditLog.UserFrom(http), "Simulated EMR mode changed", null, m.ToString());
            return Results.Ok(emr.Snapshot());
        }).RequireAuthorization(Auth.Policy.Interfaces);

        // ---- protocol lab ----
        api.MapGet("/tap", (ProtocolTap tap, string? link, int? max) => tap.Recent(link, Math.Clamp(max ?? 200, 1, 300)));
        api.MapGet("/tap/capture", (ProtocolTap tap, string link) =>
        {
            var (source, bytes) = tap.RawCapture(link);
            return new { link, source, size = bytes.Length, hex = ProtocolAnalyzer.Hex(bytes) };
        });
        api.MapGet("/analyze/mystery", () => new { hex = ProtocolAnalyzer.Hex(MysteryDevice.Capture(14, Random.Shared.Next())) });
        api.MapPost("/analyze", async (HttpRequest req) =>
        {
            using var reader = new StreamReader(req.Body);
            var text = await reader.ReadToEndAsync();
            if (text.Length > 200_000) return Results.BadRequest(new { error = "Capture too large (max ~64 KiB of bytes)." });
            byte[] bytes;
            try { bytes = ProtocolAnalyzer.ParseHex(text); }
            catch (FormatException) { return Results.BadRequest(new { error = "Not valid hex." }); }
            return Results.Ok(ProtocolAnalyzer.Analyze(bytes.Length > 16384 ? bytes[..16384] : bytes));
        });
    }
}
