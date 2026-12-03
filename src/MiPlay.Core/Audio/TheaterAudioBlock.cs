namespace MiPlay.Core.Audio;

public enum TheaterChannel
{
    FrontLeft,
    FrontRight,
    FrontCenter,
    LowFrequency,
    BackLeft,
    BackRight,
    SideLeft,
    SideRight,
    BackCenter
}

public enum TheaterSurroundMode
{
    Automatic,
    Original,
    StereoOnly,
    All,
}

public sealed record TheaterAudioBlock(
    long FirstSample, IReadOnlyList<TheaterChannel> Channels, float[] InterleavedSamples, bool Discontinuity = false)
{
    public const int SampleRate = 48_000;
    public static IReadOnlyList<TheaterChannel> Surround71Layout { get; } = Array.AsReadOnly<TheaterChannel>(
    [
        TheaterChannel.FrontLeft, TheaterChannel.FrontRight, TheaterChannel.FrontCenter, TheaterChannel.LowFrequency,
        TheaterChannel.BackLeft, TheaterChannel.BackRight, TheaterChannel.SideLeft, TheaterChannel.SideRight,
    ]);

    public int FrameCount => InterleavedSamples.Length / Channels.Count;

    public TheaterAudioModeBlend? ModeBlend { get; init; }
}

/// <summary>Maps capture to the 7.1 layout with optional rear ambience derived from the front stereo difference.</summary>
public sealed class TheaterSurroundProcessor
{
    private const int FrontLeft = 0;
    private const int FrontRight = 1;
    private const int BackLeft = 4;
    private const int BackRight = 5;
    private const float BackCenterGain = 0.70710678f;
    private const float NativeRearAmbienceGain = 0.2f;
    private const float RearAllPassFeedback = 0.5f;
    private static readonly IReadOnlyList<TheaterChannel> Layout = TheaterAudioBlock.Surround71Layout;
    private readonly float gain;
    private readonly TheaterSurroundMode mode;
    private readonly float[] rearDelay;
    private TheaterChannel[] inputLayout = [];
    private int[] sourceIndices = [];
    private int backCenter = -1;
    private bool isCanonical71;
    private bool addAmbience;
    private int delayPosition;
    private float lowFrequency;
    private float highFrequency;

    public TheaterSurroundProcessor(float strength, TheaterSurroundMode mode = TheaterSurroundMode.All)
    {
        this.mode = mode;
        gain = mode != TheaterSurroundMode.Original && float.IsFinite(strength) ? .5f * Math.Clamp(strength, 0, 1) : 0f;
        rearDelay = gain > 0 ? new float[TheaterAudioBlock.SampleRate / 200] : [];
    }

    public TheaterAudioBlock Process(TheaterAudioBlock input) => Process(input, emitAmbience: true, includeDry: false, out _);

    internal TheaterAudioBlock ProcessDry(TheaterAudioBlock input) => Process(input, emitAmbience: false, includeDry: false, out _);

    internal TheaterAudioBlock ProcessWithDry(TheaterAudioBlock input, out TheaterAudioBlock dry) =>
        Process(input, emitAmbience: true, includeDry: true, out dry);

