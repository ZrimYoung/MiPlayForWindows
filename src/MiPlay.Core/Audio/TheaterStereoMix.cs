namespace MiPlay.Core.Audio;

/// <summary>Selects the theater channels sent to each output side. An empty side is silent.</summary>
public sealed record TheaterStereoMix(IReadOnlyList<TheaterChannel> Left, IReadOnlyList<TheaterChannel> Right,
    bool IsDownmix = false, int DownmixSide = 0)
{
    public static TheaterStereoMix DefaultStereo { get; } = new(
        [TheaterChannel.FrontLeft, TheaterChannel.FrontCenter, TheaterChannel.LowFrequency,
            TheaterChannel.BackLeft, TheaterChannel.SideLeft, TheaterChannel.BackCenter],
        [TheaterChannel.FrontRight, TheaterChannel.FrontCenter, TheaterChannel.LowFrequency,
            TheaterChannel.BackRight, TheaterChannel.SideRight, TheaterChannel.BackCenter], true);
}

/// <summary>Mixes one input frame using channel indices resolved for its layout.</summary>
public sealed class TheaterStereoMixer
{
    private readonly int sourceChannelCount;
    private readonly int[] leftIndices;
    private readonly int[] rightIndices;
    private readonly float leftGain;
    private readonly float rightGain;
    private readonly float[]? downmixLeft, downmixRight;
    private readonly int mixSide;

    public TheaterStereoMixer(TheaterStereoMix mix, IReadOnlyList<TheaterChannel> sourceLayout)
    {
        ArgumentNullException.ThrowIfNull(mix);
        ArgumentNullException.ThrowIfNull(mix.Left);
        ArgumentNullException.ThrowIfNull(mix.Right);
        ArgumentNullException.ThrowIfNull(sourceLayout);

        var sourceIndices = new Dictionary<TheaterChannel, int>(sourceLayout.Count);
        for (var index = 0; index < sourceLayout.Count; index++)
        {
            if (!sourceIndices.TryAdd(sourceLayout[index], index))
                throw new ArgumentException("The input layout contains duplicate channels.", nameof(sourceLayout));
        }

        sourceChannelCount = sourceLayout.Count;
        mixSide = mix.DownmixSide;
        if (mix.IsDownmix)
        {
            float Weight(TheaterChannel ch, bool right) => ch switch
            {
                TheaterChannel.FrontLeft => right ? 0 : 1,
                TheaterChannel.FrontRight => right ? 1 : 0,
                TheaterChannel.FrontCenter or TheaterChannel.BackCenter => .70710678f,
                TheaterChannel.LowFrequency => .5f,
                TheaterChannel.BackLeft or TheaterChannel.SideLeft => right ? 0 : .70710678f,
                TheaterChannel.BackRight or TheaterChannel.SideRight => right ? .70710678f : 0,
                _ => 0,
            };
            downmixLeft = sourceLayout.Select(ch => Weight(ch, false)).ToArray();
            downmixRight = sourceLayout.Select(ch => Weight(ch, true)).ToArray();
        }
        leftIndices = Resolve(mix.Left, sourceIndices);
        rightIndices = Resolve(mix.Right, sourceIndices);
        // Give each equally weighted source its share of a side's full-scale amplitude.
        leftGain = 1f / Math.Max(1, leftIndices.Length);
        rightGain = 1f / Math.Max(1, rightIndices.Length);
    }

    public void Mix(ReadOnlySpan<float> sourceFrame, out float left, out float right)
    {
        if (sourceFrame.Length != sourceChannelCount)
            throw new ArgumentException("The input frame does not match its channel layout.", nameof(sourceFrame));

        if (downmixLeft is not null && downmixRight is not null)
        {
            left = right = 0;
            for (var i = 0; i < sourceFrame.Length; i++)
            {
                var value = float.IsFinite(sourceFrame[i]) ? Math.Clamp(sourceFrame[i], -1, 1) : 0;
                left += value * downmixLeft[i];
                right += value * downmixRight[i];
            }
            // Preserve a stereo source at unity gain; linked peak limiting keeps the stereo image.
            var peak = Math.Max(1, Math.Max(Math.Abs(left), Math.Abs(right)));
            left /= peak;
            right /= peak;
            if (mixSide < 0) right = left;
            if (mixSide > 0) left = right;
            return;
        }
        left = MixSide(sourceFrame, leftIndices, leftGain);
        right = MixSide(sourceFrame, rightIndices, rightGain);
    }

    private static int[] Resolve(IReadOnlyList<TheaterChannel> channels, Dictionary<TheaterChannel, int> sourceIndices) =>
        channels.Distinct().Select(channel => sourceIndices.GetValueOrDefault(channel, -1)).Where(index => index >= 0).ToArray();

    private static float MixSide(ReadOnlySpan<float> sourceFrame, int[] indices, float gain)
    {
        var sum = 0f;
        foreach (var index in indices)
        {
            var value = sourceFrame[index];
            if (float.IsFinite(value)) sum += Math.Clamp(value, -1f, 1f);
        }
        return Math.Clamp(sum * gain, -1f, 1f);
    }
}
