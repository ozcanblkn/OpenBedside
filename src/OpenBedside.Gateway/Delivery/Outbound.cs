using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Options;
using OpenBedside.Hl7;

namespace OpenBedside.Gateway;

public enum DeliveryState { Queued, Delivered, Rejected, NoDestination }

public sealed class OutboundItem
{
    public long Id { get; init; }                 // = message-log entry id
    public required string Type { get; init; }
    public string? Bed { get; init; }
    public required string ControlId { get; init; }
    public required string Message { get; init; }
    public DateTimeOffset EnqueuedAt { get; init; }
    public int Attempts { get; set; }
    public string? LastError { get; set; }
    public DeliveryState State { get; set; }
    public string? AckCode { get; set; }
    public DateTimeOffset? DoneAt { get; set; }
}

/// <summary>
/// Store-and-forward HL7 sender, the way an interface engine does it:
/// <list type="bullet">
/// <item>one <b>persistent MLLP connection</b>, re-established on failure;</item>
/// <item><b>FIFO, head-of-line</b>: a message is not skipped until it is acknowledged, so the EMR never sees
/// observations out of order;</item>
/// <item><b>retry with exponential back-off</b> (1 s → 30 s) on connection errors and ACK timeouts;</item>
/// <item>application rejects (<c>AE</c>/<c>AR</c>) go to a <b>dead-letter queue</b> where a person can resend or discard
/// them, instead of blocking the line forever;</item>
/// <item>the pending queue is <b>persisted</b> to disk, so a gateway restart loses nothing.</item>
/// </list>
/// </summary>
public sealed class Hl7Outbound(IOptions<GatewayOptions> options, MessageLog messages, IHubContext<MonitorHub> hub, ILogger<Hl7Outbound> log)
    : BackgroundService
{
    private const int Capacity = 20_000;
    private readonly object _gate = new();
    private readonly LinkedList<OutboundItem> _queue = new();
    private readonly LinkedList<OutboundItem> _dead = new();
    private readonly SemaphoreSlim _signal = new(0);
    private readonly Queue<(DateTimeOffset at, int depth)> _depthHistory = new();
    private long _controlId;
    private long _delivered, _rejected, _retries, _dropped;
    private DateTimeOffset _nextAttempt;
    private string? _lastError;
    private bool _connected;
    private TcpClient? _client;
    private NetworkStream? _stream;
    private bool _dirty;

    public string NextControlId() => $"OB{Interlocked.Increment(ref _controlId):D8}";

    public (string host, int port)? Destination
    {
        get
        {
            var o = options.Value;
            if (!string.IsNullOrWhiteSpace(o.MllpHost)) return (o.MllpHost, o.MllpPort);
            if (o.EmbeddedEmrPort > 0) return ("127.0.0.1", o.EmbeddedEmrPort);
            return null;
        }
    }

    /// <summary>Log the message and queue it for delivery. Returns immediately; the ACK arrives later as an "hl7update".</summary>
    public async Task<Hl7Entry> SendAsync(string type, string? bed, string controlId, string message, CancellationToken ct)
    {
        var entry = messages.Add(Hl7Direction.Out, type, bed, controlId, message, null, options.Value.Hl7LensBaseUrl);
        var item = new OutboundItem { Id = entry.Id, Type = type, Bed = bed, ControlId = controlId, Message = message, EnqueuedAt = DateTimeOffset.UtcNow };
        lock (_gate)
        {
            if (Destination is null) { item.State = DeliveryState.NoDestination; }
            else
            {
                _queue.AddLast(item);
                while (_queue.Count > Capacity) { _queue.RemoveFirst(); _dropped++; } // bounded: oldest goes first
                _dirty = true;
            }
        }
        if (item.State == DeliveryState.Queued) _signal.Release();
        await hub.Clients.All.SendAsync("hl7", entry, ct);
        return entry;
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        Restore();
        using var persist = new PeriodicTimer(TimeSpan.FromSeconds(1));
        _ = Task.Run(async () =>
        {
            while (await persist.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                lock (_gate)
                {
                    _depthHistory.Enqueue((DateTimeOffset.UtcNow, _queue.Count));
                    while (_depthHistory.Count > 180) _depthHistory.Dequeue();
                }
                Persist();
            }
        }, ct);

        while (!ct.IsCancellationRequested)
        {
            OutboundItem? head;
            lock (_gate) head = _queue.First?.Value;
            if (head is null) { await _signal.WaitAsync(TimeSpan.FromSeconds(1), ct).ConfigureAwait(false); continue; }

            var wait = _nextAttempt - DateTimeOffset.UtcNow;
            if (wait > TimeSpan.Zero) { await Task.Delay(wait < TimeSpan.FromSeconds(1) ? wait : TimeSpan.FromSeconds(1), ct).ConfigureAwait(false); continue; }

            try
            {
                string ack = await DeliverAsync(head.Message, ct).ConfigureAwait(false);
                string code;
                try { code = Hl7Message.Parse(ack).Get("MSA", 1); } catch (FormatException) { code = "??"; }
                head.Attempts++;
                head.AckCode = code;
                head.DoneAt = DateTimeOffset.UtcNow;
                _lastError = null;
                if (code is "AA" or "CA")
                {
                    head.State = DeliveryState.Delivered;
                    Interlocked.Increment(ref _delivered);
                }
                else
                {
                    head.State = DeliveryState.Rejected;
                    head.LastError = $"ACK {code}: {SafeErr(ack)}";
                    Interlocked.Increment(ref _rejected);
                    lock (_gate) { _dead.AddFirst(head); while (_dead.Count > 500) _dead.RemoveLast(); }
                    log.LogWarning("{Type} {ControlId} rejected by EMR ({Code}); moved to dead-letter queue", head.Type, head.ControlId, code);
                }
                lock (_gate) { _queue.RemoveFirst(); _dirty = true; }
                _nextAttempt = default;
                if (messages.SetAck(head.Id, ack) is { } updated) await hub.Clients.All.SendAsync("hl7update", updated, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or SocketException or TimeoutException || ex is OperationCanceledException && !ct.IsCancellationRequested)
            {
                head.Attempts++;
                Interlocked.Increment(ref _retries);
                head.LastError = _lastError = ex switch
                {
                    OperationCanceledException => "no ACK within 5 s",
                    SocketException se => se.SocketErrorCode switch
                    {
                        SocketError.ConnectionRefused => "connection refused by the EMR",
                        SocketError.TimedOut => "connection timed out",
                        SocketError.HostNotFound => "EMR host not found",
                        _ => $"socket error {se.SocketErrorCode}",
                    },
                    _ => ex.Message,
                };
                Disconnect();
                var backoff = TimeSpan.FromSeconds(Math.Min(30, Math.Pow(2, Math.Min(5, head.Attempts - 1))));
                _nextAttempt = DateTimeOffset.UtcNow + backoff;
                if (head.Attempts is 1 or 5 or 20) log.LogWarning("MLLP delivery failed ({Error}); retrying in {Backoff}s, {Depth} queued", _lastError, backoff.TotalSeconds, _queue.Count);
            }
        }
        Disconnect();
    }

    private static string SafeErr(string ack)
    {
        try { var m = Hl7Message.Parse(ack); return m.Has("ERR") ? m.Get("ERR", 8) is { Length: > 0 } t ? t : m.Get("MSA", 3) : m.Get("MSA", 3); }
        catch (FormatException) { return "unparseable ACK"; }
    }

    private async Task<string> DeliverAsync(string message, CancellationToken ct)
    {
        if (Destination is not { } dest) throw new IOException("No destination configured");
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(5));
        if (_client is null || !_client.Connected)
        {
            Disconnect();
            _client = new TcpClient { NoDelay = true };
            await _client.ConnectAsync(dest.host, dest.port, cts.Token).ConfigureAwait(false);
            _stream = _client.GetStream();
            _connected = true;
        }
        await _stream!.WriteAsync(Mllp.Frame(message), cts.Token).ConfigureAwait(false);
        var reader = new MllpReader();
        var buf = new byte[4096];
        while (true)
        {
            int n = await _stream.ReadAsync(buf, cts.Token).ConfigureAwait(false);
            if (n == 0) throw new IOException("Connection closed by the EMR");
            var acks = reader.Feed(buf.AsSpan(0, n));
            if (acks.Count > 0) return acks[0];
        }
    }

    private void Disconnect()
    {
        _connected = false;
        try { _stream?.Dispose(); _client?.Dispose(); } catch (ObjectDisposedException) { }
        _stream = null; _client = null;
    }

    // ---------------- dead letters ----------------

    public bool Resend(long id)
    {
        lock (_gate)
        {
            var node = _dead.First;
            while (node is not null && node.Value.Id != id) node = node.Next;
            if (node is null) return false;
            _dead.Remove(node);
            var item = node.Value;
            item.State = DeliveryState.Queued; item.AckCode = null; item.DoneAt = null;
            _queue.AddLast(item);
            _dirty = true;
        }
        _signal.Release();
        return true;
    }

    public bool Discard(long id)
    {
        lock (_gate)
        {
            var node = _dead.First;
            while (node is not null && node.Value.Id != id) node = node.Next;
            if (node is null) return false;
            _dead.Remove(node);
            _dirty = true;
            return true;
        }
    }

    /// <summary>Skip the back-off and try the head of the queue now.</summary>
    public void RetryNow() { _nextAttempt = default; _signal.Release(); }

    public object Snapshot()
    {
        lock (_gate)
        {
            var oldest = _queue.First?.Value;
            return new
            {
                destination = Destination is { } d ? $"{d.host}:{d.port}" : null,
                connected = _connected,
                depth = _queue.Count,
                oldestAgeSeconds = oldest is null ? 0 : Math.Round((DateTimeOffset.UtcNow - oldest.EnqueuedAt).TotalSeconds),
                headAttempts = oldest?.Attempts ?? 0,
                nextAttemptInSeconds = oldest is null ? 0 : Math.Max(0, Math.Round((_nextAttempt - DateTimeOffset.UtcNow).TotalSeconds)),
                lastError = _lastError,
                delivered = Interlocked.Read(ref _delivered),
                rejected = Interlocked.Read(ref _rejected),
                retries = Interlocked.Read(ref _retries),
                dropped = _dropped,
                // materialised inside the lock: a lazy sequence would be enumerated by the JSON writer after the
                // lock is released and throw "collection was modified" while the delivery loop runs
                head = _queue.Take(10).Select(Dto).ToList(),
                deadLetters = _dead.Take(50).Select(Dto).ToList(),
                depthHistory = _depthHistory.Select(h => h.depth).ToList(),
            };
        }
    }

    public int Depth { get { lock (_gate) return _queue.Count; } }
    public long Delivered => Interlocked.Read(ref _delivered);

    private static object Dto(OutboundItem i) => new { i.Id, i.Type, i.Bed, i.ControlId, i.EnqueuedAt, i.Attempts, i.LastError, state = i.State.ToString(), i.AckCode };

    // ---------------- persistence ----------------

    private sealed record Persisted(List<OutboundItem> Queue, List<OutboundItem> Dead, long ControlId);

    private string? PathOrNull => string.IsNullOrWhiteSpace(options.Value.OutboundQueuePath) ? null : Path.GetFullPath(options.Value.OutboundQueuePath);

    private void Persist()
    {
        if (PathOrNull is not { } path) return;
        Persisted snap;
        lock (_gate)
        {
            if (!_dirty) return;
            _dirty = false;
            snap = new Persisted([.. _queue], [.. _dead], Interlocked.Read(ref _controlId));
        }
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var tmp = path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(snap));
            File.Move(tmp, path, overwrite: true); // atomic replace: never a half-written queue
        }
        catch (IOException ex) { log.LogWarning("Could not persist the outbound queue: {Message}", ex.Message); }
    }

    private void Restore()
    {
        if (PathOrNull is not { } path || !File.Exists(path)) return;
        try
        {
            var snap = JsonSerializer.Deserialize<Persisted>(File.ReadAllText(path));
            if (snap is null) return;
            lock (_gate)
            {
                foreach (var i in snap.Queue) _queue.AddLast(i);
                foreach (var i in snap.Dead) _dead.AddLast(i);
                _controlId = Math.Max(_controlId, snap.ControlId);
            }
            if (snap.Queue.Count > 0) log.LogInformation("Restored {Count} undelivered HL7 messages from {Path}", snap.Queue.Count, path);
        }
        catch (Exception ex) when (ex is IOException or JsonException) { log.LogWarning("Ignoring unreadable outbound queue {Path}: {Message}", path, ex.Message); }
    }
}

