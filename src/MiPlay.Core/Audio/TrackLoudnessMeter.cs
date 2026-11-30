namespace MiPlay.Core.Audio;

/// <summary>
/// 48 kHz BS.1770 K-weighting and gated integrated loudness. Measures source PCM before gain/upmix.
/// Uses the coefficients and 400 ms / 75% overlap gates in ITU-R BS.1770-5, Annex 1:
/// https://www.itu.int/dms_pubrec/itu-r/rec/bs/R-REC-BS.1770-5-202311-I!!PDF-E.pdf
/// Peak is a sample peak, not an oversampled true-peak measurement.
/// </summary>
public sealed class TrackLoudnessMeter
{
    private const int HopFrames = TheaterAudioBlock.SampleRate / 10;
    private const int MaximumWindows = 72_000;
    private static readonly double AbsoluteGate = Math.Pow(10, (-70 + .691) / 10);
    private readonly TheaterChannel[] channels;
    private readonly ChannelFilter[] filters;
    private readonly double[] weights;
    private readonly double[] hops = new double[4];
    private readonly List<double> windows = [];
    private int framesInHop, hopIndex, completedHops;
    private double hopEnergy, peak;

    public TrackLoudnessMeter(IReadOnlyList<TheaterChannel> channels)
    {
        if (channels.Count is < 1 or > 9 || channels.Distinct().Count() != channels.Count)
            throw new ArgumentException("The loudness meter requires distinct known source channels.", nameof(channels));
        this.channels = channels.ToArray();
        filters = channels.Select(_ => new ChannelFilter()).ToArray();
        weights = channels.Select(channel => channel switch
        {
            TheaterChannel.LowFrequency => 0d,
            TheaterChannel.BackLeft or TheaterChannel.BackRight or TheaterChannel.SideLeft or
                TheaterChannel.SideRight or TheaterChannel.BackCenter => 1.41d,
            _ => 1d,
        }).ToArray();
    }

    public long Frames { get; private set; }
    public double SamplePeak => peak;
    public bool HasInvalidSamples { get; private set; }
    public bool CapacityExceeded { get; private set; }
    public double Seconds => Frames / (double)TheaterAudioBlock.SampleRate;

    public void Add(TheaterAudioBlock block)
    {
        if (!channels.SequenceEqual(block.Channels) || block.InterleavedSamples.Length % channels.Length != 0)
            throw new ArgumentException("The source layout must remain constant within a measurement.", nameof(block));
        var samples = block.InterleavedSamples;
        for (var frame = 0; frame < block.FrameCount; frame++)
        {
            double energy = 0;
            for (var channel = 0; channel < channels.Length; channel++)
            {
                var sample = samples[frame * channels.Length + channel];
                if (!float.IsFinite(sample)) { HasInvalidSamples = true; sample = 0; }
                peak = Math.Max(peak, Math.Abs((double)sample));
                if (weights[channel] == 0) continue;
                var weighted = filters[channel].Process(sample);
                energy += weights[channel] * weighted * weighted;
            }
            hopEnergy += energy;
            Frames++;
            if (++framesInHop < HopFrames) continue;
            hops[hopIndex] = hopEnergy / HopFrames;
            hopIndex = (hopIndex + 1) % hops.Length;
            framesInHop = 0;
            hopEnergy = 0;
            if (++completedHops < 4) continue;
            if (windows.Count < MaximumWindows) windows.Add((hops[0] + hops[1] + hops[2] + hops[3]) / 4);
            else CapacityExceeded = true;
        }
    }

    public double? IntegratedLufs
    {
        get
        {
            double absoluteSum = 0;
            var absoluteCount = 0;
            foreach (var power in windows)
                if (power > AbsoluteGate) { absoluteSum += power; absoluteCount++; }
            if (absoluteCount == 0) return null;
            var threshold = Math.Max(AbsoluteGate, absoluteSum / absoluteCount / 10);
            double relativeSum = 0;
            var relativeCount = 0;
            foreach (var power in windows)
                if (power > threshold) { relativeSum += power; relativeCount++; }
            return relativeCount == 0 ? null : -.691 + 10 * Math.Log10(relativeSum / relativeCount);
        }
    }

    private sealed class ChannelFilter
    {
        private double shelf1, shelf2, highpass1, highpass2;
        public double Process(double sample)
        {
            var shelf = 1.53512485958697 * sample + shelf1;
            shelf1 = -2.69169618940638 * sample + 1.69065929318241 * shelf + shelf2;
            shelf2 = 1.19839281085285 * sample - .73248077421585 * shelf;
            var result = shelf + highpass1;
            highpass1 = -2 * shelf + 1.99004745483398 * result + highpass2;
            highpass2 = shelf - .99007225036621 * result;
            return result;
        }
    }
}
