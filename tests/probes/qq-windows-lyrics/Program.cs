using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DLNACast.Core.MiPlay;
using MiPlay.Windows.Media.Lyrics;
using Windows.Media.Control;

// Explicit, read-only developer probe. No lyrics, images, audio, account data or player commands are saved.
if (!args.Contains("--current") && !args.Contains("--reference"))
{
    Console.WriteLine("Use --current for QQ's active media snapshot, or --reference <QQ share URL / ID>. Add --fuzzy, --native-id, --no-search, --no-local-cache, or --search-candidates. Prints IDs, counts and hashes only.");
    return;
}
try
{
    using var lifetime = new CancellationTokenSource(TimeSpan.FromSeconds(25));
    using var source = new QqExactLyricsSource();
    QqVerifiedSong? song = null;
    var referenceIndex = Array.IndexOf(args, "--reference");
    if (referenceIndex >= 0)
    {
        if (referenceIndex + 1 >= args.Length) throw new ArgumentException("Reference missing.");
        song = await source.ResolveReferenceAsync(args[referenceIndex + 1], lifetime.Token);
    }
    QqLyricsTrack track;
    var current = args.Contains("--current");
    if (current)
    {
        var manager = await GlobalSystemMediaTransportControlsSessionManager.RequestAsync().AsTask(lifetime.Token);
        var qq = manager.GetSessions().Where(session => session.SourceAppUserModelId.Equals("QQMusic.exe", StringComparison.OrdinalIgnoreCase)).ToArray();
        if (qq.Length != 1) throw new InvalidOperationException("Expected exactly one native QQ media session.");
        var media = await qq[0].TryGetMediaPropertiesAsync().AsTask(lifetime.Token);
        var timeline = qq[0].GetTimelineProperties();
        track = new(qq[0].SourceAppUserModelId, media.Title, media.Artist, media.AlbumTitle,
            (timeline.EndTime - timeline.StartTime).TotalSeconds, "read-only-probe");
    }
    else
    {
        track = new("QQMusic.exe", song!.Title, song.Artist, song.Album, song.DurationSeconds, "explicit-reference-probe");
    }
    var start = Stopwatch.GetTimestamp();
    var nativeId = args.Contains("--native-id");
    var noLocalCache = args.Contains("--no-local-cache");
    var cache = noLocalCache ? Path.Combine(AppContext.BaseDirectory, "missing-probe-cache-" + Guid.NewGuid().ToString("N")) : null;
    var snapshot = await new QqLyricsResolver(source, identitySource: nativeId ? new QqNativeIdentityReader() : null)
        .ResolveAsync(track, new(true, args.Contains("--fuzzy"), CacheDirectory: cache, ConfirmedSong: song,
            ReadCurrentSongId: nativeId, SearchQqOnline: !args.Contains("--no-search"),
            CandidateSearchRevision: args.Contains("--search-candidates") ? 1 : 0), lifetime.Token);
    bool? wireRoundTrip = null;
    if (snapshot.HasLyrics)
    {
        var media = new MiPlayMediaSnapshot(track.Title, track.Artist, track.Album, "QQ Music probe",
            (int)(track.DurationSeconds * 1000), 0, false, Lyrics: snapshot.Lrc);
        var encoded = MiPlaySetMediaInfoPayloadCodec.Encode(media.ToPayload(25));
        wireRoundTrip = MiPlaySetMediaInfoPayloadCodec.TryDecode(encoded, out var decoded) &&
            decoded?.Lyrics == snapshot.Lrc && decoded.Title == track.Title;
    }
    Console.WriteLine(JsonSerializer.Serialize(new
    {
        timestamp = DateTimeOffset.Now,
        source = snapshot.Source, snapshot.Status, snapshot.Confidence,
        snapshot.IdentityStatus,
        candidates = snapshot.Candidates?.Select(value => new { value.Song.SongId, value.Song.SongMid, value.Score, value.StrongMatch }).ToArray(),
        snapshot.HasLyrics, snapshot.LineCount, snapshot.WordCount,
        utf8Bytes = Encoding.UTF8.GetByteCount(snapshot.Lrc),
        lyricSha256 = snapshot.HasLyrics ? Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(snapshot.Lrc))) : "",
        elapsedMilliseconds = Stopwatch.GetElapsedTime(start).TotalMilliseconds,
        isCurrentPlaybackSnapshot = current, explicitSongId = song?.SongId,
        nativeReadRequested = nativeId, localCacheAllowed = !noLocalCache, onlineSearchAllowed = !args.Contains("--no-search"),
        currentTrackHash = track.Fingerprint, durationSeconds = track.DurationSeconds,
        lyricWireRoundTrip = wireRoundTrip,
        audioCaptured = false, playerControlled = false, lyricsBodyPersisted = false
    }, new JsonSerializerOptions { WriteIndented = true }));
}
catch (Exception error)
{
    Console.WriteLine(JsonSerializer.Serialize(new { failed = true, errorType = error.GetType().Name }));
    Environment.ExitCode = 1;
}
