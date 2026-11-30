using System.Threading.Channels;
using MiPlay.Windows.Media;

namespace MiPlay.Windows.Media.Tests;

public sealed class AppleArtworkEnhancerTests
{
    [Fact]
    public async Task SameRecordingAndThumbnailContentReuseOnlyTheCurrentResult()
    {
        var resolver = new Resolver(); var changes = 0;
        await using var enhancer = new AppleMusicArtworkEnhancer(resolver, () => Interlocked.Increment(ref changes));
        var request = Request();
        Assert.Null(enhancer.Request(request, true).Bytes);
        var call = await resolver.Next();
        var image = new byte[] { 7, 8 };
        call.Result.SetResult(new(image, "Apple Music 本机封面缓存"));
        await Until(() => Volatile.Read(ref changes) == 1);
        Assert.Same(image, enhancer.Request(request with { SystemArtwork = request.SystemArtwork!.ToArray() }, true).Bytes);
        Assert.Equal(1, resolver.Count);
        Assert.Equal(1, changes);
        Assert.True(AppleMusicArtworkEnhancer.IsAppleMusicSource("AppleInc.AppleMusicWin_nzyj5cx40ttqa!App"));
        Assert.True(AppleMusicArtworkEnhancer.IsAppleMusicSource("AppleMusic.exe"));
        Assert.False(AppleMusicArtworkEnhancer.IsAppleMusicSource("OtherAppleMusic.exe"));
        Assert.False(AppleMusicArtworkEnhancer.IsAppleMusicSource("C:\\unrelated\\AppleMusic.exe"));
    }

    [Fact]
    public async Task LatestPendingRequestWinsEvenWhenOldResolverIgnoresCancellation()
    {
        var resolver = new Resolver(); var changes = 0;
        await using var enhancer = new AppleMusicArtworkEnhancer(resolver, () => Interlocked.Increment(ref changes));
        var first = Request(); enhancer.Request(first, true);
        var old = await resolver.Next();
        var second = first with { BindingKey = "new session" };
        enhancer.Request(second, true);
        var latest = second with { Track = second.Track with { DurationSeconds = 200 }, SystemArtwork = [5] };
        Assert.Null(enhancer.Request(latest, true).Bytes);
        Assert.True(old.Token.IsCancellationRequested);
        Assert.Equal(1, resolver.Count);
        old.Result.SetResult(new([1], "obsolete"));
        var current = await resolver.Next();
        Assert.Equal(latest, current.Request); Assert.Equal(1, resolver.MaximumActive);
        Assert.Equal(0, changes);
        current.Result.SetResult(new([9], "current"));
        await Until(() => Volatile.Read(ref changes) == 1);
        Assert.Equal(new byte[] { 9 }, enhancer.Request(latest, true).Bytes);
        Assert.Equal(2, resolver.Count);
    }

    [Fact]
    public async Task ResetDisableAndOtherSourceRevokeInFlightResults()
    {
        var resolver = new Resolver(); var changes = 0;
        await using var enhancer = new AppleMusicArtworkEnhancer(resolver, () => Interlocked.Increment(ref changes));
        var request = Request(); enhancer.Request(request, true);
        var call = await resolver.Next();
        enhancer.Reset();
        Assert.True(call.Token.IsCancellationRequested);
        Assert.Null(enhancer.Request(request, false).Bytes);
        call.Result.SetResult(new([4], "stale"));
        var other = request with { Track = request.Track with { SourceId = "QQMusic.exe" } };
        Assert.Null(enhancer.Request(other, true).Bytes);
        await Task.Delay(30);
        Assert.Equal(0, changes); Assert.Equal(1, resolver.Count);
        enhancer.Request(request, true);
        var restarted = await resolver.Next();
        restarted.Result.SetResult(new([3], "restored"));
        await Until(() => Volatile.Read(ref changes) == 1);
        Assert.Null(enhancer.Request(request, false).Bytes);
    }

    [Fact]
    public async Task MissesRetryAfterThirtySecondsWithoutPollingDuplicates()
    {
        var resolver = new Resolver(); var currentTime = DateTimeOffset.UtcNow; var changes = 0;
        await using var enhancer = new AppleMusicArtworkEnhancer(resolver, () => Interlocked.Increment(ref changes), () => currentTime);
        var request = Request(); enhancer.Request(request, true);
        (await resolver.Next()).Result.SetResult(null);
        await Until(() => enhancer.Request(request, true).Status.Contains("未找到"));
        currentTime = currentTime.AddSeconds(29);
        for (var i = 0; i < 10; i++) Assert.Null(enhancer.Request(request, true).Bytes);
        Assert.Equal(1, resolver.Count);
        currentTime = currentTime.AddSeconds(2);
        enhancer.Request(request, true);
        var retry = await resolver.Next();
        Assert.Equal(2, resolver.Count); retry.Result.SetResult(null);
        Assert.Equal(0, changes);
    }

