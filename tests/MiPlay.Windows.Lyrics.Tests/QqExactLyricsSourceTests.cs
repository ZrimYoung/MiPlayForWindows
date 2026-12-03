using System.Net;
using System.Text;
using System.Text.Json;
using MiPlay.Windows.Media.Lyrics;

namespace MiPlay.Windows.Lyrics.Tests;

public sealed class QqExactLyricsSourceTests
{
    private const string Id = "1234567", Mid = "001AbCdE123456";
    private static readonly QqLyricsTrack Track = new("QQMusic.exe", "Test Song", "Test Singer", "Test Album", 200.391, "binding-1");
    private static readonly QqVerifiedSong Song = new(Id, Mid, "Test Song", "Test Singer", "Test Album", 200);

    [Fact]
    public async Task NumericReferenceUsesOnlyExactIdLookup()
    {
        var handler = new Handler((request, _) => Task.FromResult(Detail()));
        using var source = new QqExactLyricsSource(handler);
        var result = await source.ResolveReferenceAsync(Id, default);
        Assert.Equal(Song, result);
        var request = Assert.Single(handler.Requests);
        Assert.Equal("https://u.y.qq.com/cgi-bin/musicu.fcg", request.Uri);
        using var body = JsonDocument.Parse(request.Body);
        var query = body.RootElement.GetProperty("req");
        Assert.Equal("get_song_detail_yqq", query.GetProperty("method").GetString());
        Assert.Equal(1234567, query.GetProperty("param").GetProperty("song_id").GetInt64());
        Assert.DoesNotContain("search", request.Body, StringComparison.OrdinalIgnoreCase);
        Assert.False(request.Cookie || request.Authorization);
    }

    [Fact]
    public async Task MidReferenceRequiresReturnedMidToMatch()
    {
        var handler = new Handler((_, _) => Task.FromResult(Detail(mid: "009Other123456")));
        using var source = new QqExactLyricsSource(handler);
        await Assert.ThrowsAsync<InvalidDataException>(() => source.ResolveReferenceAsync(Mid, default));
    }

    [Fact]
    public async Task ShortShareFollowsOnlyCheckedRedirectThenQueriesExactId()
    {
        var handler = new Handler((request, _) =>
        {
            if (request.Method == HttpMethod.Get)
            {
                var redirect = new HttpResponseMessage(HttpStatusCode.Found);
                redirect.Headers.Location = new($"https://y.qq.com/n/ryqq_v2/songDetail/{Id}?ADTAG=share");
                redirect.Headers.TryAddWithoutValidation("Set-Cookie", "research=not-forwarded; Path=/");
                return Task.FromResult(redirect);
            }
            return Task.FromResult(Detail());
        });
        using var source = new QqExactLyricsSource(handler);
        Assert.Equal(Song, await source.ResolveReferenceAsync("https://c6.y.qq.com/base/fcgi-bin/u?__=test", default));
        Assert.Equal(2, handler.Requests.Count);
        Assert.All(handler.Requests, request => Assert.False(request.Cookie || request.Authorization));
        Assert.Equal("POST", handler.Requests[1].Method);
    }

    [Theory]
    [InlineData("http://y.qq.com/n/ryqq/songDetail/1234567")]
    [InlineData("https://y.qq.com.evil.example/n/ryqq/songDetail/1234567")]
    [InlineData("https://evil.example/?songid=1234567")]
    [InlineData("https://127.0.0.1/?songid=1234567")]
    [InlineData("https://user:password@y.qq.com/n/ryqq/songDetail/1234567")]
    [InlineData("https://y.qq.com:8443/n/ryqq/songDetail/1234567")]
    [InlineData("file:///C:/QQMusic/1234567")]
    public async Task UnsupportedReferencesNeverOpenTheNetwork(string reference)
    {
        var handler = new Handler((_, _) => throw new InvalidOperationException("No request expected"));
        using var source = new QqExactLyricsSource(handler);
        await Assert.ThrowsAsync<ArgumentException>(() => source.ResolveReferenceAsync(reference, default));
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task ConflictingIdsInOneLinkAreRejected()
    {
        var handler = new Handler((_, _) => throw new InvalidOperationException("No request expected"));
        using var source = new QqExactLyricsSource(handler);
        await Assert.ThrowsAsync<InvalidDataException>(() => source.ResolveReferenceAsync(
            $"https://y.qq.com/n/ryqq/songDetail/{Id}?songid=7654321", default));
        Assert.Empty(handler.Requests);
    }

    [Theory]
    [InlineData("http://y.qq.com/n/ryqq/songDetail/1234567")]
    [InlineData("https://localhost/n/ryqq/songDetail/1234567")]
    [InlineData("https://u.y.qq.com/cgi-bin/musicu.fcg")]
    public async Task RedirectCannotLeaveApprovedShareHosts(string redirectUri)
    {
        var handler = new Handler((_, _) =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.TemporaryRedirect);
            response.Headers.Location = new(redirectUri);
            return Task.FromResult(response);
        });
        using var source = new QqExactLyricsSource(handler);
        await Assert.ThrowsAsync<InvalidDataException>(() => source.ResolveReferenceAsync(
            "https://c6.y.qq.com/base/fcgi-bin/u?__=test", default));
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task StaticJavascriptRedirectIsParsedWithoutExecutingScripts()
    {
        var handler = new Handler((request, _) => Task.FromResult(request.Method == HttpMethod.Get
            ? new(HttpStatusCode.OK) { Content = new StringContent($"<script>location.replace('https://y.qq.com/n/ryqq/songDetail/{Id}');</script>") }
            : Detail()));
        using var source = new QqExactLyricsSource(handler);
        Assert.Equal(Song, await source.ResolveReferenceAsync("https://c6.y.qq.com/base/fcgi-bin/u?__=test", default));
    }

