using System.Net.Sockets;
using System.Diagnostics;
using DLNACast.Core.Audio;
using DLNACast.Core.MiPlay;
using DLNACast.Core.Models;

namespace MiPlay.Desktop.Services;

/// <summary>Owns one user-started session. Rediscovery never changes the selected speaker identity.</summary>
public sealed class CastService : IAsyncDisposable
{
    private readonly IDesktopAudioPlatform platform;
    private readonly ISpeakerDiscovery discovery;
    private readonly Func<Speaker, ICastSession> sessionFactory;
    private readonly Func<DesktopAudioSource> source;
    private readonly Func<string> encoderPath;
    private readonly TimeSpan retryDelay;
    private readonly TimeSpan stablePlaybackPeriod;
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly object statusSync = new();
    private CancellationTokenSource? lifetime;
    private Task? run;
    private ICastSession? active;
    private int? desiredVolume;
    private int desiredDelayMilliseconds = 1000;
    private string? volumeWarning;
    private int volumeWrites;
    private long castStartedAt, castEndedAt;
    private int canAwaitRediscovery;
    private string? selectedSpeakerId, selectedTransport;
    private bool receiverPauseRequested;
    private bool disposed, activeDlna;
    private CastStatus status = new(DesktopCastState.Idle, "选择音箱后开始投放");
    public CastStatus Status => Volatile.Read(ref status);
    public event EventHandler<CastStatus>? StatusChanged;
    public event EventHandler<int>? ReceiverVolumeObserved;
    public event EventHandler<SpeakerIdentity>? ReceiverIdentityObserved;
    public int? ReceiverVolume => active?.ReceiverVolume;
    public bool HasUnconfirmedVolume => volumeWarning is not null;
    internal int? VolumeControlValue => desiredVolume ?? active?.ReceiverVolume;
    public bool SupportsPlaybackControl => active?.SupportsPlaybackControl == true && IsCasting(Status.State);
    public bool ReceiverPaused => active?.ReceiverPaused == true;
    public object? PlaybackControlIdentity => active?.PlaybackControlIdentity;
    public bool CanAwaitRediscovery => Volatile.Read(ref canAwaitRediscovery) != 0 && lifetime?.IsCancellationRequested != true;
    public Task WaitForCompletionAsync() => run ?? Task.CompletedTask;
    public double? CastDurationSeconds
    {
        get
        {
            var start = Volatile.Read(ref castStartedAt);
            if (start == 0) return null;
            var end = Volatile.Read(ref castEndedAt);
            return Stopwatch.GetElapsedTime(start, end == 0 ? Stopwatch.GetTimestamp() : end).TotalSeconds;
        }
    }

    private static bool IsCasting(DesktopCastState state) => state is DesktopCastState.Casting or DesktopCastState.Paused;

    public CastService(IDesktopAudioPlatform platform, ISpeakerDiscovery discovery,
        Func<ICastSession>? sessionFactory = null, Func<string>? encoderPath = null, TimeSpan? retryDelay = null,
        Func<DesktopAudioSource>? source = null, Func<Speaker, ICastSession>? speakerSessionFactory = null,
        TimeSpan? stablePlaybackPeriod = null)
    {
        this.platform = platform;
        this.discovery = discovery;
        this.sessionFactory = speakerSessionFactory ?? (_ => sessionFactory?.Invoke() ?? new NativeCastSession(platform));
        this.source = source ?? (() => new());
        this.encoderPath = encoderPath ?? MiPlayFfmpegLocator.RequireExecutable;
        this.retryDelay = retryDelay ?? TimeSpan.FromSeconds(2);
        this.stablePlaybackPeriod = stablePlaybackPeriod ?? TimeSpan.FromSeconds(10);
        if (this.stablePlaybackPeriod < TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(stablePlaybackPeriod));
        platform.Suspending += OnSuspending;
    }

    public async Task StartAsync(Speaker speaker, CancellationToken token = default, int delayMilliseconds = 1000, int audioBitRate = MiPlayProtocolConstants.AacBitRate, AudioChannelRoute channelRoute = AudioChannelRoute.Stereo)
        => await StartCoreAsync(speaker, token, delayMilliseconds, audioBitRate, channelRoute, resumeSession: false).ConfigureAwait(false);

