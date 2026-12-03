using System.Net;
using System.Text;
using System.Text.Json;
using MiPlay.Windows.Media.Lyrics;

namespace MiPlay.Windows.Lyrics.Tests;

public sealed class QqLyricsCandidateSearchTests
{
    private static readonly QqLyricsTrack Track = new("QQMusic.exe", "Test Song", "Artist", "Album", 200.391, "binding");
    private const string Mid = "001AbCdE123456";

    [Fact]
    public async Task SearchUsesOneFixedAnonymousOfficialSongRequest()
    {
        var handler = new Handler((_, _) => Task.FromResult(Response(Song())));
        using var source = new QqExactLyricsSource(handler);
        var result = Assert.Single(await source.SearchCandidatesAsync(Track, default));
        Assert.True(result.StrongMatch);
        Assert.Equal(100, result.Score);
        var seen = Assert.Single(handler.Seen);
        Assert.Equal("https://u.y.qq.com/cgi-bin/musicu.fcg", seen.Uri);
        Assert.False(seen.Cookie || seen.Authorization);
        using var body = JsonDocument.Parse(seen.Body);
        var req = body.RootElement.GetProperty("req");
        Assert.Equal("music.search.SearchCgiService", req.GetProperty("module").GetString());
        Assert.Equal("DoSearchForQQMusicDesktop", req.GetProperty("method").GetString());
        var param = req.GetProperty("param");
        Assert.Equal("Test Song Artist", param.GetProperty("query").GetString());
        Assert.Equal(0, param.GetProperty("search_type").GetInt32());
        Assert.Equal(1, param.GetProperty("page_num").GetInt32());
        Assert.Equal(20, param.GetProperty("num_per_page").GetInt32());
    }

    [Fact]
    public async Task RankingIsStableBoundedAndDuplicateIdsAreNotRepeated()
    {
        var values = Enumerable.Range(1, 12).Select(i => Song(id: i, mid: i.ToString("D14"), duration: 210 + i)).Reverse().ToList();
        values.Add(Song(id: 100, mid: Mid)); values.Add(Song(id: 100, mid: Mid));
        var handler = new Handler((_, _) => Task.FromResult(Response(values.ToArray())));
        using var source = new QqExactLyricsSource(handler);
        var result = await source.SearchCandidatesAsync(Track, default);
        Assert.Equal(8, result.Count);
        Assert.Equal("100", result[0].Song.SongId);
        Assert.True(result[0].StrongMatch);
        Assert.Equal(result.Count, result.Select(c => c.Song.SongId).Distinct().Count());
        Assert.Equal(result.Count, result.Select(c => c.Song.SongMid).Distinct().Count());
        Assert.All(result, c => Assert.InRange(c.Score, 0, 100));
    }

    [Fact]
    public async Task ConflictingIdsOrMidsAreWithdrawnInsteadOfSelectedAsStrong()
    {
        var handler = new Handler((_, _) => Task.FromResult(Response(
            Song(id: 1, mid: "00000000000001"), Song(id: 1, mid: "00000000000002"),
            Song(id: 3, mid: "00000000000003"), Song(id: 4, mid: "00000000000003"))));
        using var source = new QqExactLyricsSource(handler);
        Assert.Empty(await source.SearchCandidatesAsync(Track, default));
    }

    [Fact]
    public async Task InvalidSongRecordsAreSkippedAndMissingDurationRemainsManualOnly()
    {
        var validWithoutDuration = new { id = 10, mid = Mid, title = Track.Title, singer = new[] { new { name = Track.Artist } }, album = new { name = Track.Album } };
        var handler = new Handler((_, _) => Task.FromResult(Response(Song(mid: "wrong"), Song(duration: -1), Song(duration: 86401),
            Song(title: "x\0y"), Song(title: new string('x', 1025)), validWithoutDuration)));
        using var source = new QqExactLyricsSource(handler);
        var result = Assert.Single(await source.SearchCandidatesAsync(Track, default));
        Assert.Equal("10", result.Song.SongId);
        Assert.Equal(0, result.Song.DurationSeconds);
        Assert.False(result.StrongMatch);
    }

