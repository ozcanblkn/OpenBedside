using System.Globalization;
using OpenBedside.Simulation;

// Standalone ICU simulator: monitors (BSP/TCP), ventilators (VNT/UDP), pump racks (IPX, polled) and an HIS (ADT/MLLP).
//   dotnet run --project src/OpenBedside.Simulator -- --host 10.0.0.5 --beds 12 --corrupt 0.01

string Arg(string name, string fallback)
{
    int i = Array.IndexOf(args, $"--{name}");
    return i >= 0 && i + 1 < args.Length ? args[i + 1] : fallback;
}
double D(string name, string fallback) => double.Parse(Arg(name, fallback), CultureInfo.InvariantCulture);

if (args.Contains("--help") || args.Contains("-h"))
{
    Console.WriteLine("""
        OpenBedside ICU simulator

          --host <ip>         gateway host                         (default 127.0.0.1)
          --port <n>          gateway BSP port (monitors)          (default 5600)
          --vent-port <n>     gateway VNT port (ventilators, UDP)  (default 5601)
          --adt-port <n>      gateway MLLP port for ADT            (default 2575, 0 = no HIS)
          --pump-port <n>     first pump-rack listen port          (default 5700; rack i listens on n+i)
          --beds <n>          number of beds                       (default 8)
          --corrupt <p>       per-frame corruption probability     (default 0)
          --cycle <seconds>   length of one deterioration scenario (default 300)
          --adt-every <s>     mean seconds between ADT events      (default 120)

        Add to the gateway's appsettings.json → Gateway:PumpRacks one entry per pump rack printed below.
        """);
    return;
}

var options = new DeviceOptions
{
    Host = Arg("host", "127.0.0.1"),
    Port = int.Parse(Arg("port", "5600"), CultureInfo.InvariantCulture),
    VentilatorPort = int.Parse(Arg("vent-port", "5601"), CultureInfo.InvariantCulture),
    PumpBasePort = int.Parse(Arg("pump-port", "5700"), CultureInfo.InvariantCulture),
    PumpBindAddress = System.Net.IPAddress.Any,
    CorruptionRate = D("corrupt", "0"),
    ScenarioCycleSeconds = D("cycle", "300"),
};
int adtPort = int.Parse(Arg("adt-port", "2575"), CultureInfo.InvariantCulture);

using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };

var beds = SimulatedBed.DemoWard(int.Parse(Arg("beds", "8"), CultureInfo.InvariantCulture))
    .Select((c, i) => new SimulatedBed(c, options, i) { Log = Console.WriteLine }).ToList();

Console.WriteLine($"Simulating {beds.Count} ICU beds → gateway {options.Host} (Ctrl+C to stop)\n");
Console.WriteLine("  Bed     Scenario            Monitor      Ventilator   Pumps");
foreach (var b in beds)
    Console.WriteLine($"  {b.Config.Bed,-7} {b.Config.Scenario,-19} {b.Config.MonitorId,-12} {(b.Config.Ventilated ? b.Config.VentilatorId : "-"),-12} " +
                      (b.Pumps.Count == 0 ? "-" : $"{b.Pumps.Count} on tcp/{b.PumpPort}: {string.Join(", ", b.Pumps.Select(p => p.Drug))}"));
Console.WriteLine();

var tasks = beds.Select(b => b.RunAsync(cts.Token)).ToList();
if (adtPort > 0) tasks.Add(new HisSimulator(beds, new HisOptions { Host = options.Host, Port = adtPort, AdtEventSeconds = D("adt-every", "120") }, Console.WriteLine).RunAsync(cts.Token));
await Task.WhenAll(tasks);
