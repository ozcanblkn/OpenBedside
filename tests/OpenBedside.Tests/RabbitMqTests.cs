using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using OpenBedside.Contracts;
using OpenBedside.Messaging;

namespace OpenBedside.Tests;

/// <summary>Runs only against a real broker: set OPENBEDSIDE_RABBITMQ (CI starts a RabbitMQ service container).</summary>
public sealed class RabbitMqFactAttribute : FactAttribute
{
    public RabbitMqFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Url)) Skip = "Set OPENBEDSIDE_RABBITMQ=amqp://guest:guest@localhost:5672/ to run against a broker.";
    }

    public static string? Url => Environment.GetEnvironmentVariable("OPENBEDSIDE_RABBITMQ");
}

public class RabbitMqTests
{
    private static async Task<RabbitMqEventBus> Start(string exchange)
    {
        var bus = new RabbitMqEventBus(Options.Create(new MessagingOptions
        {
            Transport = "RabbitMq",
            RabbitMq = new RabbitMqOptions { Url = RabbitMqFactAttribute.Url!, Exchange = exchange },
        }), NullLogger<RabbitMqEventBus>.Instance);
        await bus.StartAsync(default);
        await Until(() => bus.Status.Connected, 15_000);
        return bus;
    }

    private static async Task Until(Func<bool> ok, int ms = 10_000)
    {
        var end = DateTime.UtcNow.AddMilliseconds(ms);
        while (!ok() && DateTime.UtcNow < end) await Task.Delay(25);
        Assert.True(ok(), "condition not met in time");
    }

    private static AlarmChanged Alarm(string site, int i) => new()
    {
        Site = site, Bed = "ICU-01", AlarmId = $"A{i}", Transition = "Raised", Priority = "High", Code = "SPO2_LOW", Text = "SpO2 low",
    };

    [RabbitMqFact]
    public async Task Events_cross_the_broker_from_a_gateway_to_independent_consumers()
    {
        string exchange = $"openbedside.test.{Guid.NewGuid():N}";
        var gateway = await Start(exchange);
        var hubA = await Start(exchange);
        var hubB = await Start(exchange);
        try
        {
            var a = new List<AlarmChanged>();
            int sharedA = 0, sharedB = 0;
            string tag = Guid.NewGuid().ToString("N")[..8];
            // fan-out: "pager" sees everything; competing consumers: two instances of "chart" share one durable queue
            // (a non-durable queue is exclusive to one connection, so it cannot be shared)
            await using var pager = hubA.Subscribe<AlarmChanged>($"pager-{tag}", (e, _) => { lock (a) a.Add(e); return Task.CompletedTask; }, new(Durable: false));
            await using var c1 = hubA.Subscribe<AlarmChanged>($"chart-{tag}", (_, _) => { Interlocked.Increment(ref sharedA); return Task.CompletedTask; }, new(Prefetch: 1));
            await using var c2 = hubB.Subscribe<AlarmChanged>($"chart-{tag}", (_, _) => { Interlocked.Increment(ref sharedB); return Task.CompletedTask; }, new(Prefetch: 1));
            await Task.Delay(500); // let the consumers bind

            for (int i = 0; i < 40; i++) gateway.Publish(Alarm("site-a/icu-1", i));
            await Until(() => a.Count == 40 && sharedA + sharedB == 40);

            Assert.Equal(40, gateway.Status.Published);
            Assert.Equal(Enumerable.Range(0, 40).Select(i => $"A{i}"), a.Select(x => x.AlarmId)); // one publisher → order kept
            Assert.Equal("site-a/icu-1", a[0].Site);
        }
        finally
        {
            foreach (var b in new[] { gateway, hubA, hubB }) { await b.StopAsync(default); b.Dispose(); }
        }
    }

    [RabbitMqFact]
    public async Task A_message_the_consumer_cannot_handle_is_dead_lettered_not_redelivered_forever()
    {
        string exchange = $"openbedside.test.{Guid.NewGuid():N}";
        var bus = await Start(exchange);
        try
        {
            int calls = 0;
            await using var s = bus.Subscribe<AlarmChanged>($"poison-{Guid.NewGuid():N}", (_, _) =>
            {
                Interlocked.Increment(ref calls);
                throw new InvalidOperationException("cannot chart this");
            });
            await Task.Delay(500);
            bus.Publish(Alarm("site-a", 1));
            await Until(() => bus.Status.Failed == 1);
            await Task.Delay(1000);
            Assert.Equal(1, calls); // nacked without requeue → went to the .dead queue
            Assert.Contains("cannot chart this", bus.Status.LastError);
        }
        finally { await bus.StopAsync(default); bus.Dispose(); }
    }
}
