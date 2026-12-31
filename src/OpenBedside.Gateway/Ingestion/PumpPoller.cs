using System.Globalization;
using System.Net.Sockets;
using System.Threading.Channels;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Options;
using OpenBedside.Protocol;

namespace OpenBedside.Gateway;

/// <summary>Pump racks to poll: from configuration, plus any the embedded simulator registers at runtime.</summary>
public sealed class PumpRackRegistry
{
    private readonly Channel<PumpRackOptions> _added = Channel.CreateUnbounded<PumpRackOptions>();
    public void Add(PumpRackOptions rack) => _added.Writer.TryWrite(rack);
    public IAsyncEnumerable<PumpRackOptions> Added(CancellationToken ct) => _added.Reader.ReadAllAsync(ct);
}

/// <summary>
/// Infusion pumps (IPX, serial master/slave) through a serial device server. The gateway is the
/// master: it connects to the device server's TCP port, scans the RS-485 bus for pump addresses,
/// then polls each pump once a second. A pump that doesn't answer within the timeout is a missed
/// poll; three in a row mark the channel offline.
/// </summary>
public sealed class PumpPoller(
    IOptions<GatewayOptions> options,
    PumpRackRegistry registry,
    WardState ward,
    IHubContext<MonitorHub> hub,
    ProtocolTap tap,
    ILogger<PumpPoller> log) : BackgroundService
{
    private const int MaxAddress = 6;
    private static readonly TimeSpan ReplyTimeout = TimeSpan.FromMilliseconds(250);

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        var tasks = options.Value.PumpRacks.Where(r => r.Port > 0).Select(r => RunRackAsync(r, ct)).ToList();
        await foreach (var rack in registry.Added(ct).WithCancellation(ct).ConfigureAwait(false))
            tasks.Add(RunRackAsync(rack, ct));
        await Task.WhenAll(tasks);
    }

    private async Task RunRackAsync(PumpRackOptions rack, CancellationToken ct)
    {
        var bed = ward.GetOrAdd(rack.Bed);
        var link = bed.PumpLink;
        link.DeviceId = $"IPX-{rack.Bed}";
        link.Endpoint = $"{rack.Host}:{rack.Port}";
        link.Model = "Serial device server (RS-485 bus)";
        var backoff = TimeSpan.FromSeconds(1);
        log.LogInformation("Polling pump rack {Endpoint} for {Bed}", link.Endpoint, rack.Bed);

        while (!ct.IsCancellationRequested)
        {
            try
            {
                using var client = new TcpClient { NoDelay = true };
                await client.ConnectAsync(rack.Host, rack.Port, ct);
                link.Connected = true;
                backoff = TimeSpan.FromSeconds(1);
                await hub.Clients.All.SendAsync("status", bed.Bed, "pumps", true, ct);
                await PollAsync(client.GetStream(), bed, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception ex) when (ex is SocketException or IOException or OperationCanceledException)
            {
                if (link.Connected) log.LogInformation("Pump rack {Endpoint} lost: {Message}", link.Endpoint, ex.Message);
                link.Connected = false;
                await hub.Clients.All.SendAsync("status", bed.Bed, "pumps", false, CancellationToken.None);
                await Task.Delay(backoff, ct).ContinueWith(_ => { }, TaskScheduler.Default);
                backoff = TimeSpan.FromSeconds(Math.Min(30, backoff.TotalSeconds * 2));
            }
        }
    }

    private async Task PollAsync(NetworkStream stream, BedState bed, CancellationToken ct)
    {
        var replies = Channel.CreateUnbounded<IpxMessage>();
        var decoder = new IpxDecoder();
        using var readerCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var reader = Task.Run(async () =>
        {
            var buf = new byte[2048];
            try
            {
                while (true)
                {
                    int n = await stream.ReadAsync(buf, readerCts.Token);
                    if (n == 0) break;
                    tap.CaptureRaw("IPX", bed.PumpLink.DeviceId!, buf.AsSpan(0, n));
                    long before = decoder.LrcErrors;
                    foreach (var m in decoder.Feed(buf.AsSpan(0, n))) replies.Writer.TryWrite(m);
                    bed.PumpLink.Errors = decoder.LrcErrors;
                    bed.PumpLink.Discarded = decoder.DiscardedBytes;
                    if (decoder.LrcErrors > before) tap.Record("IPX", bed.PumpLink.DeviceId!, buf.AsSpan(0, n), [], "LRC error — reply rejected", error: true);
                }
            }
            catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException) { }
            finally { replies.Writer.TryComplete(); }
        }, CancellationToken.None);

        int seq = 0;
        var known = new SortedSet<int>();
        var misses = new Dictionary<int, int>();
        var lastScan = DateTimeOffset.MinValue;
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
            do
            {
                if (reader.IsCompleted) throw new IOException("Device server closed the connection.");
                // bus scan on connect, then every 10 s: pumps get plugged in and out of racks, and a
                // scan reply can be lost on the line
                bool scan = DateTimeOffset.UtcNow - lastScan > TimeSpan.FromSeconds(10);
                if (scan) lastScan = DateTimeOffset.UtcNow;
                foreach (int addr in scan ? Enumerable.Range(1, MaxAddress) : [.. known])
                {
                    seq = (seq + 1) % 10000;
                    var query = Ipx.Encode(new IpxMessage(addr.ToString(CultureInfo.InvariantCulture), seq, 'Q', []));
                    await stream.WriteAsync(query, ct);
                    if (tap.Active) tap.Record("IPX", bed.PumpLink.DeviceId!, query, Segments(query), $"→ Q addr={addr} seq={seq}");

                    var reply = await WaitForAsync(replies.Reader, seq, ct);
                    if (reply is null)
                    {
                        if (!known.Contains(addr)) continue; // empty slot during a scan
                        Interlocked.Increment(ref bed.PumpLink.Lost);
                        if ((misses[addr] = misses.GetValueOrDefault(addr) + 1) >= 3)
                        {
                            known.Remove(addr);
                            bed.Pumps.TryRemove(addr, out _);
                            await hub.Clients.All.SendAsync("pumps", bed.Bed, bed.PumpList, ct);
                        }
                        continue;
                    }
                    misses[addr] = 0;
                    known.Add(addr);
                    Interlocked.Increment(ref bed.PumpLink.Frames);
                    bed.PumpLink.LastSeen = DateTimeOffset.UtcNow;
                    var status = ToStatus(addr, reply);
                    bed.Pumps[addr] = status;
                    if (tap.Active)
                    {
                        var bytes = Ipx.Encode(reply);
                        tap.Record("IPX", bed.PumpLink.DeviceId!, bytes, Segments(bytes), $"← S addr={addr} {status.Drug} {status.Rate:0.#} mL/h {status.State}");
                    }
                }
                await hub.Clients.All.SendAsync("pumps", bed.Bed, bed.PumpList, ct);
            }
            while (await timer.WaitForNextTickAsync(ct));
        }
        finally
        {
            await readerCts.CancelAsync();
        }
    }

    private static IReadOnlyList<TapSegment> Segments(byte[] f) =>
        [new(0, 1, "sync"), new(1, f.Length - 4, "ascii"), new(f.Length - 3, 1, "sync"), new(f.Length - 2, 2, "crc")];

    private static async Task<IpxMessage?> WaitForAsync(ChannelReader<IpxMessage> reader, int seq, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(ReplyTimeout);
        try
        {
            while (true)
            {
                var m = await reader.ReadAsync(cts.Token);
                if (m.Command == 'S' && m.Sequence == seq) return m;
                // late reply to an earlier poll: discard
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return null; }
        catch (ChannelClosedException) { throw new IOException("Device server closed the connection."); }
    }

    private static PumpStatus ToStatus(int addr, IpxMessage m) => new(
        addr, m.Get("drug"), m.GetDouble("conc"), m.Get("cu"), m.GetDouble("dose"), m.Get("du"),
        m.GetDouble("rate"), m.GetDouble("vtbi"), m.GetDouble("vi"), m.Get("st"),
        int.TryParse(m.Get("bat"), CultureInfo.InvariantCulture, out var b) ? b : -1, DateTimeOffset.UtcNow);
}

