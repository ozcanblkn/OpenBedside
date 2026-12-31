using System.Net.Http.Json;
using Microsoft.Extensions.Options;
using OpenBedside.Contracts;
using OpenBedside.Messaging;

namespace OpenBedside.Gateway;

public sealed class HubForwardingOptions
{
    public const string Section = "HubForwarding";
    /// <summary>Base URL of an OpenBedside Hub, e.g. https://hub.example.org. Empty = off.</summary>
    public string? Url { get; set; }
    public string? ApiKey { get; set; }
}

/// <summary>
/// Edge-to-hub over HTTPS for sites whose firewall allows outbound web traffic but no AMQP. Forwards the
/// summary events (heartbeat, alarms, ADT) — not raw vitals — so one hospital costs a few requests a second.
/// </summary>
public sealed class HubForwarder(IEventBus bus, IHttpClientFactory http, IOptions<HubForwardingOptions> options, ILogger<HubForwarder> log) : BackgroundService
{
    public const string HttpClientName = "hub-forward";
    private long _sent, _failed;
    private string? _lastError;

    public object Status => new
    {
        enabled = !string.IsNullOrWhiteSpace(options.Value.Url),
        target = options.Value.Url,
        sent = Interlocked.Read(ref _sent),
        failed = Interlocked.Read(ref _failed),
        lastError = _lastError,
    };

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (string.IsNullOrWhiteSpace(options.Value.Url)) return;
        // heartbeats are superseded every 5 s: a small queue is enough; alarms and ADT must not be shed casually
        await using var a = bus.Subscribe<SiteHeartbeat>("hub-forward", Forward, new(MaxLength: 10));
        await using var b = bus.Subscribe<AlarmChanged>("hub-forward", ForwardWithRetry);
        await using var c = bus.Subscribe<AdtOccurred>("hub-forward", ForwardWithRetry);
        log.LogInformation("Forwarding site events to hub {Url}", options.Value.Url);
        try { await Task.Delay(Timeout.Infinite, stoppingToken); } catch (OperationCanceledException) { }
    }

    private async Task ForwardWithRetry<T>(T e, CancellationToken ct) where T : IntegrationEvent
    {
        for (int attempt = 1; ; attempt++)
        {
            try { await Forward(e, ct); return; }
            catch (Exception) when (attempt < 5 && !ct.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromSeconds(Math.Pow(2, attempt)), ct);
            }
        }
    }

    private async Task Forward<T>(T e, CancellationToken ct) where T : IntegrationEvent
    {
        var o = options.Value;
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, $"{o.Url!.TrimEnd('/')}/api/ingest/{EventTypes.NameOf<T>()}")
            {
                Content = JsonContent.Create(e, options: EventTypes.Json),
            };
            if (!string.IsNullOrEmpty(o.ApiKey)) req.Headers.Add("X-Api-Key", o.ApiKey);
            using var res = await http.CreateClient(HttpClientName).SendAsync(req, ct);
            res.EnsureSuccessStatusCode();
            Interlocked.Increment(ref _sent);
            _lastError = null;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            Interlocked.Increment(ref _failed);
            _lastError = ex.Message;
            throw;
        }
    }
}
