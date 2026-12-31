using System.Collections.Concurrent;
using Microsoft.AspNetCore.SignalR;

namespace OpenBedside.Gateway;

/// <summary>Live-monitor hub. Server → browser, plus opt-in to the protocol tap.</summary>
public sealed class MonitorHub(ProtocolTap tap) : Hub
{
    public async Task JoinTap()
    {
        await Groups.AddToGroupAsync(Context.ConnectionId, ProtocolTap.Group);
        tap.Subscribe(Context.ConnectionId);
    }

    public async Task LeaveTap()
    {
        await Groups.RemoveFromGroupAsync(Context.ConnectionId, ProtocolTap.Group);
        tap.Unsubscribe(Context.ConnectionId);
    }

    public override Task OnDisconnectedAsync(Exception? exception)
    {
        tap.Unsubscribe(Context.ConnectionId);
        return base.OnDisconnectedAsync(exception);
    }
}

/// <summary>A highlighted region of a captured frame (sync, header, payload, checksum…).</summary>
public sealed record TapSegment(int Start, int Length, string Kind);

public sealed record TapEntry(long Id, long T, string Link, string Source, string Hex, IReadOnlyList<TapSegment> Segments, string Summary, bool Error, int Size);

/// <summary>
/// Wire-level capture of every link (like a built-in Wireshark): raw bytes, field boundaries and a
/// decoded summary. Keeps a ring buffer per link; pushes batches to subscribed browsers 4× a second.
/// </summary>
public sealed class ProtocolTap : BackgroundService
{
    public const string Group = "tap";
    private const int MaxBytes = 256;
    private readonly ConcurrentDictionary<string, ConcurrentQueue<TapEntry>> _rings = new();
    private readonly ConcurrentQueue<TapEntry> _pending = new();
    private readonly ConcurrentDictionary<string, byte> _subscribers = new();
    private readonly ConcurrentDictionary<string, (byte[] buf, int len)> _raw = new();
    private readonly IHubContext<MonitorHub> _hub;
    private long _id;

    public ProtocolTap(IHubContext<MonitorHub> hub) => _hub = hub;

    public bool Active => !_subscribers.IsEmpty;

    public void Subscribe(string id) => _subscribers[id] = 0;
    public void Unsubscribe(string id) => _subscribers.TryRemove(id, out _);

    public void Record(string link, string source, ReadOnlySpan<byte> bytes, IReadOnlyList<TapSegment> segments, string summary, bool error = false)
    {
        var cut = bytes.Length > MaxBytes ? bytes[..MaxBytes] : bytes;
        var e = new TapEntry(Interlocked.Increment(ref _id), DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), link, source,
            Convert.ToHexString(cut), segments, summary, error, bytes.Length);
        var ring = _rings.GetOrAdd(link, _ => new ConcurrentQueue<TapEntry>());
        ring.Enqueue(e);
        while (ring.Count > 300) ring.TryDequeue(out _);
        if (Active && _pending.Count < 2000) _pending.Enqueue(e);
    }

    /// <summary>Raw byte stream per device as read from the socket — noise included — for the protocol analyzer (last 8 KiB).</summary>
    public void CaptureRaw(string link, string source, ReadOnlySpan<byte> bytes)
    {
        const int cap = 8192;
        var data = bytes.ToArray();
        _raw.AddOrUpdate($"{link}|{source}", _ => Append(new byte[cap], 0, data), (_, v) => Append(v.buf, v.len, data));

        static (byte[], int) Append(byte[] buf, int len, ReadOnlySpan<byte> data)
        {
            lock (buf)
            {
                if (data.Length >= buf.Length) { data[^buf.Length..].CopyTo(buf); return (buf, buf.Length); }
                int overflow = len + data.Length - buf.Length;
                if (overflow > 0) { Buffer.BlockCopy(buf, overflow, buf, 0, len - overflow); len -= overflow; }
                data.CopyTo(buf.AsSpan(len));
                return (buf, len + data.Length);
            }
        }
    }

    /// <summary>The fullest raw capture for a link (one device, so frames are not interleaved).</summary>
    public (string? source, byte[] bytes) RawCapture(string link)
    {
        var best = _raw.Where(kv => kv.Key.StartsWith(link + "|", StringComparison.Ordinal)).OrderByDescending(kv => kv.Value.len).FirstOrDefault();
        if (best.Key is null) return (null, []);
        lock (best.Value.buf) return (best.Key[(link.Length + 1)..], best.Value.buf[..best.Value.len]);
    }

    public IReadOnlyList<TapEntry> Recent(string? link, int max)
    {
        var src = link is null ? _rings.Values.SelectMany(r => r) : _rings.TryGetValue(link, out var r) ? r : Enumerable.Empty<TapEntry>();
        return [.. src.OrderByDescending(e => e.Id).Take(max)];
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(250));
        while (await timer.WaitForNextTickAsync(ct))
        {
            if (_pending.IsEmpty) continue;
            var batch = new List<TapEntry>();
            while (batch.Count < 400 && _pending.TryDequeue(out var e)) batch.Add(e);
            if (!Active) { _pending.Clear(); continue; }
            await _hub.Clients.Group(Group).SendAsync("tap", batch, ct);
        }
    }
}
