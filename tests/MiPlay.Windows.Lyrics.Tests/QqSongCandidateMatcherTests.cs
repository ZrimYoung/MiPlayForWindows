using MiPlay.Windows.Media.Lyrics;

namespace MiPlay.Windows.Lyrics.Tests;

public sealed class QqSongCandidateMatcherTests
{
    private static readonly QqLyricsTrack Track = new("QQMusic.exe", "Test Song", "Artist A / Artist B", "Test Album", 200, "binding");
    private static readonly QqVerifiedSong Song = new("1234567", "001AbCdE123456", "Test Song", "Artist A / Artist B", "Test Album", 200);

    [Fact]
    public void CompleteExactMetadataIsStrongButSummaryDoesNotClaimCurrentId()
    {
        var result = QqSongCandidateMatcher.Evaluate(Track, Song);
        Assert.True(result.StrongMatch);
        Assert.Equal(100, result.Score);
        Assert.Contains("歌名一致", result.MatchSummary);
        Assert.DoesNotContain("已确认", result.MatchSummary);
        Assert.DoesNotContain("ID", result.MatchSummary);
    }

    [Theory]
    [InlineData(198, true)] [InlineData(202, true)] [InlineData(197.999, false)] [InlineData(202.001, false)]
    [InlineData(0, false)] [InlineData(double.NaN, false)] [InlineData(double.PositiveInfinity, false)]
    public void StrongDurationBoundaryIsTwoSecondsAndMissingDurationNeverStrong(double duration, bool expected) =>
        Assert.Equal(expected, QqSongCandidateMatcher.IsStrongMatch(Track, Song with { DurationSeconds = duration }));

    [Theory]
    [InlineData("Test Song (Live)")] [InlineData("Test Song (Remix)")] [InlineData("Test Song (Explicit)")]
    [InlineData("Test Song - Acoustic")] [InlineData("Test Song (Taylor's Version)")]
    public void VersionsAreNeverRemovedToCreateAStrongMatch(string title)
    {
        var result = QqSongCandidateMatcher.Evaluate(Track, Song with { Title = title });
        Assert.False(result.StrongMatch);
        Assert.InRange(result.Score, 0, 99);
    }

    [Theory]
    [InlineData("Artist A;Artist B")] [InlineData("Artist A；Artist B")] [InlineData("Artist A、Artist B")]
    [InlineData(" Artist A  /  Artist B ")]
    public void DeterministicArtistListSeparatorsAndWhitespaceMayMatch(string artist) =>
        Assert.True(QqSongCandidateMatcher.IsStrongMatch(Track, Song with { Artist = artist }));

    [Fact]
    public void ArtistOrderAndLiteralArtistPunctuationRemainSignificant()
    {
        Assert.False(QqSongCandidateMatcher.IsStrongMatch(Track, Song with { Artist = "Artist B / Artist A" }));
        Assert.False(QqSongCandidateMatcher.IsStrongMatch(Track, Song with { Artist = "Artist A & Artist B" }));
        Assert.False(QqSongCandidateMatcher.IsStrongMatch(Track with { Artist = "AC/DC" }, Song with { Artist = "AC / DC" }));
    }

    [Fact]
    public void OnlyCaseWhitespaceAndCanonicalUnicodeAreNormalized()
    {
        Assert.True(QqSongCandidateMatcher.IsStrongMatch(Track with { Title = " CAFÉ  Song " }, Song with { Title = "cafe\u0301 song" }));
        Assert.False(QqSongCandidateMatcher.IsStrongMatch(Track with { Title = "Ａ" }, Song with { Title = "A" }));
        Assert.False(QqSongCandidateMatcher.IsStrongMatch(Track, Song with { Album = "Test Album (Deluxe)" }));
    }

    [Fact]
    public void IncompleteOrInvalidIdentityCannotBecomeStrong()
    {
        foreach (var song in new[] { Song with { Album = "" }, Song with { SongId = "not-an-id" }, Song with { SongMid = "bad" }, Song with { Title = "\ud800" }, Song with { Artist = "x\0y" } })
            Assert.False(QqSongCandidateMatcher.IsStrongMatch(Track, song));
        Assert.False(QqSongCandidateMatcher.IsStrongMatch(Track with { SourceId = "Browser.exe" }, Song));
    }

    [Fact]
    public void NearerMetadataRanksHigherAndAllScoresAreBounded()
    {
        var close = QqSongCandidateMatcher.Evaluate(Track, Song with { Album = "Test Album Deluxe" });
        var distant = QqSongCandidateMatcher.Evaluate(Track, Song with { Title = "Elsewhere", Artist = "Other", Album = "Unknown", DurationSeconds = 300 });
        Assert.True(close.Score > distant.Score);
        Assert.InRange(close.Score, 0, 99);
        Assert.InRange(distant.Score, 0, 99);
    }
}
