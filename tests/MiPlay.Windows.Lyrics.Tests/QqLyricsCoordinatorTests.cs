using MiPlay.Windows.Media.Lyrics;

namespace MiPlay.Windows.Lyrics.Tests;

public sealed class QqLyricsCoordinatorTests
{
    private static readonly QqLyricsTrack Track = new("QQMusic.exe", "Song", "Singer", "Album", 200, "binding");
    private static readonly QqLyricsLookupOptions Enabled = new(true, false);
    private static QqLyricsSnapshot Good(string value) => new($"[00:01.000]{value}\n", "已确认", 1, Source: "QQ 本地缓存");

    [Fact]
    public async Task Latest_track_replaces_pending_work_and_late_results_cannot_restore_old_lyrics()
    {
        var fake = new HeldResolver();
        var clock = new TestClock();
        await using var service = new QqLyricsCoordinator(fake, () => { }, clock.Read);
        service.Request(Track, Enabled);
        await fake.UntilCount(1);
        var second = Track with { Title = "Second", BindingKey = "second" };
        var third = Track with { Title = "Third", BindingKey = "third" };
        service.Request(second, Enabled);
        var pending = service.Request(third, Enabled);
        Assert.False(pending.HasLyrics);
        Assert.True(pending.Pending);
        Assert.True(fake[0].Token.IsCancellationRequested);
        fake[0].Complete(Good("old"));
        await fake.UntilCount(2);
        Assert.Equal("Third", fake[1].Track.Title);
        fake[1].Complete(Good("third"));
        var result = await UntilSnapshot(service, third, value => value.HasLyrics);
        Assert.Contains("third", result.Lrc);
        Assert.DoesNotContain("old", result.Lrc);
        Assert.Equal(1, fake.PeakActive);
    }

    [Fact]
    public async Task Duration_or_source_binding_changes_clear_the_previous_recording_immediately()
    {
        var fake = new HeldResolver();
        var clock = new TestClock();
        await using var service = new QqLyricsCoordinator(fake, () => { }, clock.Read);
        service.Request(Track, Enabled);
        await fake.UntilCount(1);
        fake[0].Complete(Good("first"));
        await UntilSnapshot(service, Track, value => value.HasLyrics);
        var otherRecording = Track with { DurationSeconds = 203, BindingKey = "another-process-birth" };
        Assert.False(service.Request(otherRecording, Enabled).HasLyrics);
        await fake.UntilCount(2);
        fake[1].Complete(Good("other"));
        Assert.Contains("other", (await UntilSnapshot(service, otherRecording, value => value.HasLyrics)).Lrc);
    }

    [Fact]
    public async Task Changing_to_another_player_cancels_and_revokes_lyrics()
    {
        var fake = new HeldResolver();
        var notifications = 0;
        await using var service = new QqLyricsCoordinator(fake, () => Interlocked.Increment(ref notifications));
        service.Request(Track, Enabled);
        await fake.UntilCount(1);
        var cleared = service.Request(Track with { SourceId = "browser.exe" }, Enabled);
        Assert.False(cleared.HasLyrics);
        Assert.False(cleared.Pending);
        Assert.True(fake[0].Token.IsCancellationRequested);
        fake[0].Complete(Good("late"));
        await Until(() => fake.Active == 0);
        Assert.Equal(0, notifications);
    }

    [Fact]
    public async Task Missing_cache_retries_after_three_seconds_and_same_key_can_recover()
    {
        var fake = new HeldResolver();
        var clock = new TestClock();
        await using var service = new QqLyricsCoordinator(fake, () => { }, clock.Read);
        service.Request(Track, Enabled);
        await fake.UntilCount(1);
        fake[0].Complete(new(Status: "尚未缓存"));
        await UntilSnapshot(service, Track, value => !value.Pending && value.Status == "尚未缓存");
        clock.Advance(2);
        service.Request(Track, Enabled);
        Assert.Equal(1, fake.Count);
        clock.Advance(1);
        service.Request(Track, Enabled);
        await fake.UntilCount(2);
        fake[1].Complete(Good("now available"));
        Assert.True((await UntilSnapshot(service, Track, value => value.HasLyrics)).HasLyrics);
    }

