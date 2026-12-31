using OpenBedside.Contracts;

namespace OpenBedside.Messaging;

/// <summary>
/// Publish/subscribe for <see cref="IntegrationEvent"/>s. The clinical path never waits for a consumer or a broker:
/// <see cref="Publish"/> only enqueues; transports deliver at-least-once in the background.
/// </summary>
public interface IEventBus
{
    /// <summary>Enqueue for delivery. Never blocks and never throws because a broker is down.</summary>
    void Publish(IntegrationEvent @event);

    /// <summary>
    /// Start a named, competing-consumer subscription. Instances that use the same <paramref name="subscriber"/>
    /// name share the work (horizontal scale-out); different names each get every event (fan-out).
    /// </summary>
    IAsyncDisposable Subscribe<T>(string subscriber, Func<T, CancellationToken, Task> handler, SubscriptionOptions? options = null)
        where T : IntegrationEvent;

    EventBusStatus Status { get; }
}

/// <param name="MaxLength">Bound the queue; oldest messages are dropped first (right for vitals, wrong for alarms).</param>
/// <param name="Prefetch">Unacknowledged messages a consumer may hold.</param>
/// <param name="Durable">False for per-replica read models: the queue lives as long as the connection (exclusive, auto-delete).</param>
public sealed record SubscriptionOptions(int? MaxLength = null, ushort Prefetch = 64, bool Durable = true);

public sealed record EventBusStatus(
    string Transport, bool Connected, long Published, long Consumed, long Dropped, long Failed, int Buffered, string? LastError);

public sealed class MessagingOptions
{
    public const string Section = "Messaging";
    /// <summary>"InMemory" (default, single process) or "RabbitMq".</summary>
    public string Transport { get; set; } = "InMemory";
    /// <summary>Site identity stamped on every published event.</summary>
    public string Site { get; set; } = "local/icu";
    public string SiteDisplayName { get; set; } = "Demo ICU";
    public RabbitMqOptions RabbitMq { get; set; } = new();
}

public sealed class RabbitMqOptions
{
    public string Url { get; set; } = "amqp://guest:guest@localhost:5672/";
    public string Exchange { get; set; } = "openbedside.events";
    /// <summary>Events held locally while the broker is unreachable; beyond this the oldest are dropped and counted.</summary>
    public int OutboxCapacity { get; set; } = 50_000;
    public int MaxReconnectDelaySeconds { get; set; } = 30;
}

/// <summary>Base for a hosted consumer: declare what you handle, the bus does the plumbing.</summary>
public abstract class EventConsumer<T>(IEventBus bus) : Microsoft.Extensions.Hosting.BackgroundService where T : IntegrationEvent
{
    protected abstract string Subscriber { get; }
    protected virtual SubscriptionOptions? Options => null;
    protected abstract Task HandleAsync(T @event, CancellationToken ct);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await using var sub = bus.Subscribe<T>(Subscriber, HandleAsync, Options);
        try { await Task.Delay(Timeout.Infinite, stoppingToken); }
        catch (OperationCanceledException) { }
    }
}
