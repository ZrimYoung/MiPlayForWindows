using MiPlay.Windows.Media.Lyrics;
using Session = global::Windows.Media.Control.GlobalSystemMediaTransportControlsSession;

namespace MiPlay.Windows.Media;

public sealed partial class WindowsMediaBridge
{
    // Accessed only under stateGate. A newer explicit association supersedes any
    // earlier network request, including one started in another settings window.
    private long qqConfirmationRevision;

    private void InvalidateQqLyricsLocked()
    {
        qqConfirmationRevision++;
        qqLyrics.Reset();
        if (current.Track?.SourceId.Equals("QQMusic.exe", StringComparison.OrdinalIgnoreCase) != true || current.Lyrics.Length == 0) return;
        // Revoke the old song's text before an asynchronous metadata/cache read.
        // The next full snapshot restores its independently observed position and artwork.
        current = current with { Lyrics = "", LyricsStatus = "歌曲信息变化，正在核对 QQ 歌词…", LyricsSource = "", LyricsConfidence = "" };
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
            return qqLyrics.Request(track, new(true, Preferences.QqStrictLocalLyrics,
                ConfirmedSong: qqBindings.Find(track)));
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
            contentRevision++;
            qqLyrics.Reset();
        }
        Signal();
        return "已解除当前歌曲的手动关联。";
    }
}
