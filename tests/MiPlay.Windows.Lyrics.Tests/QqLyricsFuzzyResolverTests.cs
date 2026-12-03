using System.Text;
using MiPlay.Windows.Media.Lyrics;

namespace MiPlay.Windows.Lyrics.Tests;

public sealed class QqLyricsFuzzyResolverTests
{
    private static readonly QqLyricsTrack Track = new("QQMusic.exe", "Song", "Singer", "Album", 235.391, "binding");

    [Fact]
    public async Task Enabled_alone_automatically_reads_strict_cache_without_an_explicit_ID_or_local_opt_in()
    {
        using var files = new Cache();
        files.Lrc("Singer - Song - 235 - Album_qm.lrc", "strict");
        var options = new QqLyricsLookupOptions(true) with { CacheDirectory = files.Root };
        Assert.False(options.AllowFuzzyMatch);
        var result = await files.Resolver.ResolveAsync(Track, options, default);
        Assert.True(result.HasLyrics);
        Assert.Contains("严格匹配", result.Status);
        Assert.Equal("曲目、专辑、时长和内容严格校验", result.Confidence);
    }

    [Fact]
    public async Task Fuzzy_accepts_different_duration_and_late_tail_without_stretching_or_reapplying_offset()
    {
        using var files = new Cache();
        files.Lrc("Singer - Song - 300 - Album_qm.lrc", "[offset:100]\n[00:01.123]first\n[05:20.007]tail", timed: true);
        Assert.False((await files.Resolve(Track, false)).HasLyrics);
        var result = await files.Resolve(Track, true);
        Assert.True(result.HasLyrics);
        Assert.Contains("模糊匹配", result.Status);
        Assert.Contains("模糊匹配", result.Confidence);
        Assert.Contains("未严格确认时长及候选内容", result.Confidence);
        Assert.Contains("时间轴未拉伸", result.Confidence);
        Assert.Equal("[00:01.023]first\n[05:19.907]tail\n", result.Lrc);
    }

    [Fact]
    public async Task Fuzzy_does_not_weaken_a_successful_strict_result()
    {
        using var files = new Cache();
        files.Lrc("Singer - Song - 235 - Album_qm.lrc", "strict");
        files.Lrc("Singer - Song - 300 - Album_qm.qrc", "far alternative");
        var result = await files.Resolve(Track, true);
        Assert.Contains("strict", result.Lrc);
        Assert.Contains("严格匹配", result.Status);
        Assert.DoesNotContain("模糊", result.Confidence);
    }

    [Fact]
    public async Task Fuzzy_picks_nearest_duration_even_when_a_farther_QRC_or_newer_file_exists()
    {
        using var files = new Cache();
        var farther = files.Lrc("Singer - Song - 250 - Album_qm.qrc", "far QRC");
        var nearer = files.Lrc("Singer - Song - 230 - Album_qm.lrc", "near LRC");
        File.SetLastWriteTimeUtc(farther, DateTime.UtcNow.AddDays(1));
        File.SetLastWriteTimeUtc(nearer, DateTime.UtcNow.AddDays(-1));
        var result = await files.Resolve(Track, true);
        Assert.Equal("[00:01.000]near LRC\n", result.Lrc);
        Assert.Contains("模糊匹配", result.Status);
    }

    [Fact]
    public async Task Fuzzy_conflicting_candidates_use_QRC_then_fixed_filename_order_independent_of_creation_and_mtime()
    {
        using var files = new Cache();
        var lrc = files.Lrc("Singer - Song - 236 - Album_qm.lrc", "LRC conflict");
        var lexicalLast = files.Lrc("Singer - Song - 236 - Album_qm.qrc", "QRC lexical last");
        var lexicalFirst = files.Lrc("Singer - Song - 235 - Album_qm.qrc", "QRC lexical first");
        File.SetLastWriteTimeUtc(lrc, DateTime.UtcNow.AddDays(2));
        File.SetLastWriteTimeUtc(lexicalLast, DateTime.UtcNow.AddDays(1));
        File.SetLastWriteTimeUtc(lexicalFirst, DateTime.UtcNow.AddDays(-1));
        var track = Track with { DurationSeconds = 235.5 };
        Assert.False((await files.Resolve(track, false)).HasLyrics);
        Assert.Equal("[00:01.000]QRC lexical first\n", (await files.Resolve(track, true)).Lrc);
        File.SetLastWriteTimeUtc(lexicalLast, DateTime.UtcNow.AddDays(-2));
        File.SetLastWriteTimeUtc(lexicalFirst, DateTime.UtcNow.AddDays(3));
        Assert.Equal("[00:01.000]QRC lexical first\n", (await files.Resolve(track, true)).Lrc);
    }

    [Fact]
    public async Task Fuzzy_can_skip_unreadable_or_invalid_alternatives_but_only_choose_a_fully_matching_document()
    {
        using var files = new Cache();
        File.WriteAllText(Path.Combine(files.Root, "Singer - Song - 235 - Album_qm.qrc"), "");
        files.Lrc("Singer - Song - 236 - Album_qm.qrc", "wrong album", album: "Album (Encore)");
        files.Lrc("Singer - Song - 250 - Album_qm.lrc", "eligible");
        Assert.False((await files.Resolve(Track, false)).HasLyrics);
        var result = await files.Resolve(Track, true);
        Assert.Equal("[00:01.000]eligible\n", result.Lrc);
        Assert.Contains("模糊匹配", result.Status);
    }

