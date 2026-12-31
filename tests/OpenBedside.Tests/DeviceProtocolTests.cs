using System.Text;
using OpenBedside.Protocol;

namespace OpenBedside.Tests;

public class DeviceProtocolTests
{
    // ---------- VNT (ventilator, UDP) ----------

    [Fact]
    public void Vnt_round_trips_and_checksums_like_NMEA()
    {
        var m = new VntMessage("VNT-1", 42, "STAT", new Dictionary<string, string> { ["peep"] = "8", ["ppeak"] = "24.5", ["mode"] = "VC-AC" });
        var text = m.Encode();
        Assert.StartsWith("$VNT,VNT-1,42,STAT,", text);
        Assert.EndsWith("\r\n", text);
        var body = text[1..text.LastIndexOf('*')];
        Assert.Equal($"{VntMessage.Checksum(body):X2}", text[(text.LastIndexOf('*') + 1)..].TrimEnd());

        var back = VntMessage.Parse(text);
        Assert.Equal(42u, back.Sequence);
        Assert.Equal(24.5, back.GetDouble("ppeak"));
        Assert.Equal("VC-AC", back.Get("mode"));
    }

    [Fact]
    public void Vnt_known_checksum() =>
        // XOR of "VNT,A,1,ID," computed by hand
        Assert.Equal((byte)"VNT,A,1,ID,".Aggregate(0, (a, c) => a ^ c), VntMessage.Checksum("VNT,A,1,ID,"));

    [Theory]
    [InlineData("$VNT,V,1,STAT,peep=8*00\r\n")]   // wrong checksum
    [InlineData("$VNT,V,1,STAT,peep=8\r\n")]      // no checksum
    [InlineData("$GPGGA,1,2*00")]                  // not ours
    [InlineData("$VNT,V,x,STAT,*00")]              // bad sequence (and checksum)
    public void Vnt_rejects_bad_sentences(string s) => Assert.Throws<FormatException>(() => VntMessage.Parse(s));

    [Fact]
    public void Vnt_samples_pack_with_one_decimal()
    {
        var packed = VntMessage.PackSamples([5.0, 12.34, -40.06]);
        Assert.Equal("50:123:-401", packed);
        Assert.Equal([5.0, 12.3, -40.1], VntMessage.UnpackSamples(packed));
    }

    // ---------- IPX (infusion pump, serial) ----------

    private static IpxMessage Status(int seq) => new("2", seq, 'S', [new("drug", "Propofol"), new("rate", "14.0"), new("st", "RUNNING")]);

    [Fact]
    public void Ipx_frame_is_stx_body_etx_lrc()
    {
        var f = Ipx.Encode(Status(7));
        Assert.Equal(Ipx.Stx, f[0]);
        Assert.Equal(Ipx.Etx, f[^3]);
        var body = f[1..^3];
        Assert.Equal("2|7|S|drug=Propofol|rate=14.0|st=RUNNING", Encoding.ASCII.GetString(body));
        Assert.Equal(Ipx.Lrc(body).ToString("X2"), Encoding.ASCII.GetString(f[^2..]));
    }

    [Fact]
    public void Ipx_decoder_handles_noise_split_reads_and_bad_lrc()
    {
        var good1 = Ipx.Encode(Status(1));
        var bad = Ipx.Encode(Status(2));
        bad[5] ^= 0x01; // corrupt body → LRC mismatch
        var good3 = Ipx.Encode(Status(3));
        byte[] stream = [0xFF, 0x00, .. good1, 0x7A, .. bad, .. good3];

        var d = new IpxDecoder();
        var got = new List<IpxMessage>();
        foreach (var b in stream) got.AddRange(d.Feed([b])); // byte by byte, like a slow UART

        Assert.Equal([1, 3], got.Select(m => m.Sequence));
        Assert.Equal("Propofol", got[0].Get("drug"));
        Assert.Equal(14.0, got[1].GetDouble("rate"));
        Assert.Equal(1, d.LrcErrors);
        Assert.True(d.DiscardedBytes >= 3);
    }

    [Fact]
    public void Ipx_truncated_frame_is_dropped_at_the_next_stx()
    {
        var full = Ipx.Encode(Status(9));
        byte[] stream = [.. full[..6], .. full];
        var got = new IpxDecoder().Feed(stream);
        Assert.Single(got);
        Assert.Equal(9, got[0].Sequence);
    }

    [Fact]
    public void Ipx_refuses_delimiters_in_values() =>
        Assert.Throws<ArgumentException>(() => new IpxMessage("1", 1, 'S', [new("drug", "A|B")]).Body());

    // ---------- protocol analyzer ----------

