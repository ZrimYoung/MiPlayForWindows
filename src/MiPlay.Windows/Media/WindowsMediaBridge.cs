using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Channels;
using DLNACast.Core.MiPlay;
using DLNACast.Core.Models;
using Microsoft.UI.Dispatching;
using MiPlay.Desktop.Services;
using MiPlay.Windows.Media.Lyrics;
using global::Windows.Media.Control;
using Session = global::Windows.Media.Control.GlobalSystemMediaTransportControlsSession;

namespace MiPlay.Windows.Media;

/// <summary>
/// Observes Windows' public GSMTC sessions. This service never opens an audio device,
/// launches a player, or sends a command without an explicit local or receiver action.
/// </summary>
public sealed partial class WindowsMediaBridge : IAsyncDisposable
{
    private readonly DesktopController controller;
    private readonly DispatcherQueue dispatcher;
    private readonly object stateGate = new();
    private readonly SemaphoreSlim refresh = new(0, 1), commands = new(1, 1);
    private readonly CancellationTokenSource lifetime = new();
    private readonly Channel<(MiPlayReceiverMediaCommand Command, MediaControlBinding? Binding, CancellationToken Token)>
        receiverCommands = Channel.CreateBounded<(MiPlayReceiverMediaCommand, MediaControlBinding?, CancellationToken)>(
            new BoundedChannelOptions(8) { SingleReader = true, FullMode = BoundedChannelFullMode.DropOldest });
    private readonly AppleMusicArtworkEnhancer artworkEnhancer;
    private readonly QqExactLyricsSource qqExactSource;
    private readonly QqLyricsCoordinator qqLyrics;
    private readonly QqLyricsBindingsStore qqBindings;
    private GlobalSystemMediaTransportControlsSessionManager? manager;
    private Session? session;
    private AudioSourceItem? captureSource;
    private MediaPresentation current = new();
    private volatile MediaControlBinding? currentBinding;
    private MediaTrack? track;
    private string sourceName = "";
    private byte[]? sourceArtwork;
    private PreparedArtwork? preparedArtwork;
    private byte[]? preparedSource;
    private byte[]? failedEnhancedSource;
    private ArtworkOptions? failedEnhancedOptions;
    private string artworkSourceStatus = "", artworkOrigin = "";
    private ArtworkOptions? preparedOptions;
    private Task? worker, receiverWorker;
    private long contentRevision, uiRevision, bindingRevision, recordingRevision;
    private int metadataDirty = 1;
    private volatile bool disposed, busy;
    private bool mediaEnabled, highResolutionEnabled;
    private volatile bool ordinaryMediaSuspended;
    private DateTimeOffset lastMetadataRead;
    private volatile string commandStatus = "";
    public NowPlayingViewModel ViewModel { get; } = new();
    public MediaPreferences Preferences { get; }

    public WindowsMediaBridge(DesktopController controller, DispatcherQueue dispatcher, string profileDirectory)
        : this(controller, dispatcher, profileDirectory, new AppleMusicCachedArtworkResolver()) { }

    internal WindowsMediaBridge(DesktopController controller, DispatcherQueue dispatcher, string profileDirectory,
        IAppleMusicArtworkResolver artworkResolver)
    {
        this.controller = controller; this.dispatcher = dispatcher;
        Preferences = new(profileDirectory);
        mediaEnabled = Preferences.Enabled;
        highResolutionEnabled = Preferences.AppleMusicHighResolution;
        artworkEnhancer = new(artworkResolver, () => Signal());
        qqExactSource = new();
        qqBindings = new(profileDirectory);
        qqLyrics = new(new QqLyricsResolver(qqExactSource, identitySource: new QqNativeIdentityReader()), () => Signal());
        ViewModel.SetExecutor((action, seconds, identity) => ExecuteAsync(action, seconds, identity));
    }