    private TheaterAudioBlock Process(TheaterAudioBlock input, bool emitAmbience, bool includeDry, out TheaterAudioBlock dry)
    {
        var inputChannels = input.Channels.Count;
        if (inputChannels == 0 || input.InterleavedSamples.Length % inputChannels != 0)
            throw new InvalidDataException("影院 PCM 的声道数与交错样本不匹配。");

        var layoutChanged = !inputLayout.SequenceEqual(input.Channels);
        if (layoutChanged) UpdateLayout(input.Channels);
        if (!addAmbience && isCanonical71) return dry = input;

        if (addAmbience && (layoutChanged || input.Discontinuity))
        {
            lowFrequency = highFrequency = 0;
            delayPosition = 0;
            Array.Clear(rearDelay);
        }

        var leftAmbienceGain = sourceIndices[BackLeft] >= 0 || backCenter >= 0 ? NativeRearAmbienceGain : 1f;
        var rightAmbienceGain = sourceIndices[BackRight] >= 0 || backCenter >= 0 ? NativeRearAmbienceGain : 1f;
        var outputChannels = Layout.Count;
        var frames = input.FrameCount;
        var result = new float[checked(frames * outputChannels)];
        var drySamples = addAmbience && includeDry ? new float[result.Length] : null;
        for (var frame = 0; frame < frames; frame++)
        {
            var source = frame * inputChannels;
            var target = frame * outputChannels;
            for (var channel = 0; channel < outputChannels; channel++)
            {
                var index = sourceIndices[channel];
                if (index >= 0) result[target + channel] = input.InterleavedSamples[source + index];
            }

            // A 6.1 back-center channel folds into the rear pair of the 7.1 layout.
            if (backCenter >= 0)
            {
                var center = ClampSample(input.InterleavedSamples[source + backCenter]) * BackCenterGain;
                result[target + BackLeft] = AddWithHeadroom(result[target + BackLeft], center);
                result[target + BackRight] = AddWithHeadroom(result[target + BackRight], center);
            }

            if (!addAmbience) continue;
            if (drySamples is not null) result.AsSpan(target, outputChannels).CopyTo(drySamples.AsSpan(target));
            var difference = ClampSample(result[target + FrontLeft]) - ClampSample(result[target + FrontRight]);
            // Smooth high-pass near 150 Hz and low-pass near 7 kHz for the rear.
            lowFrequency += .01944f * (difference - lowFrequency);
            highFrequency += .6005f * (difference - lowFrequency - highFrequency);
            var ambience = highFrequency * gain;
            // Add a short all-pass to the rear difference so the common ambience survives a mono mix.
            var decorrelated = rearDelay[delayPosition] - RearAllPassFeedback * ambience;
            rearDelay[delayPosition] = ambience + RearAllPassFeedback * decorrelated;
            if (++delayPosition == rearDelay.Length) delayPosition = 0;
            if (!emitAmbience) continue;
            var mid = .75f * ambience;
            var side = .25f * decorrelated;
            result[target + BackLeft] = AddWithHeadroom(result[target + BackLeft], (mid + side) * leftAmbienceGain);
            result[target + BackRight] = AddWithHeadroom(result[target + BackRight], (mid - side) * rightAmbienceGain);
        }
        var processed = new TheaterAudioBlock(input.FirstSample, Layout, result, input.Discontinuity);
        dry = drySamples is null ? processed : processed with { InterleavedSamples = drySamples };
        return processed;
    }

    private void UpdateLayout(IReadOnlyList<TheaterChannel> channels)
    {
        var resolved = new Dictionary<TheaterChannel, int>(channels.Count);
        for (var index = 0; index < channels.Count; index++)
        {
            if (!resolved.TryAdd(channels[index], index))
                throw new InvalidDataException("影院 PCM 声道布局包含重复声道。");
        }

        inputLayout = channels.ToArray();
        sourceIndices = Layout.Select(channel => resolved.GetValueOrDefault(channel, -1)).ToArray();
        backCenter = resolved.GetValueOrDefault(TheaterChannel.BackCenter, -1);
        isCanonical71 = inputLayout.SequenceEqual(Layout);

        addAmbience = gain > 0 && ShouldAddAmbience(channels, mode);
    }

    public static bool ShouldAddAmbience(IReadOnlyList<TheaterChannel> channels, TheaterSurroundMode mode)
    {
        // Native 7.1 is a complete set of physical positions in any order, regardless of signal level.
        return channels.Contains(TheaterChannel.FrontLeft) && channels.Contains(TheaterChannel.FrontRight) && (mode switch
        {
            TheaterSurroundMode.Automatic => channels.Count != Layout.Count || !Layout.All(channels.Contains),
            TheaterSurroundMode.StereoOnly => channels.Count == 2,
            TheaterSurroundMode.All => true,
            _ => false,
        });
    }

    private static float AddWithHeadroom(float native, float extra)
    {
        native = ClampSample(native);
        return native + Math.Clamp(extra, -1f - native, 1f - native);
    }

    private static float ClampSample(float sample) => float.IsFinite(sample) ? Math.Clamp(sample, -1f, 1f) : 0f;
}
