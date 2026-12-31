using System.Globalization;
using System.IO.Compression;
using System.Net.Sockets;
using System.Text;
using OpenBedside.Clinical;
using OpenBedside.Protocol;

namespace OpenBedside.Hl7;

/// <summary>Patient demographics as known from the HIS (ADT).</summary>
public sealed record Patient(string Mrn, string Family, string Given, string? BirthDate = null, string? Sex = null, string? VisitNumber = null)
{
    public string DisplayName => $"{Given} {Family}".Trim();
}

/// <summary>Minimal HL7 v2 reader: enough to route ADT and read ACKs. Values are unescaped.</summary>
public sealed class Hl7Message
{
    private readonly List<string[]> _segments;
    public char Field { get; }
    public char Component { get; }
    public char Repetition { get; }
    public char Escape { get; }
    public char Subcomponent { get; }
    public string Raw { get; }

    private Hl7Message(string raw, List<string[]> segments, string enc, char field)
    {
        Raw = raw;
        _segments = segments;
        Field = field;
        Component = enc.Length > 0 ? enc[0] : '^';
        Repetition = enc.Length > 1 ? enc[1] : '~';
        Escape = enc.Length > 2 ? enc[2] : '\\';
        Subcomponent = enc.Length > 3 ? enc[3] : '&';
    }

    public static Hl7Message Parse(string text)
    {
        var lines = text.Replace("\r\n", "\r").Replace('\n', '\r').Split('\r', StringSplitOptions.RemoveEmptyEntries);
        if (lines.Length == 0 || !lines[0].StartsWith("MSH", StringComparison.Ordinal) || lines[0].Length < 8)
            throw new FormatException("Message must start with an MSH segment.");
        char field = lines[0][3];
        string enc = lines[0][4..].Split(field)[0];
        var segments = lines.Select(l => l.Split(field)).ToList();
        return new Hl7Message(string.Join('\r', lines), segments, enc, field);
    }

    public IEnumerable<string> SegmentNames => _segments.Select(s => s[0]);

    /// <summary>SEG-field.component (1-based), first repetition, first subcomponent. Occurrence is 0-based.</summary>
    public string Get(string segment, int field, int component = 1, int occurrence = 0)
    {
        var seg = _segments.Where(s => s[0] == segment).Skip(occurrence).FirstOrDefault();
        if (seg is null) return "";
        string raw;
        if (segment == "MSH")
        {
            if (field == 1) return Field.ToString();
            if (field == 2) return seg.Length > 1 ? seg[1] : "";
            raw = field - 1 < seg.Length ? seg[field - 1] : "";
        }
        else raw = field < seg.Length ? seg[field] : "";
        var rep = raw.Split(Repetition)[0];
        var comps = rep.Split(Component);
        var comp = component - 1 < comps.Length ? comps[component - 1] : "";
        return Unescape(comp.Split(Subcomponent)[0]);
    }

    public bool Has(string segment) => _segments.Any(s => s[0] == segment);

    public string MessageType => $"{Get("MSH", 9, 1)}^{Get("MSH", 9, 2)}".TrimEnd('^');
    public string ControlId => Get("MSH", 10);

    private string Unescape(string v)
    {
        if (!v.Contains(Escape)) return v;
        var e = Escape.ToString();
        return v.Replace($"{e}F{e}", Field.ToString()).Replace($"{e}S{e}", Component.ToString())
                .Replace($"{e}R{e}", Repetition.ToString()).Replace($"{e}T{e}", Subcomponent.ToString())
                .Replace($"{e}.br{e}", "\n").Replace($"{e}E{e}", e);
    }
}

internal static class Seg
{
    public static void Add(StringBuilder sb, params string[] fields) => sb.Append(string.Join('|', fields)).Append('\r');
    public static string Done(StringBuilder sb) => sb.ToString().TrimEnd('\r');
    public static string I(int n) => n.ToString(CultureInfo.InvariantCulture);
}