    [Fact]
    public async Task AmbiguousJavascriptRedirectsAreRejected()
    {
        var handler = new Handler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("<script>location.href='https://y.qq.com/n/ryqq/songDetail/1234567';location.href='https://y.qq.com/n/ryqq/songDetail/7654321';</script>")
        }));
        using var source = new QqExactLyricsSource(handler);
        await Assert.ThrowsAsync<InvalidDataException>(() => source.ResolveReferenceAsync(
            "https://c6.y.qq.com/base/fcgi-bin/u?__=test", default));
    }

    [Fact]
    public async Task RedirectLoopsAreBounded()
    {
        var handler = new Handler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Found)
        { Headers = { Location = new("https://c6.y.qq.com/base/fcgi-bin/u?__=loop") } }));
        using var source = new QqExactLyricsSource(handler);
        await Assert.ThrowsAsync<InvalidDataException>(() => source.ResolveReferenceAsync(
            "https://c6.y.qq.com/base/fcgi-bin/u?__=loop", default));
        Assert.Equal(5, handler.Requests.Count);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LyricsAreDecodedFromPlainOrBase64WithTheirOriginalTimes(bool base64)
    {
        const string text = "[00:01.25]Synthetic first line\n[00:10.50]Synthetic second line\n";
        var handler = new Handler((_, _) => Task.FromResult(Lyrics(base64 ? Convert.ToBase64String(Encoding.UTF8.GetBytes(text)) : text)));
        using var source = new QqExactLyricsSource(handler);
        var result = await source.GetLyricsAsync(Track, Song, default);
        Assert.True(result.HasLyrics);
        Assert.Equal(2, result.LineCount);
        Assert.Contains("[00:01.250]", result.Lrc);
        Assert.Contains("Synthetic second line", result.Lrc);
        using var body = JsonDocument.Parse(Assert.Single(handler.Requests).Body);
        var query = body.RootElement.GetProperty("req");
        Assert.Equal("GetPlayLyricInfo", query.GetProperty("method").GetString());
        Assert.Equal(1234567, query.GetProperty("param").GetProperty("songID").GetInt64());
    }

    [Fact]
    public async Task WrongSourceOrVersionNeverRequestsLyrics()
    {
        var handler = new Handler((_, _) => throw new InvalidOperationException("No request expected"));
        using var source = new QqExactLyricsSource(handler);
        foreach (var track in new[]
        {
            Track with { SourceId = "Browser.exe" }, Track with { Title = "Test Song (Live)" },
            Track with { Album = "Different edition" }, Track with { Artist = "Different singer" },
            Track with { DurationSeconds = 204 }, Track with { DurationSeconds = double.NaN }
        }) Assert.False((await source.GetLyricsAsync(track, Song, default)).HasLyrics);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task ReturnedLyricIdMustMatchTheConfirmedRecording()
    {
        var handler = new Handler((_, _) => Task.FromResult(Lyrics("[00:01.00]Synthetic", id: "7654321")));
        using var source = new QqExactLyricsSource(handler);
        var rejected = await source.GetLyricsAsync(Track, Song, default);
        Assert.False(rejected.HasLyrics);
        Assert.False(rejected.RetainExistingOnMiss);
    }

    [Fact]
    public async Task UnexpectedEncryptedResponseIsRejected()
    {
        var handler = new Handler((_, _) => Task.FromResult(Lyrics("[00:01.00]Synthetic", crypt: 1)));
        using var source = new QqExactLyricsSource(handler);
        var rejected = await source.GetLyricsAsync(Track, Song, default);
        Assert.False(rejected.HasLyrics);
        Assert.False(rejected.RetainExistingOnMiss);
    }

    [Fact]
    public async Task ExcessiveResponseIsRejectedBeforeParsing()
    {
        var handler = new Handler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        { Content = new ByteArrayContent(new byte[1024 * 1024 + 1]) }));
        using var source = new QqExactLyricsSource(handler);
        await Assert.ThrowsAsync<InvalidDataException>(() => source.ResolveReferenceAsync(Id, default));
    }

    [Fact]
    public async Task ChunkedResponseIsBoundedWithoutAContentLength()
    {
        var stream = new NonSeekableReadStream(new byte[1024 * 1024 + 32 * 1024]);
        var handler = new Handler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        { Content = new StreamContent(stream) }));
        using var source = new QqExactLyricsSource(handler);
        await Assert.ThrowsAsync<InvalidDataException>(() => source.ResolveReferenceAsync(Id, default));
        Assert.InRange(stream.BytesRead, 1024 * 1024 + 1, 1024 * 1024 + 8192);
    }

    [Fact]
    public async Task LyricOffsetIsAppliedExactlyOnce()
    {
        var handler = new Handler((_, _) => Task.FromResult(Lyrics("[offset:1000]\n[00:10.000]Synthetic offset line")));
        using var source = new QqExactLyricsSource(handler);
        var result = await source.GetLyricsAsync(Track, Song, default);
        Assert.StartsWith("[00:09.000]", result.Lrc);
        Assert.DoesNotContain("[offset:", result.Lrc);
    }

    [Fact]
    public async Task TimelineFromAnotherLongerRecordingWithdrawsTheResult()
    {
        var handler = new Handler((_, _) => Task.FromResult(Lyrics("[04:00.000]Synthetic wrong version")));
        using var source = new QqExactLyricsSource(handler);
        var result = await source.GetLyricsAsync(Track, Song, default);
        Assert.False(result.HasLyrics);
        Assert.False(result.RetainExistingOnMiss);
    }

    [Fact]
    public async Task NonNumericDurationDoesNotProduceVerifiedMetadata()
    {
        var handler = new Handler((_, _) => Task.FromResult(Json(new
        { code = 0, req = new { code = 0, data = new { track_info = new
            { id = 1234567, mid = Mid, title = Song.Title, interval = "not-duration", singer = new[] { new { name = Song.Artist } } } } } })));
        using var source = new QqExactLyricsSource(handler);
        await Assert.ThrowsAsync<InvalidDataException>(() => source.ResolveReferenceAsync(Id, default));
    }

    [Fact]
    public async Task CancellationCannotPublishALateResponse()
    {
        var blocked = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new Handler((_, _) => blocked.Task);
        using var source = new QqExactLyricsSource(handler);
        using var cancelled = new CancellationTokenSource();
        var pending = source.GetLyricsAsync(Track, Song, cancelled.Token);
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        blocked.SetResult(Lyrics("[00:01.00]Late synthetic line"));
    }

    [Fact]
    public async Task AHandlerIgnoringCancellationStillHasABoundedDeadline()
    {
        var blocked = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new Handler((_, _) => blocked.Task);
        using var source = new QqExactLyricsSource(handler, TimeSpan.FromMilliseconds(30));
        await Assert.ThrowsAsync<TimeoutException>(() => source.ResolveReferenceAsync(Id, default));
        blocked.SetResult(Detail());
    }

    [Fact]
    public void PreciseIdentityComparisonPreservesVersionsAndAllowsRoundedSecondDuration()
    {
        Assert.True(QqExactLyricsSource.MatchesTrack(Track, Song));
        Assert.False(QqExactLyricsSource.MatchesTrack(Track with { Title = "Test Song (Explicit)" }, Song));
        Assert.False(QqExactLyricsSource.MatchesTrack(Track with { Album = "Test Album (Deluxe)" }, Song));
        Assert.False(QqExactLyricsSource.MatchesTrack(Track, Song with { SongId = "not-id" }));
    }

    private static HttpResponseMessage Detail(string id = Id, string mid = Mid) => Json(new
    {
        code = 0, req = new { code = 0, data = new { track_info = new
        {
            id = long.Parse(id), mid, title = Song.Title, interval = Song.DurationSeconds,
            album = new { name = Song.Album }, singer = new[] { new { name = Song.Artist } }
        } } }
    });

    private static HttpResponseMessage Lyrics(string lyric, string id = Id, int crypt = 0) => Json(new
    { code = 0, req = new { code = 0, data = new { songID = long.Parse(id), crypt, lyric } } });
    private static HttpResponseMessage Json(object value) => new(HttpStatusCode.OK)
    { Content = new StringContent(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json") };

    private sealed record SeenRequest(string Method, string Uri, string Body, bool Cookie, bool Authorization);
    private sealed class NonSeekableReadStream(byte[] bytes) : Stream
    {
        private readonly MemoryStream inner = new(bytes);
        public long BytesRead { get; private set; }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) { var read = inner.Read(buffer, offset, count); BytesRead += read; return read; }
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
        {
            token.ThrowIfCancellationRequested();
            var read = inner.Read(buffer.Span);
            BytesRead += read;
            return ValueTask.FromResult(read);
        }
        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        protected override void Dispose(bool disposing) { if (disposing) inner.Dispose(); base.Dispose(disposing); }
    }
    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        public List<SeenRequest> Requests { get; } = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
            Requests.Add(new(request.Method.Method, request.RequestUri!.AbsoluteUri, body,
                request.Headers.Contains("Cookie"), request.Headers.Authorization is not null));
            return await send(request, cancellationToken);
        }
    }
}
