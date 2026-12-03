using System.Diagnostics;
using System.Text.Json;
using MiPlay.Windows.Media.Lyrics;
using Windows.Media.Control;

// Explicit developer-only read-only probe. No player control, audio capture,
// process dumps, lyric text, metadata strings, or account information is printed.
if (!args.Contains("--current"))
{
    Console.WriteLine("Use --current. Prints only ID, hashes, bounded-read counts, version and verification booleans.");
    return;
}
using var lifetime = new CancellationTokenSource(TimeSpan.FromSeconds(25));
var started = Stopwatch.GetTimestamp();
try
{
    var manager = await GlobalSystemMediaTransportControlsSessionManager.RequestAsync().AsTask(lifetime.Token);
    async Task<QqLyricsTrack> ReadTrack()
    {
        var sessions = manager.GetSessions().Where(item => item.SourceAppUserModelId.Equals("QQMusic.exe", StringComparison.OrdinalIgnoreCase)).ToArray();
        if (sessions.Length != 1) throw new InvalidOperationException();
        var properties = await sessions[0].TryGetMediaPropertiesAsync().AsTask(lifetime.Token);
        var timeline = sessions[0].GetTimelineProperties();
        return new("QQMusic.exe", properties.Title, properties.Artist, properties.AlbumTitle,
            (timeline.EndTime - timeline.StartTime).TotalSeconds, "native-identity-read-only-probe");
    }
    var before = await ReadTrack();
    var reader = new QqNativeIdentityReader();
    var nativeStarted = Stopwatch.GetTimestamp();
    var first = await reader.ReadAsync(before, lifetime.Token);
    var coldReaderMilliseconds = Stopwatch.GetElapsedTime(nativeStarted).TotalMilliseconds;
    var diagnostics = reader.Diagnostics;
    var warmReads = new List<object>();
    for (var iteration = 0; iteration < 3; iteration++)
    {
        nativeStarted = Stopwatch.GetTimestamp();
        var warm = await reader.ReadAsync(before, lifetime.Token);
        warmReads.Add(new { elapsedMilliseconds = Stopwatch.GetElapsedTime(nativeStarted).TotalMilliseconds,
            memoryBytesRead = reader.Diagnostics.MemoryBytesRead,
            layoutImageBytesRead = reader.Diagnostics.LayoutImageBytesRead,
            sameId = first.Identity is not null && warm.Identity?.SongId == first.Identity.SongId, hasId = warm.Identity is not null });
    }
    bool? exactApiMetadataMatches = null, exactApiIdMatches = null, nativeIdentityStillMatches = null;
    if (first.Identity is { } identity)
    {
        using var exact = new QqExactLyricsSource();
        var song = await exact.ResolveReferenceAsync(identity.SongId, lifetime.Token);
        exactApiMetadataMatches = QqExactLyricsSource.MatchesTrack(before, song);
        exactApiIdMatches = song.SongId == identity.SongId;
        var second = await reader.ReadAsync(before, lifetime.Token);
        nativeIdentityStillMatches = second.Identity is { } latest && latest.SongId == identity.SongId &&
            latest.ProcessId == identity.ProcessId && latest.ProcessStartUtcTicks == identity.ProcessStartUtcTicks;
    }
    var after = await ReadTrack();
    Console.WriteLine(JsonSerializer.Serialize(new
    {
        timestamp = DateTimeOffset.Now, first.Status, first.CurrentTrackMismatch, songId = first.Identity?.SongId,
        diagnostics, coldReaderMilliseconds, warmReads, trackHashBefore = before.Fingerprint, trackHashAfter = after.Fingerprint,
        nativeDurationKnown = diagnostics.NativeDurationMilliseconds is > 0,
        exactApiDurationRequired = diagnostics.NativeDurationMilliseconds == 0,
        smtcTrackStable = before.Fingerprint == after.Fingerprint, exactApiIdMatches,
        exactApiMetadataMatches, nativeIdentityStillMatches,
        elapsedMilliseconds = Stopwatch.GetElapsedTime(started).TotalMilliseconds,
        audioCaptured = false, playerControlled = false, processWritten = false,
        codeInjected = false, accountRead = false, lyricBodyRead = false, metadataBodyPersisted = false
    }, new JsonSerializerOptions { WriteIndented = true }));
}
catch (Exception error)
{
    Console.WriteLine(JsonSerializer.Serialize(new { failed = true, errorType = error.GetType().Name,
        audioCaptured = false, playerControlled = false, codeInjected = false, accountRead = false }));
    Environment.ExitCode = 1;
}
