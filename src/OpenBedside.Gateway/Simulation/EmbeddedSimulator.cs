using System.Net;
using Microsoft.Extensions.Options;
using OpenBedside.Simulation;

namespace OpenBedside.Gateway;

/// <summary>
/// A whole simulated ICU inside the gateway process: per bed a monitor (TCP), ventilator (UDP) and
/// pump rack (polled serial-over-TCP), plus an HIS sending ADT over MLLP. Everything talks to the
/// gateway over real sockets, so the full integration path runs — one command, no hardware.
/// </summary>
internal sealed class EmbeddedSimulator(IOptions<GatewayOptions> options, PumpRackRegistry racks, ILogger<EmbeddedSimulator> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        var o = options.Value;
        if (o.EmbeddedSimulatorBeds <= 0) return;
        await Task.Delay(500, ct); // let the listeners bind first
        var deviceOptions = new DeviceOptions
        {
            Host = "127.0.0.1",
            Port = o.BspPort,
            VentilatorPort = o.VentilatorPort,
            PumpBasePort = o.SimulatorPumpBasePort,
            PumpBindAddress = IPAddress.Loopback,
            CorruptionRate = o.SimulatorCorruptionRate,
            ScenarioCycleSeconds = o.ScenarioCycleSeconds,
        };
        var beds = SimulatedBed.DemoWard(o.EmbeddedSimulatorBeds, o.SimulatorSeed)
            .Select((c, i) => new SimulatedBed(c, deviceOptions, i) { Log = m => log.LogDebug("{Message}", m) })
            .ToList();
        foreach (var b in beds.Where(b => b.Pumps.Count > 0))
            racks.Add(new PumpRackOptions { Host = "127.0.0.1", Port = b.PumpPort, Bed = b.Config.Bed });
        log.LogInformation("Embedded simulator: {Beds} beds ({Scenarios})", beds.Count,
            string.Join(", ", beds.Select(b => $"{b.Config.Bed}={b.Config.Scenario}{(b.Config.Ventilated ? "+vent" : "")}")));

        var his = new HisSimulator(beds, new HisOptions { Port = o.AdtPort, AdtEventSeconds = o.AdtEventSeconds, Seed = o.SimulatorSeed }, m => log.LogWarning("{Message}", m));
        await Task.WhenAll(beds.Select(b => b.RunAsync(ct)).Append(his.RunAsync(ct)));
    }
}
