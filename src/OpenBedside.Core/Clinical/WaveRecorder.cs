namespace OpenBedside.Clinical;

/// <summary>A contiguous stretch of one waveform channel.</summary>
public sealed record WaveSegment(int Channel, int SampleRate, DateTimeOffset Start, short[] Samples)
{
    public DateTimeOffset End => Start + TimeSpan.FromSeconds((double)Samples.Length / SampleRate);
}

/// <summary>
/// "Full disclosure" ring buffer: keeps the last <c>seconds</c> of every waveform channel of one bed so
/// that, when an alarm fires, the gateway can cut the strip <i>around</i> the event — including the
/// seconds before it, which is what a clinician needs to judge whether the alarm was real.
/// Thread-safe; samples are timestamped on arrival and laid end-to-end per channel.
/// </summary>
public sealed class WaveRecorder(double seconds = 60)
{
    private sealed class Channel
    {
        public int Rate;
        public DateTimeOffset Start;             // time of Buffer[0]
        public readonly List<short> Buffer = [];
    }

    private readonly object _gate = new();
    private readonly Dictionary<int, Channel> _channels = [];

    public void Append(int channel, int sampleRate, ReadOnlySpan<short> samples, DateTimeOffset receivedAt)
    {
        if (sampleRate <= 0 || samples.IsEmpty) return;
        lock (_gate)
        {
            if (!_channels.TryGetValue(channel, out var ch) || ch.Rate != sampleRate)
                _channels[channel] = ch = new Channel { Rate = sampleRate };

            var chunkStart = receivedAt - TimeSpan.FromSeconds((double)samples.Length / sampleRate);
            var bufferEnd = ch.Start + TimeSpan.FromSeconds((double)ch.Buffer.Count / sampleRate);
            // A gap of more than half a second (device restart, lost frames) starts a fresh stretch;
            // otherwise samples are laid end-to-end, absorbing network jitter.
            if (ch.Buffer.Count == 0 || Math.Abs((chunkStart - bufferEnd).TotalSeconds) > 0.5)
            {
                ch.Buffer.Clear();
                ch.Start = chunkStart;
            }
            ch.Buffer.AddRange(samples);

            int max = (int)(seconds * sampleRate);
            if (ch.Buffer.Count > max)
            {
                int drop = ch.Buffer.Count - max;
                ch.Buffer.RemoveRange(0, drop);
                ch.Start += TimeSpan.FromSeconds((double)drop / sampleRate);
            }
        }
    }

    /// <summary>The samples of <paramref name="channel"/> between <paramref name="from"/> and <paramref name="to"/>, clipped to what is buffered.</summary>
    public WaveSegment? Cut(int channel, DateTimeOffset from, DateTimeOffset to)
    {
        lock (_gate)
        {
            if (!_channels.TryGetValue(channel, out var ch) || ch.Buffer.Count == 0 || to <= from) return null;
            int i0 = (int)Math.Floor((from - ch.Start).TotalSeconds * ch.Rate);
            int i1 = (int)Math.Ceiling((to - ch.Start).TotalSeconds * ch.Rate);
            i0 = Math.Clamp(i0, 0, ch.Buffer.Count);
            i1 = Math.Clamp(i1, 0, ch.Buffer.Count);
            if (i1 <= i0) return null;
            return new WaveSegment(channel, ch.Rate, ch.Start + TimeSpan.FromSeconds((double)i0 / ch.Rate), [.. ch.Buffer.GetRange(i0, i1 - i0)]);
        }
    }

    public TimeSpan Buffered(int channel)
    {
        lock (_gate) return _channels.TryGetValue(channel, out var ch) ? TimeSpan.FromSeconds((double)ch.Buffer.Count / ch.Rate) : TimeSpan.Zero;
    }

    public void Clear() { lock (_gate) _channels.Clear(); }
}