/// <summary>One OBX row: an observation from one device.</summary>
public sealed record ObxItem(string Code, string Text, string CodingSystem, string ValueType, string Value, string? Ucum, string? UnitText, string DeviceId, string? ReferenceRange = null, string? Flag = null)
{
    /// <summary>Monitor vitals as OBX rows; flag-type parameters (O2, ACVPU) feed NEWS2 instead.</summary>
    public static IEnumerable<ObxItem> FromVitals(IEnumerable<VitalReading> readings, string deviceId)
    {
        foreach (var r in readings)
        {
            var info = r.Parameter.Info();
            if (info.MdcCode is null) continue;
            yield return new ObxItem(info.MdcCode, info.MdcRefId!, "MDC", "NM", r.Value.ToString($"F{info.Decimals}", CultureInfo.InvariantCulture), info.Ucum, info.UnitDisplay, deviceId);
        }
    }

    public static ObxItem FromNews2(News2Result n) =>
        new("NEWS2", "National Early Warning Score 2", "L", "NM", Seg.I(n.Total), "{score}", "score", "OPENBEDSIDE-NEWS2", "0-4", n.Risk >= News2Risk.Medium ? "H" : "N");
}

/// <summary>Builds HL7 v2.6 ORU^R01 messages from device observations, IHE PCD-01 style.</summary>
public static class OruBuilder
{
    public static string Build(
        Patient? patient,
        string bed,
        DateTimeOffset observedAt,
        IEnumerable<ObxItem> observations,
        string controlId,
        string sendingApp = "OPENBEDSIDE",
        string sendingFacility = "ICU",
        string resultStatus = "F",
        string? responsibleObserver = null)
    {
        // OBX-11: "R" = raw device data not yet verified, "F" = validated by a clinician (PDMS charting).
        // OBX-16: who validated it.
        string ts = Timestamp(observedAt);
        var sb = new StringBuilder();
        Seg.Add(sb, "MSH", "^~\\&", sendingApp, sendingFacility, "CIS", "HOSPITAL", Timestamp(DateTimeOffset.Now), "",
            "ORU^R01^ORU_R01", controlId, "P", "2.6", "", "", "AL", "NE");
        Seg.Add(sb, "PID", "1", "", patient is null ? "" : $"{E(patient.Mrn)}^^^HIS^MR", "", patient is null ? "UNKNOWN^PATIENT" : $"{E(patient.Family)}^{E(patient.Given)}",
            "", patient?.BirthDate ?? "", patient?.Sex ?? "");
        var pv1 = new List<string> { "PV1", "1", "I", BedLocation(bed) };
        if (patient?.VisitNumber is { } visit) { while (pv1.Count < 19) pv1.Add(""); pv1.Add(E(visit)); }
        Seg.Add(sb, [.. pv1]);
        Seg.Add(sb, "OBR", "1", "", controlId, "182777000^Monitoring of patient^SCT", "", "", ts);

        int setId = 0;
        foreach (var o in observations)
        {
            string units = o.Ucum is null ? "" : $"{E(o.Ucum)}^{E(o.UnitText ?? o.Ucum)}^UCUM";
            Seg.Add(sb, "OBX", Seg.I(++setId), o.ValueType, $"{E(o.Code)}^{E(o.Text)}^{o.CodingSystem}", "", E(o.Value),
                units, E(o.ReferenceRange ?? ""), o.Flag ?? "", "", "", resultStatus, "", "", ts, "", responsibleObserver ?? "", "", E(o.DeviceId));
        }
        return Seg.Done(sb);
    }

    /// <summary>"ICU-03" → PV1-3 "ICU^^03" (point of care ^ room ^ bed).</summary>
    public static string BedLocation(string bed)
    {
        int dash = bed.LastIndexOf('-');
        return dash > 0 ? $"{E(bed[..dash])}^^{E(bed[(dash + 1)..])}" : $"^^{E(bed)}";
    }

    /// <summary>HL7 TS with seconds and UTC offset, e.g. 20261229120005+0300.</summary>
    public static string Timestamp(DateTimeOffset t)
    {
        var off = t.Offset;
        return $"{t:yyyyMMddHHmmss}{(off < TimeSpan.Zero ? '-' : '+')}{Math.Abs(off.Hours):00}{Math.Abs(off.Minutes):00}";
    }

