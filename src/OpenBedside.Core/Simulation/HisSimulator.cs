using System.Globalization;
using System.Net.Sockets;
using OpenBedside.Hl7;

namespace OpenBedside.Simulation;

public sealed class HisOptions
{
    public string Host { get; init; } = "127.0.0.1";
    public int Port { get; init; } = 2575;
    /// <summary>Average seconds between discharge/admission events (0 = only the initial admissions).</summary>
    public double AdtEventSeconds { get; init; } = 120;
    /// <summary>How long a bed stays empty between a discharge and the next admission.</summary>
    public double TurnoverSeconds { get; init; } = 20;
    /// <summary>Different seeds give different patients: several simulated hospitals must not share a census.</summary>
    public int Seed { get; init; }
}

/// <summary>
/// The hospital information system, as seen by the ICU: admits a patient into every bed (ADT^A01),
/// then keeps the ward moving — discharges (A03), new admissions, demographic corrections (A08).
/// Messages go to the gateway's MLLP listener and every ACK is checked.
/// </summary>
public sealed class HisSimulator(IReadOnlyList<SimulatedBed> beds, HisOptions options, Action<string>? log = null)
{
    private static readonly string[] Families = ["Rivera", "Okafor", "Lindqvist", "Moreau", "Tanaka", "Novak", "Haddad", "Silva", "Kowalski", "Demir", "Petrov", "Nguyen", "Yildiz", "Costa", "Ivanova", "Becker", "Aydin", "Martins"];
    private static readonly string[] Givens = ["Alex", "Sam", "Robin", "Jordan", "Taylor", "Morgan", "Casey", "Elif", "Deniz", "Noa", "Kai", "Mira", "Ada", "Luca", "Selin", "Emre", "Nina", "Arda"];

    private readonly Random _rng = new(4242 + options.Seed);
    private readonly Dictionary<string, Patient> _occupancy = [];
    private int _control;
    private int _mrn = 300000 + (options.Seed % 100) * 10000;

    public async Task RunAsync(CancellationToken ct)
    {
        try
        {
            await Task.Delay(1500, ct); // give the gateway a moment
            foreach (var bed in beds) await AdmitAsync(bed, ct);
            if (options.AdtEventSeconds <= 0) return;

            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromSeconds(options.AdtEventSeconds * (0.6 + _rng.NextDouble() * 0.8)), ct);
                if (_rng.NextDouble() < 0.3)
                {
                    // A08: registration fixes a birth date — the gateway must update, not duplicate
                    var bed = beds[_rng.Next(beds.Count)];
                    if (_occupancy.TryGetValue(bed.Config.Bed, out var p))
                    {
                        var fixedP = p with { BirthDate = RandomBirthDate() };
                        _occupancy[bed.Config.Bed] = fixedP;
                        await SendAsync(AdtBuilder.Build("A08", fixedP, bed.Config.Bed, NextControlId()), ct);
                    }
                    continue;
                }

                // Turnover only on stable beds: nobody discharges a patient mid-deterioration
                var candidates = beds.Where(b => b.Config.Scenario == Scenario.Stable && !b.Config.Ventilated && _occupancy.ContainsKey(b.Config.Bed)).ToList();
                if (candidates.Count == 0) continue;
                var target = candidates[_rng.Next(candidates.Count)];
                await SendAsync(AdtBuilder.Build("A03", _occupancy[target.Config.Bed], target.Config.Bed, NextControlId()), ct);
                _occupancy.Remove(target.Config.Bed);
                await Task.Delay(TimeSpan.FromSeconds(options.TurnoverSeconds), ct);
                target.Readmit(_rng.Next());
                await AdmitAsync(target, ct);
            }
        }
        catch (OperationCanceledException) { }
    }

    private async Task AdmitAsync(SimulatedBed bed, CancellationToken ct)
    {
        var p = new Patient(
            Mrn: $"MRN{++_mrn:000000}",
            Family: Families[_rng.Next(Families.Length)],
            Given: Givens[_rng.Next(Givens.Length)],
            BirthDate: RandomBirthDate(),
            Sex: _rng.Next(2) == 0 ? "F" : "M",
            VisitNumber: $"V{_rng.Next(1000000, 9999999)}");
        _occupancy[bed.Config.Bed] = p;
        await SendAsync(AdtBuilder.Build("A01", p, bed.Config.Bed, NextControlId()), ct);
    }

    private string RandomBirthDate() =>
        new DateTime(1938, 1, 1).AddDays(_rng.Next(0, 365 * 60)).ToString("yyyyMMdd", CultureInfo.InvariantCulture);

    private string NextControlId() => $"HIS{++_control:000000}";

    private async Task SendAsync(string message, CancellationToken ct)
    {
        for (int attempt = 1; attempt <= 5 && !ct.IsCancellationRequested; attempt++)
        {
            try
            {
                var ack = Hl7Message.Parse(await MllpClient.SendAsync(options.Host, options.Port, message, TimeSpan.FromSeconds(5), ct));
                var code = ack.Get("MSA", 1);
                if (code != "AA") log?.Invoke($"HIS: {Hl7Message.Parse(message).MessageType} rejected: {code} {ack.Get("MSA", 3)}");
                return;
            }
            catch (Exception ex) when (ex is SocketException or IOException or FormatException || ex is OperationCanceledException && !ct.IsCancellationRequested)
            {
                log?.Invoke($"HIS: send failed ({ex.Message}), attempt {attempt}");
                await Task.Delay(TimeSpan.FromSeconds(attempt), ct);
            }
        }
    }
}
