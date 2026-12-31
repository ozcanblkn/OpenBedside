using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using OpenBedside.Contracts;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;

namespace OpenBedside.Messaging;

/// <summary>
/// RabbitMQ transport.
/// <list type="bullet">
/// <item>One durable topic exchange; routing key <c>{site}.{event-type}</c>, so a consumer can bind to
/// <c>*.alarm.changed</c> (all sites) or <c>site-a_icu-1.#</c> (one site).</item>
/// <item>Publishing goes through a local bounded outbox drained by one loop with publisher confirms: the
/// clinical pipeline never waits for the broker, and a broker outage costs buffering, not data or latency.</item>
/// <item>Each subscriber name is one durable queue (competing consumers) with a dead-letter queue for poison messages.</item>
/// <item>The loop owns the connection: on loss it backs off exponentially, reconnects and redeclares topology.</item>
/// </list>
/// </summary>
public sealed class RabbitMqEventBus : BackgroundService, IEventBus
{
    private readonly RabbitMqOptions _o;
    private readonly ILogger<RabbitMqEventBus> _log;
    private readonly Channel<Outgoing> _outbox;
    private readonly record struct Outgoing(IntegrationEvent Event, ActivityContext Parent);
    private Outgoing? _inFlight; // read from the outbox but not yet confirmed: survives a reconnect
    private readonly ConcurrentDictionary<string, Registration> _registrations = new();
    private volatile bool _connected;
    private volatile string? _lastError;
    private long _published, _consumed, _dropped, _failed;
    private IConnection? _connection;
    private readonly SemaphoreSlim _topology = new(1, 1); // serialises consumer start-up between Subscribe and (re)connect

    public RabbitMqEventBus(IOptions<MessagingOptions> options, ILogger<RabbitMqEventBus> log)
    {
        _o = options.Value.RabbitMq;
        _log = log;
        _outbox = Channel.CreateBounded<Outgoing>(new BoundedChannelOptions(_o.OutboxCapacity)
        {
            FullMode = BoundedChannelFullMode.Wait, SingleReader = true,
        });
    }

    public EventBusStatus Status => new("RabbitMq", _connected, Interlocked.Read(ref _published), Interlocked.Read(ref _consumed),
        Interlocked.Read(ref _dropped), Interlocked.Read(ref _failed), _outbox.Reader.Count, _lastError);

    public void Publish(IntegrationEvent @event)
    {
        // the caller's trace context travels with the event, so a span on the hub links back to the bedside
        var item = new Outgoing(@event, Activity.Current?.Context ?? default);
        if (_outbox.Writer.TryWrite(item)) return;
        // Outbox full (long outage): shed the oldest event to keep the newest — fresh state beats stale state.
        if (_outbox.Reader.TryRead(out _)) Interlocked.Increment(ref _dropped);
        if (!_outbox.Writer.TryWrite(item)) Interlocked.Increment(ref _dropped);
    }

    public IAsyncDisposable Subscribe<T>(string subscriber, Func<T, CancellationToken, Task> handler, SubscriptionOptions? options = null)
        where T : IntegrationEvent
    {
        var type = EventTypes.NameOf<T>();
        var queue = $"openbedside.{subscriber}.{type}";
        var reg = new Registration(queue, type, options ?? new(), async (body, ct) =>
        {
            var e = JsonSerializer.Deserialize<T>(body.Span, EventTypes.Json) ?? throw new JsonException("Empty message body.");
            await handler(e, ct);
        }, this);
        if (!_registrations.TryAdd(queue, reg)) throw new InvalidOperationException($"Subscription '{queue}' already exists in this process.");
        _ = StartLateAsync(reg);
        return reg;
    }

