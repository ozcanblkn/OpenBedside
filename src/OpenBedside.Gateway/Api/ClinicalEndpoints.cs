using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.SignalR;
using OpenBedside.Clinical;
using OpenBedside.Protocol;
using static OpenBedside.Gateway.Api.EndpointHelpers;

namespace OpenBedside.Gateway.Api;

/// <summary>Clinical workflows: alarm limits, ECG strips, flowsheet validation, handover and audit.</summary>
public static class ClinicalEndpoints
{
    public static void MapClinicalApi(this RouteGroupBuilder api)
    {
        api.MapGet("/beds/{bed}/limits", (string bed, WardState ward) =>
            ward.Get(bed) is { } b ? Results.Ok(new { limits = b.Limits, defaults = AlarmLimits.Default }) : Results.NotFound());
        api.MapPut("/beds/{bed}/limits", async (string bed, AlarmLimits limits, WardState ward, AuditLog audit, HttpContext http, IHubContext<MonitorHub> hub) =>
        {
            if (ward.Get(bed) is not { } b) return Results.NotFound();
            var errors = limits.Validate();
            if (errors.Count > 0) return Results.ValidationProblem(new Dictionary<string, string[]> { ["limits"] = [.. errors] });
            var diff = limits.DiffFrom(b.Limits);
            b.Limits = limits;
            audit.Add(AuditLog.UserFrom(http), "Alarm limits changed", b.Bed, diff);
            await hub.Clients.All.SendAsync("bed", Dashboard.BedDto(b, ward, http.RequestServices.GetRequiredService<AlarmEngine>(), Opt(http.RequestServices)));
            return Results.Ok(b.Limits);
        }).RequireAuthorization(Auth.Policy.Limits);
        api.MapDelete("/beds/{bed}/limits", (string bed, WardState ward, AuditLog audit, HttpContext http) =>
        {
            if (ward.Get(bed) is not { } b) return Results.NotFound();
            var diff = AlarmLimits.Default.DiffFrom(b.Limits);
            b.Limits = AlarmLimits.Default;
            audit.Add(AuditLog.UserFrom(http), "Alarm limits reset to defaults", b.Bed, diff);
            return Results.Ok(b.Limits);
        }).RequireAuthorization(Auth.Policy.Limits);

        api.MapGet("/beds/{bed}/beats", (string bed, WardState ward) =>
            ward.Get(bed) is { } b ? Results.Ok(new { status = b.Rhythm.Status(DateTimeOffset.UtcNow), beats = b.Rhythm.RecentBeats(200) }) : Results.NotFound());
        api.MapGet("/strips", (StripStore strips, string? bed) => strips.Recent(bed).Select(StripStore.Summary));
        api.MapGet("/strips/{id}", (string id, StripStore strips) => strips.Get(id) is { } s ? Results.Ok(s) : Results.NotFound());
        api.MapGet("/alarms/{id}/strip", (string id, StripStore strips) => strips.ForAlarm(id) is { } s ? Results.Ok(s) : Results.NotFound());
        api.MapPost("/beds/{bed}/strip", async (string bed, WardState ward, StripStore strips, AuditLog audit, HttpContext http, IHubContext<MonitorHub> hub) =>
        {
            if (ward.Get(bed) is not { } b) return Results.NotFound();
            if (strips.CutNow(b, "Manual recording", DateTimeOffset.UtcNow) is not { } s)
                return Results.Problem("No waveform buffered for this bed yet.", statusCode: 409);
            audit.Add(AuditLog.UserFrom(http), "Strip recorded", b.Bed, s.Id);
            await hub.Clients.All.SendAsync("strip", StripStore.Summary(s));
            return Results.Ok(s);
        }).RequireAuthorization(Auth.Policy.Chart);

        api.MapGet("/beds/{bed}/flowsheet", (string bed, WardState ward, HttpContext http) =>
        {
            if (ward.Get(bed) is not { } b) return Results.NotFound();
            var o = Opt(http.RequestServices);
            return Results.Ok(new
            {
                intervalSeconds = o.ChartIntervalSeconds,
                rows = Flowsheet.Rows.Select(r => new { r.Key, r.Label, r.Unit, r.Decimals }),
                columns = Flowsheet.Build(b.Trend(), o.ChartIntervalSeconds, DateTimeOffset.UtcNow, b.Validations),
            });
        });
        api.MapPost("/beds/{bed}/flowsheet/{start:long}/validate", async (string bed, long start, WardState ward, AuditLog audit, Hl7Outbound outbound, HttpContext http) =>
        {
            if (ward.Get(bed) is not { } b) return Results.NotFound();
            if (b.Patient is null) return Results.Problem("No patient admitted: there is no chart to validate into.", statusCode: 409);
            var o = Opt(http.RequestServices);
            var col = Flowsheet.Build(b.Trend(), o.ChartIntervalSeconds, DateTimeOffset.UtcNow, b.Validations, 1000).FirstOrDefault(c => c.Start == start);
            if (col is null) return Results.NotFound();
            if (!col.Complete) return Results.Problem("This interval is still running; validate it once it has closed.", statusCode: 409);
            if (col.Validated is not null) return Results.Problem($"Already validated by {col.Validated.User}.", statusCode: 409);

            var user = AuditLog.UserFrom(http);
            string controlId = outbound.NextControlId();
            string observer = "DEMO^" + OpenBedside.Hl7.OruBuilder.E(user).Replace("^", " ", StringComparison.Ordinal);
            string msg = OpenBedside.Hl7.OruBuilder.Build(b.Patient, b.Bed, DateTimeOffset.FromUnixTimeMilliseconds(col.End).ToLocalTime(),
                Flowsheet.Observations(col, b.Monitor.DeviceId ?? "MONITOR"), controlId, resultStatus: "F", responsibleObserver: observer);
            var v = new Validation(user, DateTimeOffset.UtcNow, controlId);
            if (!b.Validations.TryAdd(start, v)) return Results.Conflict();
            var flagged = string.Join(", ", col.Cells.Where(c => c.Value.Artifact).Select(c => c.Key));
            audit.Add(user, "Flowsheet validated", b.Bed,
                $"{DateTimeOffset.FromUnixTimeMilliseconds(col.Start).ToLocalTime():HH:mm}–{DateTimeOffset.FromUnixTimeMilliseconds(col.End).ToLocalTime():HH:mm} → ORU^R01 {controlId}{(flagged.Length > 0 ? $" (artefact excluded: {flagged})" : "")}");
            await outbound.SendAsync("ORU^R01", b.Bed, controlId, msg, http.RequestAborted);
            return Results.Ok(new { validated = v, message = msg });
        }).RequireAuthorization(Auth.Policy.Chart);

        api.MapGet("/beds/{bed}/handover", (string bed, WardState ward, AlarmEngine alarms, HttpContext http) =>
            ward.Get(bed) is { } b ? Results.Ok(Handover.Build(b, alarms.Active, alarms.History(500), Opt(http.RequestServices), DateTimeOffset.UtcNow)) : Results.NotFound());
        api.MapGet("/handover", (WardState ward, AlarmEngine alarms, HttpContext http) =>
            ward.All.Select(b => Handover.Build(b, alarms.Active, alarms.History(500), Opt(http.RequestServices), DateTimeOffset.UtcNow)));

        api.MapGet("/audit", (AuditLog audit, string? bed) => audit.Recent(200, bed));
    }
}
