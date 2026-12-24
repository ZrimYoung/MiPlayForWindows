namespace MiPlay.Core.Audio;

/// <summary>Session-local channel selections. One UI writer, one snapshot per captured block.</summary>
public sealed class TheaterLiveRouting
{
    private Dictionary<string, TheaterStereoMix>? routes;

    public void Update(string key, TheaterStereoMix cinema)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ArgumentNullException.ThrowIfNull(cinema);
        var current = routes;
        if (current?.GetValueOrDefault(key) is { } old && TheaterStereoMix.SameMatrix(old, cinema)) return;
        var next = current is null
            ? new Dictionary<string, TheaterStereoMix>(StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, TheaterStereoMix>(current, StringComparer.OrdinalIgnoreCase);
        next[key] = cinema.Snapshot() with { LiveKey = null, CinemaMix = null, DownmixSide = 0 };
        Volatile.Write(ref routes, next);
    }

    // Both sides of a pair and the local and network renderers must observe the same update,
    // even if a UI edit arrives while one of them is consuming this block.
    public TheaterAudioBlock Apply(TheaterAudioBlock block) =>
        Volatile.Read(ref routes) is { } snapshot ? block with { ChannelOverrides = snapshot } : block;
}
