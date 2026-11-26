namespace MiPlay.Core.Audio;

/// <summary>Selects the theater channels sent to each output side. An empty side is silent.</summary>
public sealed record TheaterStereoMix(IReadOnlyList<TheaterChannel> Left, IReadOnlyList<TheaterChannel> Right);

/// <summary>Mixes one input frame using channel indices resolved for its layout.</summary>
public sealed class TheaterStereoMixer
{
    private readonly int sourceChannelCount;
    private readonly int[] leftIndices;
    private readonly int[] rightIndices;
    private readonly float leftGain;
    private readonly float rightGain;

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
