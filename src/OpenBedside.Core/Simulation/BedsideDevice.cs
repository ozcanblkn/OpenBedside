using System.Globalization;
using System.Net;
using System.Net.Sockets;
using OpenBedside.Protocol;

namespace OpenBedside.Simulation;

/// <summary>Static configuration of one simulated ICU bed and the devices around it.</summary>
public sealed record BedConfig(string Bed, Scenario Scenario, int Seed, bool Ventilated, IReadOnlyList<Infusion> Infusions)
{
    public string MonitorId => $"MON-{Bed}";
    public string VentilatorId => $"VNT-{Bed}";
    public string PumpRackId => $"IPX-{Bed}";
}

public sealed class DeviceOptions
{
    /// <summary>Gateway host the monitor (TCP) and ventilator (UDP) send to.</summary>
    public string Host { get; init; } = "127.0.0.1";
    public int Port { get; init; } = 5600;
    public int VentilatorPort { get; init; } = 5601;
    /// <summary>Pump racks listen on PumpBasePort + bed index (they are serial device servers; the gateway polls them).</summary>
    public int PumpBasePort { get; init; } = 5700;
    public IPAddress PumpBindAddress { get; init; } = IPAddress.Loopback;
    public int EcgSampleRate { get; init; } = 250;
    /// <summary>Probability per frame/datagram of corrupting it (bit flip, line noise, or — for UDP — dropping it).</summary>
    public double CorruptionRate { get; init; }
    public double ScenarioCycleSeconds { get; init; } = 300;
    /// <summary>Random device events: vent circuit disconnects, pump occlusions.</summary>
    public bool DeviceEvents { get; init; } = true;
}

/// <summary>
/// One simulated bed: a shared physiology that three devices — speaking three different protocols —
/// report on. The patient model advances at 1 Hz; devices read it.
/// </summary>
public sealed class SimulatedBed
{
    private readonly object _gate = new();
    private PatientModel _patient;

    public BedConfig Config { get; }
    public DeviceOptions Options { get; }
    public int Index { get; }
    public VentilatorModel? Ventilator { get; }
    public IReadOnlyList<InfusionPumpModel> Pumps { get; }
    public Action<string>? Log { get; init; }

    public SimulatedBed(BedConfig config, DeviceOptions options, int index)
    {
        Config = config;
        Options = options;
        Index = index;
        _patient = NewPatientModel(config.Seed);
        Ventilator = config.Ventilated ? new VentilatorModel(config.Seed + 3) : null;
        Pumps = config.Infusions.Select((inf, i) => new InfusionPumpModel(inf, config.Seed + 10 + i)).ToList();
    }

    public PatientModel Patient { get { lock (_gate) return _patient; } }

    public int PumpPort => Options.PumpBasePort + Index;

    /// <summary>A new patient was admitted to this bed: start a fresh physiology.</summary>
    public void Readmit(int seed) { lock (_gate) _patient = NewPatientModel(seed); }

    private PatientModel NewPatientModel(int seed) =>
        new(Config.Scenario, seed, Options.ScenarioCycleSeconds) { Ventilated = Config.Ventilated };

    public async Task RunAsync(CancellationToken ct)
    {
        var tasks = new List<Task>
        {
            PhysicsAsync(ct),
            new MonitorDevice(this).RunAsync(ct),
        };
        if (Ventilator is not null) tasks.Add(new VentilatorDevice(this).RunAsync(ct));
        if (Pumps.Count > 0) tasks.Add(new PumpRackDevice(this).RunAsync(ct));
        await Task.WhenAll(tasks);
    }

