namespace MiPlay.Windows.Media;

internal enum MediaAction { Previous, PlayPause, Next, Seek, Pause, Resume }

/// <summary>Conservative source matching: never attach another player's metadata to app capture.</summary>
internal static class MediaSessionPolicy
{
    public static bool SameProcessBirth(DateTimeOffset actual, DateTimeOffset? expected) =>
        expected is null || actual.UtcTicks == expected.Value.UtcTicks;

    public static bool BindingMatches(MediaControlBinding expected, MediaControlBinding current, string commandToken) =>
        expected == current && expected.Token == commandToken;

    // Only the local play/pause button requests a toggle. Repeated absolute commands must
    // never reverse playback, even when the player has not published its new state yet.
    public static MediaAction? ResolveAction(MediaAction action, bool playing, bool canPause, bool canPlay, bool canToggle) =>
        action switch
        {
            MediaAction.Pause => playing && canPause ? MediaAction.Pause : null,
            MediaAction.Resume => !playing && canPlay ? MediaAction.Resume : null,
            MediaAction.PlayPause when playing && canPause => MediaAction.Pause,
            MediaAction.PlayPause when !playing && canPlay => MediaAction.Resume,
            MediaAction.PlayPause => canToggle ? MediaAction.PlayPause : null,
            _ => action
        };

    public static bool Matches(string sessionId, IReadOnlyCollection<string>? allowedSources) =>
        allowedSources is null || allowedSources.Any(id => string.Equals(id, sessionId, StringComparison.OrdinalIgnoreCase));

    public static string? Select(string? current, IReadOnlyList<string> sessions, IReadOnlyCollection<string>? allowedSources)
    {
        if (!string.IsNullOrEmpty(current) && sessions.Contains(current, StringComparer.OrdinalIgnoreCase) && Matches(current, allowedSources)) return current;
        return sessions.FirstOrDefault(id => Matches(id, allowedSources));
    }

    public static double Position(double anchorSeconds, double durationSeconds, DateTimeOffset updatedAt,
        DateTimeOffset now, bool playing, double rate)
    {
        if (!double.IsFinite(anchorSeconds)) return 0;
        var elapsed = playing && double.IsFinite(rate) && updatedAt >= DateTimeOffset.UnixEpoch
            ? Math.Max(0, (now - updatedAt).TotalSeconds) * Math.Clamp(rate, 0, 4) : 0;
        return Math.Clamp(anchorSeconds + elapsed, 0,
            double.IsFinite(durationSeconds) && durationSeconds > 0 ? durationSeconds : int.MaxValue / 1000d);
    }

    public static bool SameRecording(MediaTrack previous, MediaTrack incoming) =>
        !string.IsNullOrWhiteSpace(previous.Title) && previous.SourceId == incoming.SourceId && previous.Title == incoming.Title &&
        (previous.Artist.Length == 0 || incoming.Artist.Length == 0 || previous.Artist == incoming.Artist) &&
        (previous.Album.Length == 0 || incoming.Album.Length == 0 || previous.Album == incoming.Album) &&
        (previous.DurationSeconds <= 0 || incoming.DurationSeconds <= 0 || Math.Abs(previous.DurationSeconds - incoming.DurationSeconds) < .001);

    public static bool CommandMatches(MediaTrack? observed, MediaTrack actual, string expectedIdentity) =>
        observed is not null && observed.Identity == expectedIdentity && actual.Identity == expectedIdentity && SameRecording(observed, actual);
}

internal sealed record MediaTrack(string SourceId, string Title, string Artist, string Album, double DurationSeconds)
{
    public string Identity => string.Join('\u001f', SourceId, Title, Artist, Album);
    public string RecordingIdentity => Identity + '\u001f' + DurationSeconds.ToString("R", System.Globalization.CultureInfo.InvariantCulture);
}

internal sealed record MediaControlBinding(long SourceRevision, long RecordingRevision, string SourceKey, string TrackKey)
{
    public string Token => $"{SourceRevision}:{RecordingRevision}";
}
