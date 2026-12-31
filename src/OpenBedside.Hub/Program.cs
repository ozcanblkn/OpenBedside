using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;
using OpenBedside.Contracts;
using OpenBedside.Hub;
using OpenBedside.Messaging;
using OpenBedside.ServiceDefaults;

var builder = WebApplication.CreateBuilder(args);
builder.AddServiceDefaults("openbedside-hub");

builder.Services.Configure<HubOptions>(builder.Configuration.GetSection(HubOptions.Section));
builder.Services.AddOpenBedsideMessaging(builder.Configuration);
builder.Services.AddSingleton<SiteDirectory>();
builder.Services.AddHostedService<HeartbeatConsumer>();
builder.Services.AddHostedService<AlarmConsumer>();
builder.Services.AddHostedService<AdtConsumer>();
builder.Services.ConfigureHttpJsonOptions(o => o.SerializerOptions.DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull);

var app = builder.Build();
app.UseSecurityHeaders();
app.UseDefaultFiles();
app.UseStaticFiles();

TimeSpan Stale(IServiceProvider sp) => TimeSpan.FromSeconds(sp.GetRequiredService<IOptions<HubOptions>>().Value.StaleAfterSeconds);

app.MapGet("/api/sites", (SiteDirectory d, HttpContext h) => d.Sites(DateTimeOffset.UtcNow, Stale(h.RequestServices)));
app.MapGet("/api/at-risk", (SiteDirectory d, HttpContext h, int? max) => d.AtRisk(DateTimeOffset.UtcNow, Stale(h.RequestServices), Math.Clamp(max ?? 25, 1, 200)));
app.MapGet("/api/feed", (SiteDirectory d, int? max) => d.Feed(Math.Clamp(max ?? 50, 1, 200)));
app.MapGet("/api/bus", (IEventBus bus) => bus.Status);

// HTTPS ingestion for gateways that can only make outbound web calls (the usual hospital firewall rule).
// The event is republished on the hub's bus, so both paths feed the same consumers.
app.MapPost("/api/ingest/{type}", async (string type, HttpRequest req, IEventBus bus, SiteDirectory directory, IOptions<HubOptions> o) =>
{
    if (EventTypes.TypeOf(type) is not { } clr) return Results.NotFound(new { error = $"Unknown event type '{type}'." });
    IntegrationEvent? e;
    try { e = (IntegrationEvent?)await JsonSerializer.DeserializeAsync(req.Body, clr, EventTypes.Json); }
    catch (JsonException ex) { return Results.BadRequest(new { error = ex.Message }); }
    if (e is null) return Results.BadRequest(new { error = "Empty body." });

    // the key must belong to the site the event claims to come from: one site cannot speak for another
    if (!o.Value.IngestApiKeys.TryGetValue(e.Site, out var expected) || req.Headers["X-Api-Key"].ToString() is not { Length: > 0 } given
        || !CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(expected), Encoding.UTF8.GetBytes(given)))
        return Results.Unauthorized();

    // Apply locally first, so an HTTPS site stays visible on this replica even while the broker is down;
    // the copy that comes back through the bus is a no-op (heartbeats keep the newest, alarms/ADT de-duplicate by id).
    switch (e)
    {
        case SiteHeartbeat hb: directory.Apply(hb); break;
        case AlarmChanged a: directory.Apply(a); break;
        case AdtOccurred adt: directory.Apply(adt); break;
    }
    bus.Publish(e);
    return Results.Accepted();
});

app.MapDefaultEndpoints();

app.Run();

/// <summary>Exposed for WebApplicationFactory integration tests.</summary>
public partial class Program;

namespace OpenBedside.Hub
{
    // Same subscriber name on every hub replica = competing consumers; but each replica needs the whole
    // picture for its own read model, so the name includes the machine (every replica sees every event)
    // and the queue is non-durable: it disappears with the replica instead of piling up in the broker.
    internal static class Names
    {
        public static string Replica(string what) => $"hub-{Environment.MachineName.ToLowerInvariant()}-{what}";
    }

    internal sealed class HeartbeatConsumer(IEventBus bus, SiteDirectory d) : EventConsumer<SiteHeartbeat>(bus)
    {
        protected override string Subscriber => Names.Replica("sites");
        protected override SubscriptionOptions Options => new(MaxLength: 1_000, Durable: false); // only the latest matters
        protected override Task HandleAsync(SiteHeartbeat e, CancellationToken ct) { d.Apply(e); return Task.CompletedTask; }
    }

    internal sealed class AlarmConsumer(IEventBus bus, SiteDirectory d) : EventConsumer<AlarmChanged>(bus)
    {
        protected override string Subscriber => Names.Replica("alarms");
        protected override SubscriptionOptions Options => new(MaxLength: 5_000, Durable: false);
        protected override Task HandleAsync(AlarmChanged e, CancellationToken ct) { d.Apply(e); return Task.CompletedTask; }
    }

    internal sealed class AdtConsumer(IEventBus bus, SiteDirectory d) : EventConsumer<AdtOccurred>(bus)
    {
        protected override string Subscriber => Names.Replica("adt");
        protected override SubscriptionOptions Options => new(MaxLength: 5_000, Durable: false);
        protected override Task HandleAsync(AdtOccurred e, CancellationToken ct) { d.Apply(e); return Task.CompletedTask; }
    }
}
