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
            Assert.True(options.QqStrictLocalLyrics);
            options.QqLyricsEnabled = true;
            options.QqStrictLocalLyrics = false;
            var reloaded = new MediaPreferences(directory);
            Assert.True(reloaded.QqLyricsEnabled);
            Assert.False(reloaded.QqStrictLocalLyrics);
            Assert.Equal("PNG", reloaded.ArtworkFormat);
            Assert.Equal(512, reloaded.MaxDimension);
            Assert.True(reloaded.AppleMusicHighResolution);
            reloaded.ResetArtwork();
            Assert.True(reloaded.QqLyricsEnabled);
            Assert.False(reloaded.QqStrictLocalLyrics);
        }
        finally { Directory.Delete(directory, true); }
    }
}