    private async Task StartLateAsync(Registration reg)
    {
        await _topology.WaitAsync();
        try
        {
            if (_connection is { IsOpen: true } c && !reg.Started) await reg.StartAsync(c, _o.Exchange, CancellationToken.None);
        }
        catch (Exception ex) { _lastError = ex.Message; _log.LogWarning(ex, "Could not start consumer {Queue}", reg.Queue); }
        finally { _topology.Release(); }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var delay = TimeSpan.FromSeconds(1);
        while (!stoppingToken.IsCancellationRequested)
        {
            using var lost = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            try
            {
                var factory = new ConnectionFactory
                {
                    Uri = new Uri(_o.Url),
                    ClientProvidedName = $"openbedside@{Environment.MachineName}",
                    AutomaticRecoveryEnabled = false, // this loop is the single recovery mechanism
                    RequestedHeartbeat = TimeSpan.FromSeconds(15),
                };
                await using var conn = await factory.CreateConnectionAsync(stoppingToken);
                conn.ConnectionShutdownAsync += (_, e) =>
                {
                    _lastError = $"Connection closed: {e.ReplyText}";
                    lost.Cancel();
                    return Task.CompletedTask;
                };
                await using var pub = await conn.CreateChannelAsync(
                    new CreateChannelOptions(publisherConfirmationsEnabled: true, publisherConfirmationTrackingEnabled: true), stoppingToken);
                await pub.ExchangeDeclareAsync(_o.Exchange, ExchangeType.Topic, durable: true, autoDelete: false, cancellationToken: stoppingToken);
                await _topology.WaitAsync(stoppingToken);
                try
                {
                    foreach (var r in _registrations.Values.Where(r => !r.Started)) await r.StartAsync(conn, _o.Exchange, stoppingToken);
                    _connection = conn;
                }
                finally { _topology.Release(); }

                _connected = true;
                _lastError = null;
                delay = TimeSpan.FromSeconds(1);
                _log.LogInformation("RabbitMQ connected ({Endpoint}), exchange {Exchange}", conn.Endpoint, _o.Exchange);

                await PublishLoopAsync(pub, lost.Token);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                if (ex is not OperationCanceledException) _lastError = ex.Message; // keep the shutdown reason
                _log.LogWarning("RabbitMQ unavailable ({Error}); retrying in {Delay}s, {Buffered} events buffered",
                    ex.Message, delay.TotalSeconds, _outbox.Reader.Count);
            }
            finally
            {
                _connected = false;
                _connection = null;
                foreach (var r in _registrations.Values) await r.StopAsync();
            }

            try { await Task.Delay(delay, stoppingToken); } catch (OperationCanceledException) { break; }
            delay = TimeSpan.FromSeconds(Math.Min(delay.TotalSeconds * 2, _o.MaxReconnectDelaySeconds));
        }
    }

