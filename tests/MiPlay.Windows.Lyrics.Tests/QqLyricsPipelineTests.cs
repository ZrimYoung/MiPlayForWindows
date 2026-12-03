using MiPlay.Windows.Media.Lyrics;

namespace MiPlay.Windows.Lyrics.Tests;

public sealed class QqLyricsPipelineTests
{
    private static readonly QqLyricsTrack Track = new("QQMusic.exe", "Song", "Singer", "Album", 235.391, "binding");

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_new_incomplete_or_locked_candidate_withdraws_previously_sent_lyrics(bool locked)
    {
        using var files = new Files();
        files.WriteOriginal("original");
        var clock = new Clock();
        var resolver = new QqLyricsResolver(appDataDirectory: files.Root, utcNow: clock.Read);
        await using var service = new QqLyricsCoordinator(resolver, () => { }, clock.Read);
        var options = new QqLyricsLookupOptions(true, false, files.Root);
        var initial = await UntilSnapshot(service, options, snapshot => snapshot.HasLyrics && !snapshot.Pending);
        Assert.Contains("original", initial.Lrc);

        var alternative = Path.Combine(files.Root, "Singer - Song - 236 - Album_qm.lrc");
        File.WriteAllText(alternative, locked ? Files.Lrc("other content") : "");
        using var inaccessible = locked ? new FileStream(alternative, FileMode.Open, FileAccess.ReadWrite, FileShare.None) : null;
        clock.Advance(30);
        service.Request(Track, options);
        var changed = await UntilSnapshot(service, options, snapshot => !snapshot.Pending);
        Assert.False(changed.HasLyrics);
        Assert.Contains("多个候选", changed.Status);
        Assert.False(changed.RetainExistingOnMiss);
    }

    [Fact]
    public async Task A_single_previously_matched_file_can_retain_lyrics_during_a_temporary_write_then_refresh()
    {
        using var files = new Files();
        files.WriteOriginal("original");
        var clock = new Clock();
        var resolver = new QqLyricsResolver(appDataDirectory: files.Root, utcNow: clock.Read);
        await using var service = new QqLyricsCoordinator(resolver, () => { }, clock.Read);
        var options = new QqLyricsLookupOptions(true, false, files.Root);
        await UntilSnapshot(service, options, snapshot => snapshot.HasLyrics && !snapshot.Pending);
        File.WriteAllText(files.OriginalPath, "");
        clock.Advance(30);
        service.Request(Track, options);
        var retained = await UntilSnapshot(service, options, snapshot => !snapshot.Pending);
        Assert.True(retained.HasLyrics);
        Assert.Contains("original", retained.Lrc);
        Assert.Contains("保留当前已验证歌词", retained.Status);

        files.WriteOriginal("updated");
        clock.Advance(3);
        service.Request(Track, options);
        var refreshed = await UntilSnapshot(service, options, snapshot => !snapshot.Pending);
        Assert.Contains("updated", refreshed.Lrc);
        Assert.DoesNotContain("original", refreshed.Lrc);
    }

    [Fact]
    public async Task Turning_fuzzy_off_immediately_withdraws_the_actual_resolver_document_and_rechecks_strictly()
    {
        using var files = new Files();
        File.WriteAllText(Path.Combine(files.Root, "Singer - Song - 280 - Album_qm.lrc"), Files.Lrc("fuzzy recording"));
        var clock = new Clock();
        var resolver = new QqLyricsResolver(appDataDirectory: files.Root, utcNow: clock.Read);
        await using var service = new QqLyricsCoordinator(resolver, () => { }, clock.Read);
        var options = new QqLyricsLookupOptions(true, true, files.Root);
        var initial = await UntilSnapshot(service, options, snapshot => snapshot.HasLyrics && !snapshot.Pending);
        Assert.Contains("模糊匹配", initial.Status);
        Assert.Contains("fuzzy recording", initial.Lrc);

        var strict = options with { AllowFuzzyMatch = false };
        Assert.False(service.Request(Track, strict).HasLyrics);
        var withdrawn = await UntilSnapshot(service, strict, snapshot => !snapshot.Pending);
        Assert.False(withdrawn.HasLyrics);
        Assert.False(withdrawn.RetainExistingOnMiss);
    }

    private static async Task<QqLyricsSnapshot> UntilSnapshot(QqLyricsCoordinator service, QqLyricsLookupOptions options,
        Func<QqLyricsSnapshot, bool> ready)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        while (true)
        {
            var snapshot = service.Request(Track, options);
            if (ready(snapshot)) return snapshot;
            await Task.Delay(5, timeout.Token);
        }
    }
    private sealed class Clock
    {
        private long ticks = new DateTimeOffset(2026, 12, 3, 0, 0, 0, TimeSpan.Zero).Ticks;
        public DateTimeOffset Read() => new(Interlocked.Read(ref ticks), TimeSpan.Zero);
        public void Advance(int seconds) => Interlocked.Add(ref ticks, TimeSpan.FromSeconds(seconds).Ticks);
    }
    private sealed class Files : IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "miplay-qq-pipeline-" + Guid.NewGuid().ToString("N"));
        public string OriginalPath => Path.Combine(Root, "Singer - Song - 235 - Album_qm.lrc");
        public Files() => Directory.CreateDirectory(Root);
        public void WriteOriginal(string text) => File.WriteAllText(OriginalPath, Lrc(text));
        public static string Lrc(string text) => "[ti:Song]\n[ar:Singer]\n[al:Album]\n[00:01.000]" + text;
        public void Dispose()
        {
            var temp = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar);
            var path = Path.GetFullPath(Root);
            if (Path.GetDirectoryName(path)?.Equals(temp, StringComparison.OrdinalIgnoreCase) == true &&
                Path.GetFileName(path).StartsWith("miplay-qq-pipeline-", StringComparison.Ordinal)) Directory.Delete(path, true);
        }
    }
}