    [Theory]
    [InlineData("Song (Live)", "Singer", "Album")]
    [InlineData("Song", "Singer & Guest", "Album")]
    [InlineData("Song", "Singer", "Album (Deluxe)")]
    [InlineData("", "Singer", "Album")]
    [InlineData("Song", "", "Album")]
    [InlineData("Song", "Singer", "")]
    public async Task Fuzzy_still_requires_all_three_decoded_fields_even_if_filename_claims_a_match(string title, string artist, string album)
    {
        using var files = new Cache();
        files.Lrc("Singer - Song - 300 - Album_qm.lrc", "mismatch", title: title, artist: artist, album: album);
        var result = await files.Resolve(Track, true);
        Assert.False(result.HasLyrics);
        Assert.False(result.RetainExistingOnMiss);
    }

    [Theory]
    [InlineData("Singer - Song (Live) - 300 - Album_qm.lrc")]
    [InlineData("Singer & Guest - Song - 300 - Album_qm.lrc")]
    [InlineData("Singer - Song - 300 - Album (Deluxe)_qm.lrc")]
    public async Task Fuzzy_still_requires_all_three_filename_fields_and_keeps_version_labels(string filename)
    {
        using var files = new Cache();
        files.Lrc(filename, "metadata alone cannot prove this filename");
        Assert.False((await files.Resolve(Track, true)).HasLyrics);
    }

    [Fact]
    public async Task Unknown_duration_needs_fuzzy_and_uses_original_timing_and_QRC_preference()
    {
        using var files = new Cache();
        files.Lrc("Singer - Song - 300 - Album_qm.lrc", "LRC");
        files.Lrc("Singer - Song - 700 - Album_qm.qrc", "[12:34.567]original time", timed: true);
        var unknown = Track with { DurationSeconds = 0 };
        Assert.False((await files.Resolve(unknown, false)).HasLyrics);
        var result = await files.Resolve(unknown, true);
        Assert.Equal("[12:34.567]original time\n", result.Lrc);
        Assert.Contains("模糊匹配", result.Status);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(86401)]
    public async Task Fuzzy_does_not_turn_invalid_track_duration_values_into_unknown_duration(double duration)
    {
        using var files = new Cache();
        files.Lrc("Singer - Song - 300 - Album_qm.lrc", "line");
        Assert.False((await files.Resolve(Track with { DurationSeconds = duration }, true)).HasLyrics);
    }

    [Theory]
    [InlineData("[1440:00.001]outside absolute day limit")]
    [InlineData("[00:01.000]bad\0control")]
    [InlineData("[00:90.000]bad seconds")]
    public async Task Fuzzy_retains_absolute_time_and_format_limits(string body)
    {
        using var files = new Cache();
        files.Lrc("Singer - Song - 300 - Album_qm.lrc", body, timed: true);
        var result = await files.Resolve(Track, true);
        Assert.False(result.HasLyrics);
        Assert.False(result.RetainExistingOnMiss);
    }

    [Fact]
    public async Task Fuzzy_retains_complete_document_size_limit_and_can_choose_the_next_safe_candidate()
    {
        using var files = new Cache();
        files.Lrc("Singer - Song - 300 - Album_qm.qrc", new string('中', 6000));
        Assert.False((await files.Resolve(Track, true)).HasLyrics);
        files.Lrc("Singer - Song - 301 - Album_qm.lrc", "small complete document");
        // A fresh resolver avoids the intentional directory-index throttle after adding a new file.
        var resolver = new QqLyricsResolver(appDataDirectory: files.Root);
        var result = await resolver.ResolveAsync(Track, new(true, true, files.Root), default);
        Assert.Equal("[00:01.000]small complete document\n", result.Lrc);
    }

    [Fact]
    public async Task Fuzzy_keeps_candidate_budget_and_does_not_decode_an_unbounded_catalog()
    {
        using var files = new Cache();
        for (var index = 0; index < 17; index++)
            files.Lrc($"Singer - Song - {300 + index} - Album_qm.lrc", "line");
        var decoded = 0;
        var resolver = new QqLyricsResolver((QqExactLyricsSource?)null, bytes => { decoded++; return QqLyricsDecoder.Decode(bytes); });
        var result = await resolver.ResolveAsync(Track, new(true, true, files.Root), default);
        Assert.False(result.HasLyrics);
        Assert.Contains("候选过多", result.Status);
        Assert.Equal(0, decoded);
    }

    private sealed class Cache : IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "miplay-qq-fuzzy-" + Guid.NewGuid().ToString("N"));
        public QqLyricsResolver Resolver { get; }
        public Cache() { Directory.CreateDirectory(Root); Resolver = new(appDataDirectory: Root); }
        public string Lrc(string name, string body, bool timed = false, string title = "Song", string artist = "Singer", string album = "Album")
        {
            var path = Path.Combine(Root, name);
            File.WriteAllText(path, $"[ti:{title}]\n[ar:{artist}]\n[al:{album}]\n" + (timed ? body : "[00:01.000]" + body), Encoding.UTF8);
            return path;
        }
        public Task<QqLyricsSnapshot> Resolve(QqLyricsTrack track, bool fuzzy) =>
            Resolver.ResolveAsync(track, new(true, fuzzy, Root), default);
        public void Dispose()
        {
            var temp = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar);
            var resolved = Path.GetFullPath(Root);
            if (Path.GetDirectoryName(resolved)?.Equals(temp, StringComparison.OrdinalIgnoreCase) == true &&
                Path.GetFileName(resolved).StartsWith("miplay-qq-fuzzy-", StringComparison.Ordinal)) Directory.Delete(resolved, true);
        }
    }
}
