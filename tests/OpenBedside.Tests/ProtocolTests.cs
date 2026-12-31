using System.Text;
using OpenBedside.Protocol;
using OpenBedside.Simulation;

namespace OpenBedside.Tests;

public class ProtocolTests
{
    private static byte[] VitalsFrame(ushort seq = 1, double hr = 72) =>
        FrameEncoder.Encode(MessageType.Vitals, seq, new VitalsMessage(
            DateTimeOffset.FromUnixTimeMilliseconds(1_800_000_000_000),
            [new(VitalParameter.HeartRate, hr), new(VitalParameter.Temperature, 37.4)]).ToPayload());

    [Fact]
    public void Crc16_matches_the_CCITT_FALSE_check_value()
    {
        Assert.Equal(0x29B1, Crc16.Compute(Encoding.ASCII.GetBytes("123456789")));
    }

    [Fact]
    public void Frame_round_trips()
    {
        var frames = new FrameDecoder().Feed(VitalsFrame(seq: 42));
        var f = Assert.Single(frames);
        Assert.Equal(MessageType.Vitals, f.Type);
        Assert.Equal(42, f.Sequence);
        var v = VitalsMessage.Parse(f.Payload);
        Assert.Equal(72, v.Readings[0].Value);
        Assert.Equal(37.4, v.Readings[1].Value, 2);
        Assert.Equal(1_800_000_000_000, v.Timestamp.ToUnixTimeMilliseconds());
    }

    [Fact]
    public void Decoder_handles_frames_split_byte_by_byte()
    {
        var stream = VitalsFrame(1).Concat(VitalsFrame(2)).ToArray();
        var decoder = new FrameDecoder();
        var got = new List<Frame>();
        foreach (var b in stream) got.AddRange(decoder.Feed([b]));
        Assert.Equal([1, 2], got.Select(f => (int)f.Sequence));
        Assert.Equal(0, decoder.DiscardedBytes);
    }

    [Fact]
    public void Decoder_resyncs_after_line_noise()
    {
        byte[] junk = [0x00, 0xAA, 0x13, 0x55, 0xAA, 0xAA, 0xFF];
        var stream = junk.Concat(VitalsFrame(1)).Concat(junk).Concat(VitalsFrame(2)).ToArray();
        var decoder = new FrameDecoder();
        var frames = decoder.Feed(stream);
        Assert.Equal([1, 2], frames.Select(f => (int)f.Sequence));
        Assert.Equal(junk.Length * 2, decoder.DiscardedBytes);
    }

    [Fact]
    public void Decoder_drops_a_corrupted_frame_and_recovers_on_the_next()
    {
        var bad = VitalsFrame(1);
        bad[12] ^= 0x10; // flip a payload bit
        var decoder = new FrameDecoder();
        var frames = decoder.Feed(bad.Concat(VitalsFrame(2)).ToArray());
        Assert.Equal(2, Assert.Single(frames).Sequence);
        Assert.Equal(1, decoder.CrcErrors);
    }

    [Fact]
    public void Decoder_rejects_false_sync_with_absurd_length()
    {
        byte[] fake = [Bsp.Sync1, Bsp.Sync2, Bsp.Version, (byte)MessageType.Vitals, 0, 1, 0xFF, 0xFF]; // length 65535
        var frames = new FrameDecoder().Feed(fake.Concat(VitalsFrame(7)).ToArray());
        Assert.Equal(7, Assert.Single(frames).Sequence);
    }

    [Fact]
    public void Decoder_keeps_a_trailing_half_sync_byte()
    {
        var frame = VitalsFrame(9);
        var decoder = new FrameDecoder();
        Assert.Empty(decoder.Feed([0x01, 0x02, frame[0]]));       // ends with 0xAA
        Assert.Single(decoder.Feed(frame.AsSpan(1)));               // rest of the frame
    }

    [Fact]
    public void Hello_and_waveform_payloads_round_trip()
    {
        var hello = new HelloMessage("MON-1", "Model Ö", "ICU-01");
        Assert.Equal(hello, HelloMessage.Parse(hello.ToPayload()));

        var wave = new WaveformMessage(WaveChannel.EcgII, 250, [0, 1100, -250, short.MaxValue, short.MinValue]);
        var back = WaveformMessage.Parse(wave.ToPayload());
        Assert.Equal(wave.Samples, back.Samples);
        Assert.Equal(250, back.SampleRate);
    }

    [Fact]
    public void Malformed_payloads_throw_FormatException()
    {
        Assert.Throws<FormatException>(() => VitalsMessage.Parse(new byte[] { 0, 0, 0, 0, 0, 0, 0, 0, 5 }));
        Assert.Throws<FormatException>(() => HelloMessage.Parse(new byte[] { 10, 65 }));
        Assert.Throws<FormatException>(() => WaveformMessage.Parse(new byte[] { 1, 0, 250, 0, 3, 0 }));
    }

    [Fact]
    public void Sepsis_scenario_deteriorates_and_stable_does_not()
    {
        var sepsis = new PatientModel(Scenario.Sepsis, seed: 1, cycleSeconds: 100);
        var stable = new PatientModel(Scenario.Stable, seed: 1, cycleSeconds: 100);
        double hr0 = sepsis.HeartRate, temp0 = sepsis.Temperature;
        for (int i = 0; i < 75; i++) { sepsis.Step(1); stable.Step(1); }
        Assert.True(sepsis.HeartRate > hr0 + 25, $"HR {hr0:F0} -> {sepsis.HeartRate:F0}");
        Assert.True(sepsis.Temperature > temp0 + 1.2);
        Assert.InRange(stable.HeartRate, 55, 95);
    }

    [Fact]
    public void Ecg_beats_at_the_requested_rate()
    {
        var ecg = new EcgSynth(250, seed: 3);
        var samples = ecg.Next(250 * 30, heartRate: 90); // 30 s
        int peaks = 0;
        for (int i = 1; i < samples.Length - 1; i++)
            if (samples[i] > 700 && samples[i] >= samples[i - 1] && samples[i] > samples[i + 1]) peaks++;
        Assert.InRange(peaks, 43, 47); // 90 bpm * 0.5 min = 45 R waves
    }
}