    private async Task PublishLoopAsync(IChannel ch, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            _inFlight ??= await _outbox.Reader.ReadAsync(ct);
            var next = _inFlight.Value;
            var pending = next.Event;
            var name = EventTypes.NameOf(pending.GetType());
            using var activity = Telemetry.Source.StartActivity($"{name} publish", ActivityKind.Producer, next.Parent);
            activity?.SetTag("messaging.system", "rabbitmq");
            activity?.SetTag("messaging.destination.name", _o.Exchange);
            activity?.SetTag("messaging.rabbitmq.destination.routing_key", EventTypes.RoutingKey(pending));
            activity?.SetTag("messaging.message.id", pending.Id.ToString());
            var props = new BasicProperties
            {
                Persistent = true,
                ContentType = "application/json",
                Type = name,
                MessageId = pending.Id.ToString(),
                AppId = "openbedside",
                Timestamp = new AmqpTimestamp(pending.OccurredAt.ToUnixTimeSeconds()),
                Headers = new Dictionary<string, object?> { ["site"] = pending.Site, ["schema-version"] = pending.SchemaVersion },
            };
            if (activity is not null) props.Headers["traceparent"] = Telemetry.TraceParent(activity);
            var body = JsonSerializer.SerializeToUtf8Bytes(pending, pending.GetType(), EventTypes.Json);
            // Awaits the broker confirm; throws on nack or connection loss, and the event is retried after reconnect.
            await ch.BasicPublishAsync(_o.Exchange, EventTypes.RoutingKey(pending), mandatory: false, basicProperties: props, body: body, cancellationToken: ct);
            Interlocked.Increment(ref _published);
            _inFlight = null;
        }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken);
        foreach (var r in _registrations.Values) await r.StopAsync();
    }

    private sealed class Registration(string queue, string type, SubscriptionOptions opts,
        Func<ReadOnlyMemory<byte>, CancellationToken, Task> handle, RabbitMqEventBus bus) : IAsyncDisposable
    {
        private IChannel? _channel;
        private CancellationTokenSource? _cts;
        public string Queue => queue;
        public bool Started => _channel is not null;

        public async Task StartAsync(IConnection conn, string exchange, CancellationToken ct)
        {
            var ch = await conn.CreateChannelAsync(cancellationToken: ct);
            var args = new Dictionary<string, object?>();
            if (opts.Durable)
            {
                string dlx = exchange + ".dlx", dead = queue + ".dead";
                await ch.ExchangeDeclareAsync(dlx, ExchangeType.Direct, durable: true, autoDelete: false, cancellationToken: ct);
                await ch.QueueDeclareAsync(dead, durable: true, exclusive: false, autoDelete: false, cancellationToken: ct);
                await ch.QueueBindAsync(dead, dlx, queue, cancellationToken: ct);
                args["x-dead-letter-exchange"] = dlx;
                args["x-dead-letter-routing-key"] = queue;
            }
            if (opts.MaxLength is { } max) { args["x-max-length"] = max; args["x-overflow"] = "drop-head"; }
            await ch.QueueDeclareAsync(queue, durable: opts.Durable, exclusive: !opts.Durable, autoDelete: !opts.Durable, arguments: args, cancellationToken: ct);
            await ch.QueueBindAsync(queue, exchange, $"*.{type}", cancellationToken: ct);
            await ch.BasicQosAsync(0, opts.Prefetch, global: false, cancellationToken: ct);

            _cts = new CancellationTokenSource();
            var token = _cts.Token;
            var consumer = new AsyncEventingBasicConsumer(ch);
            consumer.ReceivedAsync += async (_, ea) =>
            {
                ActivityContext parent = default;
                if (ea.BasicProperties.Headers?.TryGetValue("traceparent", out var tp) == true && tp is byte[] raw)
                    ActivityContext.TryParse(Encoding.UTF8.GetString(raw), null, out parent);
                using var activity = Telemetry.Source.StartActivity($"{type} process", ActivityKind.Consumer, parent);
                activity?.SetTag("messaging.system", "rabbitmq");
                activity?.SetTag("messaging.destination.name", queue);
                activity?.SetTag("messaging.message.id", ea.BasicProperties.MessageId);
                try
                {
                    await handle(ea.Body, token);
                    await ch.BasicAckAsync(ea.DeliveryTag, multiple: false, token);
                    Interlocked.Increment(ref bus._consumed);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // Poison or failing message: dead-letter it rather than redeliver forever.
                    Interlocked.Increment(ref bus._failed);
                    bus._lastError = $"{queue}: {ex.Message}";
                    bus._log.LogError(ex, "Consumer {Queue} failed; message {MessageId} dead-lettered", queue, ea.BasicProperties.MessageId);
                    activity?.SetStatus(ActivityStatusCode.Error, ex.Message);
                    await ch.BasicNackAsync(ea.DeliveryTag, multiple: false, requeue: false, CancellationToken.None);
                }
            };
            await ch.BasicConsumeAsync(queue, autoAck: false, consumer, ct);
            _channel = ch;
        }

        public async Task StopAsync()
        {
            if (_cts is { } cts) { await cts.CancelAsync(); cts.Dispose(); _cts = null; }
            if (_channel is { } ch)
            {
                _channel = null;
                try { await ch.DisposeAsync(); } catch (Exception) { /* connection already gone */ }
            }
        }

        public async ValueTask DisposeAsync()
        {
            bus._registrations.TryRemove(queue, out _);
            await StopAsync();
        }
    }
}
