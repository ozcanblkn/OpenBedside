using System.Text.Json.Serialization;
using System.Threading.Channels;
using OpenBedside.Clinical;
using OpenBedside.Messaging;

namespace OpenBedside.Gateway.Hosting;

public static class GatewayServiceCollectionExtensions
{
    /// <summary>Registers the whole gateway: device adapters, processing pipeline, delivery and the realtime hub.</summary>
    public static IServiceCollection AddOpenBedsideGateway(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<GatewayOptions>(configuration.GetSection("Gateway"));
        services.AddOpenBedsideAuth();
        services.AddSingleton<WardState>();
        services.AddSingleton(new AlarmEngine(historySize: 5000)); // ~12 h of a busy unit, for analytics
        services.AddSingleton(new MessageLog());
        services.AddSingleton(new AuditLog());
        services.AddSingleton(new StripStore());
        services.AddSingleton<PumpRackRegistry>();
        services.AddSingleton<Hl7Outbound>();
        services.AddHostedService(sp => sp.GetRequiredService<Hl7Outbound>());
        services.AddSingleton<EmbeddedEmr>();
        services.AddHostedService(sp => sp.GetRequiredService<EmbeddedEmr>());
        services.AddSingleton<ProtocolTap>();
        services.AddHostedService(sp => sp.GetRequiredService<ProtocolTap>());
        services.AddSingleton(Channel.CreateBounded<VitalsEvent>(new BoundedChannelOptions(10_000)
        {
            FullMode = BoundedChannelFullMode.DropOldest, // under back-pressure, fresh vitals beat stale ones
            SingleReader = true,
        }));
        services.AddHostedService<DeviceListener>();
        services.AddHostedService<VentilatorListener>();
        services.AddHostedService<PumpPoller>();
        services.AddHostedService<AdtListener>();
        services.AddHostedService<ObservationPipeline>();
        services.AddHostedService<AlarmService>();
        services.AddHostedService<EmbeddedSimulator>();
        services.AddSignalR().AddJsonProtocol(o =>
        {
            o.PayloadSerializerOptions.DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull;
            o.PayloadSerializerOptions.NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals;
        });
        services.ConfigureHttpJsonOptions(o =>
        {
            o.SerializerOptions.DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull;
            o.SerializerOptions.NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals;
            o.SerializerOptions.Converters.Add(new JsonStringEnumConverter());
        });
        // ---- integration events: in-process by default, RabbitMQ when Messaging:Transport = RabbitMq ----
        services.AddOpenBedsideMessaging(configuration);
        services.AddHealthChecks().AddCheck<OutboundHealthCheck>("hl7-outbound", tags: ["ready"]);
        services.AddSingleton<IntegrationEvents>();
        services.AddHostedService<SiteHeartbeatPublisher>();

        // ---- FHIR R4 push (off unless FhirExport:BaseUrl is set) ----
        services.Configure<FhirExportOptions>(configuration.GetSection(FhirExportOptions.Section));
        services.AddHttpClient(FhirExporter.HttpClientName, c => c.Timeout = TimeSpan.FromSeconds(15));
        services.AddSingleton<FhirExporter>();
        services.AddHostedService(sp => sp.GetRequiredService<FhirExporter>());

        // ---- edge → enterprise hub over HTTPS (off unless HubForwarding:Url is set) ----
        services.Configure<HubForwardingOptions>(configuration.GetSection(HubForwardingOptions.Section));
        services.AddHttpClient(HubForwarder.HttpClientName, c => c.Timeout = TimeSpan.FromSeconds(10));
        services.AddSingleton<HubForwarder>();
        services.AddHostedService(sp => sp.GetRequiredService<HubForwarder>());
        return services;
    }
}
