using System.Runtime.InteropServices.WindowsRuntime;
using System.Windows.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using MiPlay.Windows.ViewModels;
using MiPlay.Windows.Media.Lyrics;
using global::Windows.Storage.Streams;

namespace MiPlay.Windows.Media;

internal enum MediaAction { Previous, PlayPause, Next, Seek }
internal sealed record MediaPresentation(MediaTrack? Track = null, string SourceName = "", double Position = 0,
    bool Playing = false, bool Previous = false, bool PlayPause = false, bool Next = false, bool Seek = false,
    byte[]? Artwork = null, string ArtworkSummary = "当前没有封面", string Status = "正在读取系统媒体信息…", bool Busy = false,
    string CommandToken = "", string ArtworkSourceStatus = "", string Lyrics = "", string LyricsStatus = "",
    string LyricsSource = "", string LyricsConfidence = "", IReadOnlyList<QqLyricsCandidate>? LyricsCandidates = null,
    string LyricsIdentityStatus = "");

public sealed class QqLyricsCandidateItem
{
    internal QqLyricsCandidateItem(QqLyricsCandidate candidate, string commandToken)
    {
        SongId = candidate.Song.SongId;
        CommandToken = commandToken;
        var song = candidate.Song;
        var time = TimeSpan.FromSeconds(song.DurationSeconds);
        DisplayText = $"{song.Title} · {song.Artist}\n{song.Album} · {(int)time.TotalMinutes}:{time.Seconds:00} · 匹配分 {candidate.Score}/100\n{candidate.MatchSummary}";
    }
    public string SongId { get; }
    internal string CommandToken { get; }
    public string DisplayText { get; }
}

/// <summary>UI state shared by the main window and tray; playback state always comes from Windows.</summary>
public sealed class NowPlayingViewModel : ObservableModel
{
    private MediaPresentation state = new();
    private Func<MediaAction, double, string, Task> execute = (_, _, _) => Task.CompletedTask;
    private readonly RelayCommand previous, playPause, next;
    private byte[]? artworkBytes;
    private byte[]? encodedArtworkBytes;
    private CancellationTokenSource? artworkLoad;
    private ImageSource? artwork;
    private long imageRevision;
    private IReadOnlyList<QqLyricsCandidate>? lyricCandidatesSource;
    private string lyricCandidatesToken = "";
    private IReadOnlyList<QqLyricsCandidateItem> qqLyricsCandidates = [];
    public NowPlayingViewModel()
    {
        previous = new(() => _ = ExecuteAsync(MediaAction.Previous), () => CanPrevious);
        playPause = new(() => _ = ExecuteAsync(MediaAction.PlayPause), () => CanPlayPause);
        next = new(() => _ = ExecuteAsync(MediaAction.Next), () => CanNext);
    }
    public string Title => state.Track?.Title ?? "系统音频";
    public string Artist => state.Track?.Artist ?? "";
    public string Album => state.Track?.Album ?? "";
    public string SourceName => state.SourceName;
    public string Subtitle => state.Track is null ? (state.SourceName.Length > 0 ? state.SourceName : "此电脑正在播放的声音")
        : string.Join(" · ", new[] { Artist, Album, SourceName }.Where(s => !string.IsNullOrWhiteSpace(s)));
    public string TrackIdentity => state.CommandToken.Length > 0 ? state.CommandToken : state.Track?.RecordingIdentity ?? "";
    internal MediaPresentation Snapshot => state;
    public bool HasMedia => state.Track is not null;
    public bool IsPlaying => state.Playing;
    public string PlayPauseLabel => IsPlaying ? "暂停" : "播放";
    public string PlayPauseGlyph => IsPlaying ? "\uE769" : "\uE768";
    public double PositionSeconds => state.Position;
    public double DurationSeconds => Math.Max(.001, state.Track?.DurationSeconds ?? 0);
    public string PositionLabel => HasMedia ? TimeLabel(PositionSeconds) : "--:--";
    public string DurationLabel => state.Track?.DurationSeconds > 0 ? TimeLabel(DurationSeconds) : "--:--";
    public string Status => state.Status;
    public string ArtworkSummary => state.ArtworkSummary;
    public string ArtworkSourceStatus => state.ArtworkSourceStatus;
    public string LyricsStatus => state.LyricsStatus;
    public string LyricsSource => state.LyricsSource;
    public string LyricsConfidence => state.LyricsConfidence;
    public string LyricsIdentityStatus => state.LyricsIdentityStatus;
    public IReadOnlyList<QqLyricsCandidateItem> QqLyricsCandidates => qqLyricsCandidates;
    public bool HasLyricsStatus => state.LyricsStatus.Length != 0;
    public bool HasLyrics => state.Lyrics.Length != 0;
    public bool CanAssociateQqLyrics => state.Track?.SourceId.Equals("QQMusic.exe", StringComparison.OrdinalIgnoreCase) == true;
    public ImageSource? Artwork => artwork;
    public byte[]? ArtworkBytes => artworkBytes;
    public bool CanPrevious => HasMedia && !state.Busy && state.Previous;
    public bool CanPlayPause => HasMedia && !state.Busy && state.PlayPause;
    public bool CanNext => HasMedia && !state.Busy && state.Next;
    public bool CanSeek => HasMedia && !state.Busy && state.Seek && state.Track!.DurationSeconds > 0;
    public ICommand PreviousCommand => previous;
    public ICommand PlayPauseCommand => playPause;
    public ICommand NextCommand => next;
    public Task SeekAsync(double seconds) => execute(MediaAction.Seek, seconds, TrackIdentity);
    private Task ExecuteAsync(MediaAction action) => execute(action, 0, TrackIdentity);
    internal void SetExecutor(Func<MediaAction, double, string, Task> value) => execute = value;

