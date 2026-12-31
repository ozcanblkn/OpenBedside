using System.Buffers.Binary;
using System.Globalization;
using System.Text;

namespace OpenBedside.Protocol;

/// <summary>A parameterised checksum (CRC per the Rocksoft model, or a simple sum/XOR).</summary>
public sealed record ChecksumAlgorithm(string Name, int Width, uint Poly, uint Init, bool RefIn, bool RefOut, uint XorOut, string Kind = "crc")
{
    public uint Compute(ReadOnlySpan<byte> data)
    {
        switch (Kind)
        {
            case "xor8": { byte x = 0; foreach (var b in data) x ^= b; return x; }
            case "sum8": { byte s = 0; foreach (var b in data) s += b; return s; }
            case "sum8-2c": { byte s = 0; foreach (var b in data) s += b; return (byte)(-s); }
            case "sum16": { ushort s = 0; foreach (var b in data) s += b; return s; }
        }
        uint top = 1u << (Width - 1);
        uint mask = Width == 32 ? 0xFFFFFFFF : (1u << Width) - 1;
        uint crc = Init;
        foreach (var raw in data)
        {
            uint b = RefIn ? Reflect(raw, 8) : raw;
            crc ^= b << (Width - 8);
            for (int i = 0; i < 8; i++) crc = (crc & top) != 0 ? (crc << 1) ^ Poly : crc << 1;
            crc &= mask;
        }
        if (RefOut) crc = Reflect(crc, Width);
        return (crc ^ XorOut) & mask;
    }

    private static uint Reflect(uint v, int bits)
    {
        uint r = 0;
        for (int i = 0; i < bits; i++) if ((v & (1u << i)) != 0) r |= 1u << (bits - 1 - i);
        return r;
    }

    /// <summary>Common catalogue (reveng.sourceforge.io): the algorithms embedded devices actually use.</summary>
    public static readonly IReadOnlyList<ChecksumAlgorithm> Catalog =
    [
        new("CRC-16/CCITT-FALSE", 16, 0x1021, 0xFFFF, false, false, 0),
        new("CRC-16/XMODEM", 16, 0x1021, 0x0000, false, false, 0),
        new("CRC-16/KERMIT", 16, 0x1021, 0x0000, true, true, 0),
        new("CRC-16/X-25", 16, 0x1021, 0xFFFF, true, true, 0xFFFF),
        new("CRC-16/MODBUS", 16, 0x8005, 0xFFFF, true, true, 0),
        new("CRC-16/ARC", 16, 0x8005, 0x0000, true, true, 0),
        new("CRC-16/USB", 16, 0x8005, 0xFFFF, true, true, 0xFFFF),
        new("CRC-16/DNP", 16, 0x3D65, 0x0000, true, true, 0xFFFF),
        new("CRC-8/SMBUS", 8, 0x07, 0x00, false, false, 0),
        new("CRC-8/MAXIM-DOW", 8, 0x31, 0x00, true, true, 0),
        new("CRC-32/ISO-HDLC", 32, 0x04C11DB7, 0xFFFFFFFF, true, true, 0xFFFFFFFF),
        new("XOR-8 (LRC)", 8, 0, 0, false, false, 0, "xor8"),
        new("SUM-8", 8, 0, 0, false, false, 0, "sum8"),
        new("SUM-8 two's complement", 8, 0, 0, false, false, 0, "sum8-2c"),
        new("SUM-16", 16, 0, 0, false, false, 0, "sum16"),
    ];
}

public sealed record FieldGuess(string Name, int Offset, int Length, string Description);

public sealed record AnalysisResult(
    bool Success,
    string Summary,
    string? SyncHex,
    int FramesFound,
    double Confidence,
    IReadOnlyList<FieldGuess> Layout,
    string? Checksum,
    IReadOnlyList<string> Notes,
    IReadOnlyList<string> SampleFramesHex);