    [Fact]
    public async Task Recheck_keeps_verified_body_while_pending_but_conflict_revokes_it()
    {
        var fake = new HeldResolver();
        var clock = new TestClock();
        await using var service = new QqLyricsCoordinator(fake, () => { }, clock.Read);
        service.Request(Track, Enabled);
        await fake.UntilCount(1);
        fake[0].Complete(Good("verified"));
        await UntilSnapshot(service, Track, value => value.HasLyrics);
        clock.Advance(30);
        var rechecking = service.Request(Track, Enabled);
        Assert.True(rechecking.HasLyrics);
        Assert.True(rechecking.Pending);
        await fake.UntilCount(2);
        fake[1].Complete(new(Status: "候选内容冲突"));
        var conflict = await UntilSnapshot(service, Track, value => !value.Pending);
        Assert.False(conflict.HasLyrics);
        Assert.Equal("候选内容冲突", conflict.Status);
    }

    [Fact]
    public async Task Explicit_transient_failure_retains_the_same_verified_body_and_retries_soon()
    {
        var fake = new HeldResolver();
        var clock = new TestClock();
        await using var service = new QqLyricsCoordinator(fake, () => { }, clock.Read);
        service.Request(Track, Enabled);
        await fake.UntilCount(1);
        fake[0].Complete(Good("verified"));
        await UntilSnapshot(service, Track, value => value.HasLyrics);
        clock.Advance(30);
        service.Request(Track, Enabled);
        await fake.UntilCount(2);
        fake[1].Complete(new(Status: "缓存更新中", RetainExistingOnMiss: true));
        var retained = await UntilSnapshot(service, Track, value => !value.Pending);
        Assert.True(retained.HasLyrics);
        Assert.Contains("verified", retained.Lrc);
        clock.Advance(3);
        service.Request(Track, Enabled);
        await fake.UntilCount(3);
        fake[2].Complete(new(Status: "已删除"));
        Assert.False((await UntilSnapshot(service, Track, value => !value.Pending)).HasLyrics);
    }

    [Fact]
    public async Task Invalid_data_exception_does_not_inherit_transient_IO_retention()
    {
        var fake = new HeldResolver();
        var clock = new TestClock();
        await using var service = new QqLyricsCoordinator(fake, () => { }, clock.Read);
        service.Request(Track, Enabled);
        await fake.UntilCount(1);
        fake[0].Complete(Good("verified"));
        await UntilSnapshot(service, Track, value => value.HasLyrics);
        clock.Advance(30);
        service.Request(Track, Enabled);
        await fake.UntilCount(2);
        fake[1].Fail(new InvalidDataException());
        Assert.False((await UntilSnapshot(service, Track, value => !value.Pending)).HasLyrics);
    }

    [Fact]
    public async Task Disable_and_new_confirmed_identity_clear_lyrics_without_waiting_for_a_lookup()
    {
        var fake = new HeldResolver();
        await using var service = new QqLyricsCoordinator(fake, () => { });
        service.Request(Track, Enabled);
        await fake.UntilCount(1);
        fake[0].Complete(Good("verified"));
        await UntilSnapshot(service, Track, value => value.HasLyrics);
        var confirmed = Enabled with { ConfirmedSong = new("123", "00123456789ABC", "Song", "Singer", "Album", 200) };
        Assert.False(service.Request(Track, confirmed).HasLyrics);
        await fake.UntilCount(2);
        Assert.False(service.Request(Track, Enabled with { Enabled = false }).HasLyrics);
        fake[1].Complete(Good("late"));
        await Until(() => fake.Active == 0);
        Assert.False(service.Request(Track, Enabled with { Enabled = false }).HasLyrics);
    }

    [Fact]
    public async Task Turning_fuzzy_off_revokes_the_body_and_rejects_a_late_fuzzy_recheck()
    {
        var fake = new HeldResolver();
        var clock = new TestClock();
        await using var service = new QqLyricsCoordinator(fake, () => { }, clock.Read);
        var fuzzy = Enabled with { AllowFuzzyMatch = true };
        service.Request(Track, fuzzy);
        await fake.UntilCount(1);
        fake[0].Complete(Good("fuzzy recording") with { Confidence = "模糊匹配" });
        await UntilSnapshot(service, Track, value => value.HasLyrics, fuzzy);

        clock.Advance(30);
        Assert.True(service.Request(Track, fuzzy).HasLyrics);
        await fake.UntilCount(2);
        var cleared = service.Request(Track, Enabled);
        Assert.False(cleared.HasLyrics);
        Assert.True(cleared.Pending);
        Assert.True(fake[1].Token.IsCancellationRequested);
        fake[1].Complete(Good("late fuzzy recording"));
        await fake.UntilCount(3);
        Assert.False(fake[2].Options.AllowFuzzyMatch);
        Assert.False(service.Request(Track, Enabled).HasLyrics);
        fake[2].Complete(new(Status: "严格匹配无结果"));
        var strict = await UntilSnapshot(service, Track, value => !value.Pending);
        Assert.False(strict.HasLyrics);
        Assert.Equal("严格匹配无结果", strict.Status);
        Assert.Equal(1, fake.PeakActive);
    }