    private async Task PhysicsAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        try
        {
            while (await timer.WaitForNextTickAsync(ct))
            {
                var p = Patient;
                lock (_gate)
                {
                    p.Vasopressor = Pumps.Sum(x => x.VasopressorDose);
                    p.Step(1.0);
                    Ventilator?.Step(1.0, p.Severity, Options.DeviceEvents);
                    foreach (var pump in Pumps) pump.Step(1.0, p.MeanArterial, Options.DeviceEvents);
                }
            }
        }
        catch (OperationCanceledException) { }
    }

    internal T Locked<T>(Func<T> f) { lock (_gate) return f(); }

    // ---------- demo ward ----------

    private static readonly Scenario[] Mix =
        [Scenario.Stable, Scenario.Sepsis, Scenario.RespiratoryFailure, Scenario.Stable, Scenario.Bradycardia, Scenario.Stable, Scenario.Sepsis, Scenario.RespiratoryFailure];

    /// <param name="seed">0 = the reference ward the tests use; another value rotates the scenario mix and physiology.</param>
    public static IReadOnlyList<BedConfig> DemoWard(int beds, int seed = 0) =>
        Enumerable.Range(1, beds).Select(i =>
        {
            var scenario = Mix[(i - 1 + seed) % Mix.Length];
            bool vent = scenario == Scenario.RespiratoryFailure || i % 6 == 0;
            var infusions = new List<Infusion>();
            if (scenario == Scenario.Sepsis) { infusions.Add(Infusion.Norepinephrine(48)); infusions.Add(Infusion.Fluid("Ringer's lactate", 125, 1000)); }
            if (vent) { infusions.Add(Infusion.Propofol(50)); infusions.Add(Infusion.Fentanyl(50)); }
            if (infusions.Count == 0 && i % 2 == 1) infusions.Add(Infusion.Fluid("NaCl 0.9%", 80, 500));
            return new BedConfig($"ICU-{i:00}", scenario, i * 7919 + seed * 104729, vent, infusions);
        }).ToList();
}

internal static class Reconnect
{
    /// <summary>Runs a connection loop forever with exponential back-off (1 s → 30 s).</summary>
    public static async Task LoopAsync(string name, Action<string>? log, Func<CancellationToken, Task> body, CancellationToken ct)
    {
        var backoff = TimeSpan.FromSeconds(1);
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await body(ct);
                backoff = TimeSpan.FromSeconds(1);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception ex) when (ex is SocketException or IOException)
            {
                log?.Invoke($"{name}: {ex.Message} — retrying in {backoff.TotalSeconds:0}s");
                await Task.Delay(backoff, ct).ContinueWith(_ => { }, TaskScheduler.Default);
                backoff = TimeSpan.FromSeconds(Math.Min(30, backoff.TotalSeconds * 2));
            }
        }
    }
}

/// <summary>Patient monitor: pushes BSP frames over TCP (vitals 1 Hz, ECG/pleth/resp every 100 ms).</summary>
public sealed class MonitorDevice(SimulatedBed bed)
{
    private readonly EcgSynth _waves = new(bed.Options.EcgSampleRate, bed.Config.Seed + 1);
    private readonly Random _rng = new(bed.Config.Seed + 2);
    private ushort _seq;

    public Task RunAsync(CancellationToken ct) => Reconnect.LoopAsync(bed.Config.MonitorId, bed.Log, async token =>
    {
        using var client = new TcpClient { NoDelay = true };
        await client.ConnectAsync(bed.Options.Host, bed.Options.Port, token);
        bed.Log?.Invoke($"{bed.Config.MonitorId} connected to {bed.Options.Host}:{bed.Options.Port}");
        await StreamAsync(client.GetStream(), token);
    }, ct);

