using System.Text;
using MiPlay.Windows.Media.Lyrics;

namespace MiPlay.Windows.Lyrics.Tests;

public sealed class QqLyricsResolverTests
{
    private static readonly QqLyricsTrack Track = new("QQMusic.exe", "Song", "Singer", "Album", 235.391, "binding");
    private static readonly QqLyricsLookupOptions Enabled = new(true, false);

    [Fact]
    public async Task Reads_only_the_complete_recording_and_retains_original_millisecond_times()
    {
        using var files = new CacheFixture();
        files.Lrc("Singer - Song - 235 - Album_qm.lrc", "Song", "Singer", "Album", "[00:01.123]first\n[03:40.007]last");
        var result = await files.Resolve(Track);
        Assert.True(result.HasLyrics);
        Assert.Equal(2, result.LineCount);
        Assert.Contains("[00:01.123]first", result.Lrc);
        Assert.Contains("[03:40.007]last", result.Lrc);
        Assert.Contains("严格匹配", result.Status);
    }

    [Fact]
    public async Task Non_QQ_source_never_opens_or_decodes_a_matching_cache()
    {
        using var files = new CacheFixture();
        var calls = 0;
        var resolver = new QqLyricsResolver((QqExactLyricsSource?)null, _ => { calls++; throw new InvalidOperationException(); }, files.Root, null);
        var result = await resolver.ResolveAsync(Track with { SourceId = "browser.exe" }, Enabled with { CacheDirectory = files.Cache }, default);
        Assert.False(result.HasLyrics);
        Assert.Equal(0, calls);
    }

    [Fact]
    public async Task All_track_metadata_is_required_before_matching()
    {
        using var files = new CacheFixture();
        var result = await files.Resolve(Track with { Album = "" });
        Assert.False(result.HasLyrics);
        Assert.Contains("完整曲目信息", result.Status);
    }

    [Fact]
    public async Task Version_labels_are_not_removed_to_find_a_nearby_recording()
    {
        using var files = new CacheFixture();
        files.Lrc("Singer - Song - 235 - Album_qm.lrc", "Song", "Singer", "Album", "[00:01.000]line");
        Assert.False((await files.Resolve(Track with { Title = "Song (Live)" })).HasLyrics);
        Assert.False((await files.Resolve(Track with { Album = "Album (Deluxe)" })).HasLyrics);
    }

    [Fact]
    public async Task Separators_inside_artist_or_title_and_filename_invalid_characters_are_not_misparsed()
    {
        using var files = new CacheFixture();
        var track = Track with { Artist = "Singer - Guest", Title = "Song - Part 2", Album = "Album: Deluxe" };
        files.Lrc("Singer - Guest - Song - Part 2 - 235 - Album_ Deluxe_qm.lrc", track.Title, track.Artist, track.Album, "[00:01.000]line");
        Assert.True((await files.Resolve(track)).HasLyrics);
    }

    [Fact]
    public async Task Decoded_album_must_match_even_when_filename_claims_the_correct_album()
    {
        using var files = new CacheFixture();
        files.Lrc("Singer - Song - 235 - Album (Encore)_qm.lrc", "Song", "Singer", "Album", "[00:01.000]line");
        var result = await files.Resolve(Track with { Album = "Album (Encore)" });
        Assert.False(result.HasLyrics);
        Assert.False(result.RetainExistingOnMiss);
        Assert.Contains("未通过校验", result.Status);
    }

    [Fact]
    public async Task Duplicate_candidates_with_identical_timed_content_are_unambiguous()
    {
        using var files = new CacheFixture();
        files.Lrc("Singer - Song - 235 - Album_qm.lrc", "Song", "Singer", "Album", "[00:01.000]line");
        files.Lrc("Singer - Song - 236 - Album_qm.lrc", "Song", "Singer", "Album", "[00:01.000]line");
        Assert.True((await files.Resolve(Track)).HasLyrics);
    }