    [Fact]
    public async Task Oversized_or_unstructured_returned_lyrics_are_not_published()
    {
        var fake = new HeldResolver();
        await using var service = new QqLyricsCoordinator(fake, () => { });
        service.Request(Track, Enabled);
        await fake.UntilCount(1);
        fake[0].Complete(new(new string('x', 16 * 1024 + 1), "unbounded", 1));
        Assert.False((await UntilSnapshot(service, Track, value => !value.Pending)).HasLyrics);
    }

    [Fact]
    public async Task Correction_search_revisions_keep_the_body_and_only_the_latest_candidate_list_can_publish()
    {
        var fake = new HeldResolver();
        await using var service = new QqLyricsCoordinator(fake, () => { });
        service.Request(Track, Enabled);
        await fake.UntilCount(1);
        fake[0].Complete(Good("playing body"));
        var original = await UntilSnapshot(service, Track, value => value.HasLyrics);
        var firstSearch = Enabled with { CandidateSearchRevision = 1 };
        Assert.Equal(original.Lrc, service.Request(Track, firstSearch).Lrc);
        await fake.UntilCount(2);
        var latestSearch = Enabled with { CandidateSearchRevision = 2 };
        Assert.Equal(original.Lrc, service.Request(Track, latestSearch).Lrc);
        Assert.True(fake[1].Token.IsCancellationRequested);
        var old = new QqLyricsCandidate(new("123", "00123456789ABC", "old candidate", "Singer", "Album", 200), 70, "old", false);
        var current = old with { Song = old.Song with { SongId = "456", Title = "current candidate" } };
        fake[1].Complete(new(Status: "old search", Candidates: [old]));
        await fake.UntilCount(3);
        Assert.Equal(original.Lrc, service.Request(Track, latestSearch).Lrc);
        fake[2].Complete(Good("must not replace current body") with { Candidates = [current], IdentityStatus = "new candidates" });
        var final = await UntilSnapshot(service, Track, value => !value.Pending, latestSearch);
        Assert.Equal(original.Lrc, final.Lrc);
        Assert.Equal(original.Status, final.Status);
        Assert.Equal("current candidate", Assert.Single(final.Candidates!).Song.Title);
        Assert.Equal("new candidates", final.IdentityStatus);

        var disabledOnline = latestSearch with { SearchQqOnline = false };
        var revoked = service.Request(Track, disabledOnline);
        Assert.False(revoked.HasLyrics);
        Assert.Null(revoked.Candidates);
        await fake.UntilCount(4);
        fake[3].Complete(new(Status: "online disabled"));
        await UntilSnapshot(service, Track, value => !value.Pending, disabledOnline);
    }

    [Theory]
    [InlineData("NaN")]
    [InlineData("Infinity")]
    [InlineData("negative duration")]
    [InlineData("zero duration")]
    [InlineData("over day")]
    [InlineData("negative score")]
    [InlineData("over score")]
    [InlineData("bad ID")]
    [InlineData("zero ID")]
    [InlineData("oversized ID")]
    [InlineData("bad MID")]
    public async Task Invalid_candidate_values_are_rejected_before_the_UI_can_construct_a_duration(string kind)
    {
        var fake = new HeldResolver();
        await using var service = new QqLyricsCoordinator(fake, () => { });
        var song = new QqVerifiedSong("123", "00123456789ABC", "Song", "Singer", "Album", 200);
        song = kind switch
        {
            "NaN" => song with { DurationSeconds = double.NaN },
            "Infinity" => song with { DurationSeconds = double.PositiveInfinity },
            "negative duration" => song with { DurationSeconds = -1 },
            "zero duration" => song with { DurationSeconds = 0 },
            "over day" => song with { DurationSeconds = 86401 },
            "bad ID" => song with { SongId = "../123" },
            "zero ID" => song with { SongId = "0" },
            "oversized ID" => song with { SongId = "1234567890123" },
            "bad MID" => song with { SongMid = "wrong" },
            _ => song
        };
        var score = kind == "negative score" ? -1 : kind == "over score" ? 101 : 100;
        service.Request(Track, Enabled);
        await fake.UntilCount(1);
        fake[0].Complete(Good("must not publish") with { Candidates = [new(song, score, "invalid test", true)] });
        var rejected = await UntilSnapshot(service, Track, value => !value.Pending);
        Assert.False(rejected.HasLyrics);
        Assert.Null(rejected.Candidates);
        Assert.Contains("校验未通过", rejected.Status);
    }