/// <summary>
/// Reverse-engineers an unknown binary device protocol from a raw capture: finds the sync word,
/// the length field (offset, width, endianness, what it counts), and the checksum algorithm and
/// the byte range it covers. This is the first hour of every "the vendor has no documentation" job,
/// automated. Text protocols (STX/ETX, NMEA-style) are recognised too.
/// </summary>
public static class ProtocolAnalyzer
{
    private sealed record Framing(byte[] Sync, int LenOffset, int LenWidth, bool BigEndian, int Overhead, List<int> Starts);

    public static byte[] ParseHex(string text)
    {
        var tokens = text.Split((char[])[' ', '\n', '\r', '\t', ',', ':', '-'], StringSplitOptions.RemoveEmptyEntries)
            .Select(t => t.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? t[2..] : t)
            .Where(t => t.Length > 0 && t.All(Uri.IsHexDigit))
            .ToList();
        // byte-per-token input (hexdump style): longer tokens are offsets — skip them; otherwise one hex blob
        bool byteTokens = tokens.Count(t => t.Length == 2) > tokens.Count / 2;
        var digits = string.Concat(byteTokens ? tokens.Where(t => t.Length == 2) : tokens.Where(t => t.Length % 2 == 0));
        return Convert.FromHexString(digits);
    }

    public static AnalysisResult Analyze(ReadOnlySpan<byte> data)
    {
        var bytes = data.ToArray();
        if (bytes.Length < 24) return Fail("Capture too short — need at least a few frames (≥ 24 bytes).");

        if (LooksLikeText(bytes) is { } text) return text;

        var framing = FindFraming(bytes);
        if (framing is null) return Fail("No repeating sync pattern with a consistent length field found.", Notes: ["Try a longer capture, or a capture that starts mid-stream — at least 5 frames help."]);

        var frames = framing.Starts.Zip(framing.Starts.Skip(1), (a, b) => bytes[a..b]).Where(f => f.Length > 0).ToList();
        var notes = new List<string>();
        var layout = new List<FieldGuess>
        {
            new("sync", 0, framing.Sync.Length, $"Sync word {Hex(framing.Sync)} — present at every frame start"),
        };

        int headerEnd = framing.LenOffset + framing.LenWidth;
        // bytes between sync and length field: try to classify (constant = version/type, incrementing = sequence)
        layout.AddRange(ClassifyHeader(frames, framing.Sync.Length, framing.LenOffset, notes));
        layout.Add(new("length", framing.LenOffset, framing.LenWidth,
            $"Length, u{framing.LenWidth * 8} {(framing.LenWidth == 1 ? "" : framing.BigEndian ? "big-endian" : "little-endian")}".TrimEnd() +
            $" — frame = length + {framing.Overhead} bytes"));
        layout.AddRange(ClassifyHeader(frames, headerEnd, Math.Min(headerEnd + 2, frames.Min(f => f.Length) - 1), notes, onlyIfConstant: true));

        var (algo, trailer, from, matched) = FindChecksum(frames, framing.Sync.Length, headerEnd);
        string? checksum = null;
        int payloadStart = layout.Max(l => l.Offset + l.Length);
        if (algo is not null)
        {
            checksum = $"{algo.Name}, {trailer.width} byte{(trailer.width > 1 ? "s" : "")}{(trailer.width > 1 ? trailer.bigEndian ? " big-endian" : " little-endian" : "")}, computed over bytes {from}…end of payload";
            layout.Add(new("payload", payloadStart, -1, "Payload (length bytes)"));
            layout.Add(new("checksum", -trailer.width, trailer.width, checksum));
            if (matched < frames.Count) notes.Add($"{frames.Count - matched} of {frames.Count} frames failed the checksum — corrupted in transit, or the capture boundaries cut them.");
        }
        else
        {
            layout.Add(new("payload", payloadStart, -1, "Payload"));
            notes.Add($"Trailer of {framing.Overhead - headerEnd} byte(s) did not match any catalogued checksum (CRC-8/16/32, XOR, SUM). It may be a vendor-specific CRC — try reveng with the sample frames.");
        }

        double confidence = Math.Round((double)framing.Starts.Count / Math.Max(1, EstimateFrameCount(bytes, framing)) * (algo is null ? 0.6 : (double)matched / frames.Count), 2);
        var summary = $"Binary protocol: sync {Hex(framing.Sync)}, u{framing.LenWidth * 8}{(framing.LenWidth > 1 ? framing.BigEndian ? "BE" : "LE" : "")} length at offset {framing.LenOffset}" +
                      (algo is null ? ", unknown checksum" : $", {algo.Name}");
        return new AnalysisResult(true, summary, Hex(framing.Sync), framing.Starts.Count, Math.Min(1, confidence), layout, checksum, notes,
            [.. frames.Take(5).Select(Hex)]);
    }