    [Fact]
    public async Task Any_conflicting_candidate_prevents_sending_instead_of_picking_the_first()
    {
        using var files = new CacheFixture();
        files.Lrc("Singer - Song - 235 - Album_qm.lrc", "Song", "Singer", "Album", "[00:01.000]one");
        files.Lrc("Singer - Song - 236 - Album_qm.lrc", "Song", "Singer", "Album", "[00:02.000]two");
        var result = await files.Resolve(Track);
        Assert.False(result.HasLyrics);
        Assert.False(result.RetainExistingOnMiss);
        Assert.Contains("内容冲突", result.Status);
    }

    [Fact]
    public async Task An_invalid_alternative_cannot_be_ignored_to_make_a_valid_one_appear_unique()
    {
        using var files = new CacheFixture();
        files.Lrc("Singer - Song - 235 - Album_qm.lrc", "Song", "Singer", "Album", "[00:01.000]one");
        files.Lrc("Singer - Song - 236 - Album_qm.lrc", "Song", "Singer", "Another album", "[00:02.000]two");
        Assert.False((await files.Resolve(Track)).HasLyrics);
    }

    [Fact]
    public async Task Same_line_QRC_and_centisecond_LRC_choose_the_word_timed_document()
    {
        using var files = new CacheFixture();
        File.WriteAllBytes(Path.Combine(files.Cache, "Singer - Song - 235 - Album_qm.qrc"), [1]);
        File.WriteAllBytes(Path.Combine(files.Cache, "Singer - Song - 235 - Album_qm.lrc"), [2]);
        var qrc = new QqDecodedLyrics("Song", "Singer", "Album", 0,
            [new QqLyricLine(1003, 2000, "line", [new QqLyricWord(1003, 2000, "line")])]);
        var lrc = new QqDecodedLyrics("Song", "Singer", "Album", 0,
            [new QqLyricLine(1000, null, "line", [])]);
        var resolver = new QqLyricsResolver((QqExactLyricsSource?)null, bytes => bytes.Span[0] == 1 ? qrc : lrc, files.Root, null);
        var result = await resolver.ResolveAsync(Track, Enabled with { CacheDirectory = files.Cache }, default);
        Assert.True(result.HasLyrics);
        Assert.Equal(1, result.WordCount);
        Assert.Contains("[00:01.003]line", result.Lrc);
    }

    [Fact]
    public async Task Impossible_timeline_and_wrong_duration_are_rejected()
    {
        using var files = new CacheFixture();
        files.Lrc("Singer - Song - 235 - Album_qm.lrc", "Song", "Singer", "Album", "[04:10.000]beyond duration");
        Assert.False((await files.Resolve(Track)).HasLyrics);
        Assert.False((await files.Resolve(Track with { DurationSeconds = 220 })).HasLyrics);
    }

    [Fact]
    public async Task Two_wordless_QRC_documents_with_different_line_end_times_still_conflict()
    {
        using var files = new CacheFixture();
        File.WriteAllBytes(Path.Combine(files.Cache, "Singer - Song - 235 - Album_qm.qrc"), [1]);
        File.WriteAllBytes(Path.Combine(files.Cache, "Singer - Song - 236 - Album_qm.qrc"), [2]);
        var resolver = new QqLyricsResolver((QqExactLyricsSource?)null, bytes =>
            new QqDecodedLyrics("Song", "Singer", "Album", 0,
                [new QqLyricLine(1000, bytes.Span[0] == 1 ? 2000 : 3000, "same text", [])]), files.Root, null);
        var result = await resolver.ResolveAsync(Track, Enabled with { CacheDirectory = files.Cache }, default);
        Assert.False(result.HasLyrics);
        Assert.Contains("内容冲突", result.Status);
    }

    [Fact]
    public async Task Empty_file_is_a_retryable_in_progress_write()
    {
        using var files = new CacheFixture();
        File.WriteAllBytes(Path.Combine(files.Cache, "Singer - Song - 235 - Album_qm.qrc"), []);
        var result = await files.Resolve(Track);
        Assert.False(result.HasLyrics);
        Assert.True(result.RetainExistingOnMiss);
    }

    [Fact]
    public async Task Oversized_file_is_not_treated_as_a_transient_update()
    {
        using var files = new CacheFixture();
        File.WriteAllBytes(Path.Combine(files.Cache, "Singer - Song - 235 - Album_qm.qrc"), new byte[512 * 1024 + 1]);
        var result = await files.Resolve(Track);
        Assert.False(result.HasLyrics);
        Assert.False(result.RetainExistingOnMiss);
    }