    [Fact]
    public async Task InvalidOrExcessiveCurrentMetadataNeverSearches()
    {
        var handler = new Handler((_, _) => throw new InvalidOperationException());
        using var source = new QqExactLyricsSource(handler);
        foreach (var track in new[] { Track with { SourceId = "Browser.exe" }, Track with { Title = "" }, Track with { Artist = "" },
            Track with { Title = new string('x', 257) }, Track with { Title = "bad\nquery" }, Track with { DurationSeconds = double.NaN } })
            Assert.Empty(await source.SearchCandidatesAsync(track, default));
        Assert.Empty(handler.Seen);
    }

    [Theory]
    [InlineData("Test Song", "Live")]
    [InlineData("Test Song (Remix)", "")]
    public async Task SeparatelyReportedSearchVersionTextIsPreservedAndNeverSilentlyStrong(string name, string subtitle)
    {
        var value = new { id = 1234567, mid = Mid, title = Track.Title, name, subtitle,
            singer = new[] { new { name = Track.Artist } }, album = new { name = Track.Album }, interval = 200 };
        var handler = new Handler((_, _) => Task.FromResult(Response(value)));
        using var source = new QqExactLyricsSource(handler);
        var candidate = Assert.Single(await source.SearchCandidatesAsync(Track, default));
        Assert.False(candidate.StrongMatch);
        Assert.Contains(subtitle.Length > 0 ? subtitle : "Remix", candidate.Song.Title);
    }

    [Fact]
    public async Task SuccessAndEmptyResultsAreCachedForThirtySecondsAndExpire()
    {
        var now = DateTimeOffset.UtcNow;
        var handler = new Handler((request, _) => Task.FromResult(request.Method == HttpMethod.Get ? LegacyResponse() : Response()));
        using var source = new QqExactLyricsSource(handler, utcNow: () => now);
        Assert.Empty(await source.SearchCandidatesAsync(Track, default));
        Assert.Empty(await source.SearchCandidatesAsync(Track, default));
        Assert.Equal(2, handler.Seen.Count);
        now = now.AddSeconds(30);
        await source.SearchCandidatesAsync(Track, default);
        Assert.Equal(4, handler.Seen.Count);
    }

