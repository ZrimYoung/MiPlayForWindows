namespace MiPlay.Core.Audio;

/// <summary>The cinema contribution for each source frame in the block. A null alternate uses the primary PCM.</summary>
public sealed class TheaterAudioModeBlend
{
    public const int TransitionFrames = TheaterAudioBlock.SampleRate * 300 / 1_000;

    private readonly int firstPosition;
    private readonly int step;

    private readonly StandardGainRamp gain;

    internal TheaterAudioModeBlend(float[]? cinemaSamples, int firstPosition, int step, StandardGainRamp gain)
    {
        CinemaSamples = cinemaSamples;
        this.firstPosition = firstPosition;
        this.step = step;
        this.gain = gain;
    }

    public float[]? CinemaSamples { get; }

    public float GetCinemaWeight(int frameIndex)
    {
        if (step == 0) return firstPosition == 0 ? 0f : 1f;
        var t = Math.Clamp(firstPosition + (long)frameIndex * step, 0, TransitionFrames) / (float)TransitionFrames;
        // Complementary weights keep correlated content (such as center dialogue) from peaking mid-fade.
        return t * t * (3f - 2f * t);
    }

    internal float GetStandardGain(int frameIndex) => gain.At(frameIndex);
}

// Immutable per block: the local renderer and every AAC route can consume the same frame independently.
internal readonly record struct StandardGainRamp(float Start, float Target, int Remaining)
{
    private const int Frames = TheaterAudioBlock.SampleRate * 50 / 1_000;

    public static float FromDecibels(double db) =>
        double.IsFinite(db) ? (float)Math.Pow(10, Math.Clamp(db, -12, 0) / 20) : 1f;

    public static StandardGainRamp Fixed(float gain) => new(gain, gain, 0);
    public StandardGainRamp Retarget(float target) => new(Start, target, Frames);
    public float At(int index) => index >= Remaining ? Target : Start + (Target - Start) * (index / (float)Remaining);
    public StandardGainRamp Advance(int frames) => frames >= Remaining
        ? Fixed(Target) : new(At(frames), Target, Remaining - frames);
}

/// <summary>Produces a continuous source timeline for live standard/cinema transitions.</summary>
public sealed class TheaterPlaybackScene(bool cinema, float strength, TheaterSurroundMode mode, double standardGainDb = 0,
    TheaterDetectionMode detection = TheaterDetectionMode.TrackStart)
{
    private static readonly TheaterAudioModeBlend CinemaOnly = new(null, TheaterAudioModeBlend.TransitionFrames, 0,
        StandardGainRamp.Fixed(1f));
    private float requestedGain = StandardGainRamp.FromDecibels(standardGainDb);
    private StandardGainRamp standardGain = StandardGainRamp.Fixed(StandardGainRamp.FromDecibels(standardGainDb));
    private TheaterAudioModeBlend? standardOnly;
    private readonly TheaterSurroundProcessor surround = new(strength, mode, keepHistory: true, detection);
    private SurroundSettings requestedSurround = new(strength, mode, detection);
    private int requestedTrack, appliedTrack;
    private SurroundSettings? appliedSurround;
    private bool requestedCinema = cinema;
    private int position = cinema ? TheaterAudioModeBlend.TransitionFrames : 0;

    /// <summary>May be called concurrently with capture. The next source block begins the transition.</summary>
    public void RequestMode(bool cinema) => Volatile.Write(ref requestedCinema, cinema);

    public void RequestStandardGain(double decibels) =>
        Volatile.Write(ref requestedGain, StandardGainRamp.FromDecibels(decibels));

    /// <summary>Publishes one complete setting; capture applies it at its next block without restarting the source.</summary>
    public void RequestSurround(float strength, TheaterSurroundMode mode, TheaterDetectionMode? detection = null) =>
        Volatile.Write(ref requestedSurround, new SurroundSettings(strength, mode,
            detection ?? Volatile.Read(ref requestedSurround).Detection));

    /// <summary>Publish a song boundary without touching the audio producer or restarting capture.</summary>
    public void BeginTrack() => Interlocked.Increment(ref requestedTrack);

    /// <summary>Call from the single capture producer after any track gain, before output routing.</summary>
    public TheaterAudioBlock Process(TheaterAudioBlock raw)
    {
        var settings = Volatile.Read(ref requestedSurround);
        if (!ReferenceEquals(settings, appliedSurround))
        {
            surround.SetSurround(settings.Strength, settings.Mode, settings.Detection);
            appliedSurround = settings;
        }
        var track = Volatile.Read(ref requestedTrack);
        if (appliedTrack != track)
        {
            surround.BeginTrack();
            appliedTrack = track;
        }

        var requested = Volatile.Read(ref requestedGain);
        if (requested != standardGain.Target)
        {
            standardGain = standardGain.Retarget(requested);
            standardOnly = null;
        }
        var gain = standardGain;
        if (gain.Remaining > 0) standardGain = gain.Advance(raw.FrameCount);

        var target = Volatile.Read(ref requestedCinema) ? TheaterAudioModeBlend.TransitionFrames : 0;
        var step = Math.Sign(target - position);
        if (step == 0)
        {
            if (position == TheaterAudioModeBlend.TransitionFrames)
                return surround.Process(raw) with { ModeBlend = CinemaOnly };

            // Keep the filter history ready without rendering a second bus in standard mode.
            var dry = standardOnly ?? new TheaterAudioModeBlend(null, 0, 0, gain);
            if (gain.Remaining == 0) standardOnly = dry;
            return surround.ProcessDry(raw) with { ModeBlend = dry };
        }

        var cinemaBlock = surround.ProcessWithDry(raw, out var standardBlock);
        var alternate = ReferenceEquals(cinemaBlock, standardBlock) ? null : cinemaBlock.InterleavedSamples;
        var blend = new TheaterAudioModeBlend(alternate, position, step, gain);
        position = (int)Math.Clamp(position + (long)step * raw.FrameCount, 0, TheaterAudioModeBlend.TransitionFrames);
        return standardBlock with { ModeBlend = blend };
    }

    private sealed record SurroundSettings(float Strength, TheaterSurroundMode Mode, TheaterDetectionMode Detection);
}
