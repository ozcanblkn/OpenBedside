using System.Globalization;
using System.Text;

namespace OpenBedside.Protocol;

/// <summary>
/// IPX — infusion-pump serial protocol (RS-232 style), reached through a serial device server
/// (RS-232 ⇄ TCP, "raw socket" mode). Master/slave: the gateway polls, the pump answers.
/// <code>
/// STX | body | ETX | LRC(2 hex chars)
/// body = &lt;address&gt;|&lt;seq&gt;|&lt;command&gt;[|key=value]...
/// LRC  = XOR of every body byte and the ETX byte
/// </code>
/// Commands: <c>Q</c> query (gateway → pump), <c>S</c> status (pump → gateway).
/// </summary>
public static class Ipx
{
    public const byte Stx = 0x02, Etx = 0x03;

    public static byte Lrc(ReadOnlySpan<byte> body)
    {
        byte lrc = Etx;
        foreach (var b in body) lrc ^= b;
        return lrc;
    }

    public static byte[] Encode(IpxMessage m)
    {
        var body = Encoding.ASCII.GetBytes(m.Body());
        var buf = new byte[body.Length + 4];
        buf[0] = Stx;
        body.CopyTo(buf, 1);
        buf[^3] = Etx;
        var hex = Lrc(body).ToString("X2", CultureInfo.InvariantCulture);
        buf[^2] = (byte)hex[0];
        buf[^1] = (byte)hex[1];
        return buf;
    }
}

public sealed record IpxMessage(string Address, int Sequence, char Command, IReadOnlyList<KeyValuePair<string, string>> Fields)
{
    public string Body()
    {
        var sb = new StringBuilder();
        sb.Append(Address).Append('|').Append(Sequence.ToString(CultureInfo.InvariantCulture)).Append('|').Append(Command);
        foreach (var (k, v) in Fields)
        {
            if (k.Contains('|') || v.Contains('|') || k.Contains('=')) throw new ArgumentException("IPX keys/values may not contain '|' or '='.");
            sb.Append('|').Append(k).Append('=').Append(v);
        }
        return sb.ToString();
    }

    public string Get(string key, string fallback = "") => Fields.FirstOrDefault(f => f.Key == key) is { Key: not null } kv ? kv.Value : fallback;

    public double GetDouble(string key) =>
        double.TryParse(Get(key), NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : double.NaN;

    public static IpxMessage ParseBody(string body)
    {
        var parts = body.Split('|');
        if (parts.Length < 3 || parts[2].Length != 1) throw new FormatException("IPX body needs address|seq|command.");
        if (!int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var seq)) throw new FormatException("Bad IPX sequence.");
        var fields = new List<KeyValuePair<string, string>>();
        foreach (var p in parts.Skip(3))
        {
            int eq = p.IndexOf('=');
            if (eq <= 0) throw new FormatException($"Bad IPX field '{p}'.");
            fields.Add(new(p[..eq], p[(eq + 1)..]));
        }
        return new IpxMessage(parts[0], seq, parts[2][0], fields);
    }
}

/// <summary>Incremental STX/ETX/LRC decoder for a serial byte stream. Bytes outside frames (line noise) are skipped.</summary>
public sealed class IpxDecoder
{
    private readonly List<byte> _buf = [];
    public long LrcErrors { get; private set; }
    public long DiscardedBytes { get; private set; }

    public List<IpxMessage> Feed(ReadOnlySpan<byte> data)
    {
        _buf.AddRange(data);
        var result = new List<IpxMessage>();
        while (true)
        {
            int stx = _buf.IndexOf(Ipx.Stx);
            if (stx < 0) { DiscardedBytes += _buf.Count; _buf.Clear(); break; }
            if (stx > 0) { DiscardedBytes += stx; _buf.RemoveRange(0, stx); }

            int etx = _buf.IndexOf(Ipx.Etx, 1);
            int nextStx = _buf.IndexOf(Ipx.Stx, 1);
            if (nextStx > 0 && (etx < 0 || nextStx < etx))
            {
                // a new STX before ETX: the previous frame was truncated
                DiscardedBytes += nextStx;
                _buf.RemoveRange(0, nextStx);
                continue;
            }
            if (etx < 0 || _buf.Count < etx + 3)
            {
                if (_buf.Count > 4096) { DiscardedBytes += _buf.Count; _buf.Clear(); }
                break;
            }

            var body = _buf.GetRange(1, etx - 1).ToArray();
            var lrcText = Encoding.ASCII.GetString([_buf[etx + 1], _buf[etx + 2]]);
            _buf.RemoveRange(0, etx + 3);

            if (!byte.TryParse(lrcText, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var lrc) || lrc != Ipx.Lrc(body))
            {
                LrcErrors++;
                continue;
            }
            try { result.Add(IpxMessage.ParseBody(Encoding.ASCII.GetString(body))); }
            catch (FormatException) { LrcErrors++; }
        }
        return result;
    }
}
