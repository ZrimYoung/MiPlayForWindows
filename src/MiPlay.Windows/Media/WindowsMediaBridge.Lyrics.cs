using MiPlay.Windows.Media.Lyrics;
using Session = global::Windows.Media.Control.GlobalSystemMediaTransportControlsSession;

namespace MiPlay.Windows.Media;

public sealed partial class WindowsMediaBridge
{
    // Accessed only under stateGate. A newer explicit association supersedes any
    // earlier network request, including one started in another settings window.
    private long qqConfirmationRevision;
    private long qqCandidateSearchRevision;
    private QqLyricsTrack? qqCandidateSearchTrack;
    private (QqLyricsTrack Track, string SongId)? qqOneTimeSelection;

    private void InvalidateQqLyricsLocked()
    {
        qqConfirmationRevision++;
        qqLyrics.Reset();
        if (current.Track?.SourceId.Equals("QQMusic.exe", StringComparison.OrdinalIgnoreCase) != true) return;
        // Revoke the old song's text before an asynchronous metadata/cache read.
        // The next full snapshot restores its independently observed position and artwork.
        current = current with { Lyrics = "", LyricsStatus = "歌曲信息变化，正在核对 QQ 歌词…", LyricsSource = "", LyricsConfidence = "",
            LyricsCandidates = null, LyricsIdentityStatus = "" };
        controller.UpdateMedia(null);
        Post(current);
    }

    private QqLyricsTrack QqTrack(MediaTrack item) => new(item.SourceId, item.Title, item.Artist, item.Album,
        item.DurationSeconds, $"{bindingRevision}:{recordingRevision}:{SourceKeyLocked()}");

    private QqLyricsSnapshot ReadQqLyrics(MediaTrack item)
    {
        lock (stateGate)
        {
            var track = QqTrack(item);
            if (disposed || !Preferences.Enabled || !Preferences.QqLyricsEnabled || ordinaryMediaSuspended || !track.IsQq)
            {
                qqLyrics.Reset();
                return new(Status: "");
            }
            return qqLyrics.Request(track, new(true, Preferences.QqAllowFuzzyLyrics,
                ConfirmedSong: qqBindings.Find(track), ReadCurrentSongId: Preferences.QqReadCurrentSongId,
                SearchQqOnline: Preferences.QqOnlineLyricsSearch,
                CandidateSearchRevision: qqCandidateSearchTrack == track ? qqCandidateSearchRevision : 0,
                SelectedSongId: qqOneTimeSelection is { } once && once.Track == track ? once.SongId : qqBindings.FindSelectedSongId(track)));
        }
    }

    internal async Task<string> ConfirmQqLyricsReferenceAsync(string reference, CancellationToken token = default)
    {
        QqLyricsTrack expected;
        Session expectedSession;
        long expectedContentRevision, confirmationRevision;
        lock (stateGate)
        {
            if (disposed || ordinaryMediaSuspended || !Preferences.Enabled || !Preferences.QqLyricsEnabled ||
                session is not { } active || current.Track is not { } item || !QqTrack(item).IsQq)
                throw new InvalidOperationException("请先开启 QQ 歌词，并让 QQ 音乐播放要关联的歌曲。");
            expected = QqTrack(item);
            expectedSession = active;
            expectedContentRevision = contentRevision;
            confirmationRevision = ++qqConfirmationRevision;
        }
        if (string.IsNullOrWhiteSpace(reference)) throw new ArgumentException("请粘贴 QQ 歌曲分享链接或歌曲 ID。");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token, lifetime.Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        var song = await qqExactSource.ResolveReferenceAsync(reference, timeout.Token).ConfigureAwait(false);
        if (!QqExactLyricsSource.MatchesTrack(expected, song))
            throw new InvalidOperationException("分享链接与当前 QQ 歌曲的歌名、歌手、专辑或时长不一致，未保存关联。");
        // The player can switch songs before its media-change event arrives.
        // Read its actual metadata again after the network lookup; never rely on
        // the older presentation alone when persisting an explicit association.
        var properties = await expectedSession.TryGetMediaPropertiesAsync().AsTask(timeout.Token)
            .WaitAsync(TimeSpan.FromSeconds(4), timeout.Token).ConfigureAwait(false);
        var timeline = expectedSession.GetTimelineProperties();
        var actual = new QqLyricsTrack(expectedSession.SourceAppUserModelId, Text(properties.Title), Text(properties.Artist),
            Text(properties.AlbumTitle), Math.Max(0, (timeline.EndTime - timeline.StartTime).TotalSeconds), expected.BindingKey);
        if (!actual.IsQq || !QqExactLyricsSource.MatchesTrack(actual, song))
            throw new InvalidOperationException("QQ 音乐的当前曲目已变化或信息不完整，请重新关联。");
        lock (stateGate)
        {
            if (disposed || ordinaryMediaSuspended || !Preferences.Enabled || !Preferences.QqLyricsEnabled ||
                confirmationRevision != qqConfirmationRevision || expectedContentRevision != contentRevision ||
                !Equals(session, expectedSession) ||
                current.Track is not { } item || QqTrack(item) != expected)
                throw new InvalidOperationException("查询期间歌曲或音源已变化，请重新关联当前歌曲。");
            qqBindings.Confirm(expected, song);
            qqOneTimeSelection = null;
            contentRevision++;
            qqLyrics.Reset();
        }
        Signal();
        return "已关联当前 QQ 歌曲，正在按确认的歌曲 ID 读取歌词。";
    }

