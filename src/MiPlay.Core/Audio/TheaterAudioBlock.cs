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
    public TheaterAmbienceTarget AmbienceTarget { get; init; }
    internal IReadOnlyDictionary<string, TheaterStereoMix>? ChannelOverrides { get; init; }
}

/// <summary>Maps capture to the 7.1 layout with optional rear ambience derived from the front stereo difference.</summary>
public sealed class TheaterSurroundProcessor
{
    public const int GainTransitionFrames = TheaterAudioBlock.SampleRate * 30 / 1_000;
    private const int FrontLeft = 0;
    private const int FrontRight = 1;
    private const int BackLeft = 4;
    private const int BackRight = 5;
    private const int SideLeft = 6;
    private const int SideRight = 7;
    private const float BackCenterGain = 0.70710678f;
    private const float NativeRearAmbienceGain = 0.2f;
    private const float RearAllPassFeedback = 0.5f;
    private static readonly IReadOnlyList<TheaterChannel> Layout = TheaterAudioBlock.Surround71Layout;
    private float gain;
    private TheaterSurroundMode mode;
    private readonly bool keepHistory;
    private readonly float[] rearDelay;
    private TheaterChannel[] inputLayout = [];
    private int[] sourceIndices = [];
    private int backCenter = -1;
    private bool isCanonical71;
    private bool addAmbience;
    private int delayPosition;
    private float lowFrequency;
    private float highFrequency;
    private readonly TheaterSurroundDetector detector = new();
    private TheaterDetectionMode detection;
    private bool watchActivity;
    private TheaterAmbienceTarget target;
    private GainRamp rearLeft, rearRight, sides;

    public TheaterSurroundProcessor(float strength, TheaterSurroundMode mode = TheaterSurroundMode.All,
        TheaterDetectionMode detection = TheaterDetectionMode.TrackStart)
        : this(strength, mode, keepHistory: false, detection) { }

    internal TheaterSurroundProcessor(float strength, TheaterSurroundMode mode, bool keepHistory,
        TheaterDetectionMode detection = TheaterDetectionMode.TrackStart)
    {
        this.keepHistory = keepHistory;
        this.detection = detection;
        this.mode = mode;
        gain = NormalizeGain(strength, mode);
        rearDelay = keepHistory || gain > 0 ? new float[TheaterAudioBlock.SampleRate / 200] : [];
    }

    /// <summary>Single capture producer only. Live changes preserve the filter history and signal detector.</summary>
    internal void SetSurround(float strength, TheaterSurroundMode mode, TheaterDetectionMode detection)
    {
        if (this.detection != detection)
        {
            this.detection = detection;
            detector.Reset();
        }
        this.mode = mode;
        gain = NormalizeGain(strength, mode);
        if (inputLayout.Length > 0) UpdateTarget(immediate: false);
    }

    internal void BeginTrack()
    {
        detector.Reset();
        if (watchActivity && mode == TheaterSurroundMode.Automatic) UpdateTarget(immediate: false);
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
        if (layoutChanged || input.Discontinuity)
        {
            lowFrequency = highFrequency = 0;
            delayPosition = 0;
            Array.Clear(rearDelay);
            if (layoutChanged)
            {
                detector.Reset();
                UpdateTarget(immediate: true);
            }
            else detector.CaptureGap();
        }

        dry = isCanonical71 ? input : MapToBus(input);
        if (!addAmbience) return dry;
        var samples = dry.InterleavedSamples;
        float[]? wet = null;
        for (var offset = 0; offset < samples.Length; offset += Layout.Count)
        {
            var frame = samples.AsSpan(offset, Layout.Count);
            if (watchActivity)
            {
                var previous = detector.Target;
                detector.Observe(frame, detection);
                if (previous != detector.Target && mode == TheaterSurroundMode.Automatic)
                    UpdateTarget(immediate: false);
            }

            // Keep filters and decisions warm in standard mode, but never mix into the dry bus.
            var difference = ClampSample(frame[FrontLeft]) - ClampSample(frame[FrontRight]);
            AdvanceRear(difference, out var ambience, out var decorrelated);
            var leftGain = rearLeft.Take();
            var rightGain = rearRight.Take();
            var sideGain = sides.Take();
            if (!emitAmbience || (leftGain == 0 && rightGain == 0 && sideGain == 0)) continue;

            // Native 7.1 needs no copy until the first wet sample. Never edit capture memory.
            wet ??= isCanonical71 || includeDry ? (float[])samples.Clone() : samples;
            var mid = .75f * ambience;
            var side = .25f * decorrelated;
            if (leftGain > 0) wet[offset + BackLeft] = AddWithHeadroom(frame[BackLeft], (mid + side) * leftGain);
            if (rightGain > 0) wet[offset + BackRight] = AddWithHeadroom(frame[BackRight], (mid - side) * rightGain);
            if (sideGain > 0)
            {
                wet[offset + SideLeft] = AddWithHeadroom(frame[SideLeft], (mid + side) * sideGain);
                wet[offset + SideRight] = AddWithHeadroom(frame[SideRight], (mid - side) * sideGain);
            }
        }
        return wet is null ? dry : dry with { InterleavedSamples = wet, AmbienceTarget = target };
    }

