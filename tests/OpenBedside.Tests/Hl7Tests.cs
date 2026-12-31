using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Text;
using OpenBedside.Clinical;
using OpenBedside.Hl7;
using OpenBedside.Protocol;

namespace OpenBedside.Tests;

public class Hl7Tests
{
    private static readonly Patient Patient = new("MRN42", "O^Brien|Jr", "Ayşe", "19800214", "F", "V77");
    private static readonly VitalReading[] Readings =
    [
        new(VitalParameter.HeartRate, 118),
        new(VitalParameter.SpO2, 91),
        new(VitalParameter.Temperature, 38.6),
        new(VitalParameter.SupplementalO2, 1),
    ];
    private static readonly DateTimeOffset At = new(2026, 12, 29, 12, 0, 5, TimeSpan.FromHours(3));

    private static IEnumerable<ObxItem> Obx(News2Result? n) =>
        ObxItem.FromVitals(Readings, "MON-ICU-01").Concat(n is null ? [] : [ObxItem.FromNews2(n)]);

    private static string[][] Segments(string msg) => msg.Split('\r').Select(s => s.Split('|')).ToArray();

    [Fact]
    public void Builds_a_well_formed_ORU_R01()
    {
        var news2 = News2.Calculate(new News2Input(26, 91, true, 95, 118, true, 38.6));
        var segs = Segments(OruBuilder.Build(Patient, "ICU-01", At, Obx(news2), "CTRL1"));

        Assert.Equal(["MSH", "PID", "PV1", "OBR", "OBX", "OBX", "OBX", "OBX"], segs.Select(s => s[0]));
        var msh = segs[0];
        Assert.Equal("^~\\&", msh[1]);
        Assert.Equal("ORU^R01^ORU_R01", msh[8]);   // MSH-9 (MSH-1 is the separator itself)
        Assert.Equal("CTRL1", msh[9]);
        Assert.Equal("2.6", msh[11]);

        var hr = segs[4];
        Assert.Equal("147842^MDC_ECG_HEART_RATE^MDC", hr[3]);
        Assert.Equal("118", hr[5]);
        Assert.Equal("/min^bpm^UCUM", hr[6]);
        Assert.Equal("F", hr[11]);
        Assert.Equal("20261229120005+0300", hr[14]);
        Assert.Equal("MON-ICU-01", hr[18]);

        Assert.Equal("38.6", segs[6][5]);                         // temperature keeps one decimal
        Assert.Equal(news2.Total.ToString(), segs[7][5]);        // NEWS2 as the last OBX
        Assert.StartsWith("NEWS2^", segs[7][3]);
    }

    [Fact]
    public void Escapes_delimiters_in_patient_data()
    {
        var pid = Segments(OruBuilder.Build(Patient, "ICU-01", At, Obx(null), "C"))[1];
        Assert.Equal("O\\S\\Brien\\F\\Jr^Ayşe", pid[5]);
    }

    [Fact]
    public void Skips_flags_that_have_no_device_code()
    {
        var msg = OruBuilder.Build(Patient, "ICU-01", At, Obx(null), "C");
        Assert.Equal(3, msg.Split('\r').Count(s => s.StartsWith("OBX")));
    }

    [Theory]
    [InlineData(3, 0, "20261229120005+0300")]
    [InlineData(-5, -30, "20261229120005-0530")]
    [InlineData(0, 0, "20261229120005+0000")]
    public void Timestamps_carry_the_utc_offset(int h, int m, string expected) =>
        Assert.Equal(expected, OruBuilder.Timestamp(new DateTimeOffset(2026, 12, 29, 12, 0, 5, new TimeSpan(h, m, 0))));

    [Fact]
    public void Hl7lens_link_inflates_back_to_the_message()
    {
        var msg = OruBuilder.Build(Patient, "ICU-01", At, Obx(null), "C");
        var link = Hl7Lens.Link(msg, "https://example.org/");
        Assert.StartsWith("https://example.org/#m=", link);

        var b64 = link.Split("#m=")[1].Replace('-', '+').Replace('_', '/');
        b64 = b64.PadRight(b64.Length + (4 - b64.Length % 4) % 4, '=');
        using var inflate = new DeflateStream(new MemoryStream(Convert.FromBase64String(b64)), CompressionMode.Decompress);
        Assert.Equal(msg.Replace('\r', '\n'), new StreamReader(inflate, Encoding.UTF8).ReadToEnd());
    }

    [Fact]
    public async Task Mllp_client_frames_the_message_and_returns_the_ack()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        string? received = null;