    internal string ForgetCurrentQqLyricsReference()
    {
        lock (stateGate)
        {
            if (disposed || current.Track is not { } item || !QqTrack(item).IsQq)
                throw new InvalidOperationException("当前没有可解除关联的 QQ 歌曲。");
            qqConfirmationRevision++;
            qqBindings.Remove(QqTrack(item));
            qqOneTimeSelection = null;
            contentRevision++;
            qqLyrics.Reset();
        }
        Signal();
        return "已解除当前歌曲的手动关联。";
    }

    internal string SearchQqLyricsCandidates(string commandToken)
    {
        lock (stateGate)
        {
            if (disposed || ordinaryMediaSuspended || !Preferences.Enabled || !Preferences.QqLyricsEnabled ||
                !Preferences.QqOnlineLyricsSearch || current.Track is not { } item || !QqTrack(item).IsQq ||
                currentBinding?.Token != commandToken)
                throw new InvalidOperationException("请开启 QQ 歌词和在线候选搜索，并等待当前 QQ 曲目信息。");
            qqCandidateSearchTrack = QqTrack(item);
            qqCandidateSearchRevision++;
            qqConfirmationRevision++;
            contentRevision++;
            current = current with { LyricsCandidates = null, LyricsStatus = "正在搜索 QQ 歌词候选…" };
            Post(current);
        }
        Signal();
        return "正在从 QQ 音乐搜索候选；有多个接近版本时可手动选择。";
    }

    internal async Task<string> SelectQqLyricsCandidateAsync(string songId, string commandToken,
        bool remember, CancellationToken token = default)
    {
        QqLyricsTrack expected;
        QqLyricsCandidate candidate;
        Session expectedSession;
        long expectedContentRevision, confirmationRevision;
        lock (stateGate)
        {
            if (disposed || ordinaryMediaSuspended || !Preferences.Enabled || !Preferences.QqLyricsEnabled ||
                currentBinding?.Token != commandToken || session is not { } active ||
                current.Track is not { } item || !QqTrack(item).IsQq)
                throw new InvalidOperationException("歌曲或音源已变化，请重新选择当前歌曲的候选。");
            candidate = current.LyricsCandidates?.FirstOrDefault(value => value.Song.SongId == songId)
                ?? throw new InvalidOperationException("该候选已失效，请重新搜索。");
            expected = QqTrack(item);
            expectedSession = active;
            expectedContentRevision = contentRevision;
            confirmationRevision = ++qqConfirmationRevision;
        }
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token, lifetime.Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        var verified = await qqExactSource.ResolveReferenceAsync(candidate.Song.SongId, timeout.Token).ConfigureAwait(false);
        if (verified.SongMid != candidate.Song.SongMid || !QqExactLyricsSource.MatchesTrack(
                new("QQMusic.exe", candidate.Song.Title, candidate.Song.Artist, candidate.Song.Album,
                    candidate.Song.DurationSeconds, "candidate"), verified))
            throw new InvalidOperationException("QQ 返回的候选信息已变化，请重新搜索。");
        // Recheck the actual current player independently of the deliberately different candidate labels.
        var properties = await expectedSession.TryGetMediaPropertiesAsync().AsTask(timeout.Token)
            .WaitAsync(TimeSpan.FromSeconds(4), timeout.Token).ConfigureAwait(false);
        var timeline = expectedSession.GetTimelineProperties();
        var actual = new QqLyricsTrack(expectedSession.SourceAppUserModelId, Text(properties.Title), Text(properties.Artist),
            Text(properties.AlbumTitle), Math.Max(0, (timeline.EndTime - timeline.StartTime).TotalSeconds), expected.BindingKey);
        if (actual != expected)
            throw new InvalidOperationException("QQ 当前曲目已变化，请重新选择。");
        lock (stateGate)
        {
            if (disposed || ordinaryMediaSuspended || !Preferences.Enabled || !Preferences.QqLyricsEnabled ||
                expectedContentRevision != contentRevision || confirmationRevision != qqConfirmationRevision ||
                !Equals(session, expectedSession) || currentBinding?.Token != commandToken ||
                current.Track is not { } item || QqTrack(item) != expected ||
                current.LyricsCandidates?.Any(value => value == candidate) != true)
                throw new InvalidOperationException("选择期间曲目、设置或候选已变化，请重新操作。");
            if (remember) qqBindings.ConfirmSelection(expected, verified);
            qqOneTimeSelection = (expected, verified.SongId);
            contentRevision++;
            qqLyrics.Reset();
        }
        Signal();
        return remember ? "已选定并记住当前歌曲的 QQ 歌词来源。" : "已选定本次使用的 QQ 歌词来源；未写入关联记录。";
    }
}
