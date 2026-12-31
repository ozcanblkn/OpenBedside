using System.Globalization;
using System.Text;

namespace OpenBedside.Protocol;

/// <summary>
/// VNT — ventilator protocol over UDP. One ASCII sentence per datagram, NMEA-0183 style:
/// <code>$VNT,&lt;deviceId&gt;,&lt;seq&gt;,&lt;type&gt;,&lt;k=v;k=v...&gt;*HH\r\n</code>
/// HH = XOR of every byte between '$' and '*' (exclusive), two uppercase hex digits.
/// Types: <c>ID</c> (identity), <c>STAT</c> (settings + measurements), <c>WAVE</c> (pressure/flow samples).
/// Datagrams can be lost or reordered: the gateway tracks sequence gaps instead of failing.
/// </summary>
public sealed record VntMessage(string DeviceId, uint Sequence, string Type, IReadOnlyDictionary<string, string> Fields)
{
    public const string Prefix = "$VNT";

    public string Get(string key, string fallback = "") => Fields.TryGetValue(key, out var v) ? v : fallback;

    public double GetDouble(string key, double fallback = double.NaN) =>
        Fields.TryGetValue(key, out var v) && double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : fallback;

    public string Encode()
    {
        var body = $"VNT,{DeviceId},{Sequence.ToString(CultureInfo.InvariantCulture)},{Type},{string.Join(';', Fields.Select(kv => $"{kv.Key}={kv.Value}"))}";
        return $"${body}*{Checksum(body):X2}\r\n";
    }

    public byte[] ToDatagram() => Encoding.ASCII.GetBytes(Encode());

    public static byte Checksum(string body)
    {
        byte cs = 0;
        foreach (char c in body) cs ^= (byte)c;
        return cs;
    }

    public static VntMessage Parse(string sentence)
    {
        var s = sentence.TrimEnd('\r', '\n');
        if (!s.StartsWith(Prefix + ",", StringComparison.Ordinal)) throw new FormatException("Not a VNT sentence.");
        int star = s.LastIndexOf('*');
        if (star < 0 || star + 3 != s.Length) throw new FormatException("Missing or malformed checksum.");
        var body = s[1..star];
        if (!byte.TryParse(s.AsSpan(star + 1), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var expected))
            throw new FormatException("Checksum is not hex.");
        var actual = Checksum(body);
        if (actual != expected) throw new FormatException($"Checksum mismatch (expected {expected:X2}, got {actual:X2}).");

        var parts = body.Split(',', 5);
        if (parts.Length < 4) throw new FormatException("VNT sentence has too few fields.");
        if (!uint.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out var seq)) throw new FormatException("Bad sequence number.");

        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        if (parts.Length == 5 && parts[4].Length > 0)
        {
            foreach (var kv in parts[4].Split(';', StringSplitOptions.RemoveEmptyEntries))
            {
                int eq = kv.IndexOf('=');
                if (eq <= 0) throw new FormatException($"Bad field '{kv}'.");
                fields[kv[..eq]] = kv[(eq + 1)..];
            }
        }
        return new VntMessage(parts[1], seq, parts[3], fields);
    }

    /// <summary>Encode samples as colon-separated integers scaled by 10 (cmH2O, L/min).</summary>
    public static string PackSamples(IEnumerable<double> samples) =>
        string.Join(':', samples.Select(v => ((int)Math.Round(v * 10)).ToString(CultureInfo.InvariantCulture)));

    public static double[] UnpackSamples(string packed) =>
        packed.Length == 0 ? [] : packed.Split(':').Select(x => int.Parse(x, CultureInfo.InvariantCulture) / 10.0).ToArray();
}
