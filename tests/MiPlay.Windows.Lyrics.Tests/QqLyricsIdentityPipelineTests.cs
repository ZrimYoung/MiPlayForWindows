using MiPlay.Windows.Media.Lyrics;

namespace MiPlay.Windows.Lyrics.Tests;

public sealed class QqLyricsIdentityPipelineTests
{
    private static readonly QqLyricsTrack Track = new("QQMusic.exe", "Song", "Singer", "Album", 235.391, "current-binding");
    private static QqVerifiedSong Song(string id = "12345", string title = "Song", string artist = "Singer", string album = "Album", double duration = 235.391) =>
        new(id, id == "12345" ? "00123456789ABC" : "00123456789ABD", title, artist, album, duration);
    private static QqLyricsCandidate Candidate(QqVerifiedSong song, bool strong = true) => new(song, 100, "候选信息", strong);
    private static QqLyricsSnapshot Lyrics(string text) => new($"[00:01.000]{text}\n", "已按 ID 取词", 1, Source: "QQ 自家接口", Confidence: "已确认歌曲 ID");
    private static QqCurrentSongIdentity NativeIdentity() => new("12345", "Song", "Singer", "Album", 235.391, 123, 456);

    [Fact]
    public async Task Unique_strong_candidate_within_two_seconds_gets_lyrics_but_never_claims_native_current_ID_proof()
    {
        using var files = new Files();
        var calls = 0;
        var candidate = Song(duration: Track.DurationSeconds + 1.8);
        var resolver = files.Resolver(lyrics: (track, song, _) =>
        {
            calls++;
            Assert.Equal(candidate, song);
            Assert.Equal(candidate.DurationSeconds, track.DurationSeconds);
            Assert.Equal(Track.BindingKey, track.BindingKey);
            return Task.FromResult(Lyrics("online"));
        }, search: (_, _) => Task.FromResult<IReadOnlyList<QqLyricsCandidate>>([
            Candidate(candidate), Candidate(Song("456", album: "Album (Live)"), false)]));
        var result = await resolver.ResolveAsync(Track, files.Options, default);
        Assert.Equal(1, calls);
        Assert.Contains("唯一强匹配候选", result.Status);
        Assert.Contains("不是本机当前歌曲编号的证明", result.Confidence);
        Assert.DoesNotContain("已确认歌曲 ID", result.Confidence);
        Assert.Equal(2, result.Candidates!.Count);
        Assert.Equal("[00:01.000]online\n", result.Lrc);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Multiple_strong_or_only_approximate_candidates_require_manual_selection(bool multipleStrong)
    {
        using var files = new Files();
        var lyricCalls = 0;
        IReadOnlyList<QqLyricsCandidate> candidates = multipleStrong
            ? [Candidate(Song()), Candidate(Song("456"))]
            : [Candidate(Song(title: "Song (Live)"), false)];
        var resolver = files.Resolver(lyrics: (_, _, _) => { lyricCalls++; return Task.FromResult(Lyrics("must not fetch")); },
            search: (_, _) => Task.FromResult(candidates));
        var result = await resolver.ResolveAsync(Track, files.Options, default);
        Assert.Equal(0, lyricCalls);
        Assert.False(result.HasLyrics);
        Assert.Equal(candidates.Count, result.Candidates!.Count);
        Assert.Contains("手动选择", result.Status);
    }

    [Fact]
    public async Task Identical_ID_duplicates_are_deduplicated_before_testing_unique_strong()
    {
        using var files = new Files();
        var lyricCalls = 0;
        var song = Song();
        var resolver = files.Resolver(lyrics: (_, _, _) => { lyricCalls++; return Task.FromResult(Lyrics("deduplicated")); },
            search: (_, _) => Task.FromResult<IReadOnlyList<QqLyricsCandidate>>([Candidate(song), Candidate(song) with { Score = 95 }]));
        var result = await resolver.ResolveAsync(Track, files.Options, default);
        Assert.True(result.HasLyrics);
        Assert.Single(result.Candidates!);
        Assert.Equal(1, lyricCalls);
    }

    [Fact]
    public async Task Conflicting_metadata_for_one_ID_or_forged_strong_flags_cannot_auto_select()
    {
        using var files = new Files();
        var lyricCalls = 0;
        var resolver = files.Resolver(lyrics: (_, _, _) => { lyricCalls++; return Task.FromResult(Lyrics("must not fetch")); },
            search: (_, _) => Task.FromResult<IReadOnlyList<QqLyricsCandidate>>([
                Candidate(Song()), Candidate(Song(album: "Album (Encore)")), Candidate(Song("456", title: "Song (Live)"))]));
        var result = await resolver.ResolveAsync(Track, files.Options, default);
        Assert.False(result.HasLyrics);
        Assert.Equal(0, lyricCalls);
        Assert.Equal(2, result.Candidates!.Count);
        Assert.All(result.Candidates, candidate => Assert.False(candidate.StrongMatch));
    }

    [Fact]
    public async Task Manual_selection_verifies_the_ID_then_uses_its_own_metadata_as_an_explicit_override()
    {
        using var files = new Files();
        files.Local(235, "local");
        var selected = Song("456", "Song (Live)", "Other artist", "Another album", 300);
        var resolved = 0;
        var native = new Native((_, _) => new(NativeIdentity()));
        var resolver = files.Resolver(lyrics: (track, song, _) =>
        {
            Assert.Equal(selected, song);
            Assert.Equal(selected.Title, track.Title);
            Assert.Equal(selected.Artist, track.Artist);
            Assert.Equal(selected.Album, track.Album);
            Assert.Equal(selected.DurationSeconds, track.DurationSeconds);
            return Task.FromResult(Lyrics("manual mapping"));
        }, reference: (id, _) => { resolved++; Assert.Equal("456", id); return Task.FromResult(selected); },
            search: (_, _) => throw new InvalidOperationException("background search is disabled"), native: native);
        var options = files.Options with { SelectedSongId = "456", ConfirmedSong = Song(title: "Mismatched previous mapping"), ReadCurrentSongId = true, SearchQqOnline = false };
        var result = await resolver.ResolveAsync(Track, options, default);
        Assert.Contains("manual mapping", result.Lrc);
        Assert.Contains("手动选定", result.Status);
        Assert.Contains("允许覆盖当前媒体标签", result.Confidence);
        Assert.Equal(1, resolved);
        Assert.Equal(1, native.Calls);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Known_native_switch_preflight_blocks_valid_old_mappings_before_any_old_source_can_fetch(bool selected, bool explicitMismatch)
    {
        using var files = new Files();
        files.Local(235, "valid old local cache");
        var references = 0;
        var lyricCalls = 0;
        var searches = 0;
        var native = new Native((_, _) => explicitMismatch
            ? new(Status: "稳定本机状态已切歌", CurrentTrackMismatch: true)
            : new(NativeIdentity() with { Title = "New song" }));
        var resolver = files.Resolver(reference: (_, _) => { references++; return Task.FromResult(Song()); },
            lyrics: (_, _, _) => { lyricCalls++; return Task.FromResult(Lyrics("valid old mapping")); },
            search: (_, _) => { searches++; return Task.FromResult<IReadOnlyList<QqLyricsCandidate>>([Candidate(Song())]); }, native: native);
        var options = files.Options with { ReadCurrentSongId = true, CandidateSearchRevision = 1,
            SelectedSongId = selected ? "12345" : null, ConfirmedSong = selected ? null : Song() };
        var result = await resolver.ResolveAsync(Track, options, default);
        Assert.False(result.HasLyrics);
        Assert.True(result.RevokeExisting);
        Assert.False(result.RetainExistingOnMiss);
        Assert.Equal(0, references);
        Assert.Equal(0, lyricCalls);
        Assert.Equal(0, searches);
        Assert.Equal(1, native.Calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Unknown_or_failed_native_preflight_does_not_block_an_explicit_mapping(bool fail)
    {
        using var files = new Files();
        var native = new Native((_, _) => fail ? throw new IOException() : new(Status: "当前 QQ 版本未支持"));
        var selected = Song("456", title: "Explicitly selected other version");
        var resolver = files.Resolver(reference: (_, _) => Task.FromResult(selected), native: native);
        var result = await resolver.ResolveAsync(Track, files.Options with { SelectedSongId = "456", ReadCurrentSongId = true, SearchQqOnline = false }, default);
        Assert.True(result.HasLyrics);
        Assert.Contains("手动选定", result.Source);
        Assert.False(result.RevokeExisting);
        Assert.Equal(1, native.Calls);
    }

    [Fact]
    public async Task Manual_selection_rejects_a_different_returned_ID_and_does_not_substitute_local_lyrics()
    {
        using var files = new Files();
        files.Local(235, "local cannot replace manual choice");
        var lyricCalls = 0;
        var resolver = files.Resolver(lyrics: (_, _, _) => { lyricCalls++; return Task.FromResult(Lyrics("bad")); },
            reference: (_, _) => Task.FromResult(Song("789")));
        var result = await resolver.ResolveAsync(Track, files.Options with { SelectedSongId = "456" }, default);
        Assert.False(result.HasLyrics);
        Assert.False(result.RetainExistingOnMiss);
        Assert.Equal(0, lyricCalls);
        Assert.Contains("未通过核验", result.Status);
    }

    [Fact]
    public async Task Stable_native_ID_is_checked_again_after_metadata_and_lyrics_network_waits()
    {
        using var files = new Files();
        var native = new Native((_, _) => new(NativeIdentity(), "已读取"));
        var references = 0;
        var searches = 0;
        var resolver = files.Resolver(reference: (id, _) => { references++; Assert.Equal("12345", id); return Task.FromResult(Song()); },
            search: (_, _) => { searches++; return Task.FromResult<IReadOnlyList<QqLyricsCandidate>>([]); }, native: native);
        var result = await resolver.ResolveAsync(Track, files.Options with { ReadCurrentSongId = true }, default);
        Assert.True(result.HasLyrics);
        Assert.Contains("当前歌曲编号", result.Source);
        Assert.Contains("进程", result.Confidence);
        Assert.Equal(3, native.Calls);
        Assert.Equal(1, references);
        Assert.Equal(0, searches);
    }

    [Fact]
    public async Task Native_artist_slash_spacing_matches_SMTC_and_remains_the_same_identity_across_network_rechecks()
    {
        using var files = new Files();
        var track = Track with { Artist = "ArtistA / ArtistB" };
        var api = Song(artist: "ArtistA/ArtistB");
        var variants = new[] { "ArtistA/ArtistB", "ArtistA /ArtistB", "ArtistA/ ArtistB" };
        var native = new Native((_, count) => new(NativeIdentity() with { Artist = variants[count - 1] }));
        var lyricCalls = 0;
        var resolver = files.Resolver(reference: (_, _) => Task.FromResult(api), lyrics: (actual, song, _) =>
        {
            lyricCalls++;
            Assert.Equal(track, actual);
            Assert.Equal(api, song);
            return Task.FromResult(Lyrics("verified native duet"));
        }, native: native);
        var result = await resolver.ResolveAsync(track, files.Options with { ReadCurrentSongId = true, SearchQqOnline = false }, default);
        Assert.True(result.HasLyrics);
        Assert.Equal("[00:01.000]verified native duet\n", result.Lrc);
        Assert.Contains("当前歌曲编号", result.Source);
        Assert.False(result.RevokeExisting);
        Assert.Equal(3, native.Calls);
        Assert.Equal(1, lyricCalls);
    }

    [Theory]
    [InlineData("ArtistB/ArtistA")]
    [InlineData("ArtistA & ArtistB")]
    [InlineData("ArtistA feat. ArtistB")]
    [InlineData("ArtistA (Live)/ArtistB")]
    [InlineData("ArtistA/AnotherArtist")]
    public async Task Real_native_artist_differences_still_revoke_instead_of_becoming_a_spacing_alias(string changedArtist)
    {
        using var files = new Files();
        var track = Track with { Artist = "ArtistA / ArtistB" };
        var api = Song(artist: "ArtistA/ArtistB");
        var native = new Native((_, count) => new(NativeIdentity() with { Artist = count == 1 ? api.Artist : changedArtist }));
        var lyricCalls = 0;
        var resolver = files.Resolver(reference: (_, _) => Task.FromResult(api),
            lyrics: (_, _, _) => { lyricCalls++; return Task.FromResult(Lyrics("must not fetch")); }, native: native);
        var result = await resolver.ResolveAsync(track, files.Options with { ReadCurrentSongId = true, SearchQqOnline = false }, default);
        Assert.False(result.HasLyrics);
        Assert.True(result.RevokeExisting);
        Assert.False(result.RetainExistingOnMiss);
        Assert.Equal(0, lyricCalls);
    }

    [Theory]
    [InlineData("unknown")]
    [InlineData("becomes known")]
    [InlineData("becomes unknown")]
    public async Task Unknown_native_duration_uses_independent_positive_API_duration_without_fabricating_a_native_value(string availability)
    {
        using var files = new Files();
        var observed = new List<QqCurrentSongIdentity>();
        var native = new Native((_, count) =>
        {
            var known = availability == "becomes known" && count > 1 || availability == "becomes unknown" && count == 1;
            var identity = NativeIdentity() with { DurationSeconds = known ? Track.DurationSeconds : 0 };
            observed.Add(identity);
            return new(identity);
        });
        var referenceCalls = 0;
        var lyricCalls = 0;
        var resolver = files.Resolver(reference: (id, _) =>
        {
            referenceCalls++;
            Assert.Equal("12345", id);
            return Task.FromResult(Song());
        }, lyrics: (track, song, _) =>
        {
            lyricCalls++;
            Assert.Equal(Track.DurationSeconds, track.DurationSeconds);
            Assert.True(song.DurationSeconds > 0);
            return Task.FromResult(Lyrics("API independently verified"));
        }, native: native);
        var result = await resolver.ResolveAsync(Track, files.Options with { ReadCurrentSongId = true, SearchQqOnline = false }, default);
        Assert.True(result.HasLyrics);
        Assert.Contains("当前歌曲编号", result.Source);
        Assert.False(result.RevokeExisting);
        Assert.Equal(1, referenceCalls);
        Assert.Equal(1, lyricCalls);
        Assert.Equal(3, native.Calls);
        Assert.Equal(availability == "becomes unknown" ? Track.DurationSeconds : 0, observed[0].DurationSeconds);
        Assert.Contains(observed, identity => identity.DurationSeconds == 0);
        if (availability == "unknown") Assert.All(observed, identity => Assert.Equal(0, identity.DurationSeconds));
    }

    [Theory]
    [InlineData("duration")]
    [InlineData("album")]
    [InlineData("title")]
    [InlineData("artist")]
    public async Task Unknown_native_duration_cannot_authorize_lyrics_when_API_duration_or_metadata_fails(string mismatch)
    {
        using var files = new Files();
        var api = mismatch switch
        {
            "duration" => Song(duration: Track.DurationSeconds + 2),
            "album" => Song(album: "Album (Encore)"),
            "title" => Song(title: "Song (Live)"),
            _ => Song(artist: "Other singer")
        };
        var lyricCalls = 0;
        var resolver = files.Resolver(reference: (_, _) => Task.FromResult(api),
            lyrics: (_, _, _) => { lyricCalls++; return Task.FromResult(Lyrics("must not fetch")); },
            native: new Native((_, _) => new(NativeIdentity() with { DurationSeconds = 0 })));
        var result = await resolver.ResolveAsync(Track, files.Options with { ReadCurrentSongId = true, SearchQqOnline = false }, default);
        Assert.False(result.HasLyrics);
        Assert.False(result.RevokeExisting);
        Assert.Equal(0, lyricCalls);
        Assert.Contains("不一致", result.IdentityStatus);
    }

    [Fact]
    public async Task Unknown_native_duration_with_API_mismatch_can_use_an_independently_valid_local_cache()
    {
        using var files = new Files();
        files.Local(235, "independent strict local");
        var resolver = files.Resolver(reference: (_, _) => Task.FromResult(Song(album: "Different album")),
            native: new Native((_, _) => new(NativeIdentity() with { DurationSeconds = 0 })));
        var result = await resolver.ResolveAsync(Track, files.Options with { ReadCurrentSongId = true, SearchQqOnline = false }, default);
        Assert.Contains("independent strict local", result.Lrc);
        Assert.Contains("严格匹配", result.Status);
        Assert.False(result.RevokeExisting);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(double.NaN)]
    [InlineData(86401)]
    public async Task Invalid_native_duration_is_never_reinterpreted_as_unknown_zero(double duration)
    {
        using var files = new Files();
        var referenceCalls = 0;
        var resolver = files.Resolver(reference: (_, _) => { referenceCalls++; return Task.FromResult(Song()); },
            native: new Native((_, _) => new(NativeIdentity() with { DurationSeconds = duration })));
        var result = await resolver.ResolveAsync(Track, files.Options with { ReadCurrentSongId = true, SearchQqOnline = false }, default);
        Assert.False(result.HasLyrics);
        Assert.Equal(0, referenceCalls);
    }

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    public async Task A_newly_available_native_duration_must_still_match_the_current_track_on_every_recheck(int changedRead)
    {
        using var files = new Files();
        files.Local(235, "old cache cannot bypass mismatch");
        var native = new Native((_, count) => new(NativeIdentity() with { DurationSeconds = count < changedRead ? 0 : Track.DurationSeconds + 5 }));
        var resolver = files.Resolver(native: native);
        var result = await resolver.ResolveAsync(Track, files.Options with { ReadCurrentSongId = true, SearchQqOnline = false }, default);
        Assert.False(result.HasLyrics);
        Assert.True(result.RevokeExisting);
        Assert.False(result.RetainExistingOnMiss);
    }

    [Theory]
    [InlineData("native title")]
    [InlineData("native album")]
    [InlineData("native duration")]
    [InlineData("API album")]
    [InlineData("API duration")]
    [InlineData("API ID")]
    public async Task Known_native_mismatch_blocks_old_track_fallback_but_API_mismatch_alone_does_not(string difference)
    {
        using var files = new Files();
        files.Local(235, "strict fallback");
        var nativeIdentity = difference switch
        {
            "native title" => NativeIdentity() with { Title = "Song (Live)" },
            "native album" => NativeIdentity() with { Album = "Album (Encore)" },
            "native duration" => NativeIdentity() with { DurationSeconds = 240 },
            _ => NativeIdentity()
        };
        var api = difference switch
        {
            "API album" => Song(album: "Album (Encore)"),
            "API duration" => Song(duration: Track.DurationSeconds + 1.8),
            "API ID" => Song("456"),
            _ => Song()
        };
        var lyricCalls = 0;
        var resolver = files.Resolver(lyrics: (_, _, _) => { lyricCalls++; return Task.FromResult(Lyrics("native must not fetch")); },
            reference: (_, _) => Task.FromResult(api), native: new Native((_, _) => new(nativeIdentity)));
        var result = await resolver.ResolveAsync(Track, files.Options with { ReadCurrentSongId = true, SearchQqOnline = false }, default);
        Assert.Equal(0, lyricCalls);
        if (difference.StartsWith("native", StringComparison.Ordinal))
        {
            Assert.False(result.HasLyrics);
            Assert.True(result.RevokeExisting);
            Assert.False(result.RetainExistingOnMiss);
        }
        else
        {
            Assert.Contains("strict fallback", result.Lrc);
            Assert.Contains("严格匹配", result.Status);
            Assert.False(result.RevokeExisting);
        }
        Assert.Contains("不一致", result.IdentityStatus);
    }

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    public async Task Native_track_or_process_change_during_a_network_wait_discards_native_proof(int changedRead)
    {
        using var files = new Files();
        files.Local(235, "strict fallback");
        var lyricCalls = 0;
        var native = new Native((_, count) => new(count < changedRead ? NativeIdentity() : NativeIdentity() with { SongId = "456", ProcessStartUtcTicks = 999 }));
        var resolver = files.Resolver(lyrics: (_, _, _) => { lyricCalls++; return Task.FromResult(Lyrics("stale native")); }, native: native);
        var result = await resolver.ResolveAsync(Track, files.Options with { ReadCurrentSongId = true, SearchQqOnline = false }, default);
        Assert.Equal(changedRead == 2 ? 0 : 1, lyricCalls);
        Assert.False(result.HasLyrics);
        Assert.True(result.RevokeExisting);
        Assert.False(result.RetainExistingOnMiss);
        Assert.DoesNotContain("stale native", result.Lrc);
        Assert.Contains("已改变", result.IdentityStatus);
    }

    [Fact]
    public async Task Reported_native_mismatch_without_an_ID_blocks_old_local_search_and_fuzzy_results()
    {
        using var files = new Files();
        files.Local(235, "old strict lyrics");
        files.Local(300, "old fuzzy lyrics");
        var searches = 0;
        var resolver = files.Resolver(search: (_, _) => { searches++; return Task.FromResult<IReadOnlyList<QqLyricsCandidate>>([Candidate(Song())]); },
            native: new Native((_, _) => new(Status: "QQ 已切歌，系统信息尚未更新", CurrentTrackMismatch: true)));
        var result = await resolver.ResolveAsync(Track, files.Options with { ReadCurrentSongId = true, AllowFuzzyMatch = true }, default);
        Assert.False(result.HasLyrics);
        Assert.True(result.RevokeExisting);
        Assert.False(result.RetainExistingOnMiss);
        Assert.Equal(0, searches);
        Assert.Null(result.Candidates);
    }

    [Fact]
    public async Task Unsupported_native_version_can_still_use_a_valid_local_cache_without_claiming_a_track_mismatch()
    {
        using var files = new Files();
        files.Local(235, "local fallback");
        var resolver = files.Resolver(native: new Native((_, _) => new(Status: "此 QQ 版本未支持")));
        var result = await resolver.ResolveAsync(Track, files.Options with { ReadCurrentSongId = true }, default);
        Assert.Contains("local fallback", result.Lrc);
        Assert.Contains("严格匹配", result.Status);
        Assert.False(result.RevokeExisting);
        Assert.Contains("未支持", result.IdentityStatus);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Native_read_or_API_transport_failure_is_not_treated_as_known_track_change(bool apiFailure)
    {
        using var files = new Files();
        files.Local(235, "local fallback");
        var native = new Native((_, _) => apiFailure ? new(NativeIdentity()) : throw new IOException());
        var resolver = files.Resolver(reference: (_, _) => throw new HttpRequestException(), native: native);
        var result = await resolver.ResolveAsync(Track, files.Options with { ReadCurrentSongId = true }, default);
        Assert.Contains("local fallback", result.Lrc);
        Assert.False(result.RevokeExisting);
    }

    [Fact]
    public async Task Unsupported_native_reader_falls_back_to_online_candidates_with_the_boundary_visible()
    {
        using var files = new Files();
        var resolver = files.Resolver(search: (_, _) => Task.FromResult<IReadOnlyList<QqLyricsCandidate>>([Candidate(Song())]),
            native: new Native((_, _) => new(Status: "当前 QQ 版本未支持")));
        var result = await resolver.ResolveAsync(Track, files.Options with { ReadCurrentSongId = true }, default);
        Assert.True(result.HasLyrics);
        Assert.Contains("未支持", result.IdentityStatus);
        Assert.Contains("在线候选", result.Source);
        Assert.Contains("不是本机当前歌曲编号的证明", result.Confidence);
    }

    [Theory]
    [InlineData("switches off")]
    [InlineData("feature off")]
    [InlineData("other source")]
    public async Task Disabled_features_and_other_sources_make_no_native_or_background_online_calls(string condition)
    {
        using var files = new Files();
        var native = new Native((_, _) => throw new InvalidOperationException("must not read native state"));
        var resolver = files.Resolver(search: (_, _) => throw new InvalidOperationException("must not search"), native: native);
        var options = condition == "switches off" ? files.Options with { ReadCurrentSongId = false, SearchQqOnline = false }
            : files.Options with { Enabled = condition != "feature off", ReadCurrentSongId = true };
        var track = condition == "other source" ? Track with { SourceId = "browser.exe" } : Track;
        Assert.False((await resolver.ResolveAsync(track, options, default)).HasLyrics);
        Assert.Equal(0, native.Calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Explicit_search_enriches_strict_local_lyrics_even_on_search_failure_without_replacing_them(bool fail)
    {
        using var files = new Files();
        files.Local(235, "strict local");
        var searches = 0;
        var resolver = files.Resolver(search: (_, _) =>
        {
            searches++;
            return fail ? throw new HttpRequestException() : Task.FromResult<IReadOnlyList<QqLyricsCandidate>>([Candidate(Song()), Candidate(Song("456"))]);
        });
        var ordinary = await resolver.ResolveAsync(Track, files.Options, default);
        Assert.Contains("strict local", ordinary.Lrc);
        Assert.Equal(0, searches);
        var correction = await resolver.ResolveAsync(Track, files.Options with { CandidateSearchRevision = 1 }, default);
        Assert.Equal(ordinary.Lrc, correction.Lrc);
        Assert.Equal(ordinary.Status, correction.Status);
        Assert.Equal(ordinary.Confidence, correction.Confidence);
        Assert.Equal(fail ? 0 : 2, correction.Candidates!.Count);
        Assert.Equal(1, searches);
    }

    [Fact]
    public async Task Explicit_search_also_enriches_a_successful_confirmed_ID_without_auto_switching_to_a_candidate()
    {
        using var files = new Files();
        var calls = 0;
        var resolver = files.Resolver(lyrics: (_, song, _) => { calls++; Assert.Equal("12345", song.SongId); return Task.FromResult(Lyrics("confirmed")); },
            search: (_, _) => Task.FromResult<IReadOnlyList<QqLyricsCandidate>>([Candidate(Song("456"))]));
        var result = await resolver.ResolveAsync(Track, files.Options with { ConfirmedSong = Song(), CandidateSearchRevision = 1 }, default);
        Assert.Equal("[00:01.000]confirmed\n", result.Lrc);
        Assert.Equal("已确认歌曲 ID", result.Confidence);
        Assert.Single(result.Candidates!);
        Assert.Equal(1, calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Search_runs_before_fuzzy_and_candidates_survive_the_fuzzy_fallback(bool strong)
    {
        using var files = new Files();
        files.Local(300, "local fuzzy");
        var song = strong ? Song() : Song(title: "Song (Live)");
        var resolver = files.Resolver(search: (_, _) => Task.FromResult<IReadOnlyList<QqLyricsCandidate>>([Candidate(song, strong)]));
        var result = await resolver.ResolveAsync(Track, files.Options with { AllowFuzzyMatch = true }, default);
        Assert.Single(result.Candidates!);
        Assert.Contains(strong ? "在线候选" : "本地缓存", result.Source);
        Assert.Contains(strong ? "唯一强匹配" : "模糊匹配", result.Status);
    }

    [Fact]
    public async Task Missing_album_can_offer_weak_candidates_without_automatically_using_their_lyrics()
    {
        using var files = new Files();
        var calls = 0;
        var resolver = files.Resolver(lyrics: (_, _, _) => { calls++; return Task.FromResult(Lyrics("not automatic")); },
            search: (_, _) => Task.FromResult<IReadOnlyList<QqLyricsCandidate>>([Candidate(Song())]));
        var result = await resolver.ResolveAsync(Track with { Album = "" }, files.Options, default);
        Assert.False(result.HasLyrics);
        Assert.Single(result.Candidates!);
        Assert.False(result.Candidates![0].StrongMatch);
        Assert.Equal(0, calls);
    }

    [Fact]
    public async Task Track_change_cancels_a_slow_search_and_its_late_candidates_cannot_replace_the_new_track()
    {
        using var files = new Files();
        var oldSearch = new TaskCompletionSource<IReadOnlyList<QqLyricsCandidate>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resolver = files.Resolver(lyrics: (track, _, _) => Task.FromResult(Lyrics(track.Title)), search: (track, _) =>
        {
            if (track.Title == "Song") { started.TrySetResult(); return oldSearch.Task; }
            return Task.FromResult<IReadOnlyList<QqLyricsCandidate>>([Candidate(Song("456", title: track.Title))]);
        });
        await using var coordinator = new QqLyricsCoordinator(resolver, () => { });
        coordinator.Request(Track, files.Options);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(4));
        var next = Track with { Title = "Next", BindingKey = "next-binding" };
        Assert.False(coordinator.Request(next, files.Options).HasLyrics);
        var current = await Until(coordinator, next, files.Options, snapshot => snapshot.HasLyrics && !snapshot.Pending);
        oldSearch.SetResult([Candidate(Song())]);
        await Task.Yield();
        current = coordinator.Request(next, files.Options);
        Assert.Equal("[00:01.000]Next\n", current.Lrc);
        Assert.Equal("Next", Assert.Single(current.Candidates!).Song.Title);
    }

    [Fact]
    public async Task Correction_revision_preserves_the_playing_body_even_if_the_source_disappears_and_search_is_ambiguous()
    {
        using var files = new Files();
        files.Local(235, "playing body");
        var pendingSearch = new TaskCompletionSource<IReadOnlyList<QqLyricsCandidate>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resolver = files.Resolver(search: (_, _) => { started.TrySetResult(); return pendingSearch.Task; });
        await using var coordinator = new QqLyricsCoordinator(resolver, () => { });
        var initial = await Until(coordinator, Track, files.Options, snapshot => snapshot.HasLyrics && !snapshot.Pending);
        File.Delete(files.LocalPath(235));
        var correction = files.Options with { CandidateSearchRevision = 1 };
        var held = coordinator.Request(Track, correction);
        Assert.Equal(initial.Lrc, held.Lrc);
        Assert.True(held.Pending);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(4));
        pendingSearch.SetResult([Candidate(Song()), Candidate(Song("456"))]);
        var completed = await Until(coordinator, Track, correction, snapshot => !snapshot.Pending);
        Assert.Equal(initial.Lrc, completed.Lrc);
        Assert.Equal(initial.Status, completed.Status);
        Assert.Equal(2, completed.Candidates!.Count);
    }

    [Fact]
    public async Task Known_native_mismatch_revokes_an_existing_body_even_during_a_correction_search_revision()
    {
        using var files = new Files();
        files.Local(235, "old local body");
        var changed = false;
        var searches = 0;
        var native = new Native((_, _) => changed ? new(Status: "已知 QQ 切歌", CurrentTrackMismatch: true) : new(Status: "暂未取得编号"));
        var resolver = files.Resolver(search: (_, _) => { searches++; return Task.FromResult<IReadOnlyList<QqLyricsCandidate>>([Candidate(Song())]); }, native: native);
        await using var coordinator = new QqLyricsCoordinator(resolver, () => { });
        var options = files.Options with { ReadCurrentSongId = true, AllowFuzzyMatch = true };
        var original = await Until(coordinator, Track, options, snapshot => snapshot.HasLyrics && !snapshot.Pending);
        Assert.Contains("old local body", original.Lrc);
        changed = true;
        var correction = options with { CandidateSearchRevision = 1 };
        Assert.Equal(original.Lrc, coordinator.Request(Track, correction).Lrc);
        var revoked = await Until(coordinator, Track, correction, snapshot => !snapshot.Pending);
        Assert.False(revoked.HasLyrics);
        Assert.True(revoked.RevokeExisting);
        Assert.False(revoked.RetainExistingOnMiss);
        Assert.Null(revoked.Candidates);
        Assert.Equal(0, searches);
    }

    [Fact]
    public async Task Transient_search_failure_keeps_same_track_lyrics_but_candidate_ambiguity_revokes_an_automatic_match()
    {
        using var files = new Files();
        var clock = new Clock();
        var searches = 0;
        var resolver = files.Resolver(search: (_, _) => ++searches switch
        {
            1 => Task.FromResult<IReadOnlyList<QqLyricsCandidate>>([Candidate(Song())]),
            2 => throw new HttpRequestException(),
            _ => Task.FromResult<IReadOnlyList<QqLyricsCandidate>>([Candidate(Song()), Candidate(Song("456"))])
        });
        await using var coordinator = new QqLyricsCoordinator(resolver, () => { }, clock.Read);
        var original = await Until(coordinator, Track, files.Options, snapshot => snapshot.HasLyrics && !snapshot.Pending);
        clock.Advance(30);
        coordinator.Request(Track, files.Options);
        var retained = await Until(coordinator, Track, files.Options, snapshot => !snapshot.Pending);
        Assert.Equal(original.Lrc, retained.Lrc);
        Assert.Contains("保留当前已验证歌词", retained.Status);
        clock.Advance(3);
        coordinator.Request(Track, files.Options);
        var ambiguity = await Until(coordinator, Track, files.Options, snapshot => !snapshot.Pending);
        Assert.False(ambiguity.HasLyrics);
        Assert.Equal(2, ambiguity.Candidates!.Count);
    }

    [Fact]
    public async Task A_failed_automatic_lyric_fetch_cannot_preserve_old_lyrics_over_a_definite_local_conflict()
    {
        using var files = new Files();
        files.Local(235, "one recording");
        files.Local(236, "conflicting recording");
        var resolver = files.Resolver(lyrics: (_, _, _) => throw new HttpRequestException(),
            search: (_, _) => Task.FromResult<IReadOnlyList<QqLyricsCandidate>>([Candidate(Song())]));
        var result = await resolver.ResolveAsync(Track, files.Options, default);
        Assert.False(result.HasLyrics);
        Assert.False(result.RetainExistingOnMiss);
        Assert.Single(result.Candidates!);
    }

    [Fact]
    public async Task Turning_native_off_during_its_metadata_request_isolates_late_native_ID_results()
    {
        using var files = new Files();
        files.Local(235, "strict local");
        var reference = new TaskCompletionSource<QqVerifiedSong>(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var native = new Native((_, _) => new(NativeIdentity()));
        var resolver = files.Resolver(reference: (_, _) => { started.TrySetResult(); return reference.Task; }, native: native);
        await using var service = new QqLyricsCoordinator(resolver, () => { });
        var options = files.Options with { ReadCurrentSongId = true, SearchQqOnline = false };
        service.Request(Track, options);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(4));
        var disabled = options with { ReadCurrentSongId = false };
        Assert.False(service.Request(Track, disabled).HasLyrics);
        var local = await Until(service, Track, disabled, value => value.HasLyrics && !value.Pending);
        reference.SetResult(Song());
        await Task.Yield();
        Assert.Contains("strict local", service.Request(Track, disabled).Lrc);
        Assert.Equal(1, native.Calls);
        Assert.Contains("未开启", local.IdentityStatus);
    }

    [Fact]
    public async Task Turning_online_off_during_search_isolates_late_online_candidates_and_lyrics()
    {
        using var files = new Files();
        var search = new TaskCompletionSource<IReadOnlyList<QqLyricsCandidate>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var lyricCalls = 0;
        var resolver = files.Resolver(lyrics: (_, _, _) => { lyricCalls++; return Task.FromResult(Lyrics("late")); },
            search: (_, _) => { started.TrySetResult(); return search.Task; });
        await using var service = new QqLyricsCoordinator(resolver, () => { });
        service.Request(Track, files.Options);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(4));
        var disabled = files.Options with { SearchQqOnline = false };
        Assert.False(service.Request(Track, disabled).HasLyrics);
        await Until(service, Track, disabled, value => !value.Pending);
        search.SetResult([Candidate(Song())]);
        await Task.Yield();
        var final = service.Request(Track, disabled);
        Assert.False(final.HasLyrics);
        Assert.Empty(final.Candidates!);
        Assert.Equal(0, lyricCalls);
    }

    private static async Task<QqLyricsSnapshot> Until(QqLyricsCoordinator service, QqLyricsTrack track, QqLyricsLookupOptions options,
        Func<QqLyricsSnapshot, bool> ready)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        while (true)
        {
            var snapshot = service.Request(track, options);
            if (ready(snapshot)) return snapshot;
            await Task.Delay(5, timeout.Token);
        }
    }
    private sealed class Native(Func<QqLyricsTrack, int, QqIdentityReadResult> read) : IQqCurrentSongIdentitySource
    {
        private int calls;
        public int Calls => Volatile.Read(ref calls);
        public Task<QqIdentityReadResult> ReadAsync(QqLyricsTrack track, CancellationToken cancellationToken) => Task.FromResult(read(track, Interlocked.Increment(ref calls)));
    }
    private sealed class Clock
    {
        private long ticks = DateTimeOffset.UtcNow.Ticks;
        public DateTimeOffset Read() => new(Interlocked.Read(ref ticks), TimeSpan.Zero);
        public void Advance(int seconds) => Interlocked.Add(ref ticks, TimeSpan.FromSeconds(seconds).Ticks);
    }
    private sealed class Files : IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "miplay-qq-identity-" + Guid.NewGuid().ToString("N"));
        public QqLyricsLookupOptions Options => new(true, CacheDirectory: Root);
        public Files() => Directory.CreateDirectory(Root);
        public string LocalPath(int seconds) => Path.Combine(Root, $"Singer - Song - {seconds} - Album_qm.lrc");
        public void Local(int seconds, string text) => File.WriteAllText(LocalPath(seconds), "[ti:Song]\n[ar:Singer]\n[al:Album]\n[00:01.000]" + text);
        public QqLyricsResolver Resolver(Func<QqLyricsTrack, QqVerifiedSong, CancellationToken, Task<QqLyricsSnapshot>>? lyrics = null,
            Func<string, CancellationToken, Task<QqVerifiedSong>>? reference = null,
            Func<QqLyricsTrack, CancellationToken, Task<IReadOnlyList<QqLyricsCandidate>>>? search = null,
            IQqCurrentSongIdentitySource? native = null) => new(lyrics ?? ((_, _, _) => Task.FromResult(Lyrics("online"))), null, Root, null,
                reference ?? ((_, _) => Task.FromResult(Song())), search ?? ((_, _) => Task.FromResult<IReadOnlyList<QqLyricsCandidate>>([])), native);
        public void Dispose()
        {
            var temp = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar);
            var resolved = Path.GetFullPath(Root);
            if (Path.GetDirectoryName(resolved)?.Equals(temp, StringComparison.OrdinalIgnoreCase) == true &&
                Path.GetFileName(resolved).StartsWith("miplay-qq-identity-", StringComparison.Ordinal)) Directory.Delete(resolved, true);
        }
    }
}
