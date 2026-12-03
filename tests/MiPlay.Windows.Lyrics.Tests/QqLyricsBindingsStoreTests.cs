using MiPlay.Windows.Media.Lyrics;

namespace MiPlay.Windows.Lyrics.Tests;

public sealed class QqLyricsBindingsStoreTests
{
    [Fact]
    public void ExplicitCandidateCorrectionKeepsOnlyIdsAndDoesNotMasqueradeAsMetadataVerification()
    {
        WithDirectory(directory =>
        {
            var track = new QqLyricsTrack("QQMusic.exe", "private title", "private artist", "private compilation", 235, "1");
            var selected = new QqVerifiedSong("123456", "001AbCd123EfGh", track.Title, track.Artist, "private original album", 238);
            var store = new QqLyricsBindingsStore(directory);
            store.ConfirmSelection(track, selected);
            var reloaded = new QqLyricsBindingsStore(directory);
            Assert.Null(reloaded.Find(track));
            Assert.Equal(selected.SongId, reloaded.FindSelectedSongId(track));
            Assert.Null(reloaded.FindSelectedSongId(track with { Title = "next recording" }));
            Assert.DoesNotContain("private", File.ReadAllText(Path.Combine(directory, "windows-qq-lyrics-bindings.json")));
            reloaded.Remove(track);
            Assert.Null(new QqLyricsBindingsStore(directory).FindSelectedSongId(track));
        });
    }

    [Fact]
    public void ConfirmedIdSurvivesRestartWithoutPersistingSongMetadataOrBodies()
    {
        WithDirectory(directory =>
        {
            var track = new QqLyricsTrack("QQMusic.exe", "private title", "private artist", "private album", 235.391, "1:2");
            var song = new QqVerifiedSong("123456", "001AbCd123EfGh", track.Title, track.Artist, track.Album, 235);
            new QqLyricsBindingsStore(directory).Confirm(track, song);
            var text = File.ReadAllText(Path.Combine(directory, "windows-qq-lyrics-bindings.json"));
            Assert.DoesNotContain("private", text);
            var reloaded = new QqLyricsBindingsStore(directory);
            Assert.Equal(song.SongId, reloaded.Find(track)?.SongId);
            Assert.Null(reloaded.Find(track with { Album = "different version" }));
            Assert.Null(reloaded.Find(track with { DurationSeconds = 242 }));
            reloaded.Remove(track);
            Assert.Null(new QqLyricsBindingsStore(directory).Find(track));
        });
    }

    [Theory]
    [InlineData("{")]
    [InlineData("{\"bad\":{\"SongId\":null,\"SongMid\":null}}")]
    public void InvalidFileDoesNotCreateAnAssociation(string input)
    {
        WithDirectory(directory =>
        {
            File.WriteAllText(Path.Combine(directory, "windows-qq-lyrics-bindings.json"), input);
            Assert.Null(new QqLyricsBindingsStore(directory).Find(new("QQMusic.exe", "title", "artist", "album", 200, "1")));
        });
    }

    [Fact]
    public void ARejectedRecordingCannotOverwriteAnExistingConfirmation()
    {
        WithDirectory(directory =>
        {
            var track = new QqLyricsTrack("QQMusic.exe", "title", "artist", "album", 235, "1");
            var song = new QqVerifiedSong("123456", "001AbCd123EfGh", track.Title, track.Artist, track.Album, 235);
            var store = new QqLyricsBindingsStore(directory);
            store.Confirm(track, song);
            foreach (var rejected in new[] { song with { Album = "another edition" }, song with { DurationSeconds = 245 },
                song with { SongId = "1234567890123" }, song with { SongMid = "bad" } })
                Assert.Throws<ArgumentException>(() => store.Confirm(track, rejected));
            Assert.Equal(song.SongId, new QqLyricsBindingsStore(directory).Find(track)?.SongId);
        });
    }

    private static void WithDirectory(Action<string> action)
    {
        var directory = Path.Combine(Path.GetTempPath(), "MiPlay-qq-bindings-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try { action(directory); }
        finally { Directory.Delete(directory, true); }
    }
}