    private static int EstimateFrameCount(byte[] bytes, Framing f)
    {
        int n = 0;
        for (int i = 0; i + f.Sync.Length <= bytes.Length; i++)
            if (bytes.AsSpan(i, f.Sync.Length).SequenceEqual(f.Sync)) n++;
        return Math.Max(n, f.Starts.Count);
    }

    private static Framing? FindFraming(byte[] bytes)
    {
        Framing? best = null;
        foreach (int syncLen in (int[])[2, 1])
        {
            // candidate sync words: most frequent byte sequences
            var counts = new Dictionary<int, int>();
            for (int i = 0; i + syncLen <= bytes.Length; i++)
            {
                int key = syncLen == 2 ? bytes[i] << 8 | bytes[i + 1] : bytes[i];
                counts[key] = counts.GetValueOrDefault(key) + 1;
            }
            foreach (var (key, count) in counts.OrderByDescending(kv => kv.Value).Take(12))
            {
                if (count < 3) break;
                byte[] sync = syncLen == 2 ? [(byte)(key >> 8), (byte)key] : [(byte)key];
                for (int lenOff = syncLen; lenOff <= syncLen + 6; lenOff++)
                    foreach (int width in (int[])[2, 1])
                        foreach (bool be in width == 1 ? [true] : (bool[])[true, false])
                            for (int overhead = lenOff + width; overhead <= lenOff + width + 8; overhead++)
                            {
                                var starts = Chain(bytes, sync, lenOff, width, be, overhead);
                                if (starts.Count >= 3 && (best is null || Score(starts, syncLen) > Score(best.Starts, best.Sync.Length)))
                                    best = new Framing(sync, lenOff, width, be, overhead, starts);
                            }
            }
            if (best is not null && best.Starts.Count >= 4) break; // a good 2-byte sync beats a 1-byte one
        }
        return best is null ? null : AlignSyncLeft(bytes, best);
    }

    /// <summary>
    /// "AA 55 01" in every frame looks equally like sync "AA 55" + version 01 or sync "55 01" with a
    /// constant byte before it. A frame can't start with a byte that belongs to the previous frame, so
    /// if the byte before every frame start is the same, the sync really starts one byte earlier.
    /// </summary>
    private static Framing AlignSyncLeft(byte[] bytes, Framing f)
    {
        for (int guard = 0; guard < 2; guard++)
        {
            var inner = f.Starts.Where(s => s > 0 && s < bytes.Length).ToList();
            if (inner.Count < 3) break;
            byte prev = bytes[inner[0] - 1];
            if (!inner.All(s => bytes[s - 1] == prev)) break;
            var shifted = f.Starts.Where(s => s > 0).Select(s => s == bytes.Length ? s : s - 1).ToList(); // the end marker stays put
            byte[] sync = [prev, f.Sync[0]];
            f = new Framing(sync, f.LenOffset + 1, f.LenWidth, f.BigEndian, f.Overhead + 1, shifted);
        }
        return f;
    }