    public Task StartAsync()
    {
        lock (stateGate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (worker is not null) return Task.CompletedTask;
            var snapshot = controller.Snapshot;
            captureSource = EffectiveSource(snapshot);
            ordinaryMediaSuspended = snapshot.SuppressOrdinaryMedia;
            controller.Changed += OnCaptureChanged; Preferences.Changed += OnPreferencesChanged;
            controller.ReceiverMediaCommandReceived += OnReceiverMediaCommand;
            receiverWorker = Task.Run(ProcessReceiverCommandsAsync);
            worker = Task.Run(ObserveAsync);
        }
        return Task.CompletedTask;
    }

    private static AudioSourceItem? EffectiveSource(DesktopSnapshot value) =>
        value.AudioRoute.Mode == DesktopAudioRouteMode.Direct ? value.AudioSource : null;
    private void OnCaptureChanged(object? sender, DesktopSnapshot value)
    {
        lock (stateGate)
        {
            var next = EffectiveSource(value);
            if (disposed || (Equals(captureSource, next) && ordinaryMediaSuspended == value.SuppressOrdinaryMedia)) return;
            ordinaryMediaSuspended = value.SuppressOrdinaryMedia;
            captureSource = next; contentRevision++; bindingRevision++; commandStatus = "";
            artworkEnhancer.Reset();
            qqLyrics.Reset();
            ClearCurrentLocked(ordinaryMediaSuspended ? "试听或同步测试期间暂停歌曲信息" : "正在读取所选音源的媒体信息…",
                ordinaryMediaSuspended ? "" : next?.DisplayName ?? "");
        }
        Signal(true);
    }
    private void OnPreferencesChanged(object? sender, EventArgs args)
    {
        lock (stateGate)
        {
            if (disposed) return;
            contentRevision++;
            qqLyrics.Reset();
            var enhancementChanged = highResolutionEnabled != Preferences.AppleMusicHighResolution;
            if (enhancementChanged || !Preferences.Enabled)
            {
                highResolutionEnabled = Preferences.AppleMusicHighResolution;
                artworkEnhancer.Reset();
            }
            if (mediaEnabled != Preferences.Enabled)
            {
                mediaEnabled = Preferences.Enabled; bindingRevision++; commandStatus = "";
                ClearCurrentLocked(mediaEnabled ? "正在读取系统媒体信息…" : "已关闭系统媒体信息");
            }
            else
            {
                controller.UpdateMedia(null);
                current = current with { Lyrics = "", LyricsStatus = "", LyricsSource = "", LyricsConfidence = "",
                    LyricsCandidates = null, LyricsIdentityStatus = "" };
                Post(current);
                if (enhancementChanged)
                {
                    // Revoke the old enhanced display immediately. Keep the song
                    // and controls while the ordinary observer restores its cover.
                    current = current with { Artwork = null, ArtworkSummary = "正在重新处理当前封面…",
                        ArtworkSourceStatus = highResolutionEnabled ? "正在查找 Apple Music 高清封面…" : "已关闭 Apple Music 高清封面" };
                    Post(current);
                }
            }
        }
        Signal(true);
    }
    private void Signal(bool metadata = false)
    {
        if (metadata) Interlocked.Exchange(ref metadataDirty, 1);
        try { if (refresh.CurrentCount == 0) refresh.Release(); }
        catch (Exception e) when (e is ObjectDisposedException or SemaphoreFullException) { }
    }

