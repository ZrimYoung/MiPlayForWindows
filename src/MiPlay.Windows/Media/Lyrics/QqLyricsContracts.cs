using System.Security.Cryptography;
using System.Text;

namespace MiPlay.Windows.Media.Lyrics;

internal sealed record QqLyricsTrack(string SourceId, string Title, string Artist, string Album,
    double DurationSeconds, string BindingKey)
{
    public bool IsQq => string.Equals(SourceId, "QQMusic.exe", StringComparison.OrdinalIgnoreCase);
    // Explicit user associations retain a hash and QQ ID, never lyric text or song metadata.
    public string Fingerprint => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\u001f',
        SourceId.ToUpperInvariant(), Title, Artist, Album,
        Math.Round(DurationSeconds, 3).ToString("F3", System.Globalization.CultureInfo.InvariantCulture)))));
}

internal sealed record QqVerifiedSong(string SongId, string SongMid, string Title, string Artist,
    string Album, double DurationSeconds);

internal sealed record QqLyricsCandidate(QqVerifiedSong Song, int Score, string MatchSummary, bool StrongMatch);

internal sealed record QqCurrentSongIdentity(string SongId, string Title, string Artist, string Album,
    double DurationSeconds, int ProcessId, long ProcessStartUtcTicks, string Source = "QQ 只读播放状态");

internal sealed record QqIdentityReadResult(QqCurrentSongIdentity? Identity = null, string Status = "未读取 QQ 当前歌曲编号",
    bool CurrentTrackMismatch = false);

internal interface IQqCurrentSongIdentitySource
{
    Task<QqIdentityReadResult> ReadAsync(QqLyricsTrack track, CancellationToken cancellationToken);
}

internal sealed record QqLyricsLookupOptions(bool Enabled, bool AllowFuzzyMatch = false,
    string? CacheDirectory = null, QqVerifiedSong? ConfirmedSong = null,
    bool ReadCurrentSongId = false, bool SearchQqOnline = true, long CandidateSearchRevision = 0,
    string? SelectedSongId = null);

internal sealed record QqLyricsSnapshot(string Lrc = "", string Status = "QQ 音乐歌词未开启",
    int LineCount = 0, int WordCount = 0, string Source = "", string Confidence = "", bool Pending = false,
    bool RetainExistingOnMiss = false, IReadOnlyList<QqLyricsCandidate>? Candidates = null,
    string IdentityStatus = "", bool RevokeExisting = false)
{
    public bool HasLyrics => !string.IsNullOrEmpty(Lrc);
}

internal interface IQqLyricsResolver
{
    Task<QqLyricsSnapshot> ResolveAsync(QqLyricsTrack track, QqLyricsLookupOptions options,
        CancellationToken cancellationToken);
}
