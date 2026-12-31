using System.Collections.Concurrent;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using OpenBedside.Contracts;

namespace OpenBedside.Messaging;

/// <summary>
/// Single-process transport. Each subscriber name owns one bounded queue (so a slow consumer cannot stall the
/// publisher or other consumers) drained by one worker; same semantics as a RabbitMQ queue per subscriber.
/// </summary>
public sealed class InMemoryEventBus(ILogger<InMemoryEventBus> log, int capacityPerSubscriber = 10_000) : IEventBus
{
    private readonly ILogger<InMemoryEventBus> _log = log;
    private readonly ConcurrentDictionary<string, Subscription> _subs = new();
    private long _published, _consumed, _dropped, _failed;
    private string? _lastError;

    public EventBusStatus Status => new("InMemory", true, Interlocked.Read(ref _published), Interlocked.Read(ref _consumed),
        Interlocked.Read(ref _dropped), Interlocked.Read(ref _failed), _subs.Values.Sum(s => s.Count), _lastError);

    public void Publish(IntegrationEvent @event)
    {
        Interlocked.Increment(ref _published);
        foreach (var s in _subs.Values)
            if (s.Accepts(@event) && !s.TryWrite(@event)) Interlocked.Increment(ref _dropped);
    }

    public IAsyncDisposable Subscribe<T>(string subscriber, Func<T, CancellationToken, Task> handler, SubscriptionOptions? options = null)
        where T : IntegrationEvent
    {
        var key = $"{subscriber}:{EventTypes.NameOf<T>()}";
        var sub = new Subscription(typeof(T), options?.MaxLength ?? capacityPerSubscriber,
            (e, ct) => handler((T)e, ct), this, key);
        if (!_subs.TryAdd(key, sub)) throw new InvalidOperationException($"Subscription '{key}' already exists in this process.");
        return sub;
    }

    private sealed class Subscription : IAsyncDisposable
    {
        private readonly Type _type;
        private readonly Channel<IntegrationEvent> _queue;
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _worker;
        private readonly InMemoryEventBus _bus;
        private readonly string _key;
        private int _count;

        public Subscription(Type type, int capacity, Func<IntegrationEvent, CancellationToken, Task> handler, InMemoryEventBus bus, string key)
        {
            _type = type; _bus = bus; _key = key;
            _queue = Channel.CreateBounded<IntegrationEvent>(new BoundedChannelOptions(capacity)
            {
                // Wait mode makes TryWrite return false when full, so a drop is counted instead of silently swallowed.
                FullMode = BoundedChannelFullMode.Wait, SingleReader = true,
            });
            _worker = Task.Run(() => RunAsync(handler));
        }

        public int Count => Volatile.Read(ref _count);
        public bool Accepts(IntegrationEvent e) => _type.IsInstanceOfType(e);

        public bool TryWrite(IntegrationEvent e)
        {
            if (!_queue.Writer.TryWrite(e)) return false;
            Interlocked.Increment(ref _count);
            return true;
        }

        private async Task RunAsync(Func<IntegrationEvent, CancellationToken, Task> handler)
        {
            try
            {
                await foreach (var e in _queue.Reader.ReadAllAsync(_cts.Token))
                {
                    Interlocked.Decrement(ref _count);
                    try
                    {
                        await handler(e, _cts.Token);
                        Interlocked.Increment(ref _bus._consumed);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        Interlocked.Increment(ref _bus._failed);
                        _bus._lastError = $"{_key}: {ex.Message}";
                        _bus._log.LogError(ex, "Consumer {Subscription} failed on {EventId}", _key, e.Id);
                    }
                }
            }
            catch (OperationCanceledException) { }
        }

        public async ValueTask DisposeAsync()
        {
            _bus._subs.TryRemove(_key, out _);
            _queue.Writer.TryComplete();
            await _cts.CancelAsync();
            try { await _worker; } catch (OperationCanceledException) { }
            _cts.Dispose();
        }
    }
}
