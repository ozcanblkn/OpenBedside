using System.Net;
using System.Net.Sockets;
using System.Threading.Channels;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Options;
using OpenBedside.Protocol;

namespace OpenBedside.Gateway;

public sealed record VitalsEvent(BedState Bed, VitalsMessage Vitals);

/// <summary>
/// Patient monitors (BSP over TCP). Decodes frames and fans out: vitals → pipeline channel,
/// waveforms → straight to SignalR (latency matters more than processing there).
/// </summary>
public sealed class DeviceListener(
    IOptions<GatewayOptions> options,
    WardState ward,
    Channel<VitalsEvent> vitals,
    IHubContext<MonitorHub> hub,
    ProtocolTap tap,
    ILogger<DeviceListener> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        var listener = new TcpListener(IPAddress.Any, options.Value.BspPort);
        listener.Start();
        log.LogInformation("Patient monitors (BSP/TCP) on tcp/{Port}", options.Value.BspPort);
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var client = await listener.AcceptTcpClientAsync(ct);
                _ = Task.Run(() => HandleAsync(client, ct), ct);
            }
        }
        catch (OperationCanceledException) { }
        finally { listener.Stop(); }
    }

    private async Task HandleAsync(TcpClient client, CancellationToken ct)
    {
        var remote = client.Client.RemoteEndPoint?.ToString() ?? "?";
        var decoder = new FrameDecoder();
        BedState? bed = null;
        var buffer = new byte[16 * 1024];
        var idle = TimeSpan.FromSeconds(options.Value.OfflineAfterSeconds);

        using (client)
        {
            try
            {
                var stream = client.GetStream();
                while (!ct.IsCancellationRequested)
                {
                    using var readCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    readCts.CancelAfter(idle);
                    int n = await stream.ReadAsync(buffer, readCts.Token);
                    if (n == 0) break;
                    tap.CaptureRaw("BSP", bed?.Monitor.DeviceId ?? remote, buffer.AsSpan(0, n));

                    long crcBefore = decoder.CrcErrors;
                    foreach (var frame in decoder.Feed(buffer.AsSpan(0, n)))
                        bed = await HandleFrameAsync(frame, bed, remote, ct);

                    if (decoder.CrcErrors > crcBefore)
                        tap.Record("BSP", bed?.Monitor.DeviceId ?? remote, [], [], $"CRC error — frame dropped, resynchronising ({decoder.CrcErrors} total)", error: true);
                    if (bed is not null)
                    {
                        bed.Monitor.LastSeen = DateTimeOffset.UtcNow;
                        bed.Monitor.Errors = decoder.CrcErrors;
                        bed.Monitor.Discarded = decoder.DiscardedBytes;
                    }
                }
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                log.LogWarning("{Device} silent for {Seconds}s — dropping connection", bed?.Monitor.DeviceId ?? remote, idle.TotalSeconds);
            }
            catch (Exception ex) when (ex is IOException or SocketException or InvalidOperationException)
            {
                log.LogInformation("{Device} disconnected: {Message}", bed?.Monitor.DeviceId ?? remote, ex.Message);
            }
            catch (OperationCanceledException) { }
        }

        if (bed is not null)
        {
            bed.Monitor.Connected = false;
            await hub.Clients.All.SendAsync("status", bed.Bed, "monitor", false, CancellationToken.None);
        }
    }

    private async Task<BedState?> HandleFrameAsync(Frame frame, BedState? bed, string remote, CancellationToken ct)
    {
        string summary;
        try
        {
            switch (frame.Type)
            {
                case MessageType.Hello:
                    var hello = HelloMessage.Parse(frame.Payload);
                    summary = $"HELLO device={hello.DeviceId} model=\"{hello.Model}\" bed={hello.Bed}";
                    if (bed is not null && bed.Monitor.DeviceId == hello.DeviceId && bed.Bed == hello.Bed) break; // periodic repeat
                    bed = ward.GetOrAdd(hello.Bed);
                    bed.Monitor.DeviceId = hello.DeviceId;
                    bed.Monitor.Model = hello.Model;
                    bed.Monitor.Endpoint = remote;
                    bed.Monitor.Connected = true;
                    bed.Monitor.LastSeen = DateTimeOffset.UtcNow;
                    log.LogInformation("{Device} ({Model}) online at {Bed} from {Remote}", hello.DeviceId, hello.Model, hello.Bed, remote);
                    await hub.Clients.All.SendAsync("status", hello.Bed, "monitor", true, ct);
                    break;

                case MessageType.Vitals when bed is not null:
                    var v = VitalsMessage.Parse(frame.Payload);
                    await vitals.Writer.WriteAsync(new VitalsEvent(bed, v), ct);
                    summary = "VITALS " + string.Join(' ', v.Readings.Select(r => $"{r.Parameter}={r.Value:0.#}"));
                    break;

                case MessageType.Waveform when bed is not null:
                    var wave = WaveformMessage.Parse(frame.Payload);
                    var arrived = DateTimeOffset.UtcNow;
                    bed.Waves.Append((int)wave.Channel, wave.SampleRate, wave.Samples, arrived); // full disclosure
                    if (wave.Channel == WaveChannel.EcgII) bed.Rhythm.Process(wave.Samples, wave.SampleRate, arrived);
                    await hub.Clients.All.SendAsync("wave", bed.Bed, (int)wave.Channel, wave.SampleRate, wave.Samples, ct);
                    summary = $"WAVE {wave.Channel} {wave.SampleRate} Hz × {wave.Samples.Length} samples";
                    break;

                case MessageType.Heartbeat:
                    summary = "HEARTBEAT";
                    break;

                default:
                    summary = $"{frame.Type} before HELLO — ignored";
                    break;
            }
            if (bed is not null) Interlocked.Increment(ref bed.Monitor.Frames);
        }
        catch (FormatException ex)
        {
            // CRC was fine but the payload is malformed: a firmware bug, not line noise. Log and carry on.
            log.LogWarning("Malformed {Type} payload from {Device}: {Message}", frame.Type, bed?.Monitor.DeviceId ?? remote, ex.Message);
            summary = $"Malformed {frame.Type}: {ex.Message}";
        }

        if (tap.Active)
        {
            var bytes = FrameEncoder.Encode(frame.Type, frame.Sequence, frame.Payload.ToArray());
            int p = frame.Payload.Length;
            tap.Record("BSP", bed?.Monitor.DeviceId ?? remote, bytes,
                [new(0, 2, "sync"), new(2, 6, "header"), new(8, p, "payload"), new(8 + p, 2, "crc")],
                $"#{frame.Sequence} {summary}");
        }
        return bed;
    }
}
