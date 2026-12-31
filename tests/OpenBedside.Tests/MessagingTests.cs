using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using OpenBedside.Contracts;
using OpenBedside.Messaging;

namespace OpenBedside.Tests;

public class MessagingTests
{
    private static VitalsObserved Vitals(string bed, int news2 = 1) => new()
    {
        Site = "site-a/icu-1",
        Bed = bed,
        Vitals = [new VitalSign("HeartRate", 88, "/min", "147842")],
        News2 = news2,
    };

    private static async Task Until(Func<bool> ok, int ms = 3000)
    {
        var end = DateTime.UtcNow.AddMilliseconds(ms);
        while (!ok() && DateTime.UtcNow < end) await Task.Delay(10);
        Assert.True(ok(), "condition not met in time");
    }

    [Fact]
    public async Task Every_subscriber_name_gets_every_event()
    {
        var bus = new InMemoryEventBus(NullLogger<InMemoryEventBus>.Instance);
        int a = 0, b = 0;
        await using var sa = bus.Subscribe<VitalsObserved>("fhir-export", (_, _) => { Interlocked.Increment(ref a); return Task.CompletedTask; });
        await using var sb = bus.Subscribe<VitalsObserved>("analytics", (_, _) => { Interlocked.Increment(ref b); return Task.CompletedTask; });

        for (int i = 0; i < 50; i++) bus.Publish(Vitals("ICU-01"));
        await Until(() => a == 50 && b == 50);
        Assert.Equal(50, bus.Status.Published);
        Assert.Equal(100, bus.Status.Consumed);
    }

    [Fact]
    public async Task Subscribers_only_see_their_event_type()
    {
        var bus = new InMemoryEventBus(NullLogger<InMemoryEventBus>.Instance);
        var alarms = new List<AlarmChanged>();
        await using var s = bus.Subscribe<AlarmChanged>("pager", (e, _) => { lock (alarms) alarms.Add(e); return Task.CompletedTask; });

        bus.Publish(Vitals("ICU-01"));
        bus.Publish(new AlarmChanged { Site = "s", Bed = "ICU-01", AlarmId = "A1", Transition = "Raised", Priority = "High", Code = "SPO2_LOW", Text = "SpO2 low" });
        await Until(() => alarms.Count == 1);
        await Task.Delay(50);
        Assert.Single(alarms);
    }

    [Fact]
    public async Task A_failing_consumer_neither_blocks_nor_breaks_the_others()
    {
        var bus = new InMemoryEventBus(NullLogger<InMemoryEventBus>.Instance);
        int good = 0;
        await using var bad = bus.Subscribe<VitalsObserved>("broken", (_, _) => throw new InvalidOperationException("boom"));
        await using var ok = bus.Subscribe<VitalsObserved>("healthy", (_, _) => { Interlocked.Increment(ref good); return Task.CompletedTask; });

        for (int i = 0; i < 10; i++) bus.Publish(Vitals("ICU-01"));
        await Until(() => good == 10 && bus.Status.Failed == 10);
        Assert.Contains("boom", bus.Status.LastError);
    }

    [Fact]
    public async Task A_slow_consumer_is_bounded_and_drops_are_counted_not_hidden()
    {
        var bus = new InMemoryEventBus(NullLogger<InMemoryEventBus>.Instance, capacityPerSubscriber: 5);
        var gate = new TaskCompletionSource();
        await using var slow = bus.Subscribe<VitalsObserved>("slow", async (_, ct) => await gate.Task.WaitAsync(ct));

        for (int i = 0; i < 20; i++) bus.Publish(Vitals("ICU-01")); // publisher never waits
        Assert.True(bus.Status.Dropped >= 14, $"dropped {bus.Status.Dropped}");
        gate.SetResult();
    }

    [Fact]
    public void Wire_format_is_camelCase_json_with_a_stable_type_name_and_routing_key()
    {
        var e = Vitals("ICU-03", news2: 7);
        var json = JsonSerializer.Serialize(e, EventTypes.Json);
        Assert.Contains("\"bed\":\"ICU-03\"", json);
        Assert.Contains("\"schemaVersion\":1", json);
        Assert.DoesNotContain("patientMrn", json); // nulls omitted

        Assert.Equal("vitals.observed", EventTypes.NameOf<VitalsObserved>());
        Assert.Equal("site-a_icu-1.vitals.observed", EventTypes.RoutingKey(e));
        Assert.Equal(typeof(AlarmChanged), EventTypes.TypeOf("alarm.changed"));

        // consumers ignore members they do not know (forward compatibility)
        var newer = json.Replace("{", "{\"addedInV1_3\":true,");
        var back = JsonSerializer.Deserialize<VitalsObserved>(newer, EventTypes.Json)!;
        Assert.Equal(7, back.News2);
        Assert.Equal(e.Id, back.Id);
    }
}