    internal Task ResumeAfterRediscoveryAsync(Speaker speaker, CancellationToken token = default,
        int delayMilliseconds = 1000, int audioBitRate = MiPlayProtocolConstants.AacBitRate,
        AudioChannelRoute channelRoute = AudioChannelRoute.Stereo) =>
        StartCoreAsync(speaker, token, delayMilliseconds, audioBitRate, channelRoute, resumeSession: true);

    private async Task StartCoreAsync(Speaker speaker, CancellationToken token, int delayMilliseconds,
        int audioBitRate, AudioChannelRoute channelRoute, bool resumeSession)
    {
        MiPlayAudioQuality.Validate(audioBitRate);
        if (delayMilliseconds is < 0 or > 2000) throw new ArgumentOutOfRangeException(nameof(delayMilliseconds));
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (run is { IsCompleted: false }) throw new InvalidOperationException("请先停止当前投放。");
            if (resumeSession && (!CanAwaitRediscovery ||
                !string.Equals(selectedSpeakerId, speaker.Id, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(selectedTransport, speaker.Transport, StringComparison.Ordinal)))
                throw new InvalidOperationException("只能恢复尚未停止的原音箱投放，请重新选择音箱。");
            selectedSpeakerId = speaker.Id;
            selectedTransport = speaker.Transport;
            lifetime?.Dispose();
            lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
            desiredDelayMilliseconds = delayMilliseconds;
            Volatile.Write(ref canAwaitRediscovery, 0);
            if (!resumeSession)
            {
                receiverPauseRequested = false;
                Interlocked.Exchange(ref castStartedAt, 0);
            }
            Interlocked.Exchange(ref castEndedAt, 0);
            run = RunAsync(speaker, ready, lifetime.Token, audioBitRate, channelRoute, resumeSession);
        }
        finally { gate.Release(); }
        await ready.Task.ConfigureAwait(false);
    }