    private async Task StreamAsync(NetworkStream stream, CancellationToken ct)
    {
        var hello = new HelloMessage(bed.Config.MonitorId, "OB-Sim Monitor 2.0", bed.Config.Bed).ToPayload();
        await SendAsync(stream, MessageType.Hello, hello, ct);

        const int tickMs = 100;
        int rate = bed.Options.EcgSampleRate;
        int samples = rate * tickMs / 1000;
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(tickMs));
        int tick = 0;
        while (await timer.WaitForNextTickAsync(ct))
        {
            tick++;
            var p = bed.Patient;
            var chunk = bed.Locked(() => _waves.NextChunk(samples, p.HeartRate, p.RespRate, p.Perfusion, p.Rhythm));
            await SendAsync(stream, MessageType.Waveform, new WaveformMessage(WaveChannel.EcgII, (ushort)rate, chunk.Ecg).ToPayload(), ct);
            await SendAsync(stream, MessageType.Waveform, new WaveformMessage(WaveChannel.Pleth, (ushort)rate, chunk.Pleth).ToPayload(), ct);
            // respiration is slow: decimate to half rate
            await SendAsync(stream, MessageType.Waveform, new WaveformMessage(WaveChannel.Resp, (ushort)(rate / 2), [.. chunk.Resp.Where((_, i) => i % 2 == 0)]).ToPayload(), ct);
            if (tick % 10 == 0) await SendAsync(stream, MessageType.Vitals, BuildVitals(p).ToPayload(), ct);
            if (tick % 50 == 0)
            {
                await SendAsync(stream, MessageType.Heartbeat, [], ct);
                // identity is repeated: if the first HELLO was corrupted, the gateway still learns who we are
                await SendAsync(stream, MessageType.Hello, hello, ct);
            }
        }
    }

    public static VitalsMessage BuildVitals(PatientModel p) => new(DateTimeOffset.UtcNow,
    [
        new(VitalParameter.HeartRate, Math.Round(p.HeartRate)),
        new(VitalParameter.SpO2, Math.Round(p.SpO2)),
        new(VitalParameter.RespRate, Math.Round(p.RespRate)),
        new(VitalParameter.NibpSystolic, Math.Round(p.Systolic)),
        new(VitalParameter.NibpDiastolic, Math.Round(p.Diastolic)),
        new(VitalParameter.NibpMean, Math.Round(p.MeanArterial)),
        new(VitalParameter.Temperature, Math.Round(p.Temperature, 1)),
        new(VitalParameter.SupplementalO2, p.OnOxygen ? 1 : 0),
        new(VitalParameter.Consciousness, p.Acvpu),
    ]);

    private async Task SendAsync(NetworkStream stream, MessageType type, byte[] payload, CancellationToken ct)
    {
        var frame = FrameEncoder.Encode(type, _seq++, payload);
        if (bed.Options.CorruptionRate > 0 && _rng.NextDouble() < bed.Options.CorruptionRate)
        {
            if (_rng.Next(2) == 0)
                frame[_rng.Next(2, frame.Length)] ^= (byte)(1 << _rng.Next(8)); // bit flip → CRC error
            else
                await stream.WriteAsync(Enumerable.Range(0, _rng.Next(1, 16)).Select(_ => (byte)_rng.Next(256)).ToArray(), ct); // line noise
        }
        await stream.WriteAsync(frame, ct);
    }
}

/// <summary>Ventilator: fire-and-forget VNT sentences over UDP. Losing a datagram is normal.</summary>
public sealed class VentilatorDevice(SimulatedBed bed)
{
    private readonly Random _rng = new(bed.Config.Seed + 4);
    private uint _seq;
    private const int WaveRate = 50;

