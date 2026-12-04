namespace MiPlay.Core.Audio;

/// <summary>The cinema contribution for each source frame in the block. A null alternate uses the primary PCM.</summary>
public sealed class TheaterAudioModeBlend
{
    public const int TransitionFrames = TheaterAudioBlock.SampleRate * 30 / 1_000;

    private readonly int firstPosition;
    private readonly int step;

    internal TheaterAudioModeBlend(float[]? cinemaSamples, int firstPosition, int step)
    {
        CinemaSamples = cinemaSamples;
        this.firstPosition = firstPosition;
        this.step = step;
    }

    public float[]? CinemaSamples { get; }

    public float GetCinemaWeight(int frameIndex) =>
        Math.Clamp(firstPosition + (long)frameIndex * step, 0, TransitionFrames) / (float)TransitionFrames;
}

/// <summary>Produces a continuous source timeline for live standard/cinema transitions.</summary>
public sealed class TheaterPlaybackScene(bool cinema, float strength, TheaterSurroundMode mode)
{
    private static readonly TheaterAudioModeBlend StandardOnly = new(null, 0, 0);
    private static readonly TheaterAudioModeBlend CinemaOnly = new(null, TheaterAudioModeBlend.TransitionFrames, 0);
    private readonly TheaterSurroundProcessor surround = new(strength, mode, keepHistory: true);
    private SurroundSettings requestedSurround = new(strength, mode);
    private SurroundSettings? appliedSurround;
    private bool requestedCinema = cinema;
    private int position = cinema ? TheaterAudioModeBlend.TransitionFrames : 0;

    /// <summary>May be called concurrently with capture. The next source block begins the transition.</summary>
    public void RequestMode(bool cinema) => Volatile.Write(ref requestedCinema, cinema);

    /// <summary>Publishes one complete setting; capture applies it at its next block without restarting the source.</summary>
    public void RequestSurround(float strength, TheaterSurroundMode mode) =>
        Volatile.Write(ref requestedSurround, new SurroundSettings(strength, mode));

    /// <summary>Call from the single capture producer after any track gain, before output routing.</summary>
    public TheaterAudioBlock Process(TheaterAudioBlock raw)
    {
        var settings = Volatile.Read(ref requestedSurround);
        if (!ReferenceEquals(settings, appliedSurround))
        {
            surround.SetSurround(settings.Strength, settings.Mode);
            appliedSurround = settings;
        }

        var target = Volatile.Read(ref requestedCinema) ? TheaterAudioModeBlend.TransitionFrames : 0;
        var step = Math.Sign(target - position);
        if (step == 0)
        {
            if (position == TheaterAudioModeBlend.TransitionFrames)
                return surround.Process(raw) with { ModeBlend = CinemaOnly };

            // Keep the filter history ready without rendering a second bus in standard mode.
            return surround.ProcessDry(raw) with { ModeBlend = StandardOnly };
        }

        var cinemaBlock = surround.ProcessWithDry(raw, out var standardBlock);
        var alternate = ReferenceEquals(cinemaBlock, standardBlock) ? null : cinemaBlock.InterleavedSamples;
        var blend = new TheaterAudioModeBlend(alternate, position, step);
        position = (int)Math.Clamp(position + (long)step * raw.FrameCount, 0, TheaterAudioModeBlend.TransitionFrames);
        return standardBlock with { ModeBlend = blend };
    }

    private sealed record SurroundSettings(float Strength, TheaterSurroundMode Mode);
}
