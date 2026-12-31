using System.Diagnostics;

namespace OpenBedside.Messaging;

/// <summary>
/// Tracing without a hard OpenTelemetry dependency: plain <see cref="ActivitySource"/> spans that cost nothing
/// unless a listener (OpenTelemetry, see OpenBedside.ServiceDefaults) is attached. Context crosses the broker
/// as a W3C <c>traceparent</c> header.
/// </summary>
public static class Telemetry
{
    public static readonly ActivitySource Source = new("OpenBedside.Messaging");

    public static string TraceParent(Activity a) =>
        $"00-{a.TraceId.ToHexString()}-{a.SpanId.ToHexString()}-{((a.ActivityTraceFlags & ActivityTraceFlags.Recorded) != 0 ? "01" : "00")}";
}
