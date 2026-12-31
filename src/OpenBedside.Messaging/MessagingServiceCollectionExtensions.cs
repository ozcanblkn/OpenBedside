using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace OpenBedside.Messaging;

public static class MessagingServiceCollectionExtensions
{
    /// <summary>
    /// Registers <see cref="IEventBus"/> from the "Messaging" section. InMemory needs nothing; RabbitMq also
    /// registers the connection loop as a hosted service and a readiness check named "event-bus".
    /// </summary>
    public static IServiceCollection AddOpenBedsideMessaging(this IServiceCollection services, IConfiguration configuration)
    {
        var section = configuration.GetSection(MessagingOptions.Section);
        services.Configure<MessagingOptions>(section);
        var transport = section["Transport"] ?? "InMemory";

        if (transport.Equals("RabbitMq", StringComparison.OrdinalIgnoreCase))
        {
            services.AddSingleton<RabbitMqEventBus>();
            services.AddSingleton<IEventBus>(sp => sp.GetRequiredService<RabbitMqEventBus>());
            services.AddHostedService(sp => sp.GetRequiredService<RabbitMqEventBus>());
        }
        else if (transport.Equals("InMemory", StringComparison.OrdinalIgnoreCase))
        {
            services.AddSingleton<IEventBus, InMemoryEventBus>();
        }
        else throw new InvalidOperationException($"Unknown Messaging:Transport '{transport}'. Use InMemory or RabbitMq.");

        services.AddHealthChecks().AddCheck<EventBusHealthCheck>("event-bus", tags: ["ready"]);
        return services;
    }
}

/// <summary>
/// Degraded (not Unhealthy) while the broker is away: the gateway keeps monitoring patients and buffers events,
/// so an orchestrator must not restart it for that — but operators should see it.
/// </summary>
public sealed class EventBusHealthCheck(IEventBus bus) : IHealthCheck
{
    public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        var s = bus.Status;
        var data = new Dictionary<string, object>
        {
            ["transport"] = s.Transport, ["published"] = s.Published, ["consumed"] = s.Consumed,
            ["dropped"] = s.Dropped, ["failed"] = s.Failed, ["buffered"] = s.Buffered,
        };
        return Task.FromResult(s.Connected
            ? HealthCheckResult.Healthy($"{s.Transport} connected", data)
            : HealthCheckResult.Degraded($"{s.Transport} disconnected, {s.Buffered} events buffered: {s.LastError}", data: data));
    }
}
