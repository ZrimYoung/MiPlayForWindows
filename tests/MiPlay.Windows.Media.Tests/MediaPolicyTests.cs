using MiPlay.Windows.Media;

namespace MiPlay.Windows.Media.Tests;

public sealed class MediaPolicyTests
{
    [Fact]
    public void AppCaptureNeverFallsBackToUnrelatedCurrentPlayer()
    {
        Assert.Equal("qqmusic.exe", MediaSessionPolicy.Select("other.exe", ["other.exe", "qqmusic.exe"], ["QQMusic.exe"]));
        Assert.Null(MediaSessionPolicy.Select("other.exe", ["other.exe"], ["QQMusic.exe"]));
        Assert.Null(MediaSessionPolicy.Select("other.exe", ["other.exe"], []));
        Assert.Null(MediaSessionPolicy.Select("qqmusic-helper.exe", ["qqmusic-helper.exe"], ["qqmusic.exe"]));
    }
    [Fact]
    public void SystemCaptureFollowsCurrentAvailableSessionAndClearsAfterRemoval()
    {
        Assert.Equal("current", MediaSessionPolicy.Select("current", ["first", "current"], null));
        Assert.Equal("first", MediaSessionPolicy.Select("removed", ["first"], null));
        Assert.Null(MediaSessionPolicy.Select("removed", [], null));
    }
    [Fact]
    public void ProgressAdvancesOnlyWhenPlayingAndClampsToKnownDuration()
    {
        var anchor = DateTimeOffset.UtcNow;
        Assert.Equal(14, MediaSessionPolicy.Position(10, 100, anchor, anchor.AddSeconds(2), true, 2));
        Assert.Equal(10, MediaSessionPolicy.Position(10, 100, anchor, anchor.AddSeconds(2), false, 2));
        Assert.Equal(100, MediaSessionPolicy.Position(99, 100, anchor, anchor.AddSeconds(2), true, 1));
        Assert.Equal(10, MediaSessionPolicy.Position(10, 100, anchor.AddSeconds(2), anchor, true, 1));
        Assert.Equal(0, MediaSessionPolicy.Position(double.NaN, 100, anchor, anchor, true, 1));
        Assert.Equal(10, MediaSessionPolicy.Position(10, 100, DateTimeOffset.MinValue, anchor, true, 1));
    }
    [Fact]
    public void ArtworkContinuityRequiresSameSourceAndRecording()
    {
        var track = new MediaTrack("player", "Song", "Artist", "Album", 100);
        Assert.True(MediaSessionPolicy.SameRecording(track, track with { Artist = "", DurationSeconds = 0 }));
        Assert.False(MediaSessionPolicy.SameRecording(track, track with { SourceId = "other" }));
        Assert.False(MediaSessionPolicy.SameRecording(track, track with { DurationSeconds = 110 }));
        Assert.False(MediaSessionPolicy.SameRecording(track, track with { Title = "Next" }));
        Assert.False(MediaSessionPolicy.SameRecording(track, track with { Album = "Live" }));
    }
    [Fact]
    public void ADelayedSeekCannotApplyToAnotherTrackOrRecording()
    {
        var old = new MediaTrack("qqmusic.exe", "Song", "Artist", "Album", 100);
        Assert.True(MediaSessionPolicy.CommandMatches(old, old, old.Identity));
        Assert.False(MediaSessionPolicy.CommandMatches(old, old with { Title = "Next song" }, old.Identity));
        Assert.False(MediaSessionPolicy.CommandMatches(old, old with { DurationSeconds = 120 }, old.Identity));
        Assert.False(MediaSessionPolicy.CommandMatches(old, old with { SourceId = "other.exe" }, old.Identity));
        Assert.False(MediaSessionPolicy.CommandMatches(null, old, old.Identity));
    }
    [Fact]
    public void ProcessBirthMatchesTheSameInstantAcrossHongKongAndUtc()
    {
        var localBirth = new DateTimeOffset(2026, 11, 29, 22, 15, 0, TimeSpan.FromHours(8));
        var catalogBirth = localBirth.UtcDateTime;
        Assert.True(MediaSessionPolicy.SameProcessBirth(localBirth, new DateTimeOffset(catalogBirth)));
        Assert.False(MediaSessionPolicy.SameProcessBirth(localBirth.AddSeconds(1), new DateTimeOffset(catalogBirth)));
        Assert.True(MediaSessionPolicy.SameProcessBirth(localBirth, null));
    }
    [Fact]
    public void ASourceChangeDuringMetadataReadRevokesTheOldCommandBinding()
    {
        var before = new MediaControlBinding(10, 20, "process:42", "Song:100");
        Assert.True(MediaSessionPolicy.BindingMatches(before, before, before.Token));
        // Represents the same command resuming after its asynchronous metadata read.
        var switchedSource = before with { SourceRevision = 11, SourceKey = "process:84" };
        Assert.False(MediaSessionPolicy.BindingMatches(before, switchedSource, before.Token));
        // Disable/re-enable or replacement of the same source/session also revokes it.
        Assert.False(MediaSessionPolicy.BindingMatches(before, before with { SourceRevision = 12 }, before.Token));
    }
    [Fact]
    public void SameNamedRecordingWithDifferentDurationGetsANewScrubToken()
    {
        var oldTrack = new MediaTrack("player", "Song", "Artist", "Album", 100);
        var newTrack = oldTrack with { DurationSeconds = 120 };
        Assert.Equal(oldTrack.Identity, newTrack.Identity);
        Assert.NotEqual(oldTrack.RecordingIdentity, newTrack.RecordingIdentity);
        var oldBinding = new MediaControlBinding(10, 20, "source", oldTrack.RecordingIdentity);
        var newBinding = oldBinding with { RecordingRevision = 21, TrackKey = newTrack.RecordingIdentity };
        Assert.NotEqual(oldBinding.Token, newBinding.Token);
        Assert.False(MediaSessionPolicy.BindingMatches(oldBinding, newBinding, oldBinding.Token));
    }
    [Fact]
    public void PreferencesPersistOnlySettingsAndNormalizeUnsupportedFormat()
    {
        var directory = Path.Combine(Path.GetTempPath(), "MiPlay-media-tests-" + Guid.NewGuid().ToString("N"));
        try
        {
            var preferences = new MediaPreferences(directory, () => false) { Enabled = false, ArtworkFormat = "WebP", MaxDimension = 99999, MaxBytes = 99999999, Quality = 999, AppleMusicHighResolution = true };
            var reloaded = new MediaPreferences(directory, () => false);
            Assert.False(reloaded.Enabled); Assert.Equal("WebP", reloaded.ArtworkFormat);
            Assert.True(reloaded.AppleMusicHighResolution);
            Assert.Equal(2048, reloaded.MaxDimension); Assert.Equal(1024 * 1024, reloaded.MaxBytes); Assert.Equal(100, reloaded.Quality);
            Assert.Equal(new[] { "JPEG", "PNG" }, reloaded.AvailableFormats);
            var text = File.ReadAllText(Path.Combine(directory, "windows-media-preferences.json"));
            Assert.DoesNotContain("Title", text); Assert.DoesNotContain("ArtworkBase64", text);
            reloaded.ResetArtwork(); Assert.Equal(1024, reloaded.MaxDimension); Assert.False(reloaded.Enabled);
            Assert.False(reloaded.AppleMusicHighResolution);
        }
        finally { if (Directory.Exists(directory)) Directory.Delete(directory, true); }
    }
    [Fact]
    public void LegacyMediaPreferencesDoNotEnableNetworkEnhancement()
    {
        var directory = Path.Combine(Path.GetTempPath(), "MiPlay-media-legacy-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(directory);
            File.WriteAllText(Path.Combine(directory, "windows-media-preferences.json"), "{\"ArtworkFormat\":\"PNG\",\"MaxDimension\":512}");
            var preferences = new MediaPreferences(directory);
            Assert.False(preferences.AppleMusicHighResolution); Assert.Equal("PNG", preferences.ArtworkFormat);
            Assert.Equal(512, preferences.MaxDimension);
        }
        finally { if (Directory.Exists(directory)) Directory.Delete(directory, true); }
    }
}
