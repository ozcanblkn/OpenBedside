using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.SignalR;
using OpenBedside.Clinical;
using OpenBedside.Protocol;
using static OpenBedside.Gateway.Api.EndpointHelpers;

namespace OpenBedside.Gateway.Api;

/// <summary>Live ward, alarms, trends, forecast and analytics for the central station.</summary>
public static class WardEndpoints
{
    public static void MapWardApi(this RouteGroupBuilder api)
    {
        api.MapGet("/ward", (WardState ward, AlarmEngine alarms, HttpContext http) =>
            ward.All.Select(b => Dashboard.BedDto(b, ward, alarms, Opt(http.RequestServices))));
        api.MapGet("/beds/{bed}", (string bed, WardState ward, AlarmEngine alarms, HttpContext http) =>
            ward.Get(bed) is { } b ? Results.Ok(Dashboard.BedDto(b, ward, alarms, Opt(http.RequestServices))) : Results.NotFound());
        api.MapGet("/beds/{bed}/trends", (string bed, WardState ward) =>
            ward.Get(bed) is { } b ? Results.Ok(b.Trend()) : Results.NotFound());
        api.MapGet("/beds/{bed}/hl7", (string bed, MessageLog log) => log.Recent(50, bed));
        api.MapGet("/hl7", (MessageLog log, int? max) => log.Recent(Math.Clamp(max ?? 100, 1, 400)));
        api.MapGet("/alarms", (AlarmEngine alarms) => alarms.Active.Select(Dashboard.AlarmDto));
        api.MapGet("/analytics", (AlarmEngine alarms, WardState ward, int? minutes) =>
            AlarmAnalytics.Build(alarms.History(5000), ward.All, DateTimeOffset.UtcNow, TimeSpan.FromMinutes(Math.Clamp(minutes ?? 60, 5, 720))));
        api.MapGet("/beds/{bed}/forecast", (string bed, WardState ward) =>
            ward.Get(bed) is { } b ? Results.Ok(BedForecast.Build(b, DateTimeOffset.UtcNow)) : Results.NotFound());
        api.MapGet("/alarms/history", (AlarmEngine alarms) => alarms.History().Select(Dashboard.AlarmDto));
        api.MapPost("/alarms/{id}/ack", async (string id, AlarmEngine alarms, AuditLog audit, HttpContext http, IHubContext<MonitorHub> hub, IntegrationEvents events) =>
        {
            if (alarms.Acknowledge(id, DateTimeOffset.UtcNow) is not { } ev) return Results.NotFound();
            audit.Add(AuditLog.UserFrom(http), "Alarm acknowledged", ev.Alarm.Bed, $"{ev.Alarm.Text} {ev.Alarm.Value} ({ev.Alarm.Priority}, {ev.Alarm.Id})".Trim());
            events.AlarmChanged(ev);
            await hub.Clients.All.SendAsync("alarm", ev.Transition.ToString(), Dashboard.AlarmDto(ev.Alarm));
            await hub.Clients.All.SendAsync("alarms", alarms.Active.Select(Dashboard.AlarmDto));
            return Results.Ok(Dashboard.AlarmDto(ev.Alarm));
        }).RequireAuthorization(Auth.Policy.Acknowledge);
    }
}