    [Fact]
    public async Task Explicit_revocation_wins_over_correction_retention_and_invalid_payload_fields()
    {
        var fake = new HeldResolver();
        await using var service = new QqLyricsCoordinator(fake, () => { });
        service.Request(Track, Enabled);
        await fake.UntilCount(1);
        fake[0].Complete(Good("old body"));
        await UntilSnapshot(service, Track, value => value.HasLyrics);
        var correction = Enabled with { CandidateSearchRevision = 1 };
        Assert.True(service.Request(Track, correction).HasLyrics);
        await fake.UntilCount(2);
        fake[1].Complete(Good("invalid body\0") with { RetainExistingOnMiss = true, RevokeExisting = true, IdentityStatus = "known native change" });
        var revoked = await UntilSnapshot(service, Track, value => !value.Pending, correction);
        Assert.False(revoked.HasLyrics);
        Assert.True(revoked.RevokeExisting);
        Assert.False(revoked.RetainExistingOnMiss);
        Assert.Null(revoked.Candidates);
    }

    [Fact]
    public async Task Reset_discards_late_completion_and_dispose_never_notifies_after_shutdown()
    {
        var fake = new HeldResolver();
        var notices = 0;
        var service = new QqLyricsCoordinator(fake, () => Interlocked.Increment(ref notices));
        service.Request(Track, Enabled);
        await fake.UntilCount(1);
        service.Reset();
        var shutdown = service.DisposeAsync().AsTask();
        fake[0].Complete(Good("late"));
        await shutdown;
        Assert.Equal(0, notices);
        Assert.False(service.Request(Track, Enabled).HasLyrics);
    }

    private static async Task<QqLyricsSnapshot> UntilSnapshot(QqLyricsCoordinator service, QqLyricsTrack track,
        Func<QqLyricsSnapshot, bool> condition, QqLyricsLookupOptions? options = null)
    {
        QqLyricsSnapshot? current = null;
        await Until(() => condition(current = service.Request(track, options ?? Enabled)));
        return current!;
    }
    private static async Task Until(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        while (!condition()) await Task.Delay(5, timeout.Token);
    }
    private sealed class TestClock
    {
        private long ticks = new DateTimeOffset(2026, 12, 3, 0, 0, 0, TimeSpan.Zero).Ticks;
        public DateTimeOffset Read() => new(Interlocked.Read(ref ticks), TimeSpan.Zero);
        public void Advance(int seconds) => Interlocked.Add(ref ticks, TimeSpan.FromSeconds(seconds).Ticks);
    }
    private sealed class HeldResolver : IQqLyricsResolver
    {
        private readonly List<Call> calls = [];
        private int active, peak;
        public int Count { get { lock (calls) return calls.Count; } }
        public int Active => Volatile.Read(ref active);
        public int PeakActive => Volatile.Read(ref peak);
        public Call this[int index] { get { lock (calls) return calls[index]; } }
        public Task UntilCount(int count) => Until(() => Count >= count);
        public async Task<QqLyricsSnapshot> ResolveAsync(QqLyricsTrack track, QqLyricsLookupOptions options, CancellationToken token)
        {
            var call = new Call(track, options, token);
            var current = Interlocked.Increment(ref active);
            var previous = Volatile.Read(ref peak);
            while (current > previous && Interlocked.CompareExchange(ref peak, current, previous) != previous) previous = Volatile.Read(ref peak);
            lock (calls) calls.Add(call);
            try { return await call.Completion.Task; }
            finally { Interlocked.Decrement(ref active); }
        }
    }
    private sealed class Call(QqLyricsTrack track, QqLyricsLookupOptions options, CancellationToken token)
    {
        public QqLyricsTrack Track { get; } = track;
        public QqLyricsLookupOptions Options { get; } = options;
        public CancellationToken Token { get; } = token;
        public TaskCompletionSource<QqLyricsSnapshot> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public void Complete(QqLyricsSnapshot result) => Completion.SetResult(result);
        public void Fail(Exception error) => Completion.SetException(error);
    }
}