public enum EmrMode { Online, Down, Slow, Reject, Flaky }

/// <summary>
/// A stand-in EMR/interface engine on MLLP, so the delivery guarantees can be demonstrated without a real one.
/// Its behaviour can be switched at run time: online, down (port closed), slow (2.5 s per ACK),
/// rejecting everything (AE) or flaky (random AE and dropped connections).
/// </summary>
public sealed class EmbeddedEmr(IOptions<GatewayOptions> options, ILogger<EmbeddedEmr> log) : BackgroundService
{
    private volatile EmrMode _mode = EmrMode.Online;
    private CancellationTokenSource _modeChange = new();
    private readonly Random _rng = new();
    private long _received, _accepted, _errors;
    private readonly HashSet<string> _seen = [];

    public EmrMode Mode => _mode;

    public void SetMode(EmrMode mode)
    {
        if (_mode == mode) return;
        _mode = mode;
        var old = Interlocked.Exchange(ref _modeChange, new CancellationTokenSource());
        old.Cancel(); // drops current connections, so the change is felt immediately
        old.Dispose();
        log.LogInformation("Simulated EMR is now {Mode}", mode);
    }

    public object Snapshot() => new { mode = _mode.ToString(), port = options.Value.EmbeddedEmrPort, received = _received, accepted = _accepted, errors = _errors, duplicates = _duplicates };
    private long _duplicates;

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        int port = options.Value.EmbeddedEmrPort;
        if (port <= 0 || !string.IsNullOrWhiteSpace(options.Value.MllpHost)) return; // a real destination is configured
        while (!ct.IsCancellationRequested)
        {
            if (_mode == EmrMode.Down) { await Task.Delay(200, ct).ConfigureAwait(false); continue; }
            var token = _modeChange.Token;
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, token);
            var listener = new TcpListener(IPAddress.Loopback, port);
            try
            {
                listener.Start();
                while (!linked.IsCancellationRequested)
                {
                    var client = await listener.AcceptTcpClientAsync(linked.Token).ConfigureAwait(false);
                    _ = Task.Run(() => HandleAsync(client, linked.Token), CancellationToken.None);
                }
            }
            catch (OperationCanceledException) { }
            catch (SocketException ex) { log.LogWarning("Simulated EMR cannot listen on {Port}: {Message}", port, ex.Message); await Task.Delay(5000, ct).ConfigureAwait(false); }
            finally { listener.Stop(); }
        }
    }

    private async Task HandleAsync(TcpClient client, CancellationToken ct)
    {
        using (client)
        {
            var reader = new MllpReader();
            var buf = new byte[8192];
            try
            {
                var stream = client.GetStream();
                while (!ct.IsCancellationRequested)
                {
                    int n = await stream.ReadAsync(buf, ct).ConfigureAwait(false);
                    if (n == 0) return;
                    foreach (var raw in reader.Feed(buf.AsSpan(0, n)))
                    {
                        Interlocked.Increment(ref _received);
                        Hl7Message msg;
                        try { msg = Hl7Message.Parse(raw); } catch (FormatException) { continue; }
                        if (_mode == EmrMode.Slow) await Task.Delay(2500, ct).ConfigureAwait(false);
                        if (_mode == EmrMode.Flaky && _rng.NextDouble() < 0.05) return; // drop the connection mid-conversation

                        string code = "AA"; string? text = null;
                        if (_mode == EmrMode.Reject) { code = "AE"; text = "Simulated EMR: interface paused by administrator"; }
                        else if (_mode == EmrMode.Flaky && _rng.NextDouble() < 0.1) { code = "AE"; text = "Simulated EMR: database deadlock, please resend"; }
                        else if (string.IsNullOrEmpty(msg.Get("PID", 3))) { code = "AR"; text = "PID-3 (patient identifier) missing"; }
                        lock (_seen) { if (!_seen.Add(msg.ControlId)) _duplicates++; if (_seen.Count > 50_000) _seen.Clear(); }

                        if (code == "AA") Interlocked.Increment(ref _accepted); else Interlocked.Increment(ref _errors);
                        var ack = AckBuilder.Build(msg, code, text, $"EMR{_received:D8}");
                        await stream.WriteAsync(Mllp.Frame(ack), ct).ConfigureAwait(false);
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException) { }
        }
    }
}
