using System.Globalization;
using System.Text.Json;
using MiPlay.Core.Audio;
using MiPlay.Windows.Audio;

namespace MiPlay.Windows.Audio.Tests;

public sealed class TrackLoudnessStoreTests
{
    [Fact]
    public void RecordingKeyDoesNotDependOnPositionOrPlayingState()
    {
        var initial = Bind(position: 0, playing: true);
        var progressed = Bind(position: 123.456, playing: false);
        Assert.Equal(initial.Key, progressed.Key);
        Assert.Equal(64, initial.Key.Length);
        Assert.All(initial.Key, character => Assert.True(character is >= '0' and <= '9' or >= 'A' and <= 'F'));
        Assert.Equal("Private song title", initial.Title);
        Assert.Equal(123.456, progressed.PositionSeconds);
        Assert.False(progressed.Playing);
    }

    [Fact]
    public void SourceTitleArtistAlbumDurationAndCaptureContextEachSeparateRecordings()
    {
        var initial = Bind().Key;
        var variants = new[]
        {
            Bind(source: "another player"), Bind(title: "another title"), Bind(artist: "another artist"),
            Bind(album: "another album"), Bind(duration: 181.5), Bind(context: "capture:another endpoint"),
        };
        foreach (var variant in variants) Assert.NotEqual(initial, variant.Key);
        Assert.Equal(variants.Length, variants.Select(variant => variant.Key).Distinct().Count());
        // Array serialization keeps identity fields unambiguous even when their text contains separators.
        Assert.NotEqual(Bind(title: "a\u001fb", artist: "c").Key, Bind(title: "a", artist: "b\u001fc").Key);
    }

