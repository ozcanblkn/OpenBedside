using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace OpenBedside.Gateway;

/// <summary>
/// Degraded when the EMR has not acknowledged for a while: patients are still monitored and nothing is lost
/// (store-and-forward), but charting is delayed and someone should look at the interface.
/// </summary>
public sealed class OutboundHealthCheck(Hl7Outbound outbound) : IHealthCheck
{
    public const int DegradedDepth = 200;

    public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        int depth = outbound.Depth;
        var data = new Dictionary<string, object> { ["depth"] = depth, ["delivered"] = outbound.Delivered };
        return Task.FromResult(depth >= DegradedDepth
            ? HealthCheckResult.Degraded($"{depth} HL7 messages waiting for the EMR", data: data)
            : HealthCheckResult.Healthy($"{depth} queued", data));
    }
}
