using System.Buffers.Binary;

namespace OpenBedside.Protocol;

/// <summary>
/// BSP ("Bedside Simple Protocol") — a deliberately vendor-style binary protocol used by the
/// simulator, modelled on what real bedside monitors put on the wire.
///
/// <code>
/// +------+------+---------+------+---------+-------------+-----------+----------+
/// | 0xAA | 0x55 | version | type | seq u16 | length u16  | payload   | crc16    |
/// +------+------+---------+------+---------+-------------+-----------+----------+
///   sync (2)      1 byte   1 byte  big-end.  big-endian    length B    CCITT-FALSE over
///                                                                      version..payload
/// </code>
/// </summary>
public static class Bsp
{
    public const byte Sync1 = 0xAA;
    public const byte Sync2 = 0x55;
    public const byte Version = 1;
    public const int HeaderSize = 8;   // sync(2) + version + type + seq(2) + len(2)
    public const int CrcSize = 2;
    public const int MaxPayload = 4096;
}

public enum MessageType : byte
{
    Hello = 0x01,
    Vitals = 0x10,
    Waveform = 0x20,
    Heartbeat = 0x7F,
}

public sealed record Frame(MessageType Type, ushort Sequence, byte[] Payload);

/// <summary>CRC-16/CCITT-FALSE (poly 0x1021, init 0xFFFF, no reflection, no xor-out).</summary>
public static class Crc16
{
    private static readonly ushort[] Table = BuildTable();

    private static ushort[] BuildTable()
    {
        var t = new ushort[256];
        for (int i = 0; i < 256; i++)
        {
            ushort c = (ushort)(i << 8);
            for (int b = 0; b < 8; b++) c = (ushort)((c & 0x8000) != 0 ? (c << 1) ^ 0x1021 : c << 1);
            t[i] = c;
        }
        return t;
    }

    public static ushort Compute(ReadOnlySpan<byte> data)
    {
        ushort crc = 0xFFFF;
        foreach (var b in data) crc = (ushort)((crc << 8) ^ Table[(crc >> 8) ^ b]);
        return crc;
    }
}

public static class FrameEncoder
{
    public static byte[] Encode(MessageType type, ushort seq, ReadOnlySpan<byte> payload)
    {
        if (payload.Length > Bsp.MaxPayload) throw new ArgumentException($"Payload exceeds {Bsp.MaxPayload} bytes.", nameof(payload));
        var buf = new byte[Bsp.HeaderSize + payload.Length + Bsp.CrcSize];
        buf[0] = Bsp.Sync1;
        buf[1] = Bsp.Sync2;
        buf[2] = Bsp.Version;
        buf[3] = (byte)type;
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(4), seq);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(6), (ushort)payload.Length);
        payload.CopyTo(buf.AsSpan(Bsp.HeaderSize));
        var crc = Crc16.Compute(buf.AsSpan(2, Bsp.HeaderSize - 2 + payload.Length));
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(Bsp.HeaderSize + payload.Length), crc);
        return buf;
    }
}

/// <summary>
/// Incremental decoder for a TCP byte stream. Handles frames split across reads,
/// several frames per read, and garbage/corruption: on a bad header or CRC it drops
/// one byte and hunts for the next sync pattern instead of giving up on the connection.
/// </summary>
public sealed class FrameDecoder
{
    private byte[] _buffer = new byte[8192];
    private int _count;

    /// <summary>Bytes discarded while resynchronising (useful for diagnostics).</summary>
    public long DiscardedBytes { get; private set; }

    /// <summary>Frames rejected because of a CRC mismatch.</summary>
    public long CrcErrors { get; private set; }

    public List<Frame> Feed(ReadOnlySpan<byte> data)
    {
        EnsureCapacity(_count + data.Length);
        data.CopyTo(_buffer.AsSpan(_count));
        _count += data.Length;

        var frames = new List<Frame>();
        int pos = 0;
        while (true)
        {
            int start = FindSync(pos);
            if (start < 0)
            {
                // keep a trailing 0xAA: it may be the first half of the next sync
                int keep = _count > pos && _buffer[_count - 1] == Bsp.Sync1 ? 1 : 0;
                DiscardedBytes += _count - pos - keep;
                pos = _count - keep;
                break;
            }
            DiscardedBytes += start - pos;
            pos = start;

            if (_count - pos < Bsp.HeaderSize) break; // need more data

            var span = _buffer.AsSpan(pos, _count - pos);
            byte version = span[2];
            ushort length = BinaryPrimitives.ReadUInt16BigEndian(span[6..]);
            if (version != Bsp.Version || length > Bsp.MaxPayload || !Enum.IsDefined((MessageType)span[3]))
            {
                pos++; DiscardedBytes++; // false sync — keep hunting
                continue;
            }

            int total = Bsp.HeaderSize + length + Bsp.CrcSize;
            if (span.Length < total) break; // need more data

            ushort expected = BinaryPrimitives.ReadUInt16BigEndian(span[(Bsp.HeaderSize + length)..]);
            ushort actual = Crc16.Compute(span.Slice(2, Bsp.HeaderSize - 2 + length));
            if (expected != actual)
            {
                CrcErrors++;
                pos++; DiscardedBytes++;
                continue;
            }

            frames.Add(new Frame(
                (MessageType)span[3],
                BinaryPrimitives.ReadUInt16BigEndian(span[4..]),
                span.Slice(Bsp.HeaderSize, length).ToArray()));
            pos += total;
        }

        // compact
        if (pos > 0)
        {
            Buffer.BlockCopy(_buffer, pos, _buffer, 0, _count - pos);
            _count -= pos;
        }
        return frames;
    }

    private int FindSync(int from)
    {
        for (int i = from; i < _count - 1; i++)
            if (_buffer[i] == Bsp.Sync1 && _buffer[i + 1] == Bsp.Sync2) return i;
        return -1;
    }

    private void EnsureCapacity(int size)
    {
        if (size <= _buffer.Length) return;
        if (size > 1024 * 1024) throw new InvalidOperationException("Decoder buffer overflow: peer is not speaking BSP.");
        Array.Resize(ref _buffer, Math.Max(size, _buffer.Length * 2));
    }
}