    [Fact]
    public void DurationRoundingAndIdentityAreIndependentOfCurrentCulture()
    {
        var previous = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("en-US");
            var english = Bind(duration: 180.11);
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("fr-FR");
            var french = Bind(duration: 180.14);
            Assert.Equal(english.Key, french.Key);
            Assert.NotEqual(english.Key, Bind(duration: 180.21).Key);
        }
        finally { CultureInfo.CurrentCulture = previous; }
    }

    [Theory]
    [InlineData(null, "title", 180, 0)]
    [InlineData("", "title", 180, 0)]
    [InlineData(" \t", "title", 180, 0)]
    [InlineData("player", null, 180, 0)]
    [InlineData("player", " \t", 180, 0)]
    [InlineData("player", "title", double.NaN, 0)]
    [InlineData("player", "title", double.PositiveInfinity, 0)]
    [InlineData("player", "title", 180, double.NegativeInfinity)]
    [InlineData("player", "title", 180, double.NaN)]
    public void IncompleteOrNonfiniteSystemMetadataDoesNotCreateAnIdentity(string? source, string? title,
        double duration, double position) => Assert.Null(TrackLoudnessBinding.Create(source!, title!, "artist", "album",
            duration, position, true, "capture-context"));

    [Fact]
    public void NegativeTimelineValuesAreClampedForPresentationWithoutChangingRecordingIdentity()
    {
        var value = Bind(duration: -10, position: -3);
        Assert.Equal(0, value.DurationSeconds);
        Assert.Equal(0, value.PositionSeconds);
        Assert.Equal(value.Key, Bind(duration: -10, position: 100).Key);
    }

    [Fact]
    public async Task OptionsAndScalarMeasurementsSurviveAtomicReplacement()
    {
        using var directory = new TemporaryDirectory();
        var store = new TrackLoudnessStore(directory.Path);
        Assert.Null(store.Load());
        var key = Bind().Key;
        var first = new TrackLoudnessState(new(true, -19.5, .5, 7.5),
            [new(key, TrackLoudnessKind.Multichannel, 4.25)],
            [new(key, "0,1,2,3,4,5", -25.5, .31, 180, 180)]);
        Assert.True(await store.SaveAsync(first));
        var read = Assert.IsType<TrackLoudnessState>(new TrackLoudnessStore(directory.Path).Load());
        Assert.Equal(first.Options, read.Options);
        Assert.Equal(first.Overrides, read.Overrides);
        Assert.Equal(first.Measurements, read.Measurements);
        Assert.False(File.Exists(System.IO.Path.Combine(directory.Path, "track-loudness.json.tmp")));

        var replacement = first with { Options = first.Options with { TargetLufs = -17 }, Overrides = [] };
        Assert.True(await store.SaveAsync(replacement));
        read = Assert.IsType<TrackLoudnessState>(new TrackLoudnessStore(directory.Path).Load());
        Assert.Equal(replacement.Options, read.Options);
        Assert.Empty(read.Overrides);
        Assert.Equal(first.Measurements, read.Measurements);
        Assert.Equal("", store.Status);
        Assert.Equal(["track-loudness.json"], Directory.GetFiles(directory.Path).Select(System.IO.Path.GetFileName));
    }

    [Fact]
    public async Task SavedFactoryIdentitiesContainNoSongMetadataArtworkOrAudio()
    {
        using var directory = new TemporaryDirectory();
        const string player = "Private source application";
        const string title = "Unpublished private song";
        const string artist = "Private Artist";
        const string album = "Private Album";
        const string context = "Private endpoint identity";
        var binding = TrackLoudnessBinding.Create(player, title, artist, album, 180, 0, true, context)!;
        var engine = new TrackLoudnessProcessor();
        engine.SetOptions(new(true));
        engine.UpdateTrack(binding);
        engine.SetTrackKind(TrackLoudnessKind.Multichannel);
        engine.SetManualGain(3.5);
        var store = new TrackLoudnessStore(directory.Path);
        Assert.True(await store.SaveAsync(engine.ExportState()));
        var saved = await File.ReadAllTextAsync(System.IO.Path.Combine(directory.Path, "track-loudness.json"));
        foreach (var forbidden in new[] { player, title, artist, album, context }) Assert.DoesNotContain(forbidden, saved);
        using var document = JsonDocument.Parse(saved);
        var root = document.RootElement;
        Assert.Equal(new[] { "Options", "Overrides", "Measurements" }, root.EnumerateObject().Select(property => property.Name));
        var entry = Assert.Single(root.GetProperty("Overrides").EnumerateArray());
        Assert.Equal(binding.Key, entry.GetProperty("TrackKey").GetString());
        Assert.Equal(new[] { "TrackKey", "Kind", "ManualGainDb" }, entry.EnumerateObject().Select(property => property.Name));
        Assert.Empty(root.GetProperty("Measurements").EnumerateArray());
    }

    [Theory]
    [InlineData("{invalid JSON")]
    [InlineData("{\"Options\":\"invalid shape\"}")]
    [InlineData("{\"Options\": {\"TargetLufs\": NaN}}")]
    public async Task CorruptOrWrongShapeJsonIsIgnoredAndCanBeReplaced(string json)
    {
        using var directory = new TemporaryDirectory();
        var file = System.IO.Path.Combine(directory.Path, "track-loudness.json");
        await File.WriteAllTextAsync(file, json);
        var store = new TrackLoudnessStore(directory.Path);
        Assert.Null(store.Load());
        Assert.NotEmpty(store.Status);
        Assert.True(await store.SaveAsync(new(new(), [], [])));
        Assert.Equal("", store.Status);
        Assert.NotNull(store.Load());
    }

    [Fact]
    public async Task OversizedJsonIsIgnoredEvenWhenItsJsonSyntaxIsValid()
    {
        using var directory = new TemporaryDirectory();
        var file = System.IO.Path.Combine(directory.Path, "track-loudness.json");
        await File.WriteAllTextAsync(file, "{\"unknown\":\"" + new string('a', 2 * 1024 * 1024) + "\"}");
        var store = new TrackLoudnessStore(directory.Path);
        Assert.Null(store.Load());
        Assert.True(await store.SaveAsync(new(new(true), [], [])));
        Assert.True(Assert.IsType<TrackLoudnessState>(store.Load()).Options.Enabled);
    }

    [Fact]
    public async Task InaccessibleProfilePathReturnsARecoverableSaveFailure()
    {
        using var directory = new TemporaryDirectory();
        var file = System.IO.Path.Combine(directory.Path, "not-a-directory");
        await File.WriteAllTextAsync(file, "preserve existing file");
        var store = new TrackLoudnessStore(file);
        Assert.False(await store.SaveAsync(new(new(), [], [])));
        Assert.NotEmpty(store.Status);
        Assert.Equal("preserve existing file", await File.ReadAllTextAsync(file));
    }

    private static TrackLoudnessTrack Bind(string source = "Private source", string title = "Private song title",
        string artist = "Private singer", string album = "Private album", double duration = 180.5,
        double position = 0, bool playing = true, string context = "capture:endpoint") =>
        TrackLoudnessBinding.Create(source, title, artist, album, duration, position, playing, context)!;

    private sealed class TemporaryDirectory : IDisposable
    {
        internal string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "MiPlay-LoudnessStore-" + Guid.NewGuid().ToString("N"));
        internal TemporaryDirectory() => Directory.CreateDirectory(Path);
        public void Dispose() => Directory.Delete(Path, true);
    }
}