    public async Task RunAsync(CancellationToken ct)
    {
        using var udp = new UdpClient();
        udp.Connect(bed.Options.Host, bed.Options.VentilatorPort);
        var vent = bed.Ventilator!;
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(200));
        int tick = 0;
        try
        {
            while (await timer.WaitForNextTickAsync(ct))
            {
                if (tick % 50 == 0) Send(udp, "ID", new() { ["model"] = "OB-Sim Vent 1.0", ["bed"] = bed.Config.Bed, ["sw"] = "1.4.2" });
                var (p, f) = bed.Locked(() => vent.Waveform(WaveRate / 5, WaveRate));
                Send(udp, "WAVE", new() { ["rate"] = WaveRate.ToString(CultureInfo.InvariantCulture), ["paw"] = VntMessage.PackSamples(p), ["flow"] = VntMessage.PackSamples(f) });
                if (tick % 5 == 0)
                {
                    var stat = bed.Locked(() => new Dictionary<string, string>
                    {
                        ["mode"] = vent.Mode,
                        ["rr_set"] = F(vent.RrSet, 0), ["vt_set"] = F(vent.VtSet, 0), ["peep"] = F(vent.Peep, 0), ["fio2"] = F(vent.FiO2, 0),
                        ["ppeak"] = F(vent.PeakPressure, 1), ["pplat"] = F(vent.PlateauPressure, 1), ["vte"] = F(vent.ExhaledVt, 0),
                        ["mv"] = F(vent.MinuteVolume, 2), ["cstat"] = F(vent.Compliance, 1),
                        ["disc"] = vent.Disconnected ? "1" : "0",
                    });
                    Send(udp, "STAT", stat);
                }
                tick++;
            }
        }
        catch (OperationCanceledException) { }
    }

    private static string F(double v, int d) => v.ToString($"F{d}", CultureInfo.InvariantCulture);

    private void Send(UdpClient udp, string type, Dictionary<string, string> fields)
    {
        var bytes = new VntMessage(bed.Config.VentilatorId, _seq++, type, fields).ToDatagram();
        if (bed.Options.CorruptionRate > 0 && _rng.NextDouble() < bed.Options.CorruptionRate)
        {
            if (_rng.Next(2) == 0) return;                                   // datagram lost
            bytes[_rng.Next(5, bytes.Length - 4)] ^= (byte)(1 << _rng.Next(7)); // checksum error
        }
        try { udp.Send(bytes); } catch (SocketException) { /* nobody listening: UDP doesn't care */ }
    }
}

/// <summary>
/// A rack of infusion pumps on one RS-485 line behind a serial device server, emulated as a TCP
/// server. Pumps only speak when polled; address = channel number (1..n).
/// </summary>
public sealed class PumpRackDevice(SimulatedBed bed)
{
    private readonly Random _rng = new(bed.Config.Seed + 5);

    public async Task RunAsync(CancellationToken ct)
    {
        var listener = new TcpListener(bed.Options.PumpBindAddress, bed.PumpPort);
        listener.Start();
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var client = await listener.AcceptTcpClientAsync(ct);
                _ = Task.Run(() => ServeAsync(client, ct), ct);
            }
        }
        catch (OperationCanceledException) { }
        finally { listener.Stop(); }
    }

    private async Task ServeAsync(TcpClient client, CancellationToken ct)
    {
        using (client)
        {
            var stream = client.GetStream();
            var decoder = new IpxDecoder();
            var buf = new byte[1024];
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    int n = await stream.ReadAsync(buf, ct);
                    if (n == 0) return;
                    foreach (var q in decoder.Feed(buf.AsSpan(0, n)))
                    {
                        if (q.Command != 'Q' || !int.TryParse(q.Address, CultureInfo.InvariantCulture, out var addr) || addr < 1 || addr > bed.Pumps.Count) continue; // not for us: stay silent, like RS-485
                        await Task.Delay(_rng.Next(5, 40), ct); // serial turnaround
                        var reply = Ipx.Encode(Status(q.Address, q.Sequence, bed.Pumps[addr - 1]));
                        if (bed.Options.CorruptionRate > 0 && _rng.NextDouble() < bed.Options.CorruptionRate)
                        {
                            if (_rng.Next(2) == 0) continue;                              // pump didn't answer
                            reply[_rng.Next(1, reply.Length - 3)] ^= (byte)(1 << _rng.Next(7)); // LRC error
                        }
                        await stream.WriteAsync(reply, ct);
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException) { }
        }
    }

    private IpxMessage Status(string addr, int seq, InfusionPumpModel p) => bed.Locked(() => new IpxMessage(addr, seq, 'S',
    [
        new("drug", p.Drug), new("conc", F(p.Concentration, 2)), new("cu", p.ConcUnit),
        new("dose", F(p.Dose, 3)), new("du", p.DoseUnit), new("rate", F(p.Rate, 1)),
        new("vtbi", F(p.Vtbi, 1)), new("vi", F(p.VolumeInfused, 1)),
        new("st", p.State.ToString().ToUpperInvariant()), new("bat", p.Battery.ToString(CultureInfo.InvariantCulture)),
    ]));

    private static string F(double v, int d) => v.ToString($"F{d}", CultureInfo.InvariantCulture);
}
