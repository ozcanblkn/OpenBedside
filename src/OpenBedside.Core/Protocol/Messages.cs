using System.Buffers.Binary;
using System.Text;

namespace OpenBedside.Protocol;

/// <summary>Sent once after connecting. Like a real monitor, it knows its own identity and the bed it is
/// configured for — never the patient. Patient context comes from the HIS via ADT.</summary>
public sealed record HelloMessage(string DeviceId, string Model, string Bed)
{
    public byte[] ToPayload()
    {
        using var ms = new MemoryStream();
        foreach (var s in new[] { DeviceId, Model, Bed }) WriteString(ms, s);
        return ms.ToArray();
    }

    public static HelloMessage Parse(ReadOnlySpan<byte> p)
    {
        int pos = 0;
        var parts = new string[3];
        for (int i = 0; i < parts.Length; i++) parts[i] = ReadString(p, ref pos);
        return new HelloMessage(parts[0], parts[1], parts[2]);
    }

    private static void WriteString(Stream s, string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        if (bytes.Length > 255) throw new ArgumentException("String too long for BSP (max 255 bytes).");
        s.WriteByte((byte)bytes.Length);
        s.Write(bytes);
    }

    private static string ReadString(ReadOnlySpan<byte> p, ref int pos)
    {
        if (pos >= p.Length) throw new FormatException("HELLO payload truncated.");
        int len = p[pos++];
        if (pos + len > p.Length) throw new FormatException("HELLO payload truncated.");
        var s = Encoding.UTF8.GetString(p.Slice(pos, len));
        pos += len;
        return s;
    }
}

/// <summary>One numeric reading. Values travel as int32 scaled by 100 (fixed point).</summary>
public readonly record struct VitalReading(VitalParameter Parameter, double Value);

public sealed record VitalsMessage(DateTimeOffset Timestamp, IReadOnlyList<VitalReading> Readings)
{
    // payload: unix-ms i64 | count u8 | count * (param u16, value i32)
    public byte[] ToPayload()
    {
        var buf = new byte[8 + 1 + Readings.Count * 6];
        BinaryPrimitives.WriteInt64BigEndian(buf, Timestamp.ToUnixTimeMilliseconds());
        buf[8] = checked((byte)Readings.Count);
        int pos = 9;
        foreach (var r in Readings)
        {
            BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(pos), (ushort)r.Parameter);
            BinaryPrimitives.WriteInt32BigEndian(buf.AsSpan(pos + 2), (int)Math.Round(r.Value * 100));
            pos += 6;
        }
        return buf;
    }

    public static VitalsMessage Parse(ReadOnlySpan<byte> p)
    {
        if (p.Length < 9) throw new FormatException("VITALS payload too short.");
        var ts = DateTimeOffset.FromUnixTimeMilliseconds(BinaryPrimitives.ReadInt64BigEndian(p));
        int count = p[8];
        if (p.Length != 9 + count * 6) throw new FormatException("VITALS payload length does not match count.");
        var list = new List<VitalReading>(count);
        for (int i = 0, pos = 9; i < count; i++, pos += 6)
        {
            var param = (VitalParameter)BinaryPrimitives.ReadUInt16BigEndian(p[pos..]);
            var value = BinaryPrimitives.ReadInt32BigEndian(p[(pos + 2)..]) / 100.0;
            list.Add(new VitalReading(param, value));
        }
        return new VitalsMessage(ts, list);
    }
}

public enum WaveChannel : byte { EcgII = 1, Pleth = 2, Resp = 3 }

public sealed record WaveformMessage(WaveChannel Channel, ushort SampleRate, short[] Samples)
{
    // payload: channel u8 | rate u16 | n u16 | n * i16 (ECG in microvolts)
    public byte[] ToPayload()
    {
        var buf = new byte[5 + Samples.Length * 2];
        buf[0] = (byte)Channel;
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(1), SampleRate);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(3), (ushort)Samples.Length);
        for (int i = 0; i < Samples.Length; i++) BinaryPrimitives.WriteInt16BigEndian(buf.AsSpan(5 + i * 2), Samples[i]);
        return buf;
    }

    public static WaveformMessage Parse(ReadOnlySpan<byte> p)
    {
        if (p.Length < 5) throw new FormatException("WAVE payload too short.");
        int n = BinaryPrimitives.ReadUInt16BigEndian(p[3..]);
        if (p.Length != 5 + n * 2) throw new FormatException("WAVE payload length does not match sample count.");
        var samples = new short[n];
        for (int i = 0; i < n; i++) samples[i] = BinaryPrimitives.ReadInt16BigEndian(p[(5 + i * 2)..]);
        return new WaveformMessage((WaveChannel)p[0], BinaryPrimitives.ReadUInt16BigEndian(p[1..]), samples);
    }
}