    [Fact]
    public void Checksum_catalogue_matches_published_check_values()
    {
        // reveng.sourceforge.io check values for the ASCII string "123456789"
        var data = Encoding.ASCII.GetBytes("123456789");
        uint Check(string name) => ChecksumAlgorithm.Catalog.Single(a => a.Name == name).Compute(data);
        Assert.Equal(0x29B1u, Check("CRC-16/CCITT-FALSE"));
        Assert.Equal(0x31C3u, Check("CRC-16/XMODEM"));
        Assert.Equal(0x2189u, Check("CRC-16/KERMIT"));
        Assert.Equal(0x906Eu, Check("CRC-16/X-25"));
        Assert.Equal(0x4B37u, Check("CRC-16/MODBUS"));
        Assert.Equal(0xBB3Du, Check("CRC-16/ARC"));
        Assert.Equal(0xB4C8u, Check("CRC-16/USB"));
        Assert.Equal(0xEA82u, Check("CRC-16/DNP"));
        Assert.Equal(0xF4u, Check("CRC-8/SMBUS"));
        Assert.Equal(0xA1u, Check("CRC-8/MAXIM-DOW"));
        Assert.Equal(0xCBF43926u, Check("CRC-32/ISO-HDLC"));
        Assert.Equal(Crc16.Compute(data), (ushort)Check("CRC-16/CCITT-FALSE")); // same as BSP's own CRC
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void Analyzer_cracks_the_mystery_device(int seed)
    {
        var r = ProtocolAnalyzer.Analyze(MysteryDevice.Capture(12, seed));
        Assert.True(r.Success, r.Summary);
        Assert.Equal("7E A5", r.SyncHex);
        Assert.Contains("CRC-16/MODBUS", r.Checksum);
        Assert.Contains("little-endian", r.Checksum);
        var len = r.Layout.Single(f => f.Name == "length");
        Assert.Equal(4, len.Offset);
        Assert.Equal(2, len.Length);
        Assert.Contains(r.Layout, f => f.Name == "type" && f.Offset == 3);
        Assert.True(r.FramesFound >= 11);
    }

    [Fact]
    public void Analyzer_recovers_BSP_from_a_noisy_stream()
    {
        var ms = new MemoryStream();
        var rng = new Random(5);
        for (ushort i = 0; i < 40; i++)
        {
            var payload = new byte[10 + rng.Next(30)];
            rng.NextBytes(payload);
            ms.Write(FrameEncoder.Encode(i % 3 == 0 ? MessageType.Vitals : MessageType.Waveform, (ushort)(1000 + i), payload));
            if (i == 17) ms.Write([0x13, 0x37, 0x00]); // a burst of line noise
        }
        var r = ProtocolAnalyzer.Analyze(ms.ToArray());
        Assert.Equal("AA 55", r.SyncHex);
        Assert.Contains("CRC-16/CCITT-FALSE", r.Checksum);
        Assert.Contains("big-endian", r.Checksum);
        Assert.Contains(r.Layout, f => f.Name == "sequence" && f.Offset == 4 && f.Length == 2);
        Assert.Contains(r.Layout, f => f.Name == "length" && f.Offset == 6);
    }

    [Fact]
    public void Analyzer_recognises_text_protocols()
    {
        var ipx = Enumerable.Range(1, 6).SelectMany(i => Ipx.Encode(Status(i))).ToArray();
        Assert.Contains("STX", ProtocolAnalyzer.Analyze(ipx).Summary);
        Assert.Contains("LRC", ProtocolAnalyzer.Analyze(ipx).Checksum);

        var vnt = Encoding.ASCII.GetBytes(string.Concat(Enumerable.Range(1, 5).Select(i =>
            new VntMessage("V", (uint)i, "STAT", new Dictionary<string, string> { ["peep"] = "8" }).Encode())));
        Assert.Contains("NMEA", ProtocolAnalyzer.Analyze(vnt).Summary);

        var mllp = Enumerable.Range(1, 3).SelectMany(i => OpenBedside.Hl7.Mllp.Frame($"MSH|^~\\&|A|B|||||ADT^A01|{i}|P|2.5\rPID|1")).ToArray();
        Assert.Contains("MLLP", ProtocolAnalyzer.Analyze(mllp).Summary);
    }

    [Fact]
    public void Analyzer_says_so_when_it_finds_nothing()
    {
        var noise = new byte[400];
        new Random(1).NextBytes(noise);
        Assert.False(ProtocolAnalyzer.Analyze(noise).Success);
        Assert.False(ProtocolAnalyzer.Analyze([1, 2, 3]).Success);
    }

    [Fact]
    public void Hex_parser_tolerates_hexdump_formatting()
    {
        Assert.Equal(new byte[] { 0xAA, 0x55, 0x01 }, ProtocolAnalyzer.ParseHex("00000000  AA 55\n0x01"));
        Assert.Equal(new byte[] { 0xDE, 0xAD }, ProtocolAnalyzer.ParseHex("de:ad"));
    }
}
