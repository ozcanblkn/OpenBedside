using Microsoft.Extensions.Options;

namespace OpenBedside.Gateway.Api;

internal static class EndpointHelpers
{
    public static GatewayOptions Opt(IServiceProvider sp) => sp.GetRequiredService<IOptions<GatewayOptions>>().Value;
}
