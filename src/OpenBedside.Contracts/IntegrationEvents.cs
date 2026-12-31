using System.Text.Json;
using System.Text.Json.Serialization;

namespace OpenBedside.Contracts;

/// <summary>
/// Base of every event a gateway publishes. Events are facts ("vitals were observed"), never commands,
/// so any number of consumers can subscribe without the publisher knowing about them.
/// </summary>
/// <remarks>
/// Compatibility rule: within a <see cref="SchemaVersion"/> fields are only ever added, never renamed or
/// removed, so consumers must ignore members they do not know. A breaking change gets a new event type.
/// </remarks>
public abstract record IntegrationEvent
{
    /// <summary>Unique per event; consumers use it to de-duplicate redeliveries (at-least-once transport).</summary>
    public Guid Id { get; init; } = Guid.NewGuid();
    /// <summary>The publishing gateway, e.g. "site-a/icu-1". Becomes the first routing-key segment.</summary>
    public required string Site { get; init; }
    public DateTimeOffset OccurredAt { get; init; } = DateTimeOffset.UtcNow;
    public int SchemaVersion { get; init; } = 1;
}

/// <summary>One measured value, coded the way FHIR and HL7 consumers expect.</summary>
/// <param name="Parameter">Stable parameter key, e.g. "HeartRate".</param>
/// <param name="Mdc">ISO/IEEE 11073-10101 code when there is one.</param>
/// <param name="Ucum">UCUM unit, e.g. "/min", "mm[Hg]".</param>
public sealed record VitalSign(string Parameter, double Value, string Ucum, string? Mdc = null);

/// <summary>A scored set of vitals for one bed (emitted at the HL7 cadence, not per device frame).</summary>
public sealed record VitalsObserved : IntegrationEvent
{
    public required string Bed { get; init; }
    public string? PatientMrn { get; init; }
    public string? PatientName { get; init; }
    public string? MonitorId { get; init; }
    public required IReadOnlyList<VitalSign> Vitals { get; init; }
    public int? News2 { get; init; }
    public string? News2Risk { get; init; }
}

/// <summary>An alarm was raised, cleared or acknowledged (IEC 60601-1-8 priorities).</summary>
public sealed record AlarmChanged : IntegrationEvent
{
    public required string Bed { get; init; }
    public required string AlarmId { get; init; }
    /// <summary>Raised, Cleared or Acknowledged.</summary>
    public required string Transition { get; init; }
    /// <summary>Low, Medium or High.</summary>
    public required string Priority { get; init; }
    public required string Code { get; init; }
    public required string Text { get; init; }
    public string? Value { get; init; }
}

/// <summary>Patient admitted (A01), transferred (A02) or discharged (A03) by the HIS.</summary>
public sealed record AdtOccurred : IntegrationEvent
{
    /// <summary>HL7 trigger event, e.g. "A01".</summary>
    public required string Trigger { get; init; }
    public string? Bed { get; init; }
    public string? FromBed { get; init; }
    public string? PatientMrn { get; init; }
    public string? PatientName { get; init; }
}

/// <summary>Periodic summary of a whole gateway — what an enterprise view needs without replaying every vital.</summary>
public sealed record SiteHeartbeat : IntegrationEvent
{
    public required string DisplayName { get; init; }
    public required IReadOnlyList<BedSummary> Beds { get; init; }
    public int DevicesOnline { get; init; }
    public int OutboundQueueDepth { get; init; }
    public long Hl7Delivered { get; init; }
    public string? Version { get; init; }
}

public sealed record BedSummary(
    string Bed, string? PatientMrn, string? PatientName, int? News2, string? Risk,
    int ActiveAlarms, string? TopAlarm, string? TopAlarmPriority, double? HeartRate, double? SpO2, double? Map, string? ForecastWarning);

/// <summary>Maps event CLR types to stable wire names (used as AMQP routing-key suffix and message type).</summary>
public static class EventTypes
{
    private static readonly Dictionary<Type, string> Names = new()
    {
        [typeof(VitalsObserved)] = "vitals.observed",
        [typeof(AlarmChanged)] = "alarm.changed",
        [typeof(AdtOccurred)] = "adt.occurred",
        [typeof(SiteHeartbeat)] = "site.heartbeat",
    };
    private static readonly Dictionary<string, Type> Types = Names.ToDictionary(kv => kv.Value, kv => kv.Key);

    public static string NameOf(Type t) => Names.TryGetValue(t, out var n) ? n : throw new ArgumentException($"{t.Name} is not a registered integration event.");
    public static string NameOf<T>() where T : IntegrationEvent => NameOf(typeof(T));
    public static Type? TypeOf(string name) => Types.GetValueOrDefault(name);
    public static IEnumerable<string> All => Names.Values;

    /// <summary>Wire format: camelCase JSON, enums as strings, nulls omitted, unknown members ignored.</summary>
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
        Converters = { new JsonStringEnumConverter() },
    };

    /// <summary>Routing key "{site}.{type}" with the site reduced to AMQP-safe characters ("site-a/icu-1" → "site-a_icu-1").</summary>
    public static string RoutingKey(IntegrationEvent e) => $"{SafeSite(e.Site)}.{NameOf(e.GetType())}";

    public static string SafeSite(string site) =>
        new(site.Trim().ToLowerInvariant().Select(c => char.IsAsciiLetterOrDigit(c) || c == '-' ? c : '_').ToArray());
}
