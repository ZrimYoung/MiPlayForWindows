namespace MiPlay.Core.Audio;

/// <summary>
/// Selects the theater channels sent to each output side. An empty side is silent.
/// A nonzero DownmixSide duplicates one side of the completed mix for a paired speaker.
/// </summary>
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
    private const float SurroundGain = .70710678f;
    private const float LowFrequencyGain = .5f;
    private readonly int sourceChannelCount;
    private readonly ChannelRoute[] routes;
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
        float[] leftWeights, rightWeights;
        if (mix.IsDownmix)
        {
            leftWeights = sourceLayout.Select(channel => DownmixWeight(channel, right: false)).ToArray();
            rightWeights = sourceLayout.Select(channel => DownmixWeight(channel, right: true)).ToArray();
        }
        else
        {
            leftWeights = ResolveCustomWeights(mix.Left, sourceIndices);
            rightWeights = ResolveCustomWeights(mix.Right, sourceIndices);
        }

        routes = sourceLayout.Select((_, index) => new ChannelRoute(index, leftWeights[index], rightWeights[index]))
            .Where(route => route.Left != 0 || route.Right != 0).ToArray();
    }

    public void Mix(ReadOnlySpan<float> sourceFrame, out float left, out float right)
    {
        if (sourceFrame.Length != sourceChannelCount)
            throw new ArgumentException("The input frame does not match its channel layout.", nameof(sourceFrame));

        left = right = 0;
        foreach (var route in routes)
        {
            var sample = sourceFrame[route.Index];
            var value = float.IsFinite(sample) ? Math.Clamp(sample, -1, 1) : 0;
            left += value * route.Left;
            right += value * route.Right;
        }
        // Use the same overload protection on both sides to preserve their balance.
        var peak = Math.Max(1, Math.Max(Math.Abs(left), Math.Abs(right)));
        left /= peak;
        right /= peak;
        if (mixSide < 0) right = left;
        if (mixSide > 0) left = right;
    }

    private static float DownmixWeight(TheaterChannel channel, bool right) => channel switch
    {
        TheaterChannel.FrontLeft => right ? 0 : 1,
        TheaterChannel.FrontRight => right ? 1 : 0,
        TheaterChannel.FrontCenter or TheaterChannel.BackCenter => SurroundGain,
        TheaterChannel.LowFrequency => LowFrequencyGain,
        TheaterChannel.BackLeft or TheaterChannel.SideLeft => right ? 0 : SurroundGain,
        TheaterChannel.BackRight or TheaterChannel.SideRight => right ? SurroundGain : 0,
        _ => 0,
    };

    private static float[] ResolveCustomWeights(IReadOnlyList<TheaterChannel> channels,
        Dictionary<TheaterChannel, int> sourceIndices)
    {
        var weights = new float[sourceIndices.Count];
        var selectedChannels = channels.Distinct().Where(sourceIndices.ContainsKey).ToArray();
        foreach (var channel in selectedChannels)
        {
            // A dedicated speaker keeps the full signal for its role. Composite assignments
            // use fixed weights, so silent channels never attenuate the front signal.
            weights[sourceIndices[channel]] = selectedChannels.Length == 1 ? 1 : channel switch
            {
                TheaterChannel.FrontCenter or TheaterChannel.BackCenter or TheaterChannel.BackLeft or
                    TheaterChannel.BackRight or TheaterChannel.SideLeft or TheaterChannel.SideRight => SurroundGain,
                TheaterChannel.LowFrequency => LowFrequencyGain,
                _ => 1,
            };
        }
        return weights;
    }

    private readonly record struct ChannelRoute(int Index, float Left, float Right);
}