    private async Task ObserveAsync()
    {
        var token = lifetime.Token;
        var retryAfter = DateTimeOffset.MinValue;
        try
        {
            while (!token.IsCancellationRequested)
            {
                try
                {
                    if (ordinaryMediaSuspended)
                    {
                        DetachSession(); ResetContent(); PublishEmpty("试听或同步测试期间暂停歌曲信息");
                    }
                    else if (!Preferences.Enabled)
                    {
                        DetachSession(); DetachManager(); ResetContent(); PublishEmpty("已关闭系统媒体信息");
                    }
                    else if (manager is null && DateTimeOffset.UtcNow >= retryAfter)
                    {
                        manager = await GlobalSystemMediaTransportControlsSessionManager.RequestAsync().AsTask(token).WaitAsync(TimeSpan.FromSeconds(5), token);
                        manager.SessionsChanged += OnSessionsChanged;
                        manager.CurrentSessionChanged += OnCurrentSessionChanged;
                        Signal(true);
                    }
                    if (Preferences.Enabled && !ordinaryMediaSuspended && manager is not null) await ReadSessionAsync(token);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { break; }
                catch (Exception)
                {
                    DetachSession(); DetachManager(); ResetContent();
                    retryAfter = DateTimeOffset.UtcNow.AddSeconds(15);
                    PublishEmpty("暂时无法读取系统媒体；将自动重试。播放器需要向 Windows 提供媒体信息。");
                }
                await refresh.WaitAsync(TimeSpan.FromSeconds(1), token);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        finally { DetachSession(); DetachManager(); ResetContent(); }
    }

    private static Session? SelectSession(GlobalSystemMediaTransportControlsSessionManager manager, AudioSourceItem? source)
    {
        var allowed = source?.ProcessId is not null ? ProcessMediaIdentity.Read(source) : null;
        var sessions = manager.GetSessions();
        var systemCurrent = manager.GetCurrentSession();
        var currentId = systemCurrent?.SourceAppUserModelId;
        var id = MediaSessionPolicy.Select(currentId, sessions.Select(s => s.SourceAppUserModelId).ToArray(), allowed);
        // Several browser tabs can share an AUMID. Keep the exact Windows-selected
        // session object rather than selecting another tab with the same app ID.
        return systemCurrent is not null && sessions.Any(s => Equals(s, systemCurrent)) &&
            MediaSessionPolicy.Matches(systemCurrent.SourceAppUserModelId, allowed) ? systemCurrent
            : sessions.FirstOrDefault(s => s.SourceAppUserModelId == id);
    }

    private async Task ReadSessionAsync(CancellationToken token)
    {
        AudioSourceItem? source;
        long revision;
        lock (stateGate) { source = captureSource; revision = contentRevision; }
        var selected = SelectSession(manager!, source);
        if (!Equals(selected, session))
        {
            DetachSession(); ResetContent();
            lock (stateGate)
            {
                session = selected; bindingRevision++;
                ClearCurrentLocked("正在读取播放器信息…", source?.DisplayName ?? "");
            }
            if (selected is not null)
            {
                sourceName = source?.DisplayName ?? SourceDisplayName(selected.SourceAppUserModelId);
                selected.MediaPropertiesChanged += OnMediaChanged;
                selected.PlaybackInfoChanged += OnPlaybackChanged;
                selected.TimelinePropertiesChanged += OnTimelineChanged;
            }
            Interlocked.Exchange(ref metadataDirty, 1);
        }
        if (selected is null)
        {
            PublishEmpty(source?.ProcessId is not null ? "所选应用没有可用的 Windows 媒体信息" : "没有可用的系统媒体信息", source?.DisplayName ?? "");
            return;
        }
        var playback = selected.GetPlaybackInfo();
        if (playback.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Closed)
        { ResetContent(); PublishEmpty("播放器已关闭"); return; }
        var timeline = selected.GetTimelineProperties();
        var duration = Math.Max(0, (timeline.EndTime - timeline.StartTime).TotalSeconds);
        var playing = playback.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;
        var reportedRate = playback.PlaybackRate ?? 1;
        var rate = double.IsFinite(reportedRate) ? Math.Clamp(reportedRate, 0, 4) : 1;
        var position = MediaSessionPolicy.Position((timeline.Position - timeline.StartTime).TotalSeconds, duration,
            timeline.LastUpdatedTime, DateTimeOffset.UtcNow, playing, rate);
        if (Interlocked.Exchange(ref metadataDirty, 0) != 0 || track is null || DateTimeOffset.UtcNow - lastMetadataRead > TimeSpan.FromSeconds(5))
        {
            var properties = await selected.TryGetMediaPropertiesAsync().AsTask(token).WaitAsync(TimeSpan.FromSeconds(4), token);
            lastMetadataRead = DateTimeOffset.UtcNow;
            var incoming = new MediaTrack(selected.SourceAppUserModelId, Text(properties.Title), Text(properties.Artist), Text(properties.AlbumTitle), duration);
            if (string.IsNullOrWhiteSpace(incoming.Title)) { ResetContent(); PublishEmpty("播放器没有提供曲目信息"); return; }
            var same = track is not null && MediaSessionPolicy.SameRecording(track, incoming);
            if (same) incoming = incoming with { Artist = incoming.Artist.Length == 0 ? track!.Artist : incoming.Artist,
                Album = incoming.Album.Length == 0 ? track!.Album : incoming.Album,
                DurationSeconds = incoming.DurationSeconds <= 0 ? track!.DurationSeconds : incoming.DurationSeconds };
            if (track != incoming) { lock (stateGate) recordingRevision++; }
            if (!same)
            {
                sourceArtwork = null; preparedArtwork = null; preparedOptions = null; commandStatus = "";
                preparedSource = failedEnhancedSource = null; failedEnhancedOptions = null;
                artworkOrigin = artworkSourceStatus = ""; artworkEnhancer.Reset();
                Publish(BuildPresentation(incoming, position, playing, playback, null), rate, revision);
            }
            byte[]? bytes = null;
            try { bytes = await WindowsArtworkEncoder.ReadAsync(properties.Thumbnail, token).WaitAsync(TimeSpan.FromSeconds(4), token); }
            catch (Exception e) when (e is not OperationCanceledException) { }
            if (bytes is not null)
            {
                if (sourceArtwork is null || !bytes.AsSpan().SequenceEqual(sourceArtwork)) { sourceArtwork = bytes; preparedOptions = null; }
            }
            else if (!same) sourceArtwork = null;
            track = incoming;
        }
        if (track is null) return;
        var timedTrack = track with { DurationSeconds = duration > 0 ? duration : track.DurationSeconds };
        if (track != timedTrack) { lock (stateGate) recordingRevision++; }
        track = timedTrack;
        EnhancementSnapshot enhancement;
        lock (stateGate)
        {
            if (disposed || ordinaryMediaSuspended || revision != contentRevision || !Preferences.Enabled) return;
            var bindingKey = $"{bindingRevision}:{recordingRevision}:{SourceKeyLocked()}";
            enhancement = artworkEnhancer.Request(new(track, sourceArtwork, bindingKey), Preferences.AppleMusicHighResolution);
        }
        artworkSourceStatus = enhancement.Status;
        var options = Preferences.Artwork;
        var failedEnhancement = enhancement.Bytes is not null && ReferenceEquals(enhancement.Bytes, failedEnhancedSource) && failedEnhancedOptions == options;
        var enhancedBytes = failedEnhancement ? null : enhancement.Bytes;
        if (failedEnhancement) artworkSourceStatus = "高清封面处理失败，使用系统封面";
        var effectiveArtwork = enhancedBytes ?? sourceArtwork;
        var origin = enhancedBytes is null ? "" : enhancement.Status;
        if (effectiveArtwork is not null && (preparedOptions != options || !ReferenceEquals(preparedSource, effectiveArtwork)))
        {
            var previous = preparedArtwork;
            var previousSource = preparedSource;
            var previousOptions = preparedOptions;
            preparedArtwork = await PrepareArtworkAsync(effectiveArtwork, options, token);
            if (preparedArtwork is null && enhancedBytes is not null)
            {
                failedEnhancedSource = enhancedBytes; failedEnhancedOptions = options;
                artworkSourceStatus = "高清封面处理失败，使用系统封面";
                effectiveArtwork = sourceArtwork; origin = "";
                preparedArtwork = ReferenceEquals(previousSource, sourceArtwork) && previousOptions == options ? previous
                    : sourceArtwork is null ? null : await PrepareArtworkAsync(sourceArtwork, options, token);
            }
            preparedOptions = options; preparedSource = effectiveArtwork; artworkOrigin = origin;
        }
        Publish(BuildPresentation(track, position, playing, playback, preparedArtwork), rate, revision);
    }

    private static async Task<PreparedArtwork?> PrepareArtworkAsync(byte[] bytes, ArtworkOptions options, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        try { return await WindowsArtworkEncoder.EncodeAsync(bytes, options, timeout.Token).WaitAsync(timeout.Token); }
        catch (Exception) when (!token.IsCancellationRequested) { return null; }
    }

    private MediaPresentation BuildPresentation(MediaTrack item, double position, bool playing,
        GlobalSystemMediaTransportControlsSessionPlaybackInfo playback, PreparedArtwork? artwork)
    {
        var controls = playback.Controls;
        var lyrics = ReadQqLyrics(item);
        return new(item, sourceName, position, playing, controls.IsPreviousEnabled,
            controls.IsPlayPauseToggleEnabled || (playing ? controls.IsPauseEnabled : controls.IsPlayEnabled),
            controls.IsNextEnabled, controls.IsPlaybackPositionEnabled, artwork?.Bytes,
            artwork is null ? "当前没有可用封面" : artwork.Summary + (artworkOrigin.Length == 0 ? "" : " · " + artworkOrigin),
            commandStatus, busy, ArtworkSourceStatus: artworkSourceStatus,
            Lyrics: lyrics.Lrc, LyricsStatus: lyrics.Status, LyricsSource: lyrics.Source, LyricsConfidence: lyrics.Confidence,
            LyricsCandidates: lyrics.Candidates, LyricsIdentityStatus: lyrics.IdentityStatus);
    }

    private void Publish(MediaPresentation value, double rate, long revision)
    {
        lock (stateGate)
        {
            if (disposed || revision != contentRevision || !Preferences.Enabled || ordinaryMediaSuspended) return;
            currentBinding = new(bindingRevision, recordingRevision, SourceKeyLocked(), value.Track?.RecordingIdentity ?? "");
            value = value with { CommandToken = currentBinding.Token };
            current = value;
            var media = value.Track is { } item ? new MiPlayMediaSnapshot(item.Title, item.Artist, item.Album, Text(value.SourceName),
                (int)Math.Clamp(item.DurationSeconds * 1000, 0, int.MaxValue), (long)Math.Clamp(value.Position * 1000, 0, int.MaxValue),
                value.Playing, value.Artwork is null ? "" : Convert.ToBase64String(value.Artwork), rate, value.Lyrics) : null;
            controller.UpdateMedia(media);
            Post(value);
        }
    }
    private void PublishEmpty(string status, string source = "")
    {
        lock (stateGate)
        {
            if (disposed) return;
            ClearCurrentLocked(status, source);
        }
    }
    private void ClearCurrentLocked(string status, string source = "")
    {
        current = new(SourceName: source, Status: status); currentBinding = null;
        controller.UpdateMedia(null); Post(current);
    }
    private string SourceKeyLocked() => captureSource is null ? "$system" : string.Join('\u001f', captureSource.Id,
        captureSource.ProcessId?.ToString() ?? "", captureSource.ProcessStartedAt?.ToUniversalTime().Ticks.ToString() ?? "");
    private bool IsBindingCurrentLocked(MediaControlBinding expected, Session target, string token) =>
        !disposed && !ordinaryMediaSuspended && Preferences.Enabled && Equals(target, session) && currentBinding is not null && current.Track is not null &&
        MediaSessionPolicy.BindingMatches(expected, currentBinding, token) &&
        MediaSessionPolicy.BindingMatches(expected, new(bindingRevision, recordingRevision, SourceKeyLocked(), current.Track.RecordingIdentity), token);
    private void Post(MediaPresentation value)
    {
        var revision = Interlocked.Increment(ref uiRevision);
        dispatcher.TryEnqueue(() => { if (!disposed && revision == Volatile.Read(ref uiRevision)) ViewModel.Apply(value); });
    }
    private void ResetContent()
    {
        track = null; sourceArtwork = null; preparedArtwork = null; preparedOptions = null; preparedSource = null;
        failedEnhancedSource = null; failedEnhancedOptions = null;
        artworkOrigin = artworkSourceStatus = ""; artworkEnhancer.Reset();
        qqLyrics.Reset();
    }
    private static string Text(string? text) => string.IsNullOrEmpty(text) ? "" : text[..Math.Min(512, text.Length)].Replace('\0', ' ');
    private static string SourceDisplayName(string id)
    {
        try
        {
            var app = global::Windows.ApplicationModel.AppInfo.GetFromAppUserModelId(id);
            if (app?.DisplayInfo.DisplayName is { Length: > 0 } name) return name;
        }
        catch (Exception) { }
        return id.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? Path.GetFileNameWithoutExtension(id) : id;
    }

    // This callback runs on the control reader. Capture the binding before queueing so
    // a late command cannot follow the observer to a new player, tab or recording.
    private void OnReceiverMediaCommand(MiPlayReceiverMediaCommand command, CancellationToken token)
    {
        if (!disposed && !token.IsCancellationRequested)
            receiverCommands.Writer.TryWrite((command, currentBinding, token));
    }

    private async Task ProcessReceiverCommandsAsync()
    {
        await foreach (var (command, binding, token) in receiverCommands.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            if (disposed) break;
            var action = command.Action switch
            {
                MiPlayReceiverMediaAction.Pause => MediaAction.Pause,
                MiPlayReceiverMediaAction.Resume => MediaAction.Resume,
                MiPlayReceiverMediaAction.Previous => MediaAction.Previous,
                MiPlayReceiverMediaAction.Next => MediaAction.Next,
                MiPlayReceiverMediaAction.Seek when command.PositionMilliseconds >= 0 => MediaAction.Seek,
                _ => (MediaAction?)null
            };
            var outcome = token.IsCancellationRequested ? "canceled" : binding is null ? "unbound" :
                action is null ? "unsupported" : await ExecuteAsync(action.Value, command.PositionMilliseconds / 1000d,
                    binding.Token, token).ConfigureAwait(false);
            try { controller.LogReceiverMediaCommand(command.Action, outcome); }
            catch (Exception) { /* Diagnostics must not interrupt subsequent commands. */ }
        }
    }

    private async Task<string> ExecuteAsync(MediaAction action, double seconds, string identity, CancellationToken? castToken = null)
    {
        lock (stateGate) { if (disposed) return "canceled"; }
        try
        {
            // A local operation may still be completing when a receiver key arrives.
            // Bound this wait and recheck the original binding after acquiring the gate.
            if (!await commands.WaitAsync(castToken.HasValue ? 500 : 0, castToken ?? CancellationToken.None))
                return "busy";
        }
        catch (OperationCanceledException) { return "canceled"; }
        catch (ObjectDisposedException) { return "canceled"; }
        Session? target = null;
        MediaControlBinding? binding = null;
        MediaTrack? observedTrack = null;
        try
        {
            using var linked = castToken is { } cast ? CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, cast) : null;
            var token = linked?.Token ?? lifetime.Token;
            token.ThrowIfCancellationRequested();
            AudioSourceItem? source;
            lock (stateGate)
            {
                if (session is null || currentBinding is null || !IsBindingCurrentLocked(currentBinding, session, identity)) return "stale";
                source = captureSource;
                target = session; binding = currentBinding; observedTrack = current.Track; busy = true;
            }
            // Re-read the actual player before executing. A song can change before
            // its notification reaches our observer, especially during scrubbing.
            var actualProperties = await target.TryGetMediaPropertiesAsync().AsTask(token).WaitAsync(TimeSpan.FromSeconds(4), token);
            if (castToken.HasValue && (manager is not { } active || !Equals(SelectSession(active, source), target))) return "stale";
            var actualTimeline = target.GetTimelineProperties();
            var actualTrack = new MediaTrack(target.SourceAppUserModelId, Text(actualProperties.Title), Text(actualProperties.Artist),
                Text(actualProperties.AlbumTitle), Math.Max(0, (actualTimeline.EndTime - actualTimeline.StartTime).TotalSeconds));
            lock (stateGate)
            {
                if (!IsBindingCurrentLocked(binding!, target, identity)) return "stale";
                if (!MediaSessionPolicy.CommandMatches(observedTrack, actualTrack, observedTrack!.Identity))
                { commandStatus = "曲目或播放器已变化，请重新操作。"; return "stale"; }
            }
            var playback = target.GetPlaybackInfo();
            if (playback.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Closed) return "stale";
            var controls = playback.Controls;
            var playing = playback.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;
            var resolved = MediaSessionPolicy.ResolveAction(action, playing, controls.IsPauseEnabled,
                controls.IsPlayEnabled, controls.IsPlayPauseToggleEnabled);
            if (resolved is null)
                return (action == MediaAction.Pause && !playing) || (action == MediaAction.Resume && playing) ? "unchanged" : "unsupported";
            global::Windows.Foundation.IAsyncOperation<bool>? operation;
            lock (stateGate)
            {
                // Source changes and command creation share the same lock. A delayed
                // metadata read cannot issue a command against an obsolete capture binding.
                token.ThrowIfCancellationRequested();
                if (!IsBindingCurrentLocked(binding!, target, identity)) return "stale";
                operation = resolved switch
                {
                    MediaAction.Previous when controls.IsPreviousEnabled => target.TrySkipPreviousAsync(),
                    MediaAction.Next when controls.IsNextEnabled => target.TrySkipNextAsync(),
                    MediaAction.Pause => target.TryPauseAsync(),
                    MediaAction.Resume => target.TryPlayAsync(),
                    MediaAction.PlayPause => target.TryTogglePlayPauseAsync(),
                    MediaAction.Seek when controls.IsPlaybackPositionEnabled && double.IsFinite(seconds) => Seek(target, seconds),
                    _ => null
                };
            }
            if (operation is null) return "unsupported";
            Signal();
            var accepted = await operation.AsTask(token).WaitAsync(TimeSpan.FromSeconds(4), token);
            lock (stateGate)
            { if (IsBindingCurrentLocked(binding!, target, identity)) commandStatus = accepted ? "" : "播放器没有接受操作，请重试。"; }
            return accepted ? "accepted" : "rejected";
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested || castToken?.IsCancellationRequested == true)
        { return "canceled"; }
        catch (Exception)
        {
            lock (stateGate)
            { if (binding is not null && target is not null && IsBindingCurrentLocked(binding, target, identity)) commandStatus = "播放器操作未完成，请检查播放器状态。"; }
            return "failed";
        }
        finally { busy = false; commands.Release(); Signal(true); }
    }
    private static global::Windows.Foundation.IAsyncOperation<bool>? Seek(Session target, double seconds)
    {
        var timeline = target.GetTimelineProperties();
        if (timeline.EndTime <= timeline.StartTime) return null;
        var requested = timeline.StartTime + TimeSpan.FromSeconds(Math.Clamp(seconds, 0, (timeline.EndTime - timeline.StartTime).TotalSeconds));
        var minimum = timeline.MinSeekTime > timeline.StartTime ? timeline.MinSeekTime : timeline.StartTime;
        var maximum = timeline.MaxSeekTime > minimum ? timeline.MaxSeekTime : timeline.EndTime;
        return target.TryChangePlaybackPositionAsync(Math.Clamp(requested.Ticks, minimum.Ticks, maximum.Ticks));
    }

    private void OnSessionsChanged(GlobalSystemMediaTransportControlsSessionManager sender, SessionsChangedEventArgs args) { lock (stateGate) { contentRevision++; bindingRevision++; artworkEnhancer.Reset(); InvalidateQqLyricsLocked(); } Signal(true); }
    private void OnCurrentSessionChanged(GlobalSystemMediaTransportControlsSessionManager sender, CurrentSessionChangedEventArgs args) { lock (stateGate) { contentRevision++; bindingRevision++; artworkEnhancer.Reset(); InvalidateQqLyricsLocked(); } Signal(true); }
    private void OnMediaChanged(Session sender, MediaPropertiesChangedEventArgs args) { lock (stateGate) { contentRevision++; artworkEnhancer.Reset(); InvalidateQqLyricsLocked(); } Signal(true); }
    private void OnPlaybackChanged(Session sender, PlaybackInfoChangedEventArgs args) => Signal();
    private void OnTimelineChanged(Session sender, TimelinePropertiesChangedEventArgs args) => Signal();
    private void DetachSession()
    {
        if (session is not { } old) return;
        try { old.MediaPropertiesChanged -= OnMediaChanged; old.PlaybackInfoChanged -= OnPlaybackChanged; old.TimelinePropertiesChanged -= OnTimelineChanged; }
        catch (Exception) { }
        lock (stateGate) session = null;
    }
    private void DetachManager()
    {
        if (manager is not { } old) return;
        try { old.SessionsChanged -= OnSessionsChanged; old.CurrentSessionChanged -= OnCurrentSessionChanged; }
        catch (Exception) { }
        manager = null;
    }
    public async ValueTask DisposeAsync()
    {
        lock (stateGate)
        {
            if (disposed) return;
            disposed = true; contentRevision++; uiRevision++;
            ViewModel.SetExecutor((_, _, _) => Task.CompletedTask);
            controller.Changed -= OnCaptureChanged; Preferences.Changed -= OnPreferencesChanged;
            controller.ReceiverMediaCommandReceived -= OnReceiverMediaCommand;
            receiverCommands.Writer.TryComplete();
            controller.UpdateMedia(null); lifetime.Cancel(); artworkEnhancer.Reset();
        }
        if (receiverWorker is not null) await receiverWorker.ConfigureAwait(false);
        if (worker is not null) await worker.ConfigureAwait(false);
        await qqLyrics.DisposeAsync().ConfigureAwait(false);
        qqExactSource.Dispose();
        await artworkEnhancer.DisposeAsync().ConfigureAwait(false);
        await commands.WaitAsync().ConfigureAwait(false); commands.Release();
        lifetime.Dispose(); refresh.Dispose(); commands.Dispose();
    }
}

internal static class ProcessMediaIdentity
{
    // Match exact OS identity or the exact executable identifier used by unpackaged SMTC.
    // Display names, substrings, and unrelated current sessions are deliberately not accepted.
    public static IReadOnlyCollection<string> Read(AudioSourceItem source)
    {
        try
        {
            using var process = Process.GetProcessById(source.ProcessId!.Value);
            var expectedBirth = source.ProcessStartedAt is { } started ? new DateTimeOffset(started) : (DateTimeOffset?)null;
            if (process.HasExited || !MediaSessionPolicy.SameProcessBirth(new DateTimeOffset(process.StartTime), expectedBirth)) return [];
            var values = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            uint length = 0;
            if (GetApplicationUserModelId(process.Handle, ref length, null) == 122 && length is > 0 and < 4096)
            {
                var id = new StringBuilder((int)length);
                if (GetApplicationUserModelId(process.Handle, ref length, id) == 0 && id.Length > 0) values.Add(id.ToString());
            }
            if (process.MainModule?.FileName is { Length: > 0 } executable)
            { values.Add(executable); values.Add(Path.GetFileName(executable)); }
            return values;
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException) { return []; }
    }
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetApplicationUserModelId(IntPtr process, ref uint length, StringBuilder? appId);
}
