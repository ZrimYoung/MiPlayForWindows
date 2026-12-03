using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace MiPlay.Windows.Media.Lyrics;

/// <summary>Independent metadata ranking, not proof of the native player's recording ID.</summary>
internal static class QqSongCandidateMatcher
{
    private static readonly Regex Whitespace = new(@"\s+", RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
    // Only explicit list separators are normalized. An unspaced slash in an artist's name
    // (such as AC/DC) and '&', featuring credits or version labels are preserved.
    private static readonly Regex ArtistSeparators = new(@"\s+ / \s+|\s*[/;；、]\s+|\s+[;；、]\s*|[;；、]", RegexOptions.IgnorePatternWhitespace | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));

    public static QqLyricsCandidate Evaluate(QqLyricsTrack track, QqVerifiedSong song)
    {
        ArgumentNullException.ThrowIfNull(track);
        ArgumentNullException.ThrowIfNull(song);
        if (!ValidText(track.Title) || !ValidText(track.Artist) || !ValidText(track.Album) ||
            !ValidText(song.Title) || !ValidText(song.Artist) || !ValidText(song.Album))
            return new(song, 0, "候选曲目信息无效", false);
        var title = Same(track.Title, song.Title);
        var artist = Same(track.Artist, song.Artist, artist: true);
        var album = Same(track.Album, song.Album);
        var durationValid = ValidDuration(track.DurationSeconds) && ValidDuration(song.DurationSeconds);
        var difference = durationValid ? Math.Abs(track.DurationSeconds - song.DurationSeconds) : double.PositiveInfinity;
        var validIds = song.SongId is { Length: > 0 and <= 12 } && song.SongId[0] != '0' && song.SongId.All(char.IsAsciiDigit) &&
            song.SongMid is { Length: 14 } && song.SongMid.All(char.IsAsciiLetterOrDigit);
        var strong = track.IsQq && validIds && title && artist && album && difference <= 2;
        var score = (int)Math.Round(45 * Similarity(track.Title, song.Title) +
            30 * Similarity(track.Artist, song.Artist, artist: true) + 15 * Similarity(track.Album, song.Album) +
            (difference <= 2 ? 10 : difference <= 10 ? 7 : difference <= 30 ? 3 : 0), MidpointRounding.AwayFromZero);
        score = Math.Clamp(score, 0, strong ? 100 : 99);
        var timing = durationValid ? $"时长差 {difference.ToString("0.###", CultureInfo.InvariantCulture)} 秒" : "时长缺失";
        return new(song, score, $"歌名{(title ? "一致" : "不同")} · 歌手{(artist ? "一致" : "不同")} · 专辑{(album ? "一致" : "不同")} · {timing}", strong);
    }

    public static bool IsStrongMatch(QqLyricsTrack track, QqVerifiedSong song) => Evaluate(track, song).StrongMatch;

    internal static string NormalizeText(string value) => Whitespace.Replace(value.Normalize(NormalizationForm.FormC).Trim(), " ");
    internal static string NormalizeArtist(string value) => ArtistSeparators.Replace(NormalizeText(value), " / ");
    private static bool Same(string left, string right, bool artist = false) =>
        !string.IsNullOrWhiteSpace(left) && !string.IsNullOrWhiteSpace(right) && string.Equals(
            artist ? NormalizeArtist(left) : NormalizeText(left), artist ? NormalizeArtist(right) : NormalizeText(right), StringComparison.OrdinalIgnoreCase);
    private static bool ValidDuration(double seconds) => double.IsFinite(seconds) && seconds is > 0 and <= 86400;
    private static bool ValidText(string value)
    {
        if (value is null || value.Length > 1024 || value.Any(char.IsControl)) return false;
        try { _ = value.Normalize(NormalizationForm.FormC); return true; }
        catch (ArgumentException) { return false; }
    }
    private static double Similarity(string left, string right, bool artist = false)
    {
        left = (artist ? NormalizeArtist(left) : NormalizeText(left)).ToUpperInvariant();
        right = (artist ? NormalizeArtist(right) : NormalizeText(right)).ToUpperInvariant();
        if (left.Length == 0 || right.Length == 0) return 0;
        if (left == right) return 1;
        // The expensive ranking path is bounded independently from the metadata read limit.
        // Longer names can still match exactly, but never receive approximate similarity.
        if (left.Length > 256 || right.Length > 256) return 0;
        var previous = Enumerable.Range(0, right.Length + 1).ToArray();
        var current = new int[right.Length + 1];
        for (var i = 1; i <= left.Length; i++)
        {
            current[0] = i;
            for (var j = 1; j <= right.Length; j++)
                current[j] = Math.Min(Math.Min(current[j - 1] + 1, previous[j] + 1), previous[j - 1] + (left[i - 1] == right[j - 1] ? 0 : 1));
            (previous, current) = (current, previous);
        }
        return 1 - (double)previous[right.Length] / Math.Max(left.Length, right.Length);
    }
}