    internal void Apply(MediaPresentation value)
    {
        state = value;
        foreach (var property in new[] { nameof(Title), nameof(Artist), nameof(Album), nameof(SourceName), nameof(Subtitle), nameof(TrackIdentity),
            nameof(HasMedia), nameof(IsPlaying), nameof(PlayPauseLabel), nameof(PlayPauseGlyph), nameof(PositionSeconds), nameof(DurationSeconds),
            nameof(PositionLabel), nameof(DurationLabel), nameof(Status), nameof(ArtworkSummary), nameof(ArtworkSourceStatus),
            nameof(LyricsStatus), nameof(LyricsSource), nameof(LyricsConfidence), nameof(HasLyricsStatus), nameof(HasLyrics), nameof(CanAssociateQqLyrics),
            nameof(LyricsIdentityStatus),
            nameof(CanPrevious), nameof(CanPlayPause), nameof(CanNext), nameof(CanSeek) }) Notify(property);
        previous.Refresh(); playPause.Refresh(); next.Refresh();
        // Keep a selected candidate stable during ordinary one-second progress updates.
        if (!ReferenceEquals(lyricCandidatesSource, value.LyricsCandidates) || lyricCandidatesToken != TrackIdentity)
        {
            lyricCandidatesSource = value.LyricsCandidates;
            lyricCandidatesToken = TrackIdentity;
            qqLyricsCandidates = value.LyricsCandidates?.Select(candidate => new QqLyricsCandidateItem(candidate, TrackIdentity)).ToArray() ?? [];
            Notify(nameof(QqLyricsCandidates));
        }
        if (ReferenceEquals(encodedArtworkBytes, value.Artwork)) return;
        encodedArtworkBytes = value.Artwork;
        artworkLoad?.Cancel();
        artworkBytes = null; Notify(nameof(ArtworkBytes));
        var revision = ++imageRevision;
        artwork = null; Notify(nameof(Artwork));
        if (encodedArtworkBytes is not null)
        {
            var cancellation = new CancellationTokenSource();
            artworkLoad = cancellation;
            _ = LoadArtworkAsync(encodedArtworkBytes, revision, cancellation);
        }
    }

    private async Task LoadArtworkAsync(byte[] bytes, long revision, CancellationTokenSource cancellation)
    {
        try
        {
            var display = await WindowsArtworkEncoder.CreateDisplayPreviewAsync(bytes, cancellation.Token);
            if (display is null || revision != imageRevision || cancellation.IsCancellationRequested) return;
            artworkBytes = display; Notify(nameof(ArtworkBytes));
            using var stream = new InMemoryRandomAccessStream();
            await stream.WriteAsync(display.AsBuffer()).AsTask(cancellation.Token); stream.Seek(0);
            var image = new BitmapImage { DecodePixelWidth = 256 };
            await image.SetSourceAsync(stream).AsTask(cancellation.Token);
            if (revision != imageRevision || cancellation.IsCancellationRequested) return;
            artwork = image; Notify(nameof(Artwork));
        }
        catch (Exception) { if (revision == imageRevision) { artwork = null; Notify(nameof(Artwork)); } }
        finally
        {
            if (ReferenceEquals(artworkLoad, cancellation)) artworkLoad = null;
            cancellation.Dispose();
        }
    }

    public static NowPlayingViewModel CreatePreview()
    {
        var model = new NowPlayingViewModel();
        model.Apply(new(new("preview", "示例歌曲", "示例歌手", "示例专辑", 240), "播放器预览", 80, true,
            Status: "预览不会读取媒体或控制播放器。"));
        return model;
    }
    private static string TimeLabel(double seconds)
    {
        var time = TimeSpan.FromSeconds(double.IsFinite(seconds) ? Math.Clamp(seconds, 0, 86400 * 365) : 0);
        return time.TotalHours >= 1 ? $"{(int)time.TotalHours}:{time.Minutes:00}:{time.Seconds:00}" : $"{(int)time.TotalMinutes}:{time.Seconds:00}";
    }
}
