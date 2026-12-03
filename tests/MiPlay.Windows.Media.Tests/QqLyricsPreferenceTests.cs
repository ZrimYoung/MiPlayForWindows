using MiPlay.Windows.Media;

namespace MiPlay.Windows.Media.Tests;

public sealed class QqLyricsPreferenceTests
{
    [Fact]
    public void ExistingProfileKeepsExperimentalLyricsOffWithoutLosingArtwork()
    {
        var directory = Path.Combine(Path.GetTempPath(), "MiPlay-qq-preferences-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            File.WriteAllText(Path.Combine(directory, "windows-media-preferences.json"),
                "{\"Enabled\":true,\"ArtworkFormat\":\"PNG\",\"MaxDimension\":512,\"AppleMusicHighResolution\":true}");
            var options = new MediaPreferences(directory);
            Assert.False(options.QqLyricsEnabled);
            Assert.False(options.QqAllowFuzzyLyrics);
            Assert.False(options.QqReadCurrentSongId);
            Assert.True(options.QqOnlineLyricsSearch);
            options.QqLyricsEnabled = true;
            options.QqAllowFuzzyLyrics = true;
            options.QqReadCurrentSongId = true;
            options.QqOnlineLyricsSearch = false;
            var reloaded = new MediaPreferences(directory);
            Assert.True(reloaded.QqLyricsEnabled);
            Assert.True(reloaded.QqAllowFuzzyLyrics);
            Assert.True(reloaded.QqReadCurrentSongId);
            Assert.False(reloaded.QqOnlineLyricsSearch);
            Assert.Equal("PNG", reloaded.ArtworkFormat);
            Assert.Equal(512, reloaded.MaxDimension);
            Assert.True(reloaded.AppleMusicHighResolution);
            reloaded.ResetArtwork();
            Assert.True(reloaded.QqLyricsEnabled);
            Assert.True(reloaded.QqAllowFuzzyLyrics);
            Assert.True(reloaded.QqReadCurrentSongId);
            Assert.False(reloaded.QqOnlineLyricsSearch);
        }
        finally { Directory.Delete(directory, true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LegacyLocalMatchSwitchDoesNotEnableFuzzyMatching(bool previousStrict)
    {
        var directory = Path.Combine(Path.GetTempPath(), "MiPlay-qq-preferences-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var path = Path.Combine(directory, "windows-media-preferences.json");
            File.WriteAllText(path, "{\"QqLyricsEnabled\":true,\"QqStrictLocalLyrics\":" +
                (previousStrict ? "true" : "false") + ",\"ArtworkFormat\":\"PNG\"}");
            var options = new MediaPreferences(directory);
            Assert.True(options.QqLyricsEnabled);
            Assert.False(options.QqAllowFuzzyLyrics);
            Assert.False(options.QqReadCurrentSongId);
            Assert.True(options.QqOnlineLyricsSearch);
            Assert.Equal("PNG", options.ArtworkFormat);
            options.QqAllowFuzzyLyrics = true;
            Assert.True(new MediaPreferences(directory).QqAllowFuzzyLyrics);
            Assert.DoesNotContain("QqStrictLocalLyrics", File.ReadAllText(path));
        }
        finally { Directory.Delete(directory, true); }
    }
}
