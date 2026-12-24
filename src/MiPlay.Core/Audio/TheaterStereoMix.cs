using System.Text.Json.Serialization;

namespace MiPlay.Core.Audio;

/// <summary>
/// Selects the theater channels sent to each output side. An empty side is silent.
/// A nonzero DownmixSide duplicates one side of the completed mix for a paired speaker.
/// </summary>
public sealed record TheaterStereoMix(IReadOnlyList<TheaterChannel> Left, IReadOnlyList<TheaterChannel> Right,
    bool IsDownmix = false, int DownmixSide = 0)
{
    /// <summary>In-memory alternate applied by a playback scene. Saved channel selections remain single matrices.</summary>
    [JsonIgnore]
    public TheaterStereoMix? CinemaMix { get; init; }

    /// <summary>Identifies an independently editable output for this session only.</summary>
    [JsonIgnore]
    public string? LiveKey { get; init; }

    public static TheaterStereoMix DefaultStereo { get; } = new(
        [TheaterChannel.FrontLeft, TheaterChannel.FrontCenter, TheaterChannel.LowFrequency,
            TheaterChannel.BackLeft, TheaterChannel.SideLeft, TheaterChannel.BackCenter],
        [TheaterChannel.FrontRight, TheaterChannel.FrontCenter, TheaterChannel.LowFrequency,
            TheaterChannel.BackRight, TheaterChannel.SideRight, TheaterChannel.BackCenter], true);

    public TheaterStereoMix Snapshot()
    {
        if (CinemaMix?.CinemaMix is not null)
            throw new ArgumentException("A theater output cannot contain a nested cinema mix.");

        return CopyMatrix(this) with { LiveKey = LiveKey, CinemaMix = CinemaMix is { } cinema ? CopyMatrix(cinema) : null };
    }

    public bool Matches(TheaterStereoMix other)
    {
        // Do not merge two independently editable speakers just because their initial matrices match.
        if (LiveKey is not null || other.LiveKey is not null)
            return string.Equals(LiveKey, other.LiveKey, StringComparison.OrdinalIgnoreCase) && DownmixSide == other.DownmixSide;
        return SameMatrix(this, other) &&
            (CinemaMix is null ? other.CinemaMix is null : other.CinemaMix is { } cinema && SameMatrix(CinemaMix, cinema));
    }

    private static TheaterStereoMix CopyMatrix(TheaterStereoMix matrix)
    {
        if (matrix.DownmixSide is < -1 or > 1 || matrix.Left is null || matrix.Right is null ||
            matrix.Left.Concat(matrix.Right).Any(channel => !Enum.IsDefined(channel)))
            throw new ArgumentException("The theater mix contains an invalid channel selection.");

        return new(Array.AsReadOnly(matrix.Left.ToArray()), Array.AsReadOnly(matrix.Right.ToArray()),
            matrix.IsDownmix, matrix.DownmixSide);
    }

    internal static bool SameMatrix(TheaterStereoMix first, TheaterStereoMix second) =>
        first.IsDownmix == second.IsDownmix && first.DownmixSide == second.DownmixSide &&
        first.Left.SequenceEqual(second.Left) && first.Right.SequenceEqual(second.Right);
}

/// <summary>Mixes one input frame using channel indices resolved for its layout.</summary>
public sealed class TheaterStereoMixer
{
    private const float SurroundGain = .70710678f;
    private const float LowFrequencyGain = .5f;
    private readonly int sourceChannelCount;
    private readonly ChannelRoute[] routes;
    private readonly int mixSide;
    private readonly TheaterStereoMixer? cinemaMixer;
    private readonly LiveOutput? live;

    public TheaterStereoMixer(TheaterStereoMix mix, IReadOnlyList<TheaterChannel> sourceLayout)
    {
        ArgumentNullException.ThrowIfNull(mix);
        ArgumentNullException.ThrowIfNull(mix.Left);
        ArgumentNullException.ThrowIfNull(mix.Right);
        ArgumentNullException.ThrowIfNull(sourceLayout);
        if (mix.CinemaMix?.CinemaMix is not null)
            throw new ArgumentException("A theater output cannot contain a nested cinema mix.", nameof(mix));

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
        if (mix.CinemaMix is { } cinema && !TheaterStereoMix.SameMatrix(mix, cinema))
            cinemaMixer = new(cinema, sourceLayout);
        if (mix.LiveKey is not null) live = new(this, mix.Snapshot(), sourceLayout.ToArray());
    }

    public void Mix(TheaterAudioBlock block, int frameIndex, out float left, out float right)
    {
        if (live is not null && block.ChannelOverrides is not null)
            live.Render(block, frameIndex, out left, out right);
        else
            MixBlock(block, frameIndex, out left, out right);
    }

    private void MixBlock(TheaterAudioBlock block, int frameIndex, out float left, out float right)
    {
        int offset = frameIndex * sourceChannelCount;
        var standard = block.InterleavedSamples.AsSpan(offset, sourceChannelCount);
        var blend = block.ModeBlend;
        if (blend is null)
        {
            Mix(standard, out left, out right);
            return;
        }

        var weight = blend.GetCinemaWeight(frameIndex);
        var cinema = blend.CinemaSamples is { } samples ? samples.AsSpan(offset, sourceChannelCount) : standard;
        if (weight == 1)
        {
            (cinemaMixer ?? this).Mix(cinema, out left, out right);
            return;
        }

        // Apply the trim after downmix and overload protection, even when both matrices are identical.
        Mix(standard, out left, out right);
        var gain = blend.GetStandardGain(frameIndex);
        left *= gain;
        right *= gain;
        if (weight == 0) return;

        (cinemaMixer ?? this).Mix(cinema, out var cinemaLeft, out var cinemaRight);
        left += (cinemaLeft - left) * weight;
        right += (cinemaRight - right) * weight;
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

    // Each renderer owns its transition. Consume in sample order, never update the matrix in place.
    private sealed class LiveOutput(TheaterStereoMixer initial, TheaterStereoMix original, TheaterChannel[] layout)
    {
        private const int FadeFrames = TheaterAudioBlock.SampleRate * 30 / 1_000;
        private TheaterStereoMixer current = initial;
        private TheaterStereoMixer? previous;
        private IReadOnlyDictionary<string, TheaterStereoMix>? observed;
        private TheaterStereoMix? selection;
        private long fadeStart;

        public void Render(TheaterAudioBlock block, int index, out float left, out float right)
        {
            var sample = block.FirstSample + index;
            if (previous is not null && sample - fadeStart >= FadeFrames) previous = null;
            // Finish a short fade before taking the newest edit. Rapid clicks cannot build up a queue.
            if (previous is null && !ReferenceEquals(observed, block.ChannelOverrides))
            {
                observed = block.ChannelOverrides;
                if (observed!.TryGetValue(original.LiveKey!, out var next) && !ReferenceEquals(next, selection))
                {
                    selection = next;
                    var side = next with { DownmixSide = original.DownmixSide };
                    var updated = original.CinemaMix is null ? side : original with { LiveKey = null, CinemaMix = side };
                    previous = current;
                    current = new(updated, layout);
                    fadeStart = sample;
                }
            }
            current.MixBlock(block, index, out left, out right);
            if (previous is null) return;
            previous.MixBlock(block, index, out var oldLeft, out var oldRight);
            var t = Math.Clamp((sample - fadeStart) / (float)FadeFrames, 0f, 1f);
            var weight = t * t * (3f - 2f * t);
            left = oldLeft + (left - oldLeft) * weight;
            right = oldRight + (right - oldRight) * weight;
        }
    }
}
