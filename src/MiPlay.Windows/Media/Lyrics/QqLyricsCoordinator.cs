using System.Text;
using System.Text.RegularExpressions;

namespace MiPlay.Windows.Media.Lyrics;

/// <summary>One bounded background lookup, one replacement, and no lyric body persisted outside current memory.</summary>
internal sealed class QqLyricsCoordinator(IQqLyricsResolver resolver, Action changed,
    Func<DateTimeOffset>? utcNow = null) : IAsyncDisposable
{
    private readonly object gate = new();
    private readonly Func<DateTimeOffset> now = utcNow ?? (() => DateTimeOffset.UtcNow);
    private RequestKey? key;
    private QqLyricsSnapshot snapshot = new();
    private CancellationTokenSource? active;
    private Task? worker;
    private bool running, pending, disposed, correctionSearch;
    private long generation;
    private DateTimeOffset retryAfter;

    public QqLyricsSnapshot Request(QqLyricsTrack track, QqLyricsLookupOptions options)
    {
        ArgumentNullException.ThrowIfNull(track);
        ArgumentNullException.ThrowIfNull(options);
        CancellationTokenSource? cancel = null;
        QqLyricsSnapshot result;
        lock (gate)
        {
            if (disposed) return new(Status: "QQ 歌词服务已关闭");
            if (!options.Enabled || !track.IsQq || string.IsNullOrWhiteSpace(track.Title))
                cancel = ClearLocked(!options.Enabled ? "QQ 音乐歌词未开启" : !track.IsQq ? "当前来源不是 QQ 音乐" : "等待 QQ 曲目信息");
            else
            {
                var next = new RequestKey(track, options);
                if (key != next)
                {
                    // A correction search only refreshes candidate choices. Keep the currently
                    // playing body while it runs; other option changes still revoke immediately.
                    correctionSearch = snapshot.HasLyrics && key is { } previous && previous.Track == next.Track &&
                        previous.Options.CandidateSearchRevision != next.Options.CandidateSearchRevision &&
                        previous.Options with { CandidateSearchRevision = 0 } == next.Options with { CandidateSearchRevision = 0 };
                    generation++;
                    key = next;
                    pending = true;
                    retryAfter = DateTimeOffset.MinValue;
                    snapshot = correctionSearch ? snapshot with { Pending = true } : new(Status: "正在读取 QQ 歌词…", Pending: true);
                    cancel = active;
                }
                else if (!pending && active is null && now() >= retryAfter)
                {
                    pending = true;
                    correctionSearch = false;
                    snapshot = snapshot with { Status = snapshot.HasLyrics ? "正在复核 QQ 歌词…" : "正在重试 QQ 歌词…", Pending = true };
                }
                if (pending && !running) { running = true; worker = Task.Run(PumpAsync); }
            }
            result = snapshot;
        }
        Cancel(cancel);
        return result;
    }

    public void Reset()
    {
        CancellationTokenSource? cancel;
        lock (gate) { if (disposed) return; cancel = ClearLocked("等待 QQ 曲目信息"); }
        Cancel(cancel);
    }

    private CancellationTokenSource? ClearLocked(string status)
    {
        generation++;
        key = null;
        pending = false;
        correctionSearch = false;
        snapshot = new(Status: status);
        retryAfter = DateTimeOffset.MinValue;
        return active;
    }

    private async Task PumpAsync()
    {
        while (true)
        {
            RequestKey request;
            long revision;
            CancellationTokenSource cancellation;
            bool candidatesOnly;
            lock (gate)
            {
                if (disposed || !pending || key is null) { running = false; return; }
                request = key;
                revision = generation;
                pending = false;
                candidatesOnly = correctionSearch;
                correctionSearch = false;
                active = cancellation = new();
            }
            QqLyricsSnapshot response;
            try
            {
                response = await resolver.ResolveAsync(request.Track, request.Options, cancellation.Token).ConfigureAwait(false);
                // A positive native mismatch invalidates the request's track itself. Honor that
                // signal before body/candidate validation and before correction-search retention.
                if (response is { RevokeExisting: true })
                    response = new(Status: "QQ 当前歌曲已变化，等待系统媒体信息更新", RevokeExisting: true,
                        IdentityStatus: response.IdentityStatus is { Length: <= 512 } text ? text : "本机播放状态与系统媒体信息不一致");
                else if (!Valid(response)) response = new(Status: "歌词校验未通过，未发送歌词");
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { response = new(); }
            catch (Exception error) when (error is InvalidDataException or FormatException or OverflowException or RegexMatchTimeoutException)
            { response = new(Status: "QQ 歌词校验未通过，稍后重试"); }
            catch (Exception error) when (error is IOException or HttpRequestException or TimeoutException)
            { response = new(Status: "QQ 歌词读取暂时不可用，稍后重试", RetainExistingOnMiss: true); }
            catch (Exception) { response = new(Status: "QQ 歌词校验未通过，稍后重试"); }

            var notify = false;
            lock (gate)
            {
                active = null;
                if (!disposed && !cancellation.IsCancellationRequested && generation == revision && key == request)
                {
                    if (response.RevokeExisting)
                        snapshot = response with { Pending = false, RetainExistingOnMiss = false };
                    else if (candidatesOnly && snapshot.HasLyrics)
                        snapshot = snapshot with { Candidates = response.Candidates ?? [], IdentityStatus = response.IdentityStatus, Pending = false };
                    else if (!response.HasLyrics && response.RetainExistingOnMiss && snapshot.HasLyrics)
                        snapshot = snapshot with { Status = response.Status + "；保留当前已验证歌词", Candidates = response.Candidates ?? snapshot.Candidates,
                            IdentityStatus = response.IdentityStatus, Pending = false };
                    else snapshot = response with { Pending = false };
                    retryAfter = now().AddSeconds(candidatesOnly && snapshot.HasLyrics || response.HasLyrics ? 30 : 3);
                    notify = true;
                }
            }
            cancellation.Dispose();
            if (notify)
            {
                lock (gate) notify = !disposed && generation == revision && key == request;
                if (notify) try { changed(); } catch (Exception) { }
            }
        }
    }

    private static bool Valid(QqLyricsSnapshot result) => result is not null && result.Lrc is not null &&
        result.Status is not null && result.Status.Length <= 512 && result.Lrc.IndexOf('\0') < 0 &&
        Encoding.UTF8.GetByteCount(result.Lrc) <= 16 * 1024 && (!result.HasLyrics || result.LineCount > 0) &&
        result.IdentityStatus is not null && result.IdentityStatus.Length <= 512 &&
        (result.Candidates is null || result.Candidates.Count <= 8 && result.Candidates.All(ValidCandidate));
    private static bool ValidCandidate(QqLyricsCandidate candidate) => candidate is not null && candidate.Song is { } song &&
        candidate.Score is >= 0 and <= 100 && candidate.MatchSummary is not null && candidate.MatchSummary.Length <= 512 &&
        song.SongId is { Length: > 0 and <= 12 } && song.SongId[0] is >= '1' and <= '9' && song.SongId.All(char.IsAsciiDigit) &&
        song.SongMid is { Length: 14 } && song.SongMid.All(char.IsAsciiLetterOrDigit) &&
        double.IsFinite(song.DurationSeconds) && song.DurationSeconds is > 0 and <= 86400 &&
        new[] { song.Title, song.Artist, song.Album }.All(value => value is not null && value.Length <= 1024);
    private static void Cancel(CancellationTokenSource? cancellation)
    { try { cancellation?.Cancel(); } catch (Exception error) when (error is ObjectDisposedException or AggregateException) { } }

    public async ValueTask DisposeAsync()
    {
        Task? completion;
        CancellationTokenSource? cancel;
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            cancel = ClearLocked("QQ 歌词服务已关闭");
            completion = worker;
        }
        Cancel(cancel);
        if (completion is not null)
            try { await completion.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false); }
            catch (TimeoutException) { /* A misbehaving resolver must not keep the application open. */ }
    }
    private sealed record RequestKey(QqLyricsTrack Track, QqLyricsLookupOptions Options);
}