    [Theory]
    [InlineData("binding")]
    [InlineData("duration")]
    [InlineData("source")]
    [InlineData("thumbnail")]
    public async Task EachIdentityFieldIndependentlyRevokesThePreviousResult(string field)
    {
        var resolver = new Resolver(); var changes = 0;
        await using var enhancer = new AppleMusicArtworkEnhancer(resolver, () => Interlocked.Increment(ref changes));
        var request = Request(); enhancer.Request(request, true);
        (await resolver.Next()).Result.SetResult(new([4], "first"));
        await Until(() => Volatile.Read(ref changes) == 1);
        var updated = field switch
        {
            "binding" => request with { BindingKey = "another session" },
            "duration" => request with { Track = request.Track with { DurationSeconds = 120 } },
            "source" => request with { Track = request.Track with { SourceId = "AppleInc.AppleMusicWin_nzyj5cx40ttqa!App" } },
            _ => request with { SystemArtwork = [9] }
        };
        Assert.Null(enhancer.Request(updated, true).Bytes);
        var second = await resolver.Next(); Assert.Equal(updated, second.Request);
        second.Result.SetResult(new([6], "second"));
        await Until(() => Volatile.Read(ref changes) == 2);
        Assert.Equal(new byte[] { 6 }, enhancer.Request(updated, true).Bytes);
    }

    [Fact]
    public async Task ThumbnailAndBindingChangesRevokeReadyImagesAndOversizedResultsAreNotRetained()
    {
        var resolver = new Resolver(); var changes = 0;
        await using var enhancer = new AppleMusicArtworkEnhancer(resolver, () => Interlocked.Increment(ref changes));
        var request = Request(); enhancer.Request(request, true);
        (await resolver.Next()).Result.SetResult(new([4], "ready"));
        await Until(() => Volatile.Read(ref changes) == 1);
        var changed = request with { SystemArtwork = [2, 3] };
        Assert.Null(enhancer.Request(changed, true).Bytes);
        (await resolver.Next()).Result.SetResult(new(new byte[WindowsArtworkEncoder.MaximumSourceBytes + 1], "too big"));
        await Until(() => enhancer.Request(changed, true).Status.Contains("未找到"));
        Assert.Equal(1, changes);
        Assert.Null(enhancer.Request(changed with { SystemArtwork = new byte[WindowsArtworkEncoder.MaximumSourceBytes + 1] }, true).Bytes);
        Assert.Equal(2, resolver.Count);
    }

    [Fact]
    public async Task DisposalIsBoundedAndLateResultCannotNotify()
    {
        var resolver = new Resolver(); var changes = 0;
        var enhancer = new AppleMusicArtworkEnhancer(resolver, () => Interlocked.Increment(ref changes));
        enhancer.Request(Request(), true);
        var old = await resolver.Next();
        await enhancer.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(3));
        Assert.True(old.Token.IsCancellationRequested);
        old.Result.SetResult(new([8], "late"));
        await Task.Delay(30);
        Assert.Equal(0, changes);
        Assert.Null(enhancer.Request(Request(), true).Bytes);
    }

    private static AppleMusicArtworkRequest Request() => new(new("AppleMusic.exe", "Song", "Artist", "Album", 100), [1], "session");
    private static async Task Until(Func<bool> check)
    { using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3)); while (!check()) await Task.Delay(5, timeout.Token); }
    private sealed record Call(AppleMusicArtworkRequest Request, CancellationToken Token, TaskCompletionSource<AppleMusicArtworkResult?> Result);
    private sealed class Resolver : IAppleMusicArtworkResolver
    {
        private readonly Channel<Call> calls = Channel.CreateUnbounded<Call>();
        private int active;
        public int Count, MaximumActive;
        public async Task<Call> Next() => await calls.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(3));
        public async Task<AppleMusicArtworkResult?> ResolveAsync(AppleMusicArtworkRequest request, CancellationToken token)
        {
            var concurrent = Interlocked.Increment(ref active);
            MaximumActive = Math.Max(MaximumActive, concurrent); Interlocked.Increment(ref Count);
            var completion = new TaskCompletionSource<AppleMusicArtworkResult?>(TaskCreationOptions.RunContinuationsAsynchronously);
            calls.Writer.TryWrite(new(request, token, completion));
            try { return await completion.Task; } // Deliberately ignores cancellation.
            finally { Interlocked.Decrement(ref active); }
        }
    }
}
