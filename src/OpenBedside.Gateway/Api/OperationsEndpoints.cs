using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.SignalR;
using OpenBedside.Clinical;
using OpenBedside.Protocol;
using OpenBedside.Messaging;
using static OpenBedside.Gateway.Api.EndpointHelpers;

namespace OpenBedside.Gateway.Api;

/// <summary>Liveness/readiness and Prometheus metrics.</summary>
public static class OperationsEndpoints
{
    public static void MapOperations(this IEndpointRouteBuilder app)
    {
        app.MapGet("/health", (WardState ward, HttpContext http) =>
        {
            var t = TimeSpan.FromSeconds(Opt(http.RequestServices).OfflineAfterSeconds);
            return new
            {
                status = "ok",
                devicesOnline = ward.All.Sum(b => (b.Monitor.IsOnline(t) ? 1 : 0) + (b.Ventilator.IsOnline(t) ? 1 : 0) + (b.PumpLink.IsOnline(t) ? 1 : 0)),
                bedsOccupied = ward.All.Count(b => b.Patient is not null),
            };
        });
        app.MapGet("/metrics", (WardState ward, AlarmEngine alarms, MessageLog log, IEventBus bus, HttpContext http) =>
            Results.Text(Metrics.Render(ward, alarms, log, Opt(http.RequestServices), http.RequestServices.GetRequiredService<Hl7Outbound>())
                + Metrics.RenderBus(bus.Status), "text/plain; version=0.0.4"));
    }

}