    /// <summary>Escape HL7 delimiters inside a value.</summary>
    public static string E(string value)
    {
        var sb = new StringBuilder(value.Length);
        foreach (var ch in value)
        {
            sb.Append(ch switch
            {
                '\\' => "\\E\\",
                '|' => "\\F\\",
                '^' => "\\S\\",
                '~' => "\\R\\",
                '&' => "\\T\\",
                '\r' or '\n' => "\\.br\\",
                _ => ch.ToString(),
            });
        }
        return sb.ToString();
    }
}

/// <summary>ADT messages, as sent by the HIS simulator (and accepted by the gateway from any HIS).</summary>
public static class AdtBuilder
{
    public static string Build(string trigger, Patient p, string bed, string controlId, string? priorBed = null, DateTimeOffset? at = null)
    {
        var ts = OruBuilder.Timestamp(at ?? DateTimeOffset.Now);
        var sb = new StringBuilder();
        Seg.Add(sb, "MSH", "^~\\&", "HIS", "HOSPITAL", "OPENBEDSIDE", "ICU", ts, "", $"ADT^{trigger}^ADT_A01", controlId, "P", "2.5");
        Seg.Add(sb, "EVN", trigger, ts);
        Seg.Add(sb, "PID", "1", "", $"{OruBuilder.E(p.Mrn)}^^^HIS^MR", "", $"{OruBuilder.E(p.Family)}^{OruBuilder.E(p.Given)}", "", p.BirthDate ?? "", p.Sex ?? "U");
        var pv1 = new List<string> { "PV1", "1", "I", OruBuilder.BedLocation(bed), "", "", priorBed is null ? "" : OruBuilder.BedLocation(priorBed) };
        while (pv1.Count < 19) pv1.Add("");          // pv1[n] is PV1-n
        pv1.Add(OruBuilder.E(p.VisitNumber ?? ""));  // PV1-19 Visit Number
        Seg.Add(sb, [.. pv1]);
        return Seg.Done(sb);
    }
}

public static class AckBuilder
{
    /// <summary>ACK with MSA-1 AA/AE/AR, MSA-2 echoing MSH-10; sender and receiver swapped.</summary>
    public static string Build(Hl7Message original, string code, string? text, string controlId)
    {
        var sb = new StringBuilder();
        var trigger = original.Get("MSH", 9, 2);
        Seg.Add(sb, "MSH", "^~\\&", original.Get("MSH", 5), original.Get("MSH", 6), original.Get("MSH", 3), original.Get("MSH", 4),
            OruBuilder.Timestamp(DateTimeOffset.Now), "", trigger.Length > 0 ? $"ACK^{trigger}^ACK" : "ACK", controlId, "P",
            original.Get("MSH", 12) is { Length: > 0 } v ? v : "2.5");
        Seg.Add(sb, "MSA", code, OruBuilder.E(original.ControlId), OruBuilder.E(text ?? ""));
        if (code != "AA" && text is not null) Seg.Add(sb, "ERR", "", "", "207^Application internal error^HL70357", "E", "", "", "", OruBuilder.E(text));
        return Seg.Done(sb);
    }
}

/// <summary>Alarm notifications as ORU^R40, loosely following IHE PCD-04 (Alert Communication Management).</summary>
public static class AlarmMessageBuilder
{
    public static string Build(Patient? patient, string bed, string deviceId, string alarmId, string code, string text,
        string priority, bool active, DateTimeOffset at, string controlId)
    {
        var ts = OruBuilder.Timestamp(at);
        var pcdPriority = priority switch { "High" => "PH", "Medium" => "PM", _ => "PL" };
        var sb = new StringBuilder();
        Seg.Add(sb, "MSH", "^~\\&", "OPENBEDSIDE", "ICU", "ACM", "HOSPITAL", OruBuilder.Timestamp(DateTimeOffset.Now), "",
            "ORU^R40^ORU_R40", controlId, "P", "2.6", "", "", "AL", "NE");
        Seg.Add(sb, "PID", "1", "", patient is null ? "" : $"{OruBuilder.E(patient.Mrn)}^^^HIS^MR", "", patient is null ? "UNKNOWN^PATIENT" : $"{OruBuilder.E(patient.Family)}^{OruBuilder.E(patient.Given)}");
        Seg.Add(sb, "PV1", "1", "I", OruBuilder.BedLocation(bed));
        Seg.Add(sb, "OBR", "1", OruBuilder.E(alarmId), "", "196616^MDC_EVT_ALARM^MDC", "", "", ts);
        Seg.Add(sb, "OBX", "1", "ST", $"{OruBuilder.E(code)}^{OruBuilder.E(text)}^L", "1.0.0.1", OruBuilder.E(text), "", "", pcdPriority, "", "", "F", "", "", ts, "", "", "", OruBuilder.E(deviceId));
        Seg.Add(sb, "OBX", "2", "ST", "68481^MDC_ATTR_EVENT_PHASE^MDC", "1.0.0.2", active ? "start" : "end", "", "", "", "", "", "F");
        Seg.Add(sb, "OBX", "3", "ST", "68482^MDC_ATTR_ALARM_STATE^MDC", "1.0.0.3", active ? "active" : "inactive", "", "", "", "", "", "F");
        return Seg.Done(sb);
    }
}