    private TheaterAudioBlock MapToBus(TheaterAudioBlock input)
    {
        var result = new float[checked(input.FrameCount * Layout.Count)];
        for (var frame = 0; frame < input.FrameCount; frame++)
        {
            var source = frame * input.Channels.Count;
            var offset = frame * Layout.Count;
            for (var channel = 0; channel < Layout.Count; channel++)
            {
                var index = sourceIndices[channel];
                if (index >= 0) result[offset + channel] = input.InterleavedSamples[source + index];
            }

            // A 6.1 back-center channel folds into the rear pair of the 7.1 layout.
            if (backCenter >= 0)
            {
                var center = ClampSample(input.InterleavedSamples[source + backCenter]) * BackCenterGain;
                result[offset + BackLeft] = AddWithHeadroom(result[offset + BackLeft], center);
                result[offset + BackRight] = AddWithHeadroom(result[offset + BackRight], center);
            }
        }
        return new(input.FirstSample, Layout, result, input.Discontinuity);
    }

    private void UpdateLayout(IReadOnlyList<TheaterChannel> channels)
    {
        var resolved = new Dictionary<TheaterChannel, int>(channels.Count);
        for (var index = 0; index < channels.Count; index++)
        {
            if (!resolved.TryAdd(channels[index], index))
                throw new ArgumentException("The input layout contains duplicate channels.", nameof(channels));
        }

        inputLayout = channels.ToArray();
        sourceIndices = Layout.Select(channel => resolved.GetValueOrDefault(channel, -1)).ToArray();
        backCenter = resolved.GetValueOrDefault(TheaterChannel.BackCenter, -1);
        isCanonical71 = inputLayout.SequenceEqual(Layout);
        watchActivity = sourceIndices.All(index => index >= 0);
        addAmbience = keepHistory
            ? channels.Contains(TheaterChannel.FrontLeft) && channels.Contains(TheaterChannel.FrontRight)
            : gain > 0 && ShouldAddAmbience(channels, mode);
    }

    private void UpdateTarget(bool immediate)
    {
        target = TheaterAmbienceTarget.None;
        if (gain > 0 && ShouldAddAmbience(inputLayout, mode))
        {
            target = mode switch
            {
                TheaterSurroundMode.Automatic when watchActivity => detector.Target,
                TheaterSurroundMode.Automatic when sourceIndices[BackLeft] >= 0 && sourceIndices[BackRight] >= 0 &&
                    sourceIndices[SideLeft] < 0 && sourceIndices[SideRight] < 0 => TheaterAmbienceTarget.Side,
                _ => TheaterAmbienceTarget.Rear
            };
        }
        var rearGain = target == TheaterAmbienceTarget.Rear ? gain : 0f;
        // Manual "All" still overlays a small amount on native rears. A detected empty pair gets full strength.
        float RearScale(int channel) => !watchActivity || mode != TheaterSurroundMode.Automatic
            ? (sourceIndices[channel] >= 0 || backCenter >= 0 ? NativeRearAmbienceGain : 1f) : 1f;
        rearLeft.Set(rearGain * RearScale(BackLeft), immediate);
        rearRight.Set(rearGain * RearScale(BackRight), immediate);
        sides.Set(target == TheaterAmbienceTarget.Side ? gain : 0f, immediate);
    }

    private struct GainRamp
    {
        private double current, step;
        private float destination;
        private int remaining;

        public void Set(float next, bool immediate)
        {
            if (!immediate && destination == next) return;
            destination = next;
            remaining = immediate ? 0 : GainTransitionFrames;
            if (immediate) current = next;
            else step = (next - current) / remaining;
        }

        public float Take()
        {
            var value = (float)current;
            if (remaining > 0)
            {
                current += step;
                if (--remaining == 0) current = destination;
            }
            return value;
        }
    }

    private void AdvanceRear(float difference, out float ambience, out float decorrelated)
    {
        // Smooth high-pass near 150 Hz and low-pass near 7 kHz for the rear.
        lowFrequency += .01944f * (difference - lowFrequency);
        highFrequency += .6005f * (difference - lowFrequency - highFrequency);
        // A live processor keeps a unit-gain history, then fades its wet contribution. This avoids
        // gain-dependent delay tails and permits reversing or retargeting a fade on any block.
        ambience = highFrequency;
        decorrelated = rearDelay[delayPosition] - RearAllPassFeedback * ambience;
        rearDelay[delayPosition] = ambience + RearAllPassFeedback * decorrelated;
        if (++delayPosition == rearDelay.Length) delayPosition = 0;
    }

    private static float NormalizeGain(float strength, TheaterSurroundMode mode) =>
        mode != TheaterSurroundMode.Original && float.IsFinite(strength) ? .5f * Math.Clamp(strength, 0, 1) : 0f;

    public static bool ShouldAddAmbience(IReadOnlyList<TheaterChannel> channels, TheaterSurroundMode mode)
    {
        // Eligibility only. An eight-lane device may contain stereo, 5.1 or native 7.1 at different times.
        return channels.Contains(TheaterChannel.FrontLeft) && channels.Contains(TheaterChannel.FrontRight) && (mode switch
        {
            TheaterSurroundMode.Automatic => true,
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