    [Fact]
    public async Task Uses_only_the_cache_path_discovered_from_QQ_configuration()
    {
        using var files = new CacheFixture();
        var ini = Path.Combine(files.Root, "Tencent", "QQMusic", "WebkitCachePath.ini");
        Directory.CreateDirectory(Path.GetDirectoryName(ini)!);
        File.WriteAllText(ini, "[Webkit]\nPath=" + Path.Combine(files.Root, "WebkitCache"));
        files.Lrc("Singer - Song - 235 - Album_qm.lrc", "Song", "Singer", "Album", "[00:01.000]line");
        var result = await new QqLyricsResolver(appDataDirectory: files.Root).ResolveAsync(Track, Enabled, default);
        Assert.True(result.HasLyrics);
    }

    [Fact]
    public async Task Newly_written_cache_retries_after_the_index_throttle_without_restart()
    {
        using var files = new CacheFixture();
        var time = DateTimeOffset.UtcNow;
        var resolver = new QqLyricsResolver(appDataDirectory: files.Root, utcNow: () => time);
        var options = Enabled with { CacheDirectory = files.Cache };
        Assert.False((await resolver.ResolveAsync(Track, options, default)).HasLyrics);
        files.Lrc("Singer - Song - 235 - Album_qm.lrc", "Song", "Singer", "Album", "[00:01.000]late lyric");
        Assert.False((await resolver.ResolveAsync(Track, options, default)).HasLyrics);
        time += TimeSpan.FromSeconds(3);
        Assert.True((await resolver.ResolveAsync(Track, options, default)).HasLyrics);
    }