    [Fact]
    public async Task FailedRequestsAreThrottledButNotConvertedToSuccessfulEmptyResults()
    {
        var now = DateTimeOffset.UtcNow;
        var handler = new Handler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)));
        using var source = new QqExactLyricsSource(handler, utcNow: () => now);
        await Assert.ThrowsAsync<HttpRequestException>(() => source.SearchCandidatesAsync(Track, default));
        now = now.AddSeconds(29);
        await Assert.ThrowsAsync<HttpRequestException>(() => source.SearchCandidatesAsync(Track, default));
        Assert.Single(handler.Seen);
        now = now.AddSeconds(2);
        await Assert.ThrowsAsync<HttpRequestException>(() => source.SearchCandidatesAsync(Track, default));
        Assert.Equal(2, handler.Seen.Count);
    }

    [Fact]
    public async Task CacheRetainsAtMostSixtyFourTrackKeys()
    {
        var now = DateTimeOffset.UtcNow;
        var handler = new Handler((request, _) => Task.FromResult(request.Method == HttpMethod.Get ? LegacyResponse() : Response()));
        using var source = new QqExactLyricsSource(handler, utcNow: () => now);
        for (var i = 0; i < 65; i++) { await source.SearchCandidatesAsync(Track with { Title = "Track " + i }, default); now = now.AddMilliseconds(1); }
        await source.SearchCandidatesAsync(Track with { Title = "Track 0" }, default);
        Assert.Equal(132, handler.Seen.Count);
    }

    [Fact]
    public async Task CachedResultsAreImmutableAndStillRespectCallerCancellation()
    {
        var handler = new Handler((_, _) => Task.FromResult(Response(Song())));
        using var source = new QqExactLyricsSource(handler);
        var result = await source.SearchCandidatesAsync(Track, default);
        Assert.Throws<NotSupportedException>(() => ((IList<QqLyricsCandidate>)result).Clear());
        using var cancel = new CancellationTokenSource(); cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => source.SearchCandidatesAsync(Track, cancel.Token));
        Assert.Single(handler.Seen);
    }

    [Fact]
    public async Task LateCancelledSearchDoesNotPopulateCache()
    {
        var blocked = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new Handler((_, _) => blocked.Task);
        using var source = new QqExactLyricsSource(handler);
        using var cancel = new CancellationTokenSource();
        var pending = source.SearchCandidatesAsync(Track, cancel.Token); cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        blocked.SetResult(Response(Song()));
        Assert.Single(await source.SearchCandidatesAsync(Track, default));
        Assert.Equal(2, handler.Seen.Count);
    }

    [Fact]
    public async Task DeadlineBoundsAHandlerThatIgnoresCancellationAndIsThrottled()
    {
        var blocked = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new Handler((_, _) => blocked.Task);
        using var source = new QqExactLyricsSource(handler, TimeSpan.FromMilliseconds(30));
        await Assert.ThrowsAsync<TimeoutException>(() => source.SearchCandidatesAsync(Track, default));
        await Assert.ThrowsAsync<TimeoutException>(() => source.SearchCandidatesAsync(Track, default));
        Assert.Single(handler.Seen);
        blocked.SetResult(Response());
    }

    [Fact]
    public async Task ConcurrentSameTrackSearchesShareTheCompletedCacheResult()
    {
        var blocked = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new Handler((_, _) => blocked.Task);
        using var source = new QqExactLyricsSource(handler);
        var first = source.SearchCandidatesAsync(Track, default);
        var second = source.SearchCandidatesAsync(Track, default);
        blocked.SetResult(Response(Song()));
        Assert.Single(await first); Assert.Single(await second);
        Assert.Single(handler.Seen);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"code\":0,\"req\":{\"code\":0,\"data\":{}}}")]
    [InlineData("{\"code\":0,\"req\":{\"code\":0,\"data\":{\"body\":{\"song\":{\"list\":{}}}}}}")]
    [InlineData("{\"code\":0,\"req\":{\"code\":500,\"data\":{}}}")]
    public async Task MalformedOrRejectedSearchIsNotAUsableCandidateList(string json)
    {
        var handler = new Handler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json) }));
        using var source = new QqExactLyricsSource(handler);
        await Assert.ThrowsAsync<InvalidDataException>(() => source.SearchCandidatesAsync(Track, default));
        await Assert.ThrowsAsync<InvalidDataException>(() => source.SearchCandidatesAsync(Track, default));
        Assert.Single(handler.Seen);
    }

    [Fact]
    public async Task ExcessiveSearchResponseIsRejectedByTheExistingOneMiBBoundary()
    {
        var handler = new Handler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[1024 * 1024 + 1]) }));
        using var source = new QqExactLyricsSource(handler);
        await Assert.ThrowsAsync<InvalidDataException>(() => source.SearchCandidatesAsync(Track, default));
    }

    [Fact]
    public async Task SearchRedirectsCannotBeFollowedToAnyHost()
    {
        var handler = new Handler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Found) { Headers = { Location = new("https://127.0.0.1/private") } }));
        using var source = new QqExactLyricsSource(handler);
        await Assert.ThrowsAsync<HttpRequestException>(() => source.SearchCandidatesAsync(Track, default));
        Assert.Single(handler.Seen);
    }

    [Fact]
    public async Task AValidEmptyDesktopTableHasExactlyOneFixedQqLegacyFallback()
    {
        var handler = new Handler((request, _) => Task.FromResult(request.Method == HttpMethod.Get ? LegacyResponse(LegacySong()) : Response()));
        using var source = new QqExactLyricsSource(handler);
        var result = Assert.Single(await source.SearchCandidatesAsync(Track, default));
        Assert.True(result.StrongMatch);
        Assert.Equal(2, handler.Seen.Count);
        var fallback = handler.Seen[1];
        Assert.StartsWith("https://c.y.qq.com/soso/fcgi-bin/client_search_cp?format=json&w=Test%20Song%20Artist&", fallback.Uri);
        Assert.DoesNotContain("new_json", fallback.Uri);
        Assert.False(fallback.Cookie || fallback.Authorization);
        await source.SearchCandidatesAsync(Track, default);
        Assert.Equal(2, handler.Seen.Count);
    }

    [Fact]
    public async Task LegacyQueryCannotInjectParametersOrHosts()
    {
        var handler = new Handler((request, _) => Task.FromResult(request.Method == HttpMethod.Get ? LegacyResponse() : Response()));
        using var source = new QqExactLyricsSource(handler);
        await source.SearchCandidatesAsync(Track with { Title = "Song &callback=https://127.0.0.1/" }, default);
        var uri = new Uri(handler.Seen[1].Uri);
        Assert.Equal("c.y.qq.com", uri.Host);
        Assert.Contains("%26callback%3Dhttps%3A%2F%2F127.0.0.1%2F", uri.Query);
        Assert.DoesNotContain("&callback=", uri.Query);
    }

    [Theory]
    [InlineData(true)] [InlineData(false)]
    public async Task LegacyFailureDoesNotBecomeASuccessfulEmptyResult(bool excessive)
    {
        var handler = new Handler((request, _) => Task.FromResult(request.Method != HttpMethod.Get ? Response() :
            excessive ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[1024 * 1024 + 1]) } :
            new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"code\":0,\"data\":{}}") }));
        using var source = new QqExactLyricsSource(handler);
        await Assert.ThrowsAsync<InvalidDataException>(() => source.SearchCandidatesAsync(Track, default));
        await Assert.ThrowsAsync<InvalidDataException>(() => source.SearchCandidatesAsync(Track, default));
        Assert.Equal(2, handler.Seen.Count);
    }

    [Fact]
    public async Task LegacyRedirectIsNeverFollowedAndFailureIsThrottled()
    {
        var handler = new Handler((request, _) => Task.FromResult(request.Method != HttpMethod.Get ? Response() :
            new HttpResponseMessage(HttpStatusCode.Found) { Headers = { Location = new("https://127.0.0.1/private") } }));
        using var source = new QqExactLyricsSource(handler);
        await Assert.ThrowsAsync<HttpRequestException>(() => source.SearchCandidatesAsync(Track, default));
        await Assert.ThrowsAsync<HttpRequestException>(() => source.SearchCandidatesAsync(Track, default));
        Assert.Equal(2, handler.Seen.Count);
    }

    [Fact]
    public async Task DesktopAndLegacyShareOneTotalDeadline()
    {
        var blocked = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new Handler(async (request, token) =>
        {
            if (request.Method == HttpMethod.Get) return await blocked.Task;
            await Task.Delay(10, token); return Response();
        });
        using var source = new QqExactLyricsSource(handler, TimeSpan.FromMilliseconds(100));
        await Assert.ThrowsAsync<TimeoutException>(() => source.SearchCandidatesAsync(Track, default));
        Assert.Equal(2, handler.Seen.Count);
        blocked.SetResult(LegacyResponse());
    }

    private static object Song(int id = 1234567, string mid = Mid, string title = "Test Song", string artist = "Artist", string album = "Album", double duration = 200) =>
        new { id, mid, title, singer = new[] { new { name = artist } }, album = new { name = album }, interval = duration };
    private static HttpResponseMessage Response(params object[] values) => new(HttpStatusCode.OK)
    { Content = new StringContent(JsonSerializer.Serialize(new { code = 0, req = new { code = 0, data = new { body = new { song = new { list = values } } } } }), Encoding.UTF8, "application/json") };
    private static object LegacySong() => new { songid = 1234567, songmid = Mid, songname = Track.Title, singer = new[] { new { name = Track.Artist } }, albumname = Track.Album, interval = 200 };
    private static HttpResponseMessage LegacyResponse(params object[] values) => new(HttpStatusCode.OK)
    { Content = new StringContent(JsonSerializer.Serialize(new { code = 0, data = new { song = new { list = values } } }), Encoding.UTF8, "application/json") };
    private sealed record Request(string Uri, string Body, bool Cookie, bool Authorization);
    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        public List<Request> Seen { get; } = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Seen.Add(new(request.RequestUri!.AbsoluteUri, request.Content is null ? "" : await request.Content.ReadAsStringAsync(token), request.Headers.Contains("Cookie"), request.Headers.Authorization is not null));
            return await send(request, token);
        }
    }
}
