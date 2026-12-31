using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Options;
using OpenBedside.Protocol;

namespace OpenBedside.Gateway;

/// <summary>
/// Ventilators (VNT over UDP). Connectionless: a device is "online" while datagrams keep coming.
/// Sequence numbers reveal lost datagrams; checksum failures are counted per device.
/// The device id is in every sentence, but the bed is only known after an ID sentence.
/// </summary>
public sealed class VentilatorListener(
    IOptions<GatewayOptions> options,
    WardState ward,
    IHubContext<MonitorHub> hub,
    ProtocolTap tap,
    ILogger<VentilatorListener> log) : BackgroundService
{
    private readonly ConcurrentDictionary<string, BedState> _devices = new();
    private readonly ConcurrentDictionary<string, uint> _lastSeq = new();
    private readonly ConcurrentDictionary<IPEndPoint, string> _endpoints = new();

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        using var udp = new UdpClient(new IPEndPoint(IPAddress.Any, options.Value.VentilatorPort));
        log.LogInformation("Ventilators (VNT/UDP) on udp/{Port}", options.Value.VentilatorPort);
        while (!ct.IsCancellationRequested)
        {
            UdpReceiveResult r;
            try { r = await udp.ReceiveAsync(ct); }
            catch (OperationCanceledException) { break; }
            catch (SocketException ex) { log.LogDebug("UDP receive: {Message}", ex.Message); continue; } // ICMP port unreachable etc.

            try { await HandleAsync(r.Buffer, r.RemoteEndPoint, ct); }
            catch (Exception ex) when (ex is not OperationCanceledException) { log.LogWarning(ex, "VNT datagram from {Remote} failed", r.RemoteEndPoint); }
        }
    }

    private async Task HandleAsync(byte[] datagram, IPEndPoint remote, CancellationToken ct)
    {
        string text = Encoding.ASCII.GetString(datagram);
        tap.CaptureRaw("VNT", _endpoints.GetValueOrDefault(remote) ?? remote.ToString(), datagram);
        VntMessage msg;
        try { msg = VntMessage.Parse(text); }
        catch (FormatException ex)
        {
            if (_endpoints.TryGetValue(remote, out var dev) && _devices.TryGetValue(dev, out var b)) Interlocked.Increment(ref b.Ventilator.Errors);
            tap.Record("VNT", dev ?? remote.ToString(), datagram, [new(0, datagram.Length, "ascii")], $"Rejected: {ex.Message}", error: true);
            return;
        }
        _endpoints[remote] = msg.DeviceId;

        if (msg.Type == "ID" && msg.Get("bed") is { Length: > 0 } bedName)
        {
            var bed = ward.GetOrAdd(bedName);
            bool wasOnline = bed.Ventilator.IsOnline(TimeSpan.FromSeconds(options.Value.OfflineAfterSeconds));
            bed.Ventilator.DeviceId = msg.DeviceId;
            bed.Ventilator.Model = msg.Get("model");
            bed.Ventilator.Endpoint = remote.ToString();
            bed.Ventilator.Connected = true;
            _devices[msg.DeviceId] = bed;
            if (!wasOnline)
            {
                log.LogInformation("{Device} ({Model}) online at {Bed} from {Remote}", msg.DeviceId, msg.Get("model"), bedName, remote);
                await hub.Clients.All.SendAsync("status", bed.Bed, "ventilator", true, ct);
            }
        }

        if (!_devices.TryGetValue(msg.DeviceId, out var target))
        {
            tap.Record("VNT", msg.DeviceId, datagram, [new(0, datagram.Length, "ascii")], $"{msg.Type} from unknown device — waiting for ID");
            return;
        }

        var link = target.Ventilator;
        if (_lastSeq.TryGetValue(msg.DeviceId, out var last) && msg.Sequence > last + 1 && msg.Sequence - last < 1000)
            Interlocked.Add(ref link.Lost, msg.Sequence - last - 1);
        _lastSeq[msg.DeviceId] = msg.Sequence;
        Interlocked.Increment(ref link.Frames);
        link.LastSeen = DateTimeOffset.UtcNow;
        link.Connected = true;

        switch (msg.Type)
        {
            case "STAT":
                target.Vent = new VentStatus(msg.Get("mode"), msg.GetDouble("rr_set"), msg.GetDouble("vt_set"), msg.GetDouble("peep"), msg.GetDouble("fio2"),
                    msg.GetDouble("ppeak"), msg.GetDouble("pplat"), msg.GetDouble("vte"), msg.GetDouble("mv"), msg.GetDouble("cstat"),
                    msg.Get("disc") == "1", DateTimeOffset.UtcNow);
                await hub.Clients.All.SendAsync("vent", target.Bed, target.Vent, ct);
                break;
            case "WAVE":
                await hub.Clients.All.SendAsync("vwave", target.Bed, (int)msg.GetDouble("rate", 50),
                    VntMessage.UnpackSamples(msg.Get("paw")), VntMessage.UnpackSamples(msg.Get("flow")), ct);
                break;
        }

        if (tap.Active)
        {
            int star = text.LastIndexOf('*');
            tap.Record("VNT", msg.DeviceId, datagram,
                [new(0, 1, "sync"), new(1, star - 1, "ascii"), new(star, 3, "crc")],
                $"#{msg.Sequence} {msg.Type} {(msg.Type == "WAVE" ? $"{msg.Get("paw").Count(c => c == ':') + 1} samples" : string.Join(' ', msg.Fields.Take(6).Select(kv => $"{kv.Key}={kv.Value}")))}");
        }
    }
}