/// <summary>MLLP framing: &lt;VT&gt;message&lt;FS&gt;&lt;CR&gt;.</summary>
public static class Mllp
{
    public const byte StartBlock = 0x0B, EndBlock = 0x1C, CarriageReturn = 0x0D;

    public static byte[] Frame(string message)
    {
        var body = Encoding.UTF8.GetBytes(message);
        var buf = new byte[body.Length + 3];
        buf[0] = StartBlock;
        body.CopyTo(buf, 1);
        buf[^2] = EndBlock;
        buf[^1] = CarriageReturn;
        return buf;
    }
}

/// <summary>Incremental MLLP reader for a TCP stream.</summary>
public sealed class MllpReader
{
    private readonly List<byte> _buf = [];

    public List<string> Feed(ReadOnlySpan<byte> data)
    {
        _buf.AddRange(data);
        var messages = new List<string>();
        while (true)
        {
            int start = _buf.IndexOf(Mllp.StartBlock);
            if (start < 0) { _buf.Clear(); break; }
            int end = _buf.IndexOf(Mllp.EndBlock, start + 1);
            if (end < 0) { if (start > 0) _buf.RemoveRange(0, start); break; }
            messages.Add(Encoding.UTF8.GetString(_buf.GetRange(start + 1, end - start - 1).ToArray()));
            int consumed = end + 1 < _buf.Count && _buf[end + 1] == Mllp.CarriageReturn ? end + 2 : end + 1;
            _buf.RemoveRange(0, consumed);
        }
        return messages;
    }
}

/// <summary>Minimal MLLP client: send one message and wait for the ACK.</summary>
public static class MllpClient
{
    public const byte StartBlock = Mllp.StartBlock, EndBlock = Mllp.EndBlock, CarriageReturn = Mllp.CarriageReturn;

    public static byte[] Frame(string message) => Mllp.Frame(message);

    public static async Task<string> SendAsync(string host, int port, string message, TimeSpan timeout, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        using var client = new TcpClient();
        await client.ConnectAsync(host, port, cts.Token);
        var stream = client.GetStream();
        await stream.WriteAsync(Mllp.Frame(message), cts.Token);

        var reader = new MllpReader();
        var buf = new byte[4096];
        while (true)
        {
            int n = await stream.ReadAsync(buf, cts.Token);
            if (n == 0) break;
            var msgs = reader.Feed(buf.AsSpan(0, n));
            if (msgs.Count > 0) return msgs[0];
        }
        throw new IOException("Connection closed before an ACK was received.");
    }
}

/// <summary>Builds a share link for hl7lens (https://github.com/ozcanblkn/hl7lens): raw-deflate + base64url in the URL fragment.</summary>
public static class Hl7Lens
{
    public const string DefaultBaseUrl = "https://ozcanblkn.github.io/hl7lens/";

    public static string Link(string message, string baseUrl = DefaultBaseUrl)
    {
        var text = message.Replace("\r", "\n");
        using var ms = new MemoryStream();
        using (var deflate = new DeflateStream(ms, CompressionLevel.SmallestSize, leaveOpen: true))
            deflate.Write(Encoding.UTF8.GetBytes(text));
        var b64 = Convert.ToBase64String(ms.ToArray()).Replace('+', '-').Replace('/', '_').TrimEnd('=');
        return $"{baseUrl}#m={b64}";
    }
}