    [Fact]
    public async Task Explicitly_confirmed_ID_is_preferred_to_cache_and_mismatch_never_fetches()
    {
        using var files = new CacheFixture();
        var calls = 0;
        var verified = new QqVerifiedSong("12345", "00123456789ABC", Track.Title, Track.Artist, Track.Album, 235);
        var resolver = new QqLyricsResolver((_, _, _) =>
        { calls++; return Task.FromResult(new QqLyricsSnapshot("[00:01.000]verified\n", "明确 ID", 1, Source: "QQ 歌曲 ID")); }, null, files.Root, null);
        var options = Enabled with { CacheDirectory = files.Cache, ConfirmedSong = verified };
        Assert.True((await resolver.ResolveAsync(Track, options, default)).HasLyrics);
        Assert.Equal(1, calls);
        Assert.False((await resolver.ResolveAsync(Track with { Album = "Different" }, options, default)).HasLyrics);
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task Network_failure_can_fall_back_to_strict_cache_without_claiming_exact_ID_confirmation()
    {
        using var files = new CacheFixture();
        files.Lrc("Singer - Song - 235 - Album_qm.lrc", "Song", "Singer", "Album", "[00:01.000]line");
        var verified = new QqVerifiedSong("12345", "00123456789ABC", Track.Title, Track.Artist, Track.Album, 235);
        var resolver = new QqLyricsResolver((_, _, _) => throw new HttpRequestException(), null, files.Root, null);
        var result = await resolver.ResolveAsync(Track, Enabled with { CacheDirectory = files.Cache, ConfirmedSong = verified }, default);
        Assert.True(result.HasLyrics);
        Assert.Equal("QQ 本地缓存", result.Source);
    }

    [Fact]
    public async Task Exact_ID_transient_failure_can_retain_a_previously_verified_document_when_cache_is_missing()
    {
        using var files = new CacheFixture();
        var verified = new QqVerifiedSong("12345", "00123456789ABC", Track.Title, Track.Artist, Track.Album, 235);
        var resolver = new QqLyricsResolver((_, _, _) => throw new HttpRequestException(), null, files.Root, null);
        var result = await resolver.ResolveAsync(Track, Enabled with { CacheDirectory = files.Cache, ConfirmedSong = verified }, default);
        Assert.False(result.HasLyrics);
        Assert.True(result.RetainExistingOnMiss);
    }

    [Fact]
    public async Task Semantic_exact_ID_failure_and_conflicting_cache_are_never_transient()
    {
        using var files = new CacheFixture();
        var verified = new QqVerifiedSong("12345", "00123456789ABC", Track.Title, Track.Artist, Track.Album, 235);
        var semantic = new QqLyricsResolver((_, _, _) => throw new InvalidDataException(), null, files.Root, null);
        Assert.False((await semantic.ResolveAsync(Track, Enabled with { CacheDirectory = files.Cache, ConfirmedSong = verified }, default)).RetainExistingOnMiss);
        files.Lrc("Singer - Song - 235 - Album_qm.lrc", "Song", "Singer", "Album", "[00:01.000]first");
        files.Lrc("Singer - Song - 236 - Album_qm.lrc", "Song", "Singer", "Album", "[00:02.000]second");
        var offline = new QqLyricsResolver((_, _, _) => throw new HttpRequestException(), null, files.Root, null);
        Assert.False((await offline.ResolveAsync(Track, Enabled with { CacheDirectory = files.Cache, ConfirmedSong = verified }, default)).RetainExistingOnMiss);
    }

    [Fact]
    public async Task Parser_timeout_is_a_rejected_document_instead_of_a_transient_file_update()
    {
        using var files = new CacheFixture();
        files.Lrc("Singer - Song - 235 - Album_qm.lrc", "Song", "Singer", "Album", "[00:01.000]line");
        var resolver = new QqLyricsResolver((QqExactLyricsSource?)null,
            _ => throw new System.Text.RegularExpressions.RegexMatchTimeoutException(), files.Root, null);
        var result = await resolver.ResolveAsync(Track, Enabled with { CacheDirectory = files.Cache }, default);
        Assert.False(result.HasLyrics);
        Assert.False(result.RetainExistingOnMiss);
    }

    [Fact]
    public async Task Candidate_count_is_bounded_before_decoding_all_matching_files()
    {
        using var files = new CacheFixture();
        for (var index = 0; index < 17; index++)
            files.Lrc("Singer" + new string(' ', index + 1) + "- Song - 235 - Album_qm.lrc", "Song", "Singer", "Album", "[00:01.000]line");
        var decoded = 0;
        var resolver = new QqLyricsResolver((QqExactLyricsSource?)null, bytes => { decoded++; return QqLyricsDecoder.Decode(bytes); }, files.Root, null);
        var result = await resolver.ResolveAsync(Track, Enabled with { CacheDirectory = files.Cache }, default);
        Assert.False(result.HasLyrics);
        Assert.Equal(0, decoded);
        Assert.Contains("候选过多", result.Status);
    }

    [Fact]
    public async Task Network_share_override_is_rejected_without_accessing_a_remote_directory()
    {
        using var files = new CacheFixture();
        var resolver = new QqLyricsResolver(appDataDirectory: files.Root);
        var result = await resolver.ResolveAsync(Track, Enabled with { CacheDirectory = "\\\\example.invalid\\share" }, default);
        Assert.False(result.HasLyrics);
    }

    private sealed class CacheFixture : IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "miplay-qq-resolver-" + Guid.NewGuid().ToString("N"));
        public string Cache => Path.Combine(Root, "QQMusicLyricNew");
        public CacheFixture() => Directory.CreateDirectory(Cache);
        public void Lrc(string name, string title, string artist, string album, string body) =>
            File.WriteAllText(Path.Combine(Cache, name), $"[ti:{title}]\n[ar:{artist}]\n[al:{album}]\n" + body, Encoding.UTF8);
        public Task<QqLyricsSnapshot> Resolve(QqLyricsTrack track) => new QqLyricsResolver(appDataDirectory: Root)
            .ResolveAsync(track, Enabled with { CacheDirectory = Cache }, default);
        public void Dispose()
        {
            var parent = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar);
            var resolved = Path.GetFullPath(Root);
            if (Path.GetDirectoryName(resolved)?.Equals(parent, StringComparison.OrdinalIgnoreCase) == true &&
                Path.GetFileName(resolved).StartsWith("miplay-qq-resolver-", StringComparison.Ordinal)) Directory.Delete(resolved, true);
        }
    }
}