    public async Task StopAsync(string message = "已停止投放")
    {
        Task? pending;
        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            lifetime?.Cancel();
            Volatile.Write(ref canAwaitRediscovery, 0);
            pending = run;
            if (pending is { IsCompleted: false }) Publish(new(DesktopCastState.Stopping, "正在停止…"));
        }
        finally { gate.Release(); }
        if (pending is not null) await pending.ConfigureAwait(false);
        Volatile.Write(ref canAwaitRediscovery, 0);
        FreezeDuration();
        Publish(new(DesktopCastState.Idle, message));
    }

    public async Task SetVolumeAsync(int volume, CancellationToken token = default)
    {
        RequestVolume(volume);
        var session = active;
        if (session is null || !IsCasting(Status.State)) return;
        await ApplyVolumeAsync(session, Math.Clamp(volume, 0, 100), token).ConfigureAwait(false);
    }

    internal void RequestVolume(int volume) => desiredVolume = Math.Clamp(volume, 0, 100);

    public async Task SetDelayAsync(int milliseconds, CancellationToken token = default)
    {
        if (milliseconds is < 0 or > 2000) throw new ArgumentOutOfRangeException(nameof(milliseconds));
        Volatile.Write(ref desiredDelayMilliseconds, milliseconds);
        var session = active;
        if (session is not null && IsCasting(Status.State))
            await session.SetDelayAsync(milliseconds, token).ConfigureAwait(false);
    }

    public async Task SetPlaybackPausedAsync(bool paused, CancellationToken token = default)
    {
        var session = active;
        var currentLifetime = lifetime;
        if (session is null || !session.SupportsPlaybackControl || !IsCasting(Status.State))
            throw new InvalidOperationException("投放尚未进入可控制的播放状态。");
        receiverPauseRequested = paused;
        using var command = CancellationTokenSource.CreateLinkedTokenSource(token, currentLifetime?.Token ?? token);
        command.CancelAfter(TimeSpan.FromSeconds(10));
        await session.SetPlaybackPausedAsync(paused, command.Token).ConfigureAwait(false);
        command.Token.ThrowIfCancellationRequested();
        if (ReferenceEquals(active, session)) RefreshPlaybackState();
    }

    internal void RequestPlaybackPause(bool paused) => receiverPauseRequested = paused;

    internal void RefreshPlaybackState()
    {
        var session = active;
        if (session is null || !IsCasting(Status.State) || lifetime?.IsCancellationRequested == true) return;
        var paused = session.ReceiverPaused;
        receiverPauseRequested = paused;
        PublishForSession(session, current => current with {
            State = paused ? DesktopCastState.Paused : DesktopCastState.Casting,
            Message = paused ? "投放已暂停" : volumeWarning ?? "正在投放",
            Diagnostics = current.Diagnostics is { } d ? d with { ReceiverPaused = paused } : null
        });
    }

    private void FreezeDuration()
    {
        if (Volatile.Read(ref castStartedAt) != 0)
            Interlocked.CompareExchange(ref castEndedAt, Stopwatch.GetTimestamp(), 0);
    }

    private async Task ApplyVolumeAsync(ICastSession session, int volume, CancellationToken token)
    {
        Interlocked.Increment(ref volumeWrites);
        try
        {
            await session.SetVolumeAsync(volume, token).ConfigureAwait(false);
            volumeWarning = null;
        }
        catch (MiPlayVolumeAcknowledgementTimeoutException)
        {
            volumeWarning = "正在投放，音量调整未获确认，可稍后重试";
        }
        catch (Exception ex) when (activeDlna && ex is not OperationCanceledException)
        {
            volumeWarning = "正在投放，DLNA 音量调整未获确认";
        }
        finally { Interlocked.Decrement(ref volumeWrites); }
        PublishForSession(session, current => current with {
            Message = current.State == DesktopCastState.Paused ? "投放已暂停" : volumeWarning ?? "正在投放",
            Failure = volumeWarning is null ? DesktopFailure.None : DesktopFailure.VolumeControl });
    }

    private async Task RunAsync(Speaker selected, TaskCompletionSource ready, CancellationToken token, int audioBitRate,
        AudioChannelRoute channelRoute, bool resumeSession)
    {
        var everStreamed = resumeSession;
        var retryAttempt = resumeSession ? 1 : 0;
        var useRediscoveredEndpoint = resumeSession;
        MiPlayCastDiagnostics? lastAttemptDiagnostics = null;
        volumeWarning = null;
        try
        {
            var path = encoderPath();
            while (true)
            {
                token.ThrowIfCancellationRequested();
                Exception? failure = null;
                Exception? cleanupFailure = null;
                MiPlayCastDiagnostics? terminalDiagnostics = null;
                MiPlayCastDiagnostics? attemptDiagnostics = null;
                long playbackStartedAt = 0;
                var stablePlaybackAchieved = false;
                var reconnecting = retryAttempt > 0;
                using var attempt = CancellationTokenSource.CreateLinkedTokenSource(token);
                try
                {
                    if (reconnecting)
                    {
                        Publish(new(DesktopCastState.Reconnecting, $"正在重新连接 {selected.Name}（{retryAttempt}/3）"));
                        if (!useRediscoveredEndpoint)
                        {
                            await Task.Delay(retryDelay, token).ConfigureAwait(false);
                            var found = await discovery.SearchAsync(token).ConfigureAwait(false);
                            selected = found.FirstOrDefault(s => string.Equals(s.Id, selected.Id, StringComparison.OrdinalIgnoreCase))
                                ?? throw new SocketException((int)SocketError.HostUnreachable);
                        }
                    }
                    else Publish(new(DesktopCastState.Connecting, $"正在连接 {selected.Name}…"));
                    useRediscoveredEndpoint = false;

                    var session = sessionFactory(selected);
                    var startupStartedAt = Stopwatch.GetTimestamp();
                    double? startupElapsed = null;
                    var ended = new TaskCompletionSource<MiPlayCastDiagnostics>(TaskCreationOptions.RunContinuationsAsynchronously);
                    void OnDiagnostics(object? sender, MiPlayCastDiagnostics diagnostic)
                    {
                        // Native callbacks may already have captured the delegate when
                        // unsubscription happens. An old attempt cannot revive its state.
                        var paused = diagnostic.ReceiverPaused == true || session.ReceiverPaused;
                        CastStatus? update = null;
                        lock (statusSync)
                        {
                            if (attempt.IsCancellationRequested || !ReferenceEquals(active, session)) return;
                            if (diagnostic.State == MiPlayCastState.Streaming)
                            {
                                startupElapsed ??= Stopwatch.GetElapsedTime(startupStartedAt).TotalMilliseconds;
                                Interlocked.CompareExchange(ref castStartedAt, Stopwatch.GetTimestamp(), 0);
                            }
                            diagnostic = diagnostic with { StartupElapsedMilliseconds = startupElapsed ??
                                Stopwatch.GetElapsedTime(startupStartedAt).TotalMilliseconds };
                            if (diagnostic.State is MiPlayCastState.Error or MiPlayCastState.Idle)
                                ended.TrySetResult(diagnostic);
                            else if ((diagnostic.State is MiPlayCastState.Connecting or MiPlayCastState.Bootstrapping or MiPlayCastState.AwaitingReceiver) &&
                                     !token.IsCancellationRequested && startupElapsed is null)
                                update = new(reconnecting ? DesktopCastState.Reconnecting : DesktopCastState.Connecting,
                                    diagnostic.State == MiPlayCastState.AwaitingReceiver ? "正在准备音箱播放…" : $"正在连接 {selected.Name}…",
                                    Diagnostics: diagnostic);
                            else if (diagnostic.State == MiPlayCastState.Streaming && !token.IsCancellationRequested)
                                update = new(paused ? DesktopCastState.Paused : DesktopCastState.Casting,
                                    paused ? "投放已暂停" :
                                    volumeWarning ?? (diagnostic.ContainsAudiblePcm == false ? "正在投放，当前没有声音输入" : $"正在投放到 {selected.Name}"),
                                    volumeWarning is not null ? DesktopFailure.VolumeControl :
                                        diagnostic.ContainsAudiblePcm == false ? DesktopFailure.NoInput : DesktopFailure.None, diagnostic);
                            if (update is not null) Volatile.Write(ref status, update);
                        }
                        if (update is not null) StatusChanged?.Invoke(this, update);
                    }
                    session.DiagnosticsChanged += OnDiagnostics;
                    Task? monitor = null;
                    try
                    {
                        lock (statusSync) { active = session; activeDlna = selected.Transport == "DLNA"; }
                        var sourceOptions = source();
                        var selection = sourceOptions.Resolve(platform, requireActiveProcess: false);
                        attempt.CancelAfter(TimeSpan.FromSeconds(30));
                        await session.StartAsync(new(selected.Renderer,
                            selection, path, ChannelRoute: channelRoute, PlaybackDelayMicroseconds: Volatile.Read(ref desiredDelayMilliseconds) * 1000, AudioBitRate: audioBitRate), attempt.Token).ConfigureAwait(false);
                        attempt.CancelAfter(Timeout.InfiniteTimeSpan);
                        token.ThrowIfCancellationRequested();
                        if (receiverPauseRequested && session.SupportsPlaybackControl)
                            await session.RestoreReceiverPauseAsync(true, attempt.Token).ConfigureAwait(false);
                        startupElapsed ??= Stopwatch.GetElapsedTime(startupStartedAt).TotalMilliseconds;
                        Interlocked.CompareExchange(ref castStartedAt, Stopwatch.GetTimestamp(), 0);
                        everStreamed = true;
                        if (desiredVolume is { } savedVolume) await ApplyVolumeAsync(session, savedVolume, token).ConfigureAwait(false);
                        playbackStartedAt = Stopwatch.GetTimestamp();
                        Publish(new(session.ReceiverPaused ? DesktopCastState.Paused : DesktopCastState.Casting,
                            session.ReceiverPaused ? "投放已暂停" : volumeWarning ?? $"正在投放到 {selected.Name}",
                            volumeWarning is null ? DesktopFailure.None : DesktopFailure.VolumeControl,
                            session.Diagnostics with { StartupElapsedMilliseconds = startupElapsed,
                                ReceiverPaused = session.ReceiverPaused }));
                        ready.TrySetResult();
                        monitor = MonitorDefaultOutputAsync(session, selection, sourceOptions, attempt.Token);
                        var winner = await Task.WhenAny(ended.Task, monitor).ConfigureAwait(false);
                        if (winner == monitor) await monitor.ConfigureAwait(false);
                        terminalDiagnostics = await ended.Task.WaitAsync(attempt.Token).ConfigureAwait(false);
                        throw new IOException(terminalDiagnostics.LastError ?? "音箱连接已结束。");
                    }
                    finally
                    {
                        stablePlaybackAchieved = playbackStartedAt != 0 &&
                            Stopwatch.GetElapsedTime(playbackStartedAt) >= stablePlaybackPeriod;
                        if (ended.Task.IsCompletedSuccessfully) terminalDiagnostics = ended.Task.Result;
                        attemptDiagnostics = terminalDiagnostics ?? session.Diagnostics;
                        lastAttemptDiagnostics = attemptDiagnostics;
                        lock (statusSync) { if (ReferenceEquals(active, session)) active = null; }
                        attempt.Cancel();
                        session.DiagnosticsChanged -= OnDiagnostics;
                        // Preserve the actual terminal reason (especially ReceiverBusy).
                        // A closed socket can make Stop or Dispose fail independently.
                        try { await session.StopAsync().ConfigureAwait(false); }
                        catch (Exception ex) { cleanupFailure ??= ex; }
                        if (monitor is not null)
                            try { await monitor.ConfigureAwait(false); }
                            catch (OperationCanceledException) { }
                            catch (Exception ex) { cleanupFailure ??= ex; }
                        try { await session.DisposeAsync().ConfigureAwait(false); }
                        catch (Exception ex) { cleanupFailure ??= ex; }
                    }
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                catch (OperationCanceledException exception) { failure = new TimeoutException("连接音箱超时。", exception); }
                catch (Exception exception) { failure = exception; }

                failure ??= cleanupFailure ?? new IOException("音箱连接已结束。");
                token.ThrowIfCancellationRequested();
                terminalDiagnostics ??= attemptDiagnostics;
                // A quick ready/close loop is still the same outage. Only stable
                // playback restores the budget, otherwise a flapping receiver could
                // trigger unlimited connections while repeatedly reporting ready.
                if (stablePlaybackAchieved)
                    retryAttempt = 0;
                var kind = ClassifyFailure(failure, terminalDiagnostics);
                if (everStreamed && kind == DesktopFailure.Compatibility && failure is MiPlayBootstrapClosedException)
                {
                    // The same receiver was compatible earlier. A peer closing during
                    // bootstrap can be rebooting; do not reinterpret explicit auth errors.
                    var text = failure.ToString();
                    kind = text.Contains("SafetyInfo", StringComparison.OrdinalIgnoreCase) ||
                        text.Contains("SafetyAuth", StringComparison.OrdinalIgnoreCase) ||
                        text.Contains("authentication", StringComparison.OrdinalIgnoreCase)
                        ? DesktopFailure.Authentication : DesktopFailure.Offline;
                }
                if (!everStreamed || retryAttempt >= 3 || kind is not DesktopFailure.Offline)
                {
                    Volatile.Write(ref canAwaitRediscovery, everStreamed && retryAttempt >= 3 &&
                        kind == DesktopFailure.Offline ? 1 : 0);
                    FreezeDuration();
                    var finalDiagnostic = (terminalDiagnostics ?? lastAttemptDiagnostics) is { } last ? last with {
                        State = MiPlayCastState.Error, LastError = last.LastError ?? failure.Message
                    } : null;
                    Publish(new(DesktopCastState.Error, ExplainFailure(kind, failure), kind, finalDiagnostic));
                    ready.TrySetException(failure);
                    return;
                }
                retryAttempt++;
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        { Volatile.Write(ref canAwaitRediscovery, 0); FreezeDuration(); ready.TrySetCanceled(token); }
        catch (Exception exception)
        {
            Volatile.Write(ref canAwaitRediscovery, 0);
            FreezeDuration();
            var kind = ClassifyFailure(exception);
            Publish(new(DesktopCastState.Error, ExplainFailure(kind, exception), kind));
            ready.TrySetException(exception);
        }
    }

    private async Task MonitorDefaultOutputAsync(ICastSession session, CaptureSelection previous, DesktopAudioSource options, CancellationToken token)
    {
        int? lastVolume = null;
        SpeakerIdentity? lastIdentity = null;
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        while (await timer.WaitForNextTickAsync(token).ConfigureAwait(false))
        {
            if (IsCasting(Status.State) && (Status.State == DesktopCastState.Paused) != session.ReceiverPaused)
                RefreshPlaybackState();
            if (Volatile.Read(ref volumeWrites) == 0 && session.ReceiverVolume is >= 0 and <= 100 && session.ReceiverVolume != lastVolume)
            {
                var resolvedWarning = volumeWarning is not null && (session.ReceiverVolume == desiredVolume || lastVolume is not null);
                lastVolume = session.ReceiverVolume;
                desiredVolume = lastVolume;
                if (resolvedWarning)
                {
                    volumeWarning = null;
                    Publish(Status with { Message = Status.State == DesktopCastState.Paused ? "投放已暂停" : "正在投放", Failure = DesktopFailure.None });
                }
                ReceiverVolumeObserved?.Invoke(this, lastVolume!.Value);
            }
            if (session.ReceiverIdentity is { } identity && identity != lastIdentity)
            {
                lastIdentity = identity;
                ReceiverIdentityObserved?.Invoke(this, identity);
            }
            CaptureSelection current;
            try
            {
                if (previous is CaptureSelection.Process process)
                {
                    options.Resolve(platform, requireActiveProcess: false);
                    continue;
                }
                current = options.Resolve(platform);
            }
            catch (Exception ex) { throw new AudioCaptureException(ex.Message, ex); }
            if (current == previous) continue;
            try { await session.SetCaptureAsync(current, token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception ex) { throw new AudioCaptureException("切换系统输出设备失败。", ex); }
            previous = current;
        }
    }

    public static DesktopFailure ClassifyFailure(Exception exception, MiPlayCastDiagnostics? diagnostic = null)
    {
        if (diagnostic?.FailureKind == MiPlayCastFailureKind.ReceiverBusy) return DesktopFailure.Busy;
        if (diagnostic?.FailureKind == MiPlayCastFailureKind.CaptureFailed) return DesktopFailure.Capture;
        if (exception is MiPlayBootstrapClosedException) return DesktopFailure.Compatibility;
        if (exception is UnauthorizedAccessException) return DesktopFailure.Permission;
        if (exception is AudioCaptureException) return DesktopFailure.Capture;
        var text = exception.ToString();
        if (text.Contains("SafetyInfo", StringComparison.OrdinalIgnoreCase) || text.Contains("SafetyAuth", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("authentication", StringComparison.OrdinalIgnoreCase)) return DesktopFailure.Authentication;
        if (exception is FileNotFoundException || text.Contains("FFmpeg", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("encoder", StringComparison.OrdinalIgnoreCase)) return DesktopFailure.Encoder;
        if (diagnostic?.FailureKind == MiPlayCastFailureKind.TransportStall ||
            exception is SocketException or TimeoutException or IOException) return DesktopFailure.Offline;
        return DesktopFailure.Unknown;
    }

    private static string ExplainFailure(DesktopFailure kind, Exception exception) => kind switch
    {
        DesktopFailure.Permission => exception is AudioInputPermissionException ? exception.Message :
            "未获得系统音频录制权限，请在系统设置中允许后重试。",
        DesktopFailure.Offline => "音箱连接中断或超时，请检查电脑和音箱的网络后重新开始。",
        DesktopFailure.Busy => "音箱正被其他设备使用，请结束其他投放后重试。",
        DesktopFailure.Compatibility => "接收端在初始化握手时关闭了连接，尚未开始发送音频。当前连接方式可能不兼容。",
        DesktopFailure.Authentication => "音箱使用了当前版本尚未支持的认证流程，请导出诊断记录。",
        DesktopFailure.Encoder => "音频编码器缺失或运行失败，请检查测试包是否完整。",
        DesktopFailure.Capture => exception.Message,
        _ => $"投放失败：{exception.Message}"
    };

    private void Publish(CastStatus value)
    {
        lock (statusSync) Volatile.Write(ref status, value);
        StatusChanged?.Invoke(this, value);
    }
    private void PublishForSession(ICastSession session, Func<CastStatus, CastStatus> update)
    {
        CastStatus value;
        lock (statusSync)
        {
            if (!ReferenceEquals(active, session) || !IsCasting(status.State) || lifetime?.IsCancellationRequested == true) return;
            value = update(status);
            Volatile.Write(ref status, value);
        }
        StatusChanged?.Invoke(this, value);
    }
    private async void OnSuspending(object? sender, EventArgs args)
    {
        try { await StopAsync("电脑已休眠；唤醒后可重新开始投放。").ConfigureAwait(false); }
        catch (Exception ex) { Publish(new(DesktopCastState.Error, ex.Message)); }
    }
    public async ValueTask DisposeAsync()
    {
        if (disposed) return;
        disposed = true;
        platform.Suspending -= OnSuspending;
        await StopAsync().ConfigureAwait(false);
        lifetime?.Dispose();
    }
}

public sealed class AudioCaptureException(string message, Exception? inner = null) : Exception(message, inner);
public sealed class AudioInputPermissionException() : UnauthorizedAccessException(
    "系统未允许音频输入，请在系统设置的隐私与安全性→麦克风中允许 MiPlay。");