        var server = Task.Run(async () =>
        {
            using var c = await listener.AcceptTcpClientAsync();
            var s = c.GetStream();
            var buf = new byte[8192];
            int n = await s.ReadAsync(buf);
            Assert.Equal(MllpClient.StartBlock, buf[0]);
            Assert.Equal(MllpClient.EndBlock, buf[n - 2]);
            Assert.Equal(MllpClient.CarriageReturn, buf[n - 1]);
            received = Encoding.UTF8.GetString(buf, 1, n - 3);
            await s.WriteAsync(MllpClient.Frame("MSH|^~\\&|EMR|||||||ACK|1|P|2.6\rMSA|AA|CTRL9"));
        });

        var ack = await MllpClient.SendAsync("127.0.0.1", port, "MSH|^~\\&|X\rPID|1", TimeSpan.FromSeconds(5), CancellationToken.None);
        await server;
        listener.Stop();

        Assert.Equal("MSH|^~\\&|X\rPID|1", received);
        Assert.Contains("MSA|AA|CTRL9", ack);
    }

    [Fact]
    public void ORU_carries_demographics_and_bed_location()
    {
        var segs = Segments(OruBuilder.Build(Patient, "ICU-01", At, Obx(null), "C"));
        Assert.Equal("MRN42^^^HIS^MR", segs[1][3]);
        Assert.Equal("19800214", segs[1][7]);
        Assert.Equal("F", segs[1][8]);
        Assert.Equal("ICU^^01", segs[2][3]);
        Assert.Equal("V77", segs[2][19]);
    }

    [Fact]
    public void Parser_reads_fields_components_and_unescapes()
    {
        var m = Hl7Message.Parse(OruBuilder.Build(Patient, "ICU-01", At, Obx(null), "CTRL7"));
        Assert.Equal("ORU^R01", m.MessageType);
        Assert.Equal("CTRL7", m.ControlId);
        Assert.Equal("|", m.Get("MSH", 1));
        Assert.Equal("^~\\&", m.Get("MSH", 2));
        Assert.Equal("O^Brien|Jr", m.Get("PID", 5, 1));
        Assert.Equal("Ayşe", m.Get("PID", 5, 2));
        Assert.Equal("91", m.Get("OBX", 5, occurrence: 1));
        Assert.Equal("", m.Get("ZZZ", 1));
        Assert.Throws<FormatException>(() => Hl7Message.Parse("PID|1"));
    }

    [Theory]
    [InlineData("A01")]
    [InlineData("A03")]
    [InlineData("A08")]
    public void ADT_round_trips_through_the_parser(string trigger)
    {
        var m = Hl7Message.Parse(AdtBuilder.Build(trigger, Patient, "ICU-04", "H1"));
        Assert.Equal($"ADT^{trigger}", m.MessageType);
        Assert.Equal(trigger, m.Get("EVN", 1));
        Assert.Equal("MRN42", m.Get("PID", 3));
        Assert.Equal("ICU", m.Get("PV1", 3, 1));
        Assert.Equal("04", m.Get("PV1", 3, 3));
        Assert.Equal("V77", m.Get("PV1", 19));
    }

    [Fact]
    public void ACK_swaps_sender_and_receiver_and_echoes_the_control_id()
    {
        var original = Hl7Message.Parse(AdtBuilder.Build("A01", Patient, "ICU-04", "H123"));
        var ack = Hl7Message.Parse(AckBuilder.Build(original, "AE", "PV1-3 missing", "ACK1"));
        Assert.Equal("ACK^A01", ack.MessageType);
        Assert.Equal("OPENBEDSIDE", ack.Get("MSH", 3));
        Assert.Equal("HIS", ack.Get("MSH", 5));
        Assert.Equal("AE", ack.Get("MSA", 1));
        Assert.Equal("H123", ack.Get("MSA", 2));
        Assert.Equal("PV1-3 missing", ack.Get("MSA", 3));
        Assert.True(ack.Has("ERR"));
    }

    [Fact]
    public void Alarm_message_is_ORU_R40_with_priority_and_phase()
    {
        var m = Hl7Message.Parse(AlarmMessageBuilder.Build(Patient, "ICU-02", "VNT-ICU-02", "AL1", "VENT_DISC", "Circuit disconnect", "High", true, At, "C9"));
        Assert.Equal("ORU^R40", m.MessageType);
        Assert.Equal("PH", m.Get("OBX", 8));
        Assert.Equal("start", m.Get("OBX", 5, occurrence: 1));
        Assert.Equal("VNT-ICU-02", m.Get("OBX", 18));
    }

    [Fact]
    public void Mllp_reader_reassembles_split_and_batched_messages()
    {
        var a = Mllp.Frame("MSH|^~\\&|A");
        var b = Mllp.Frame("MSH|^~\\&|B");
        var stream = a.Concat(b).ToArray();
        var r = new MllpReader();
        var got = new List<string>();
        foreach (var chunk in stream.Chunk(3)) got.AddRange(r.Feed(chunk));
        Assert.Equal(["MSH|^~\\&|A", "MSH|^~\\&|B"], got);
    }
}