    private static double Score(List<int> starts, int syncLen) => starts.Count + syncLen * 0.5;

    /// <summary>Follow the length field from each sync occurrence; keep the longest chain of frames that land exactly on the next sync.</summary>
    private static List<int> Chain(byte[] b, byte[] sync, int lenOff, int width, bool be, int overhead)
    {
        var best = new List<int>();
        var visited = new HashSet<int>();
        for (int i = 0; i + sync.Length <= b.Length; i++)
        {
            if (visited.Contains(i) || !b.AsSpan(i, sync.Length).SequenceEqual(sync)) continue;
            var chain = new List<int>();
            int pos = i;
            while (pos + lenOff + width <= b.Length && b.AsSpan(pos, sync.Length).SequenceEqual(sync))
            {
                int len = width == 1 ? b[pos + lenOff] : be ? BinaryPrimitives.ReadUInt16BigEndian(b.AsSpan(pos + lenOff)) : BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(pos + lenOff));
                int next = pos + overhead + len;
                chain.Add(pos);
                visited.Add(pos);
                if (next == b.Length) { chain.Add(next); break; }
                if (next > b.Length) break;
                if (next + sync.Length > b.Length || !b.AsSpan(next, sync.Length).SequenceEqual(sync)) break;
                pos = next;
            }
            if (chain.Count > best.Count) best = chain;
        }
        // the last element is the start of an incomplete frame (or the end marker): it bounds the previous frame
        return best;
    }

    private static IEnumerable<FieldGuess> ClassifyHeader(List<byte[]> frames, int from, int to, List<string> notes, bool onlyIfConstant = false)
    {
        int pos = from;
        while (pos < to)
        {
            int p = pos;
            if (!onlyIfConstant && p + 1 < to && IsCounter(frames, p, 2))
            {
                yield return new FieldGuess("sequence", p, 2, "Incrementing counter (u16 BE) — sequence number");
                notes.Add("A sequence counter means the receiver can detect lost frames.");
                pos += 2;
                continue;
            }
            if (frames.All(f => f.Length > p && f[p] == frames[0][p]))
            {
                yield return new FieldGuess("const", p, 1, $"Constant 0x{frames[0][p]:X2} — version or address");
                pos++;
                continue;
            }
            if (onlyIfConstant) yield break;
            if (IsCounter(frames, p, 1)) { yield return new FieldGuess("sequence", p, 1, "Incrementing counter (u8) — sequence number"); pos++; continue; }
            var distinct = frames.Select(f => f[p]).Distinct().Order().ToList();
            yield return new FieldGuess("type", p, 1, distinct.Count <= 8
                ? $"Few distinct values ({string.Join(", ", distinct.Select(d => $"0x{d:X2}"))}) — message type"
                : "Varies — unknown");
            pos++;
        }
    }

    private static bool IsCounter(List<byte[]> frames, int p, int width)
    {
        if (frames.Count < 3) return false;
        int ok = 0;
        for (int i = 1; i < frames.Count; i++)
        {
            int a = width == 2 ? frames[i - 1][p] << 8 | frames[i - 1][p + 1] : frames[i - 1][p];
            int b = width == 2 ? frames[i][p] << 8 | frames[i][p + 1] : frames[i][p];
            if ((b - a + (width == 2 ? 65536 : 256)) % (width == 2 ? 65536 : 256) == 1) ok++;
        }
        return ok >= (frames.Count - 1) * 0.8;
    }

    private static (ChecksumAlgorithm? algo, (int width, bool bigEndian) trailer, int from, int matched) FindChecksum(List<byte[]> frames, int syncLen, int headerEnd)
    {
        ChecksumAlgorithm? bestAlgo = null;
        (int, bool) bestTrailer = (0, true);
        int bestFrom = 0, bestMatched = 0;
        foreach (var algo in ChecksumAlgorithm.Catalog)
        {
            int w = algo.Width / 8;
            foreach (bool be in w == 1 ? [true] : (bool[])[true, false])
                foreach (int from in Enumerable.Range(0, headerEnd + 1).Where(x => x == 0 || x >= syncLen || x == headerEnd))
                {
                    int matched = 0;
                    foreach (var f in frames)
                    {
                        if (f.Length < from + w + 1) continue;
                        uint expected = w switch
                        {
                            1 => f[^1],
                            2 => be ? BinaryPrimitives.ReadUInt16BigEndian(f.AsSpan(f.Length - 2)) : BinaryPrimitives.ReadUInt16LittleEndian(f.AsSpan(f.Length - 2)),
                            _ => be ? BinaryPrimitives.ReadUInt32BigEndian(f.AsSpan(f.Length - 4)) : BinaryPrimitives.ReadUInt32LittleEndian(f.AsSpan(f.Length - 4)),
                        };
                        if (algo.Compute(f.AsSpan(from, f.Length - w - from)) == expected) matched++;
                    }
                    // prefer more matches, then stronger checks (wider), then the earliest catalogue entry
                    if (matched > bestMatched || matched == bestMatched && matched > 0 && algo.Width > (bestAlgo?.Width ?? 0))
                    {
                        (bestAlgo, bestTrailer, bestFrom, bestMatched) = (algo, (w, be), from, matched);
                    }
                }
        }
        // demand that the checksum explains most frames; one lucky 8-bit match is noise
        return bestMatched >= Math.Max(2, frames.Count * 0.6) ? (bestAlgo, bestTrailer, bestFrom, bestMatched) : (null, (0, true), 0, 0);
    }

    private static AnalysisResult? LooksLikeText(byte[] b)
    {
        int printable = b.Count(x => x is >= 0x20 and < 0x7F or 0x0D or 0x0A or 0x02 or 0x03 or 0x0B or 0x1C);
        if (printable < b.Length * 0.95) return null;
        var s = Encoding.ASCII.GetString(b);
        var notes = new List<string>();
        if (s.Contains('\x0B') && s.Contains('\x1C'))
        {
            var msgs = s.Split('\x0B', StringSplitOptions.RemoveEmptyEntries).Where(m => m.Contains('\x1C')).Select(m => m[..m.IndexOf('\x1C')]).ToList();
            int hl7 = msgs.Count(m => m.StartsWith("MSH", StringComparison.Ordinal));
            return new AnalysisResult(true, hl7 > 0 ? "HL7 v2 over MLLP: <VT> message <FS><CR>" : "MLLP-framed text: <VT> … <FS><CR>", "0B", msgs.Count, msgs.Count == 0 ? 0 : (double)hl7 / msgs.Count,
                [new("VT", 0, 1, "Start block 0x0B"), new("message", 1, -1, hl7 > 0 ? "HL7 v2 message, segments separated by CR" : "Text"), new("FS CR", -2, 2, "End block 0x1C 0x0D")],
                null, ["MLLP has no checksum: integrity is left to TCP, acknowledgement to the HL7 ACK (MSA)."], [.. msgs.Take(5).Select(m => m.Length > 120 ? m[..120] + "…" : m)]);
        }
        if (s.Contains('\x02') && s.Contains('\x03'))
        {
            var frames = s.Split('\x02', StringSplitOptions.RemoveEmptyEntries).Where(f => f.Contains('\x03')).ToList();
            int lrcOk = frames.Count(f =>
            {
                int etx = f.IndexOf('\x03');
                if (f.Length < etx + 3) return false;
                return byte.TryParse(f.AsSpan(etx + 1, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var l) &&
                       l == Ipx.Lrc(Encoding.ASCII.GetBytes(f[..etx]));
            });
            var cs = lrcOk >= frames.Count * 0.6 ? "XOR LRC over body + ETX, as 2 hex characters" : null;
            return new AnalysisResult(true, "Text protocol framed with STX (0x02) … ETX (0x03)" + (cs is null ? "" : ", LRC checksum"), "02", frames.Count,
                frames.Count == 0 ? 0 : cs is null ? 0.6 : (double)lrcOk / frames.Count,
                [new("STX", 0, 1, "Start of text"), new("body", 1, -1, $"ASCII body, fields separated by '{MostCommon(frames, "|;,")}'"), new("ETX", -3, 1, "End of text"), new("checksum", -2, 2, cs ?? "2 trailing characters — unknown")],
                cs, ["Typical of serial (RS-232/RS-485) medical devices and serial-to-Ethernet converters."], [.. frames.Take(5).Select(f => Hex(Encoding.ASCII.GetBytes("\x02" + f)))]);
        }
        var lines = s.Split(["\r\n", "\n", "\r"], StringSplitOptions.RemoveEmptyEntries);
        var nmea = lines.Where(l => l.StartsWith('$') && l.Length > 4 && l[^3] == '*').ToList();
        if (nmea.Count >= 2)
        {
            int ok = nmea.Count(l => byte.TryParse(l.AsSpan(l.Length - 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var c) && c == VntMessage.Checksum(l[1..^3]));
            return new AnalysisResult(true, "NMEA-0183-style sentences: $…*HH with XOR checksum", "24", nmea.Count, (double)ok / nmea.Count,
                [new("start", 0, 1, "'$'"), new("body", 1, -1, "Comma-separated fields"), new("checksum", -2, 2, "XOR of bytes between '$' and '*', hex")],
                "XOR-8 between '$' and '*'", [], [.. nmea.Take(5)]);
        }
        notes.Add("Mostly printable ASCII but no STX/ETX or $…* framing; probably line-oriented (CR/LF).");
        return new AnalysisResult(true, "Line-oriented text protocol", null, lines.Length, 0.4, [new("line", 0, -1, "Text line terminated by CR/LF")], null, notes, [.. lines.Take(5)]);
    }

    private static char MostCommon(List<string> frames, string candidates) =>
        candidates.OrderByDescending(c => frames.Sum(f => f.Count(x => x == c))).First();

    private static AnalysisResult Fail(string why, IReadOnlyList<string>? Notes = null) =>
        new(false, why, null, 0, 0, [], null, Notes ?? [], []);

    public static string Hex(byte[] b) => string.Join(' ', b.Select(x => x.ToString("X2", CultureInfo.InvariantCulture)));
}

/// <summary>
/// Generates a capture from a fictional "mystery" device with an undocumented protocol, as a
/// puzzle for the analyzer: sync 0x7E 0xA5, device address, u8 command, u16 little-endian length,
/// payload, CRC-16/MODBUS little-endian over everything after the sync.
/// </summary>
public static class MysteryDevice
{
    public static byte[] Capture(int frames = 12, int seed = 7, bool startMidFrame = true)
    {
        var rng = new Random(seed);
        var crc = ChecksumAlgorithm.Catalog.First(a => a.Name == "CRC-16/MODBUS");
        using var ms = new MemoryStream();
        if (startMidFrame) ms.Write([0x13, 0x88, 0x27, 0x10, 0x5A]); // capture started in the middle of a frame
        for (int i = 0; i < frames; i++)
        {
            byte cmd = (byte)(i % 3 == 0 ? 0x21 : 0x31);
            var payload = new byte[cmd == 0x21 ? 6 : 10 + rng.Next(0, 6)];
            rng.NextBytes(payload);
            var body = new List<byte> { 0x05, cmd, (byte)payload.Length, (byte)(payload.Length >> 8) };
            body.AddRange(payload);
            uint c = crc.Compute(body.ToArray());
            ms.Write([0x7E, 0xA5]);
            ms.Write(body.ToArray());
            ms.Write([(byte)c, (byte)(c >> 8)]);
        }
        return ms.ToArray();
    }
}
